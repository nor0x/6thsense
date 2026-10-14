using System.Globalization;
using SixthSense.Core.Model;
using SixthSense.Core.Storage;

namespace SixthSense.Core.Ingest;

public sealed record ImportResult(string FileName, Guid? NoteId, string? Title, string? Error, bool Replaced = false);

/// <param name="FolderPath">Pin the note to this folder.</param>
/// <param name="Replace">Update the note previously imported from a file with the same name instead of adding a new one.</param>
/// <param name="AutoPlace">Let <c>PlacementService</c> pick a folder once the note is embedded (desktop folder drops).</param>
/// <param name="Hint">Where the file came from (relative path inside a dropped folder); helps placement.</param>
/// <param name="ReplaceNoteId">Update exactly this note (a sync client saved an edited file).</param>
/// <param name="ClientId">Client-generated upload id; importing the same id again returns the existing note.</param>
/// <param name="Description">
/// Markdown describing the file, from whoever made it (e.g. an agent saving an image it generated). It becomes the
/// note's text, together with any text in the file, and no vision model is asked to describe the file's images.
/// </param>
public sealed record ImportOptions(
    string? FolderPath = null,
    bool Replace = false,
    bool AutoPlace = false,
    string? Hint = null,
    Guid? ReplaceNoteId = null,
    string? ClientId = null,
    string? Description = null);

/// <summary>
/// Turns an uploaded file (UI drop, REST, desktop folder or an agent over MCP) into a note and queues it for ingest,
/// so it is chunked, embedded and linked like any other note. The original bytes are kept in the knowledge file.
/// </summary>
public sealed class FileImportService(IngestQueue queue)
{
    public const long MaxFileSize = 100_000_000;

    public Task<ImportResult> ImportAsync(KnowledgeStore store, string userKey, string fileName, Stream content, string? folderPath = null, bool replace = false, CancellationToken ct = default) =>
        ImportAsync(store, userKey, fileName, content, new ImportOptions(folderPath, replace), ct);

    public async Task<ImportResult> ImportAsync(KnowledgeStore store, string userKey, string fileName, Stream content, ImportOptions options, CancellationToken ct = default)
    {
        fileName = Path.GetFileName(fileName.Trim());
        try
        {
            var snapshot = await store.GetSnapshotAsync(ct);
            if (options.ClientId is { Length: > 0 } clientId &&
                snapshot.Notes.Values.FirstOrDefault(n => n.Data.SyncClientId == clientId) is { } already)
                return new ImportResult(fileName, already.Id, already.Data.Title, null);

            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, ct);
            if (buffer.Length > MaxFileSize) throw new InvalidDataException($"Files larger than {MaxFileSize / 1_000_000} MB are not supported.");
            var bytes = buffer.ToArray();

            var doc = await ConvertAsync(fileName, bytes, options.Hint, ct);
            // Markdown and text files are their own note, so there is nothing to describe.
            var described = !string.IsNullOrWhiteSpace(options.Description) && !DocumentImporter.IsPlainText(fileName);
            if (described) doc = WithDescription(doc, options.Description!, fileName, bytes, options.Hint);
            var folder = string.IsNullOrWhiteSpace(options.FolderPath) ? null : options.FolderPath;

            var existing = options.ReplaceNoteId is { } id ? snapshot.Notes.GetValueOrDefault(id)
                : options.Replace ? snapshot.FindNoteByFileName(fileName) : null;
            if (options.ReplaceNoteId is not null && existing is null) throw new KeyNotFoundException("The note no longer exists.");

            Guid noteId;
            string title;
            if (existing is not null)
            {
                // A replaced file keeps its place unless the caller pins it somewhere.
                var note = await store.UpdateNoteAsync(existing.Id, new NotePatch(Title: doc.Title, Markdown: doc.Markdown, FolderPath: folder), ct);
                (noteId, title) = (existing.Id, note!.Title);
            }
            else
            {
                var note = await store.CreateNoteAsync(new NoteInput(doc.Title, doc.Markdown, folder, Source: KnowledgeSnapshot.ImportSourcePrefix + fileName), ct);
                (noteId, title) = (note.Id, note.Title);
                if (options.AutoPlace || options.Hint is not null || options.ClientId is not null)
                    await store.UpdateNoteDataAsync(noteId, d =>
                    {
                        d.PlacementPending = options.AutoPlace && folder is null;
                        d.PlacementHint = options.Hint;
                        d.SyncClientId = options.ClientId;
                    }, ct);
            }

            if (DocumentImporter.IsPlainText(fileName)) await store.UpdateNoteDataAsync(noteId, d => d.FileName = fileName, ct);
            else await store.PutBlobAsync(noteId, fileName, DocumentImporter.ContentType(fileName), bytes, ct);
            if (DocumentImporter.IsConverted(fileName) || described)
                await store.UpdateNoteDataAsync(noteId, d =>
                {
                    // Images are described by IngestPipeline once a vision model is available.
                    d.ExtractionPending = !described && doc.Images > 0;
                    d.ExtractedBy = described ? "agent" : "text";
                }, ct);
            queue.EnqueueNote(userKey, noteId);
            return new ImportResult(fileName, noteId, title, null, Replaced: existing is not null);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new ImportResult(fileName, null, null, e.Message);
        }
    }

    /// <summary>Converts to markdown; files that can't be converted still become a note describing the file, so they can be found and placed.</summary>
    private static async Task<ImportedDocument> ConvertAsync(string fileName, byte[] bytes, string? hint, CancellationToken ct)
    {
        if (DocumentImporter.IsSupported(fileName))
        {
            try
            {
                var doc = await DocumentImporter.ImportAsync(fileName, new MemoryStream(bytes, writable: false), ct);
                // Only images (a photo, a scan): describe the file until a vision model has looked at them.
                return doc.Markdown.Length > 0 ? doc : Stub(fileName, bytes, hint) with { Images = doc.Images };
            }
            catch (Exception e) when (e is not OperationCanceledException) { /* not convertible (corrupt, …): describe it instead */ }
        }
        return Stub(fileName, bytes, hint);
    }

    private static ImportedDocument Stub(string fileName, byte[] bytes, string? hint)
    {
        var title = IngestPipeline.ImportedTitle(fileName);
        var ext = Path.GetExtension(fileName).TrimStart('.').ToUpperInvariant();
        var markdown = $"# {title}\n\n{(ext.Length > 0 ? ext + " file" : "File")} `{fileName}` ({FormatSize(bytes.LongLength)}).\n";
        if (!string.IsNullOrWhiteSpace(hint)) markdown += $"\nOriginally at `{hint}`.\n";
        return new ImportedDocument(title, markdown);
    }

    /// <summary>The given description, followed by the text found in the file (if the file has more than images).</summary>
    private static ImportedDocument WithDescription(ImportedDocument doc, string description, string fileName, byte[] bytes, string? hint)
    {
        description = description.ReplaceLineEndings("\n").Trim();
        var stub = Stub(fileName, bytes, hint);
        var title = DocumentImporter.FirstHeading(description) ?? (doc.Title == stub.Title ? stub.Title : doc.Title);
        var markdown = DocumentImporter.FirstHeading(description) is null ? $"# {title}\n\n{description}\n" : description + "\n";
        if (doc.Markdown != stub.Markdown && doc.Markdown.Trim() is { Length: > 0 } text)
            markdown += $"\n## Content\n\n{text}\n";
        return new ImportedDocument(title, markdown);
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0 / 1024.0:0.#} MB"),
    };
}
