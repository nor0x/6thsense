using LiteGraph;
using LiteGraph.GraphRepositories.Sqlite;
using SixthSense.Core.Ingest;
using SixthSense.Core.Model;
using SixthSense.Core.Skills;

namespace SixthSense.Core.Storage;

/// <summary>
/// Typed access to one user's knowledge file (a LiteGraph SQLite database).
/// This is the only class that talks to LiteGraph directly.
/// </summary>
public sealed class KnowledgeStore : IAsyncDisposable
{
    private const string GraphName = "knowledge";

    private readonly LiteGraphClient _client;
    private readonly Guid _tenant;
    private readonly Guid _graph;
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly BlobStore _blobs;
    private readonly string _epoch = Guid.NewGuid().ToString("n")[..8];
    private long _version;
    private KnowledgeSnapshot? _snapshot;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string FilePath { get; }

    /// <summary>What agents and AI providers did with this knowledge.</summary>
    public ActivityLog Activity { get; }

    /// <summary>The user's Agent Skills, which agents can install from here.</summary>
    public SkillStore Skills { get; }

    public long Version => Interlocked.Read(ref _version);

    /// <summary>Opaque change cursor: the in-memory version, qualified by an id of this process so restarts are detected.</summary>
    public string Cursor => $"{_epoch}-{Version}";

    private KnowledgeStore(string filePath, LiteGraphClient client, Guid tenant, Guid graph, ActivityOptions? activity)
    {
        FilePath = filePath;
        Activity = new ActivityLog(filePath, activity);
        Skills = new SkillStore(filePath);
        // The desktop folder shows skills: a change to them is a change to the tree clients wait for.
        Skills.Changed += Invalidate;
        _client = client;
        _tenant = tenant;
        _graph = graph;
        _blobs = new BlobStore(filePath);
    }

    /// <summary>Completes on the next write after <paramref name="cursor"/> (immediately if it is already stale).</summary>
    public Task WaitForChangeAsync(string? cursor, CancellationToken ct)
    {
        var changed = _changed.Task;
        if (cursor != Cursor) return Task.CompletedTask;
        return changed.WaitAsync(ct);
    }

    public static Task<KnowledgeStore> OpenAsync(string filePath, CancellationToken ct = default) => OpenAsync(filePath, null, ct);

    public static async Task<KnowledgeStore> OpenAsync(string filePath, ActivityOptions? activity, CancellationToken ct = default)
    {
        var full = Path.GetFullPath(filePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        // Keep the knowledge file self-contained: LiteGraph's backup folder goes to temp, and the
        // (unused, file-based) vector index folder it creates next to the database is removed again.
        var storage = new StorageSettings { BackupsDirectory = Path.Combine(Path.GetTempPath(), "sixthsense", "backups") };
        var client = new LiteGraphClient(new SqliteGraphRepository(full, false), null, null, storage, true);
        client.Logging.Enable = false;
        client.InitializeRepository();
        var indexDir = Path.Combine(Path.GetDirectoryName(full)!, "indexes");
        try { if (Directory.Exists(indexDir) && !Directory.EnumerateFileSystemEntries(indexDir).Any()) Directory.Delete(indexDir); }
        catch (IOException) { /* in use by another store in the same folder */ }

        TenantMetadata? tenant = null;
        await foreach (var t in client.Tenant.ReadMany(EnumerationOrderEnum.CreatedAscending, 0, ct)) { tenant = t; break; }
        tenant ??= await client.Tenant.Create(new TenantMetadata { Name = "sixthsense" }, ct);

        var graph = await client.Graph.ReadFirst(tenant.GUID, GraphName, null, null, null, EnumerationOrderEnum.CreatedAscending, true, false, ct)
                    ?? await client.Graph.Create(new Graph { TenantGUID = tenant.GUID, Name = GraphName, Data = Json.ToElement(new KnowledgeMeta()) }, ct);

        return new KnowledgeStore(full, client, tenant.GUID, graph.GUID, activity);
    }

    // ------------------------------------------------------------------ snapshot

    public async Task<KnowledgeSnapshot> GetSnapshotAsync(CancellationToken ct = default)
    {
        var cached = _snapshot;
        var version = Version;
        if (cached is not null && cached.Version == version) return cached;

        var notes = new List<NoteNode>();
        var chunks = new List<ChunkNode>();
        var entities = new List<EntityNode>();
        var topics = new List<TopicNode>();
        async Task Load<T>(string label, Action<Guid, T> add) where T : class
        {
            await foreach (var n in _client.Node.ReadMany(_tenant, _graph, null, [label], null, null, EnumerationOrderEnum.CreatedAscending, 0, true, false, ct))
                if (Json.FromData<T>(n.Data) is { } d) add(n.GUID, d);
        }
        await Load<NoteData>(Labels.Note, (id, d) => notes.Add(new(id, d)));
        await Load<ChunkData>(Labels.Chunk, (id, d) => chunks.Add(new(id, d)));
        await Load<EntityData>(Labels.Entity, (id, d) => entities.Add(new(id, d)));
        await Load<TopicData>(Labels.Topic, (id, d) => topics.Add(new(id, d)));

        var edges = new List<GraphEdge>();
        await foreach (var e in _client.Edge.ReadAllInGraph(_tenant, _graph, EnumerationOrderEnum.CreatedAscending, 0, true, false, ct))
            edges.Add(new GraphEdge(e.GUID, e.From, e.To, e.Name, Json.FromData<RelationData>(e.Data)?.Description));

        var meta = await GetMetaAsync(ct);
        var snapshot = new KnowledgeSnapshot(version, notes, chunks, entities, topics, edges, meta.Folders);
        if (Version == version) _snapshot = snapshot;
        return snapshot;
    }

    private void Invalidate()
    {
        Interlocked.Increment(ref _version);
        _snapshot = null;
        Interlocked.Exchange(ref _changed, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    private async Task<T> WriteAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await _write.WaitAsync(ct);
        try { return await action(); }
        finally
        {
            Invalidate();
            _write.Release();
        }
    }

    private Task WriteAsync(Func<Task> action, CancellationToken ct) =>
        WriteAsync(async () => { await action(); return true; }, ct);

    // ------------------------------------------------------------------ meta

    public async Task<KnowledgeMeta> GetMetaAsync(CancellationToken ct = default)
    {
        var g = await _client.Graph.ReadByGuid(_tenant, _graph, true, false, ct);
        return Json.FromData<KnowledgeMeta>(g.Data) ?? new KnowledgeMeta();
    }

    public Task UpdateMetaAsync(Action<KnowledgeMeta> update, CancellationToken ct = default) => WriteAsync(async () =>
    {
        var g = await _client.Graph.ReadByGuid(_tenant, _graph, true, false, ct);
        var meta = Json.FromData<KnowledgeMeta>(g.Data) ?? new KnowledgeMeta();
        update(meta);
        g.Data = Json.ToElement(meta);
        await _client.Graph.Update(g, ct);
    }, ct);

    // ------------------------------------------------------------------ notes

    public async Task<Note?> GetNoteAsync(Guid id, CancellationToken ct = default)
    {
        var s = await GetSnapshotAsync(ct);
        return s.Notes.TryGetValue(id, out var n) ? s.ToNote(n) : null;
    }

    public async Task<Note> CreateNoteAsync(NoteInput input, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var data = new NoteData
        {
            Title = string.IsNullOrWhiteSpace(input.Title) ? "Untitled" : input.Title.Trim(),
            Markdown = input.Markdown ?? "",
            FolderPath = NormalizeFolder(input.FolderPath),
            Tags = input.Tags?.ToList() ?? [],
            Source = input.Source ?? "user",
            CreatedUtc = now,
            UpdatedUtc = now,
        };
        var id = await WriteAsync(async () =>
        {
            var node = await _client.Node.Create(NewNode(Labels.Note, data.Title, data), ct);
            return node.GUID;
        }, ct);

        await SyncLinksAsync(id, ct);
        await RelinkNotesReferencingAsync(data.Title, ct);
        return (await GetNoteAsync(id, ct))!;
    }

    public async Task<Note?> UpdateNoteAsync(Guid id, NotePatch patch, CancellationToken ct = default)
    {
        string? oldTitle = null, newTitle = null;
        var ok = await WriteAsync(async () =>
        {
            var node = await ReadNodeAsync(id, ct);
            if (node is null || Json.FromData<NoteData>(node.Data) is not { } data) return false;
            oldTitle = data.Title;
            if (patch.Title is not null) data.Title = string.IsNullOrWhiteSpace(patch.Title) ? "Untitled" : patch.Title.Trim();
            if (patch.Markdown is not null) data.Markdown = patch.Markdown;
            if (patch.ClearFolderPath) data.FolderPath = null;
            else if (patch.FolderPath is not null) data.FolderPath = NormalizeFolder(patch.FolderPath);
            if (patch.Tags is not null) data.Tags = patch.Tags.ToList();
            if (patch.Canvas is not null) data.Canvas = patch.Canvas;
            if (patch.Title is not null || patch.Markdown is not null || patch.Tags is not null) data.UpdatedUtc = DateTime.UtcNow;
            newTitle = data.Title;
            node.Name = data.Title;
            node.Data = Json.ToElement(data);
            await UpdateNodeKeepVectorsAsync(node, ct);
            return true;
        }, ct);
        if (!ok) return null;

        if (patch.Markdown is not null || patch.Title is not null) await SyncLinksAsync(id, ct);
        if (newTitle is not null && !string.Equals(oldTitle, newTitle, StringComparison.Ordinal))
            await RelinkNotesReferencingAsync(newTitle, ct);
        return await GetNoteAsync(id, ct);
    }

    /// <summary>Internal bookkeeping on a note (ingest status etc.) without touching UpdatedUtc.</summary>
    public Task UpdateNoteDataAsync(Guid id, Action<NoteData> update, CancellationToken ct = default) => WriteAsync(async () =>
    {
        var node = await ReadNodeAsync(id, ct);
        if (node is null || Json.FromData<NoteData>(node.Data) is not { } data) return;
        update(data);
        node.Data = Json.ToElement(data);
        await UpdateNodeKeepVectorsAsync(node, ct);
    }, ct);

    public Task SetCanvasPositionsAsync(IReadOnlyDictionary<Guid, CanvasPosition> positions, CancellationToken ct = default) => WriteAsync(async () =>
    {
        foreach (var (id, pos) in positions)
        {
            var node = await ReadNodeAsync(id, ct);
            if (node is null || Json.FromData<NoteData>(node.Data) is not { } data) continue;
            data.Canvas = pos;
            node.Data = Json.ToElement(data);
            await UpdateNodeKeepVectorsAsync(node, ct);
        }
    }, ct);

    public async Task<bool> DeleteNoteAsync(Guid id, CancellationToken ct = default)
    {
        var s = await GetSnapshotAsync(ct);
        if (!s.Notes.ContainsKey(id)) return false;
        var deleted = await WriteAsync(async () =>
        {
            if (!await _client.Node.ExistsByGuid(_tenant, id, ct)) return false;
            // Read chunks inside the lock: ingest may have replaced them since the snapshot was taken.
            var chunkIds = new List<Guid>();
            await foreach (var e in _client.Edge.ReadEdgesToNode(_tenant, _graph, id, [Rel.PartOf], null, null, EnumerationOrderEnum.CreatedAscending, 0, false, false, ct))
                chunkIds.Add(e.From);
            foreach (var c in chunkIds) await DeleteNodeInternalAsync(c, ct);
            await DeleteNodeInternalAsync(id, ct);
            _blobs.Delete(id);
            return true;
        }, ct);
        if (!deleted) return false;
        await CleanupOrphanEntitiesAsync(ct);
        return true;
    }

    // ------------------------------------------------------------------ original files

    /// <summary>Stores the original bytes of an imported file and records name, size and hash on the note.</summary>
    public Task PutBlobAsync(Guid noteId, string fileName, string contentType, byte[] data, CancellationToken ct = default) => WriteAsync(async () =>
    {
        var node = await ReadNodeAsync(noteId, ct);
        if (node is null || Json.FromData<NoteData>(node.Data) is not { } note) return;
        var info = new BlobInfo(noteId, fileName, contentType, data.LongLength, Sha256(data), DateTime.UtcNow);
        _blobs.Put(info, data);
        note.FileName = fileName;
        note.FileSize = info.Size;
        note.FileHash = info.Sha256;
        note.HasBlob = true;
        node.Data = Json.ToElement(note);
        await UpdateNodeKeepVectorsAsync(node, ct);
    }, ct);

    public (BlobInfo Info, byte[] Data)? GetBlob(Guid noteId) => _blobs.Get(noteId);

    public static string Sha256(byte[] data) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data));

    // ------------------------------------------------------------------ user folders

    /// <summary>Remembers a folder the user created, so it exists (and can receive notes) while empty.</summary>
    public Task AddFolderAsync(string path, CancellationToken ct = default) => UpdateMetaAsync(m =>
    {
        if (NormalizeFolder(path) is { } p && !m.Folders.Contains(p, StringComparer.OrdinalIgnoreCase)) m.Folders.Add(p);
    }, ct);

    /// <summary>Moves / renames a user folder: rewrites the pins of every note in it or below it.</summary>
    public async Task MoveFolderAsync(string from, string to, CancellationToken ct = default)
    {
        var src = NormalizeFolder(from);
        var dst = NormalizeFolder(to);
        if (src is null || dst is null) return;
        string? Rewrite(string? path) =>
            path is null ? null
            : string.Equals(path, src, StringComparison.OrdinalIgnoreCase) ? dst
            : path.StartsWith(src + "/", StringComparison.OrdinalIgnoreCase) ? dst + path[src.Length..]
            : path;

        var s = await GetSnapshotAsync(ct);
        foreach (var n in s.Notes.Values.Where(n => n.Data.FolderPath is { } f && Rewrite(f) != f))
            await UpdateNoteDataAsync(n.Id, d => d.FolderPath = Rewrite(d.FolderPath), ct);
        await UpdateMetaAsync(m => m.Folders = m.Folders.Select(f => Rewrite(f)!).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), ct);
    }

    /// <summary>Forgets a user folder (and its subfolders); notes pinned there are not touched.</summary>
    public Task RemoveFolderAsync(string path, CancellationToken ct = default) => UpdateMetaAsync(m =>
    {
        var p = NormalizeFolder(path);
        m.Folders.RemoveAll(f => string.Equals(f, p, StringComparison.OrdinalIgnoreCase) || f.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase));
    }, ct);

    // ------------------------------------------------------------------ links

    /// <summary>Replaces the note's LINKS_TO edges with the resolved [[wikilinks]] in its markdown.</summary>
    public async Task SyncLinksAsync(Guid noteId, CancellationToken ct = default)
    {
        var s = await GetSnapshotAsync(ct);
        if (!s.Notes.TryGetValue(noteId, out var note)) return;
        var targets = WikiLinks.Parse(note.Data.Markdown)
            .Select(t => s.FindNoteByTitle(t)?.Id)
            .OfType<Guid>()
            .Where(t => t != noteId)
            .ToHashSet();
        var existing = s.Out(noteId, Rel.LinksTo).ToList();
        if (existing.Select(e => e.To).ToHashSet().SetEquals(targets)) return;

        await WriteAsync(async () =>
        {
            foreach (var e in existing.Where(e => !targets.Contains(e.To)))
                await _client.Edge.DeleteByGuid(_tenant, _graph, e.Id, ct);
            foreach (var t in targets.Where(t => existing.All(e => e.To != t)))
                await CreateEdgeInternalAsync(noteId, t, Rel.LinksTo, null, ct);
        }, ct);
    }

    private async Task RelinkNotesReferencingAsync(string title, CancellationToken ct)
    {
        var s = await GetSnapshotAsync(ct);
        var referencing = s.Notes.Values
            .Where(n => n.Data.Markdown.Contains("[[", StringComparison.Ordinal) &&
                        WikiLinks.Parse(n.Data.Markdown).Contains(title, StringComparer.OrdinalIgnoreCase))
            .Select(n => n.Id)
            .ToList();
        foreach (var id in referencing) await SyncLinksAsync(id, ct);
    }

    // ------------------------------------------------------------------ chunks & vectors

    public Task ReplaceChunksAsync(Guid noteId, IReadOnlyList<(ChunkData Chunk, float[]? Vector)> chunks, string? model, CancellationToken ct = default) =>
        WriteAsync(async () =>
        {
            var old = new List<Guid>();
            await foreach (var e in _client.Edge.ReadEdgesToNode(_tenant, _graph, noteId, [Rel.PartOf], null, null, EnumerationOrderEnum.CreatedAscending, 0, false, false, ct))
                old.Add(e.From);
            foreach (var c in old) await DeleteNodeInternalAsync(c, ct);

            foreach (var (chunk, vector) in chunks)
            {
                var node = NewNode(Labels.Chunk, $"{chunk.HeadingPath} #{chunk.Index}", chunk);
                if (vector is not null) node.Vectors = [NewVector(vector, model, chunk.Text)];
                var created = await _client.Node.Create(node, ct);
                await CreateEdgeInternalAsync(created.GUID, noteId, Rel.PartOf, null, ct);
            }
        }, ct);

    public Task SetNodeVectorAsync(Guid nodeId, float[] vector, string? model, string content, CancellationToken ct = default) =>
        WriteAsync(async () =>
        {
            await _client.Vector.DeleteNodeVectors(_tenant, _graph, nodeId, ct);
            var v = NewVector(vector, model, content);
            v.NodeGUID = nodeId;
            await _client.Vector.Create(v, ct);
        }, ct);

    /// <summary>Loads the first vector of every node with the given ids.</summary>
    public async Task<Dictionary<Guid, float[]>> GetVectorsAsync(IEnumerable<Guid> nodeIds, CancellationToken ct = default)
    {
        var wanted = nodeIds.ToHashSet();
        var result = new Dictionary<Guid, float[]>();
        if (wanted.Count == 0) return result;
        await foreach (var v in _client.Vector.ReadAllInGraph(_tenant, _graph, EnumerationOrderEnum.CreatedAscending, 0, ct))
        {
            if (v.NodeGUID is { } id && wanted.Contains(id) && v.Vectors is { Count: > 0 } && !result.ContainsKey(id))
                result[id] = v.Vectors.ToArray();
        }
        return result;
    }

    public async Task<IReadOnlyList<(Guid Id, float Score)>> VectorSearchAsync(string label, float[] query, int topK, CancellationToken ct = default)
    {
        var results = new List<(Guid, float)>();
        var request = new VectorSearchRequest
        {
            TenantGUID = _tenant,
            GraphGUID = _graph,
            Domain = VectorSearchDomainEnum.Node,
            SearchType = VectorSearchTypeEnum.CosineSimilarity,
            Labels = [label],
            Embeddings = query.ToList(),
            TopK = topK,
        };
        await foreach (var r in _client.Vector.Search(request, ct))
            if (r.Node is not null) results.Add((r.Node.GUID, r.Score ?? 0));
        return results;
    }

    // ------------------------------------------------------------------ entities

    public Task<Guid> CreateEntityAsync(EntityData data, float[]? vector, string? model, CancellationToken ct = default) =>
        WriteAsync(async () =>
        {
            var node = NewNode(Labels.Entity, data.Name, data);
            if (vector is not null) node.Vectors = [NewVector(vector, model, $"{data.Name}: {data.Description}")];
            return (await _client.Node.Create(node, ct)).GUID;
        }, ct);

    public Task UpdateEntityAsync(Guid id, EntityData data, CancellationToken ct = default) => WriteAsync(async () =>
    {
        var node = await ReadNodeAsync(id, ct);
        if (node is null) return;
        node.Name = data.Name;
        node.Data = Json.ToElement(data);
        await UpdateNodeKeepVectorsAsync(node, ct);
    }, ct);

    /// <summary>Replaces the MENTIONS edges of a note.</summary>
    public Task ReplaceMentionsAsync(Guid noteId, IReadOnlyCollection<Guid> entityIds, CancellationToken ct = default) => WriteAsync(async () =>
    {
        var existing = new List<Edge>();
        await foreach (var e in _client.Edge.ReadEdgesFromNode(_tenant, _graph, noteId, [Rel.Mentions], null, null, EnumerationOrderEnum.CreatedAscending, 0, false, false, ct))
            existing.Add(e);
        foreach (var e in existing.Where(e => !entityIds.Contains(e.To)))
            await _client.Edge.DeleteByGuid(_tenant, _graph, e.GUID, ct);
        foreach (var id in entityIds.Where(id => existing.All(e => e.To != id)))
            await CreateEdgeInternalAsync(noteId, id, Rel.Mentions, null, ct);
    }, ct);

    /// <summary>Drops the note as a source from all relations; removes relations without sources.</summary>
    public async Task RemoveRelationSourcesAsync(Guid noteId, CancellationToken ct = default)
    {
        var edges = new List<Edge>();
        await foreach (var e in _client.Edge.ReadMany(_tenant, _graph, Rel.RelatedTo, null, null, null, EnumerationOrderEnum.CreatedAscending, 0, true, false, ct))
            edges.Add(e);
        var affected = edges
            .Select(e => (Edge: e, Data: Json.FromData<RelationData>(e.Data) ?? new RelationData()))
            .Where(x => x.Data.SourceNotes.Contains(noteId))
            .ToList();
        if (affected.Count == 0) return;
        await WriteAsync(async () =>
        {
            foreach (var (edge, data) in affected)
            {
                data.SourceNotes.Remove(noteId);
                if (data.SourceNotes.Count == 0) await _client.Edge.DeleteByGuid(_tenant, _graph, edge.GUID, ct);
                else
                {
                    edge.Data = Json.ToElement(data);
                    await _client.Edge.Update(edge, ct);
                }
            }
        }, ct);
    }

    public Task UpsertRelationAsync(Guid from, Guid to, string description, Guid sourceNote, CancellationToken ct = default) => WriteAsync(async () =>
    {
        Edge? existing = null;
        await foreach (var e in _client.Edge.ReadEdgesBetweenNodes(_tenant, _graph, from, to, [Rel.RelatedTo], null, null, EnumerationOrderEnum.CreatedAscending, 0, true, false, ct))
        { existing = e; break; }
        if (existing is null)
        {
            await CreateEdgeInternalAsync(from, to, Rel.RelatedTo, new RelationData { Description = description, SourceNotes = [sourceNote] }, ct);
            return;
        }
        var data = Json.FromData<RelationData>(existing.Data) ?? new RelationData();
        if (!data.SourceNotes.Contains(sourceNote)) data.SourceNotes.Add(sourceNote);
        if (string.IsNullOrWhiteSpace(data.Description)) data.Description = description;
        existing.Data = Json.ToElement(data);
        await _client.Edge.Update(existing, ct);
    }, ct);

    /// <summary>Deletes entities that are no longer mentioned by any note.</summary>
    public async Task CleanupOrphanEntitiesAsync(CancellationToken ct = default)
    {
        var s = await GetSnapshotAsync(ct);
        var orphans = s.Entities.Keys.Where(id => !s.In(id, Rel.Mentions).Any()).ToList();
        if (orphans.Count == 0) return;
        await WriteAsync(async () =>
        {
            foreach (var id in orphans) await DeleteNodeInternalAsync(id, ct);
        }, ct);
    }

    // ------------------------------------------------------------------ topics

    public Task<Guid> CreateTopicAsync(TopicData data, Guid? parentId, float[]? centroid, string? model, CancellationToken ct = default) =>
        WriteAsync(async () =>
        {
            var node = NewNode(Labels.Topic, data.Name, data);
            if (centroid is not null) node.Vectors = [NewVector(centroid, model, data.Name)];
            var created = await _client.Node.Create(node, ct);
            if (parentId is { } p) await CreateEdgeInternalAsync(created.GUID, p, Rel.SubtopicOf, null, ct);
            return created.GUID;
        }, ct);

    public async Task<Topic?> UpdateTopicAsync(Guid id, TopicPatch patch, CancellationToken ct = default)
    {
        var ok = await WriteAsync(async () =>
        {
            var node = await ReadNodeAsync(id, ct);
            if (node is null || Json.FromData<TopicData>(node.Data) is not { } data) return false;
            if (patch.Name is not null) { data.Name = patch.Name.Trim(); data.Locked = true; }
            if (patch.Summary is not null) data.Summary = patch.Summary;
            if (patch.Locked is { } locked) data.Locked = locked;

            if (patch.ClearParent || patch.ParentId is not null)
            {
                if (patch.ParentId == id) return false;
                await foreach (var e in _client.Edge.ReadEdgesFromNode(_tenant, _graph, id, [Rel.SubtopicOf], null, null, EnumerationOrderEnum.CreatedAscending, 0, false, false, ct))
                    await _client.Edge.DeleteByGuid(_tenant, _graph, e.GUID, ct);
                if (patch.ParentId is { } parent) await CreateEdgeInternalAsync(id, parent, Rel.SubtopicOf, null, ct);
                data.Locked = true;
            }

            node.Name = data.Name;
            node.Data = Json.ToElement(data);
            await UpdateNodeKeepVectorsAsync(node, ct);
            return true;
        }, ct);
        if (!ok) return null;
        var s = await GetSnapshotAsync(ct);
        return s.Topics.TryGetValue(id, out var t) ? s.ToTopic(t) : null;
    }

    /// <summary>
    /// Reuses an existing machine-made topic for a new cluster during reorganization: keeps its id and name
    /// (so folders stay put), replaces level, parent and centroid. Does not lock it.
    /// </summary>
    public Task ReuseTopicAsync(Guid id, int level, Guid? parentId, float[]? centroid, string? model, CancellationToken ct = default) =>
        WriteAsync(async () =>
        {
            var node = await ReadNodeAsync(id, ct);
            if (node is null || Json.FromData<TopicData>(node.Data) is not { } data) return;
            data.Level = level;
            node.Data = Json.ToElement(data);
            if (centroid is not null) node.Vectors = [NewVector(centroid, model, data.Name)];
            await _client.Node.Update(node, ct);
            await foreach (var e in _client.Edge.ReadEdgesFromNode(_tenant, _graph, id, [Rel.SubtopicOf], null, null, EnumerationOrderEnum.CreatedAscending, 0, false, false, ct))
                await _client.Edge.DeleteByGuid(_tenant, _graph, e.GUID, ct);
            if (parentId is { } p) await CreateEdgeInternalAsync(id, p, Rel.SubtopicOf, null, ct);
        }, ct);

    public Task DeleteTopicsAsync(IReadOnlyCollection<Guid> topicIds, CancellationToken ct = default) => WriteAsync(async () =>
    {
        foreach (var id in topicIds) await DeleteNodeInternalAsync(id, ct);
    }, ct);

    public Task SetNoteTopicAsync(Guid noteId, Guid? topicId, CancellationToken ct = default) => WriteAsync(async () =>
    {
        await foreach (var e in _client.Edge.ReadEdgesFromNode(_tenant, _graph, noteId, [Rel.InTopic], null, null, EnumerationOrderEnum.CreatedAscending, 0, false, false, ct))
            await _client.Edge.DeleteByGuid(_tenant, _graph, e.GUID, ct);
        if (topicId is { } t) await CreateEdgeInternalAsync(noteId, t, Rel.InTopic, null, ct);
    }, ct);

    // ------------------------------------------------------------------ helpers

    private Node NewNode<T>(string label, string name, T data) => new()
    {
        TenantGUID = _tenant,
        GraphGUID = _graph,
        Name = name,
        Labels = [label],
        Data = Json.ToElement(data),
    };

    private VectorMetadata NewVector(float[] vector, string? model, string content) => new()
    {
        TenantGUID = _tenant,
        GraphGUID = _graph,
        Model = model ?? "unknown",
        Dimensionality = vector.Length,
        Content = content.Length > 2000 ? content[..2000] : content,
        Vectors = vector.ToList(),
    };

    private Task<Node> ReadNodeAsync(Guid id, CancellationToken ct) =>
        _client.Node.ReadByGuid(_tenant, _graph, id, true, true, ct);

    /// <summary>LiteGraph replaces subordinates on update, so the node must carry the labels/vectors read with it.</summary>
    private Task UpdateNodeKeepVectorsAsync(Node node, CancellationToken ct) => _client.Node.Update(node, ct);

    private Task CreateEdgeInternalAsync(Guid from, Guid to, string type, RelationData? data, CancellationToken ct) =>
        _client.Edge.Create(new Edge
        {
            TenantGUID = _tenant,
            GraphGUID = _graph,
            From = from,
            To = to,
            Name = type,
            Labels = [type],
            Data = data is null ? null : Json.ToElement(data),
        }, ct);

    private async Task DeleteNodeInternalAsync(Guid id, CancellationToken ct)
    {
        await _client.Vector.DeleteNodeVectors(_tenant, _graph, id, ct);
        await _client.Edge.DeleteNodeEdges(_tenant, _graph, id, ct);
        await _client.Node.DeleteByGuid(_tenant, _graph, id, ct);
    }

    public static string? NormalizeFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 0 ? null : string.Join('/', parts);
    }

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        _write.Dispose();
        return ValueTask.CompletedTask;
    }
}
