using System.Collections.Concurrent;
using System.ComponentModel;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SixthSense.Core.AI;
using SixthSense.Core.Model;
using SixthSense.Core.Storage;

namespace SixthSense.Core.Topics;

/// <summary>
/// Picks a folder for a note that has none: an existing topic or user folder when one fits, otherwise
/// (with a chat model) a new topic folder — possibly as a subfolder of an existing one. The system never pins
/// notes to folders on its own, except into folders the user made.
/// </summary>
public sealed class PlacementService(AiServices ai, ILogger<PlacementService> logger)
{
    internal const float ConfidentScore = 0.55f;
    internal const float ConfidentMargin = 0.05f;
    internal const float FallbackScore = 0.3f;
    private const float DepthBonus = 0.02f;
    private const int MaxDepth = 3;
    private const int MaxCandidatesForChat = 40;

    private readonly ConcurrentDictionary<string, float[]> _nameVectors = new();

    private sealed record Candidate(string Path, Guid? TopicId, float[] Vector, int Depth, string Summary);

    public sealed record Placement(string Path, Guid? TopicId, bool Created);

    /// <summary>Places the note if it has neither a pinned folder nor a topic. Returns where it went (null: left unsorted).</summary>
    public async Task<Placement?> PlaceAsync(KnowledgeStore store, Guid noteId, CancellationToken ct)
    {
        using var activity = AiActivity.Begin(store, "placement", noteId);
        var s = await store.GetSnapshotAsync(ct);
        if (!s.Notes.TryGetValue(noteId, out var note)) return null;
        try
        {
            if (note.Data.FolderPath is { Length: > 0 } || s.TopicOf(noteId) is { } t && s.Topics.ContainsKey(t)) return null;
            if (ai.Embeddings is null) return null;

            var noteVector = (await store.GetVectorsAsync([noteId], ct)).GetValueOrDefault(noteId);
            if (noteVector is null) return null;

            var candidates = await CandidatesAsync(store, s, noteId, ct);
            var ranked = candidates
                .Select(c => (Candidate: c, Score: VectorMath.Cosine(noteVector, c.Vector) + DepthBonus * c.Depth))
                .OrderByDescending(x => x.Score)
                .ToList();

            Placement? placement = null;
            if (ranked.Count > 0 && ranked[0].Score >= ConfidentScore && (ranked.Count == 1 || ranked[0].Score - ranked[1].Score >= ConfidentMargin))
                placement = await ApplyAsync(store, noteId, ranked[0].Candidate, ct);
            else if (ai.Chat is { } chat)
                placement = await AskAsync(store, chat, note, noteVector, ranked.Select(r => r.Candidate).ToList(), candidates, ct);

            if (placement is null && ranked.Count > 0 && ranked[0].Score >= FallbackScore)
                placement = await ApplyAsync(store, noteId, ranked[0].Candidate, ct);
            return placement;
        }
        finally
        {
            if (note.Data.PlacementPending) await store.UpdateNoteDataAsync(noteId, d => d.PlacementPending = false, ct);
        }
    }

    private async Task<List<Candidate>> CandidatesAsync(KnowledgeStore store, KnowledgeSnapshot s, Guid exclude, CancellationToken ct)
    {
        var pinned = s.Notes.Values
            .Where(n => n.Id != exclude && n.Data.FolderPath is { Length: > 0 })
            .GroupBy(n => n.Data.FolderPath!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(n => n.Id).ToList(), StringComparer.OrdinalIgnoreCase);
        var vectors = await store.GetVectorsAsync(s.Topics.Keys.Concat(pinned.Values.SelectMany(v => v)), ct);

        var result = new List<Candidate>();
        foreach (var t in s.Topics.Values)
        {
            if (!vectors.TryGetValue(t.Id, out var v)) continue;
            var path = s.TopicPath(t.Id);
            result.Add(new Candidate(string.Join('/', path.Select(p => p.Data.Name)), t.Id, v, path.Count, t.Data.Summary));
        }

        var userFolders = pinned.Keys.Concat(s.Folders).Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(f => result.All(c => !string.Equals(c.Path, f, StringComparison.OrdinalIgnoreCase)));
        foreach (var folder in userFolders)
        {
            var members = pinned.GetValueOrDefault(folder)?.Where(vectors.ContainsKey).Select(id => vectors[id]).ToList();
            var v = members is { Count: > 0 } ? VectorMath.Mean(members) : await NameVectorAsync(folder, ct);
            if (v is null) continue;
            var depth = folder.Split('/').Length;
            result.Add(new Candidate(folder, null, v, depth, members is { Count: > 0 } ? $"Your folder ({members.Count} notes)" : "Your folder (empty)"));
        }
        return result;
    }

    private async Task<float[]?> NameVectorAsync(string path, CancellationToken ct)
    {
        var key = $"{ai.EmbeddingModel}\n{path}";
        if (_nameVectors.TryGetValue(key, out var cached)) return cached;
        var vector = (await ai.Embeddings!.GenerateVectorAsync(path.Replace('/', ' '), cancellationToken: ct)).ToArray();
        return _nameVectors[key] = vector;
    }

    private static async Task<Placement> ApplyAsync(KnowledgeStore store, Guid noteId, Candidate target, CancellationToken ct)
    {
        if (target.TopicId is { } topicId) await store.SetNoteTopicAsync(noteId, topicId, ct);
        else await store.UpdateNoteDataAsync(noteId, d => d.FolderPath = target.Path, ct);
        return new Placement(target.Path, target.TopicId, false);
    }

    public sealed class FolderChoice
    {
        [Description("Full folder path, segments separated by '/'. Either one of the listed folders exactly, or a new folder (at most one new segment below a listed folder, or a new top-level folder).")]
        public string Path { get; set; } = "";
        [Description("True when the path is a new folder to create")]
        public bool IsNew { get; set; }
        [Description("For a new folder: 2-3 sentences describing what belongs in it")]
        public string? Summary { get; set; }
    }

    private async Task<Placement?> AskAsync(KnowledgeStore store, IChatClient chat, NoteNode note, float[] noteVector,
        List<Candidate> ranked, List<Candidate> all, CancellationToken ct)
    {
        FolderChoice choice;
        try
        {
            var listing = ranked.Count == 0
                ? "(no folders yet)"
                : string.Join("\n", ranked.Take(MaxCandidatesForChat).OrderBy(c => c.Path, StringComparer.OrdinalIgnoreCase)
                    .Select(c => $"- {c.Path}{(c.Summary.Length > 0 ? " — " + KnowledgeSnapshot.Snippet(c.Summary, 160) : "")}"));
            var hint = note.Data.PlacementHint is { Length: > 0 } h ? $"\nThe user dropped it as: {h}" : "";
            var response = await chat.GetResponseAsync<FolderChoice>(
            [
                new ChatMessage(ChatRole.System,
                    "You file documents into a personal knowledge base's folder tree, like a well-organized person would. " +
                    "Prefer an existing folder when it fits; the most specific fitting one. Only create a new folder when nothing fits, " +
                    $"with a short 1-3 word name in the document's language, at most {MaxDepth} levels deep. Where the user dropped the file is only a hint."),
                new ChatMessage(ChatRole.User,
                    $"Folders:\n{listing}\n\nDocument: {note.Data.Title}{hint}\n{KnowledgeSnapshot.Snippet(note.Data.Markdown, 600)}\n\nWhich folder should it go in?"),
            ], cancellationToken: ct);
            if (!response.TryGetResult(out var r) || string.IsNullOrWhiteSpace(r.Path)) return null;
            choice = r;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Folder placement by chat model failed for note {NoteId}", note.Id);
            return null;
        }

        var segments = choice.Path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0) return null;
        var path = string.Join('/', segments);

        if (all.FirstOrDefault(c => string.Equals(c.Path, path, StringComparison.OrdinalIgnoreCase)) is { } existing)
            return await ApplyAsync(store, note.Id, existing, ct);

        // New folder: attach below the deepest existing ancestor, one new level at most.
        Candidate? parent = null;
        for (var i = segments.Length - 1; i > 0 && parent is null; i--)
        {
            var prefix = string.Join('/', segments[..i]);
            parent = all.FirstOrDefault(c => string.Equals(c.Path, prefix, StringComparison.OrdinalIgnoreCase));
        }
        var depth = (parent?.Depth ?? 0) + 1;
        if (depth > MaxDepth) return parent is null ? null : await ApplyAsync(store, note.Id, parent, ct);
        var name = segments[^1];

        if (parent is { TopicId: null })
        {
            // Below a folder the user made: a plain subfolder of it.
            var folderPath = $"{parent.Path}/{name}";
            await store.UpdateNoteDataAsync(note.Id, d => d.FolderPath = folderPath, ct);
            return new Placement(folderPath, null, true);
        }

        var topicId = await store.CreateTopicAsync(
            new TopicData { Name = name, Summary = choice.Summary?.Trim() ?? "", Level = depth - 1 },
            parent?.TopicId, noteVector, ai.EmbeddingModel, ct);
        await store.SetNoteTopicAsync(note.Id, topicId, ct);
        logger.LogInformation("Created folder {Path} for note {NoteId}", parent is null ? name : $"{parent.Path}/{name}", note.Id);
        return new Placement(parent is null ? name : $"{parent.Path}/{name}", topicId, true);
    }
}
