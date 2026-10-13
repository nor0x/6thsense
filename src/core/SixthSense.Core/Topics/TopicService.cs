using System.ComponentModel;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SixthSense.Core.AI;
using SixthSense.Core.Model;
using SixthSense.Core.Storage;

namespace SixthSense.Core.Topics;

/// <summary>
/// Maintains the nested topic hierarchy (new notes are placed by <see cref="PlacementService"/>): full
/// reorganization via hierarchical spherical k-means over note embeddings, LLM-named. Reorganization is stable:
/// a new cluster that mostly holds the notes of an existing topic keeps that topic's id and name, so folders
/// in the desktop integration don't move around. Topics the user renamed or moved are <c>Locked</c> and survive.
/// </summary>
public sealed partial class TopicService(AiServices ai, ILogger<TopicService> logger)
{
    private const int MinNotesForTopics = 4;
    private const int MaxLeafSize = 12;
    private const int MaxDepth = 3;
    private const double ReuseOverlap = 0.5;
    private static readonly TimeSpan MinAutoInterval = TimeSpan.FromHours(24);

    public async Task<bool> ShouldReorganizeAsync(KnowledgeStore store, CancellationToken ct)
    {
        if (ai.Embeddings is null) return false;
        var s = await store.GetSnapshotAsync(ct);
        var notes = s.Notes.Count;
        if (notes < MinNotesForTopics + 2) return false;
        if (s.Topics.Count == 0) return true;
        var meta = await store.GetMetaAsync(ct);
        if (meta.LastReclusterUtc is { } last && DateTime.UtcNow - last < MinAutoInterval) return false;
        var unassigned = s.Notes.Keys.Count(n => s.TopicOf(n) is null);
        return unassigned >= Math.Max(5, notes / 4);
    }

    public async Task ReorganizeAsync(KnowledgeStore store, CancellationToken ct)
    {
        using var activity = AiActivity.Begin(store, "topics");
        if (ai.Embeddings is null) return;
        var s = await store.GetSnapshotAsync(ct);

        var locked = s.Topics.Values.Where(t => t.Data.Locked).Select(t => t.Id).ToHashSet();
        var keepNotes = s.Notes.Keys.Where(n => s.TopicOf(n) is { } t && locked.Contains(t)).ToHashSet();
        var candidates = s.Notes.Keys.Where(n => !keepNotes.Contains(n)).ToList();

        var vectors = await store.GetVectorsAsync(candidates, ct);
        var items = candidates.Where(vectors.ContainsKey).Select(id => (Id: id, Vector: VectorMath.Normalize(vectors[id]))).ToList();

        // Machine-made topics are rebuilt; each can be reused by the new cluster that matches its notes.
        var reusable = s.Topics.Keys.Where(t => !locked.Contains(t))
            .ToDictionary(t => t, t => NotesBelow(s, t));
        var reused = new HashSet<Guid>();

        if (items.Count >= MinNotesForTopics)
            await BuildLevelAsync(store, s, items, parent: null, level: 0, reusable, reused, ct);

        var obsolete = reusable.Keys.Where(t => !reused.Contains(t)).ToList();
        if (obsolete.Count > 0) await store.DeleteTopicsAsync(obsolete, ct);

        await store.UpdateMetaAsync(m => m.LastReclusterUtc = DateTime.UtcNow, ct);
        logger.LogInformation("Reorganized {Count} notes into topics", items.Count);
    }

    private static HashSet<Guid> NotesBelow(KnowledgeSnapshot s, Guid topic)
    {
        var notes = new HashSet<Guid>();
        var stack = new Stack<Guid>([topic]);
        var seen = new HashSet<Guid>();
        while (stack.TryPop(out var t))
        {
            if (!seen.Add(t)) continue;
            foreach (var e in s.In(t, Rel.InTopic)) notes.Add(e.From);
            foreach (var e in s.In(t, Rel.SubtopicOf)) stack.Push(e.From);
        }
        return notes;
    }

    /// <summary>The unused old topic whose notes overlap most with the cluster (Jaccard ≥ 0.5), if any.</summary>
    private static Guid? Match(IReadOnlyCollection<Guid> cluster, Dictionary<Guid, HashSet<Guid>> reusable, HashSet<Guid> reused)
    {
        var best = (Id: (Guid?)null, Score: 0.0);
        foreach (var (id, notes) in reusable)
        {
            if (reused.Contains(id) || notes.Count == 0) continue;
            var common = cluster.Count(notes.Contains);
            var score = common / (double)(cluster.Count + notes.Count - common);
            if (score > best.Score) best = (id, score);
        }
        return best.Score >= ReuseOverlap ? best.Id : null;
    }

    private async Task BuildLevelAsync(KnowledgeStore store, KnowledgeSnapshot s, List<(Guid Id, float[] Vector)> items, Guid? parent, int level,
        Dictionary<Guid, HashSet<Guid>> reusable, HashSet<Guid> reused, CancellationToken ct)
    {
        var k = Math.Clamp((int)Math.Round(Math.Sqrt(items.Count / 2.0)), level == 0 ? 1 : 2, level == 0 ? 10 : 8);
        var clusters = KMeans.Cluster(items.Select(i => i.Vector).ToList(), k)
            .Where(c => c.Count > 0)
            .Select(c => c.Select(i => items[i]).ToList())
            .ToList();

        // A single cluster below the root adds nothing; attach notes directly.
        if (clusters.Count <= 1 && parent is { } p)
        {
            foreach (var item in items) await store.SetNoteTopicAsync(item.Id, p, ct);
            return;
        }

        foreach (var cluster in clusters)
        {
            var centroid = VectorMath.Mean(cluster.Select(c => c.Vector).ToList());
            Guid topicId;
            if (Match(cluster.Select(c => c.Id).ToList(), reusable, reused) is { } old)
            {
                reused.Add(old);
                topicId = old;
                await store.ReuseTopicAsync(old, level, parent, centroid, ai.EmbeddingModel, ct);
            }
            else
            {
                var notes = cluster.Select(c => s.Notes[c.Id].Data).ToList();
                var (name, summary) = await NameAsync(notes, s, ct);
                topicId = await store.CreateTopicAsync(new TopicData { Name = name, Summary = summary, Level = level }, parent, centroid, ai.EmbeddingModel, ct);
            }

            if (cluster.Count > MaxLeafSize && level + 1 < MaxDepth)
                await BuildLevelAsync(store, s, cluster, topicId, level + 1, reusable, reused, ct);
            else
                foreach (var item in cluster) await store.SetNoteTopicAsync(item.Id, topicId, ct);
        }
    }

    public sealed class TopicName
    {
        [Description("2-4 word folder-style name for the topic")]
        public string Name { get; set; } = "";
        [Description("2-3 sentences summarizing what these notes cover, useful to answer broad questions")]
        public string Summary { get; set; } = "";
    }

    private async Task<(string Name, string Summary)> NameAsync(List<NoteData> notes, KnowledgeSnapshot s, CancellationToken ct)
    {
        if (ai.Chat is { } chat)
        {
            try
            {
                var listing = string.Join("\n", notes.Take(20).Select(n => $"- {n.Title}: {KnowledgeSnapshot.Snippet(n.Markdown, 240)}"));
                var response = await chat.GetResponseAsync<TopicName>(
                [
                    new ChatMessage(ChatRole.System, "You name clusters of personal notes like a well-organized person names folders. Use the notes' language."),
                    new ChatMessage(ChatRole.User, $"Name this group of notes and summarize it:\n{listing}"),
                ], cancellationToken: ct);
                if (response.TryGetResult(out var r) && !string.IsNullOrWhiteSpace(r.Name))
                    return (r.Name.Trim(), r.Summary.Trim());
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Topic naming failed; falling back to keywords");
            }
        }
        return (KeywordName(notes, s), "Notes: " + string.Join(", ", notes.Take(8).Select(n => n.Title)));
    }

    [GeneratedRegex(@"\p{L}[\p{L}\p{N}\-]{2,}")]
    private static partial Regex WordRegex();

    private static readonly HashSet<string> StopWords =
    [
        "the", "and", "for", "with", "that", "this", "from", "are", "was", "you", "your", "have", "has", "not", "but",
        "all", "can", "will", "about", "into", "how", "what", "when", "why", "notes", "note", "der", "die", "das", "und",
        "mit", "für", "von", "ist", "ein", "eine", "nicht", "auf", "den", "dem", "des", "sich", "auch", "als",
    ];

    /// <summary>TF-IDF-ish: words frequent in the cluster's titles/text but rare across the whole base.</summary>
    private static string KeywordName(List<NoteData> notes, KnowledgeSnapshot s)
    {
        static IEnumerable<string> Words(NoteData n) =>
            WordRegex().Matches(n.Title + " " + n.Title + " " + KnowledgeSnapshot.Snippet(n.Markdown, 600))
                .Select(m => m.Value.ToLowerInvariant())
                .Where(w => !StopWords.Contains(w))
                .Distinct();

        var df = s.Notes.Values.SelectMany(n => Words(n.Data)).GroupBy(w => w).ToDictionary(g => g.Key, g => g.Count());
        var total = Math.Max(1, s.Notes.Count);
        var top = notes.SelectMany(Words)
            .GroupBy(w => w)
            .Select(g => (Word: g.Key, Score: g.Count() * Math.Log(1 + total / (double)df.GetValueOrDefault(g.Key, 1))))
            .OrderByDescending(x => x.Score)
            .Take(2)
            .Select(x => char.ToUpperInvariant(x.Word[0]) + x.Word[1..])
            .ToList();
        return top.Count == 0 ? "Misc" : string.Join(" & ", top);
    }
}
