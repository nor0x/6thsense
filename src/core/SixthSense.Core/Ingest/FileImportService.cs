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
public sealed record ImportOptions(
    string? FolderPath = null,
    bool Replace = false,
    bool AutoPlace = false,
    string? Hint = null,
    Guid? ReplaceNoteId = null,
    string? ClientId = null);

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
            try { return await DocumentImporter.ImportAsync(fileName, new MemoryStream(bytes, writable: false), ct); }
            catch (Exception e) when (e is not OperationCanceledException) { /* not convertible (corrupt, scanned, …): describe it instead */ }
        }
        var title = Path.GetFileNameWithoutExtension(fileName).Trim() is { Length: > 0 } t ? t : fileName;
        var ext = Path.GetExtension(fileName).TrimStart('.').ToUpperInvariant();
        var markdown = $"# {title}\n\n{(ext.Length > 0 ? ext + " file" : "File")} `{fileName}` ({FormatSize(bytes.LongLength)}).\n";
        if (!string.IsNullOrWhiteSpace(hint)) markdown += $"\nOriginally at `{hint}`.\n";
        return new ImportedDocument(title, markdown);
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / 1024.0 / 1024.0:0.#} MB",
    };
}
