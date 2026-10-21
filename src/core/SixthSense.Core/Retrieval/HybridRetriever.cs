using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using SixthSense.Core.AI;
using SixthSense.Core.Ingest;
using SixthSense.Core.Model;
using SixthSense.Core.Storage;

namespace SixthSense.Core.Retrieval;

[JsonConverter(typeof(JsonStringEnumConverter<RetrievalMode>))]
public enum RetrievalMode { Local, Global }

/// <param name="NoteIds">Restricts retrieval to these notes (e.g. imported files the user asks about).</param>
public sealed record RetrievalRequest(string Query, RetrievalMode Mode = RetrievalMode.Local, int TopK = 8, int MaxTokens = 4000, IReadOnlyList<Guid>? NoteIds = null);

/// <param name="Origin">Where the note came from, if it was saved from a connected service (<see cref="NoteOrigin.Describe"/>).</param>
public sealed record ChunkHit(Guid NoteId, string NoteTitle, string HeadingPath, string Text, double Score, string? Origin = null);
public sealed record EntityHit(Guid Id, string Name, string Type, string Description, IReadOnlyList<string> Relations);
public sealed record NoteRef(Guid Id, string Title, string Reason);
public sealed record TopicHit(Guid Id, string Name, string Summary, IReadOnlyList<NoteRef> Notes, double Score);

public sealed record RetrievalResult(
    string Query,
    RetrievalMode Mode,
    IReadOnlyList<ChunkHit> Chunks,
    IReadOnlyList<EntityHit> Entities,
    IReadOnlyList<NoteRef> RelatedNotes,
    IReadOnlyList<TopicHit> Topics,
    string Markdown,
    IReadOnlyList<NoteRef>? Scope = null);

/// <summary>
/// Hybrid retrieval: vector + BM25 over chunks fused with reciprocal rank fusion, boosted and expanded
/// through the entity graph (Graph RAG), rendered as citation-rich markdown for LLM context windows.
/// </summary>
public sealed class HybridRetriever(AiServices ai)
{
    private const int Rrf = 60;
    private const int MaxChunksPerNote = 3;
    private static readonly ConditionalWeakTable<KnowledgeSnapshot, Bm25Index> Indexes = new();

    public async Task<RetrievalResult> RetrieveAsync(KnowledgeStore store, RetrievalRequest request, CancellationToken ct = default)
    {
        using var activity = AiActivity.Begin(store, "search");
        var s = await store.GetSnapshotAsync(ct);
        var query = request.Query.Trim();
        var topK = Math.Clamp(request.TopK, 1, 50);
        float[]? queryVector = null;
        if (ai.Embeddings is { } emb && query.Length > 0)
            queryVector = (await emb.GenerateVectorAsync(query, cancellationToken: ct)).ToArray();

        // Scoped to specific notes: global topic summaries don't apply, retrieve within the scope only.
        if (request.NoteIds is { Count: > 0 } ids)
        {
            var scope = ids.Where(s.Notes.ContainsKey).ToHashSet();
            var scoped = await ScopedAsync(store, s, query, queryVector, scope, topK, request.MaxTokens, ct);
            return scoped with { Markdown = Render(scoped, request.MaxTokens) };
        }

        var local = await LocalAsync(store, s, query, queryVector, request.Mode == RetrievalMode.Global ? Math.Min(3, topK) : topK, ct);
        var topics = request.Mode == RetrievalMode.Global ? await GlobalAsync(store, s, query, queryVector, topK, ct) : [];

        var result = local with { Mode = request.Mode, Topics = topics };
        return result with { Markdown = Render(result, request.MaxTokens) };
    }

    /// <summary>
    /// Retrieval inside a fixed set of notes. If they fit the token budget, all of their chunks are returned in
    /// document order (so "summarize this file" sees the whole file); otherwise chunks are ranked within the scope.
    /// </summary>
    private async Task<RetrievalResult> ScopedAsync(KnowledgeStore store, KnowledgeSnapshot s, string query, float[]? queryVector, HashSet<Guid> scope, int topK, int maxTokens, CancellationToken ct)
    {
        var scopeRefs = scope.Select(id => new NoteRef(id, s.Notes[id].Data.Title, "scope")).ToList();
        var chunksByNote = s.Chunks.Values
            .Where(c => scope.Contains(c.Data.NoteId))
            .GroupBy(c => c.Data.NoteId)
            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.Data.Index).ToList());
        // Units of retrieval: chunks, or the note itself when it hasn't been chunked yet.
        var units = scope.SelectMany(n => chunksByNote.TryGetValue(n, out var cs) ? cs.Select(c => c.Id) : [n]).ToList();

        var budget = Math.Max(500, maxTokens) * 4;
        var chunks = units.Select(id => ToHit(s, id, 0, full: true)).OfType<ChunkHit>().ToList();
        if (chunks.Sum(c => c.Text.Length + c.HeadingPath.Length + 60) > budget * 0.9)
        {
            var scores = new Dictionary<Guid, double>();
            void Fuse(IEnumerable<Guid> ranked)
            {
                var rank = 0;
                foreach (var id in ranked) scores[id] = scores.GetValueOrDefault(id) + 1.0 / (Rrf + ++rank);
            }
            var unitSet = units.ToHashSet();
            Fuse(Indexes.GetValue(s, BuildIndex).Search(query, 200).Select(h => h.Id).Where(unitSet.Contains).Take(30));
            if (queryVector is not null)
            {
                var vectors = await store.GetVectorsAsync(units, ct);
                Fuse(vectors.OrderByDescending(v => VectorMath.Cosine(queryVector, v.Value)).Take(30).Select(v => v.Key));
            }
            // Always give every scoped note an entry point, even when nothing matches the wording.
            foreach (var n in scope)
                if (chunksByNote.TryGetValue(n, out var cs) ? !cs.Any(c => scores.ContainsKey(c.Id)) : !scores.ContainsKey(n))
                    scores[chunksByNote.TryGetValue(n, out var first) ? first[0].Id : n] = 0;

            chunks = scores.OrderByDescending(x => x.Value)
                .Select(x => ToHit(s, x.Key, x.Value)).OfType<ChunkHit>()
                .Take(Math.Max(topK, scope.Count))
                .ToList();
        }

        var entities = scope
            .SelectMany(n => s.Out(n, Rel.Mentions)).GroupBy(e => e.To)
            .Where(g => s.Entities.ContainsKey(g.Key))
            .OrderByDescending(g => g.Count())
            .Take(10)
            .Select(g => ToEntityHit(s, s.Entities[g.Key]))
            .ToList();
        var related = scope
            .SelectMany(n => s.Out(n, Rel.LinksTo).Select(e => e.To).Concat(s.In(n, Rel.LinksTo).Select(e => e.From)))
            .Where(id => !scope.Contains(id) && s.Notes.ContainsKey(id))
            .Distinct()
            .Take(8)
            .Select(id => new NoteRef(id, s.Notes[id].Data.Title, "linked"))
            .ToList();

        return new RetrievalResult(query, RetrievalMode.Local, chunks, entities, related, [], "", scopeRefs);
    }

    private async Task<RetrievalResult> LocalAsync(KnowledgeStore store, KnowledgeSnapshot s, string query, float[]? queryVector, int topK, CancellationToken ct)
    {
        var scores = new Dictionary<Guid, double>(); // chunk id (or note id for un-chunked notes) -> score

        void Fuse(IEnumerable<Guid> ranked, double weight = 1)
        {
            var rank = 0;
            foreach (var id in ranked) scores[id] = scores.GetValueOrDefault(id) + weight / (Rrf + ++rank);
        }

        // 1. keyword
        var bm25 = Indexes.GetValue(s, BuildIndex);
        Fuse(bm25.Search(query, 30).Select(h => h.Id));

        // 2. vectors
        var seedEntities = new Dictionary<Guid, double>();
        if (queryVector is not null)
        {
            Fuse((await store.VectorSearchAsync(Labels.Chunk, queryVector, 30, ct)).Select(h => h.Id));
            var rank = 0;
            foreach (var (id, _) in await store.VectorSearchAsync(Labels.Entity, queryVector, 6, ct))
                seedEntities[id] = 1.0 / (Rrf + ++rank);
        }

        // 3. entities named literally in the query
        var queryKey = " " + EntityExtractor.EntityKey(query) + " ";
        foreach (var e in s.Entities.Values)
            if (e.Data.Aliases.Append(e.Data.Name).Any(n => queryKey.Contains(" " + EntityExtractor.EntityKey(n) + " ", StringComparison.Ordinal)))
                seedEntities[e.Id] = seedEntities.GetValueOrDefault(e.Id) + 1.0 / (Rrf + 1);

        // 4. graph boost: chunks of notes that mention seed entities
        var noteBoost = new Dictionary<Guid, double>();
        foreach (var (entityId, weight) in seedEntities)
            foreach (var e in s.In(entityId, Rel.Mentions))
                noteBoost[e.From] = noteBoost.GetValueOrDefault(e.From) + weight;

        foreach (var (noteId, boost) in noteBoost)
        {
            var noteChunks = s.In(noteId, Rel.PartOf).Select(e => e.From).ToList();
            if (noteChunks.Count == 0) { scores[noteId] = scores.GetValueOrDefault(noteId) + 0.5 * boost; continue; }
            // Only boost chunks that already matched, plus the first chunk as an entry point.
            var matched = noteChunks.Where(scores.ContainsKey).ToList();
            if (matched.Count == 0) matched = [noteChunks.OrderBy(c => s.Chunks.TryGetValue(c, out var ch) ? ch.Data.Index : 0).First()];
            foreach (var c in matched) scores[c] = scores.GetValueOrDefault(c) + 0.5 * boost;
        }

        // 5. select diverse top chunks
        var perNote = new Dictionary<Guid, int>();
        var chunks = new List<ChunkHit>();
        foreach (var (id, score) in scores.OrderByDescending(x => x.Value))
        {
            var hit = ToHit(s, id, score);
            if (hit is null) continue;
            if (perNote.GetValueOrDefault(hit.NoteId) >= MaxChunksPerNote) continue;
            perNote[hit.NoteId] = perNote.GetValueOrDefault(hit.NoteId) + 1;
            chunks.Add(hit);
            if (chunks.Count >= topK) break;
        }

        // 6. entity context: seeds + entities frequently mentioned by top notes
        var topNotes = chunks.Select(c => c.NoteId).Distinct().ToList();
        var entityScores = new Dictionary<Guid, double>(seedEntities);
        foreach (var n in topNotes)
            foreach (var e in s.Out(n, Rel.Mentions))
                entityScores[e.To] = entityScores.GetValueOrDefault(e.To) + 1.0 / (Rrf + 10);
        var entities = entityScores
            .Where(x => s.Entities.ContainsKey(x.Key))
            .OrderByDescending(x => x.Value)
            .Take(10)
            .Select(x => ToEntityHit(s, s.Entities[x.Key]))
            .ToList();

        // 7. related notes: wikilink neighbours + notes sharing entities
        var related = new Dictionary<Guid, (double Score, string Reason)>();
        void Relate(Guid id, double score, string reason)
        {
            if (topNotes.Contains(id) || !s.Notes.ContainsKey(id)) return;
            var cur = related.GetValueOrDefault(id);
            related[id] = (cur.Score + score, cur.Reason ?? reason);
        }
        foreach (var n in topNotes)
        {
            var title = s.Notes[n].Data.Title;
            foreach (var e in s.Out(n, Rel.LinksTo)) Relate(e.To, 1, $"linked from “{title}”");
            foreach (var e in s.In(n, Rel.LinksTo)) Relate(e.From, 1, $"links to “{title}”");
        }
        foreach (var entity in entities.Take(5))
            foreach (var e in s.In(entity.Id, Rel.Mentions))
                Relate(e.From, 0.5, $"mentions {entity.Name}");
        var relatedNotes = related
            .OrderByDescending(x => x.Value.Score)
            .Take(8)
            .Select(x => new NoteRef(x.Key, s.Notes[x.Key].Data.Title, x.Value.Reason))
            .ToList();

        return new RetrievalResult(query, RetrievalMode.Local, chunks, entities, relatedNotes, [], "");
    }

    private async Task<IReadOnlyList<TopicHit>> GlobalAsync(KnowledgeStore store, KnowledgeSnapshot s, string query, float[]? queryVector, int topK, CancellationToken ct)
    {
        if (s.Topics.Count == 0) return [];
        var scores = new Dictionary<Guid, double>();
        var rank = 0;
        var docs = s.Topics.Values.Select(t => (t.Id, $"{t.Data.Name} {t.Data.Summary} {string.Join(' ', NotesIn(s, t.Id).Select(n => n.Title))}"));
        foreach (var (id, _) in new Bm25Index(docs).Search(query, 20)) scores[id] = 1.0 / (Rrf + ++rank);

        if (queryVector is not null)
        {
            var vectors = await store.GetVectorsAsync(s.Topics.Keys, ct);
            rank = 0;
            foreach (var (id, _) in vectors.Select(v => (v.Key, Score: VectorMath.Cosine(queryVector, v.Value))).OrderByDescending(x => x.Score).Take(20))
                scores[id] = scores.GetValueOrDefault(id) + 1.0 / (Rrf + ++rank);
        }

        return scores
            .OrderByDescending(x => x.Value)
            .Take(Math.Min(topK, 6))
            .Select(x =>
            {
                var t = s.Topics[x.Key];
                var notes = NotesIn(s, t.Id).Take(12).Select(n => new NoteRef(n.Id, n.Title, "")).ToList();
                var path = string.Join(" › ", s.TopicPath(t.Id).Select(p => p.Data.Name));
                return new TopicHit(t.Id, path, t.Data.Summary, notes, x.Value);
            })
            .ToList();
    }

    private static IEnumerable<(Guid Id, string Title)> NotesIn(KnowledgeSnapshot s, Guid topicId)
    {
        var direct = s.In(topicId, Rel.InTopic).Select(e => e.From);
        var nested = s.In(topicId, Rel.SubtopicOf).SelectMany(e => NotesIn(s, e.From).Select(n => n.Id));
        return direct.Concat(nested).Distinct().Where(s.Notes.ContainsKey).Select(id => (id, s.Notes[id].Data.Title));
    }

    private static Bm25Index BuildIndex(KnowledgeSnapshot s)
    {
        var chunked = s.Chunks.Values.Select(c => c.Data.NoteId).ToHashSet();
        var docs = s.Chunks.Values.Select(c => (c.Id, $"{c.Data.HeadingPath}\n{c.Data.Text}"))
            .Concat(s.Notes.Values.Where(n => !chunked.Contains(n.Id)).Select(n => (n.Id, $"{n.Data.Title}\n{n.Data.Markdown}")));
        return new Bm25Index(docs);
    }

    private static ChunkHit? ToHit(KnowledgeSnapshot s, Guid id, double score, bool full = false)
    {
        if (s.Chunks.TryGetValue(id, out var c) && s.Notes.TryGetValue(c.Data.NoteId, out var note))
            return new ChunkHit(note.Id, note.Data.Title, c.Data.HeadingPath, c.Data.Text, score, note.Data.Origin?.Describe());
        if (s.Notes.TryGetValue(id, out var n))
            return new ChunkHit(n.Id, n.Data.Title, n.Data.Title, full || n.Data.Markdown.Length <= 3000 ? n.Data.Markdown : n.Data.Markdown[..3000], score, n.Data.Origin?.Describe());
        return null;
    }

    private static EntityHit ToEntityHit(KnowledgeSnapshot s, EntityNode e)
    {
        var relations = s.Out(e.Id, Rel.RelatedTo)
            .Where(r => s.Entities.ContainsKey(r.To))
            .Select(r => $"→ {s.Entities[r.To].Data.Name}: {r.Description}")
            .Concat(s.In(e.Id, Rel.RelatedTo)
                .Where(r => s.Entities.ContainsKey(r.From))
                .Select(r => $"← {s.Entities[r.From].Data.Name}: {r.Description}"))
            .Take(6)
            .ToList();
        return new EntityHit(e.Id, e.Data.Name, e.Data.Type, e.Data.Description, relations);
    }

    public static string Render(RetrievalResult r, int maxTokens)
    {
        var budget = Math.Max(500, maxTokens) * 4; // ~4 chars per token
        var sb = new StringBuilder();
        sb.AppendLine($"# Knowledge context for: {r.Query}");
        if (r.Scope is { Count: > 0 }) sb.AppendLine("Scoped to: " + string.Join(", ", r.Scope.Select(n => $"{n.Title} (note:{n.Id})")));

        if (r.Topics.Count > 0)
        {
            sb.AppendLine().AppendLine("## Topics");
            foreach (var t in r.Topics)
            {
                if (sb.Length > budget) break;
                sb.AppendLine($"### {t.Name}").AppendLine(t.Summary);
                if (t.Notes.Count > 0) sb.AppendLine("Notes: " + string.Join(", ", t.Notes.Select(n => $"{n.Title} (note:{n.Id})")));
                sb.AppendLine();
            }
        }

        if (r.Chunks.Count > 0)
        {
            sb.AppendLine().AppendLine("## Relevant excerpts");
            foreach (var c in r.Chunks)
            {
                var origin = c.Origin is null ? "" : $" · saved from {c.Origin}";
                var block = $"\n### {c.HeadingPath.Replace(" > ", " › ")}\nSource: note:{c.NoteId}{origin}\n\n{c.Text.Trim()}\n";
                if (sb.Length + block.Length > budget)
                {
                    var room = budget - sb.Length - 200;
                    if (room > 300) sb.Append(block[..room]).AppendLine("…");
                    break;
                }
                sb.Append(block);
            }
        }

        if (r.Entities.Count > 0 && sb.Length < budget)
        {
            sb.AppendLine().AppendLine("## Entities");
            foreach (var e in r.Entities)
            {
                if (sb.Length > budget) break;
                sb.AppendLine($"- **{e.Name}** ({e.Type}): {e.Description}");
                foreach (var rel in e.Relations) sb.AppendLine($"  - {rel}");
            }
        }

        if (r.RelatedNotes.Count > 0 && sb.Length < budget)
        {
            sb.AppendLine().AppendLine("## Related notes");
            foreach (var n in r.RelatedNotes) sb.AppendLine($"- {n.Title} (note:{n.Id}) — {n.Reason}");
        }

        if (r.Chunks.Count == 0 && r.Topics.Count == 0) sb.AppendLine().AppendLine("_No matching knowledge found._");
        return sb.ToString().ReplaceLineEndings("\n");
    }
}
