using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SixthSense.Core.AI;
using SixthSense.Core.Model;
using SixthSense.Core.Storage;
using SixthSense.Core.Topics;

namespace SixthSense.Core.Ingest;

/// <summary>
/// Turns a note into retrievable structure: chunks + embeddings, entities + relations, topic assignment.
/// Idempotent per note content (hash) and embedding model.
/// </summary>
public sealed class IngestPipeline(AiServices ai, MarkdownChunker chunker, PlacementService placement, ILogger<IngestPipeline> logger)
{
    private const float EntityMergeThreshold = 0.9f;

    public async Task<bool> ProcessNoteAsync(KnowledgeStore store, Guid noteId, bool force, CancellationToken ct)
    {
        var snapshot = await store.GetSnapshotAsync(ct);
        if (!snapshot.Notes.TryGetValue(noteId, out var note)) return false;

        var hash = Hash(note.Data.Title + "\n" + note.Data.Markdown + "\n" + ai.ChatModel);
        var model = ai.EmbeddingModel;
        var describe = note.Data.ExtractionPending && note.Data.HasBlob && ai.Vision is not null;
        if (!force && !describe && note.Data.IngestHash == hash && note.Data.IngestModel == model && note.Data.IngestError is null) return false;
        using var activity = AiActivity.Begin(store, "ingest", noteId);

        try
        {
            // 0. images (photos, scans, figures) → text, so the rest of the pipeline can index them
            string? describeError = null;
            if (describe)
            {
                describeError = await DescribeAsync(store, note, ct);
                note = (await store.GetSnapshotAsync(ct)).Notes.GetValueOrDefault(noteId) ?? note;
                hash = Hash(note.Data.Title + "\n" + note.Data.Markdown + "\n" + ai.ChatModel);
            }

            await EnsureEmbeddingModelAsync(store, ct);

            // 1. chunks (+ embeddings)
            var chunks = chunker.Chunk(note.Data.Title, note.Data.Markdown);
            float[][]? chunkVectors = null;
            if (ai.Embeddings is { } emb && chunks.Count > 0)
            {
                var inputs = chunks.Select(c => $"{c.HeadingPath}\n\n{c.Text}").ToList();
                chunkVectors = (await emb.GenerateAsync(inputs, cancellationToken: ct)).Select(e => e.Vector.ToArray()).ToArray();
            }
            await store.ReplaceChunksAsync(noteId,
                chunks.Select((c, i) => (new ChunkData { NoteId = noteId, Index = c.Index, HeadingPath = c.HeadingPath, Text = c.Text }, chunkVectors?[i])).ToList(),
                model, ct);

            // 2. note embedding = normalized mean of chunk embeddings (or the title alone for empty notes)
            if (ai.Embeddings is { } emb2)
            {
                var noteVector = chunkVectors is { Length: > 0 }
                    ? VectorMath.Mean(chunkVectors)
                    : (await emb2.GenerateVectorAsync(note.Data.Title, cancellationToken: ct)).ToArray();
                await store.SetNodeVectorAsync(noteId, noteVector, model, note.Data.Title, ct);
            }

            // 3. entities + relations
            if (ai.Chat is { } chat)
                await ExtractGraphAsync(store, noteId, note.Data, chat, ct);

            // 4. folder (existing topic / user folder, or a new one)
            await placement.PlaceAsync(store, noteId, ct);

            await store.UpdateNoteDataAsync(noteId, d => { d.IngestHash = hash; d.IngestModel = model; d.IngestError = describeError; }, ct);
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Ingest failed for note {NoteId}", noteId);
            await store.UpdateNoteDataAsync(noteId, d => { d.IngestError = ex.Message; d.PlacementPending = false; }, ct);
            return false;
        }
    }

    /// <summary>
    /// Describes the images of an imported file and puts the descriptions into the note's markdown. A title is only
    /// taken from the images when the file had none of its own. Returns an error to show on the note, if any; the
    /// note stays pending then, so the next ingest tries again.
    /// </summary>
    private async Task<string?> DescribeAsync(KnowledgeStore store, NoteNode note, CancellationToken ct)
    {
        if (store.GetBlob(note.Id) is not { } blob || !DocumentImporter.IsConverted(blob.Info.FileName))
        {
            await store.UpdateNoteDataAsync(note.Id, d => d.ExtractionPending = false, ct);
            return null;
        }

        VisualExtraction result;
        try
        {
            using var _ = AiActivity.Begin(store, "describe", note.Id);
            result = await new VisualExtractor(ai.Vision!, ai.VisionSettings).ExtractAsync(blob.Info.FileName, blob.Data, note.Data.ImageDescriptions, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Describing the images of note {NoteId} failed", note.Id);
            return $"Could not describe the images: {ex.Message}";
        }

        if (result.Markdown is not null)
        {
            var untitled = note.Data.Title == ImportedTitle(blob.Info.FileName);
            await store.UpdateNoteAsync(note.Id, new NotePatch(Title: untitled ? result.Title : null, Markdown: result.Markdown), ct);
        }
        await store.UpdateNoteDataAsync(note.Id, d =>
        {
            d.ExtractionPending = false;
            d.ExtractedBy = result.Markdown is null ? d.ExtractedBy ?? "text" : "vision:" + ai.VisionModel;
            d.ImageDescriptions = result.Descriptions.Count > 0 ? result.Descriptions : null;
        }, ct);
        return null;
    }

    /// <summary>The title an import gets when the file has no heading of its own (see <see cref="DocumentImporter"/>).</summary>
    internal static string ImportedTitle(string fileName) =>
        Path.GetFileNameWithoutExtension(fileName).Trim() is { Length: > 0 } t ? t : fileName;

    private async Task ExtractGraphAsync(KnowledgeStore store, Guid noteId, NoteData note, IChatClient chat, CancellationToken ct)
    {
        var extraction = await new EntityExtractor(chat).ExtractAsync(note.Title, note.Markdown, ct);
        var snapshot = await store.GetSnapshotAsync(ct);
        var byKey = snapshot.Entities.Values
            .SelectMany(e => e.Data.Aliases.Append(e.Data.Name).Select(n => (Key: EntityExtractor.EntityKey(n), e.Id)))
            .GroupBy(x => x.Key)
            .ToDictionary(g => g.Key, g => g.First().Id);

        var resolved = new Dictionary<string, Guid>();
        foreach (var entity in extraction.Entities)
        {
            var key = EntityExtractor.EntityKey(entity.Name);
            if (byKey.TryGetValue(key, out var existingId))
            {
                resolved[key] = existingId;
                continue;
            }

            float[]? vector = null;
            if (ai.Embeddings is { } emb)
            {
                vector = (await emb.GenerateVectorAsync($"{entity.Name}: {entity.Description}", cancellationToken: ct)).ToArray();
                var similar = await store.VectorSearchAsync(Labels.Entity, vector, 1, ct);
                if (similar.Count > 0 && similar[0].Score >= EntityMergeThreshold && snapshot.Entities.TryGetValue(similar[0].Id, out var match))
                {
                    match.Data.Aliases = match.Data.Aliases.Append(entity.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    await store.UpdateEntityAsync(match.Id, match.Data, ct);
                    resolved[key] = match.Id;
                    byKey[key] = match.Id;
                    continue;
                }
            }

            var id = await store.CreateEntityAsync(new EntityData { Name = entity.Name.Trim(), Type = entity.Type.Trim().ToLowerInvariant(), Description = entity.Description.Trim() }, vector, ai.EmbeddingModel, ct);
            resolved[key] = id;
            byKey[key] = id;
        }

        await store.ReplaceMentionsAsync(noteId, resolved.Values.ToHashSet(), ct);
        await store.RemoveRelationSourcesAsync(noteId, ct);
        foreach (var r in extraction.Relations)
        {
            if (resolved.TryGetValue(EntityExtractor.EntityKey(r.Source), out var from) &&
                resolved.TryGetValue(EntityExtractor.EntityKey(r.Target), out var to) && from != to)
                await store.UpsertRelationAsync(from, to, r.Description.Trim(), noteId, ct);
        }
        await store.CleanupOrphanEntitiesAsync(ct);
    }

    /// <summary>If the embedding model changed, vectors in the file are incompatible: record the new model and force re-ingest.</summary>
    private async Task EnsureEmbeddingModelAsync(KnowledgeStore store, CancellationToken ct)
    {
        if (ai.Embeddings is null) return;
        var meta = await store.GetMetaAsync(ct);
        if (meta.EmbeddingModel == ai.EmbeddingModel) return;
        await store.UpdateMetaAsync(m => m.EmbeddingModel = ai.EmbeddingModel, ct);
        if (meta.EmbeddingModel is not null)
            logger.LogWarning("Embedding model changed from {Old} to {New}; notes will be re-embedded as they are processed. Run 'reindex' to update all.", meta.EmbeddingModel, ai.EmbeddingModel);
    }

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..16];
}
