using SixthSense.Core.Model;

namespace SixthSense.Core.Storage;

public sealed record NoteNode(Guid Id, NoteData Data);
public sealed record ChunkNode(Guid Id, ChunkData Data);
public sealed record EntityNode(Guid Id, EntityData Data);
public sealed record TopicNode(Guid Id, TopicData Data);

/// <summary>
/// Immutable in-memory view of a whole knowledge file (without vectors).
/// Personal knowledge bases are small enough that views and retrieval can work off this directly.
/// </summary>
public sealed class KnowledgeSnapshot
{
    public long Version { get; }
    public IReadOnlyDictionary<Guid, NoteNode> Notes { get; }
    public IReadOnlyDictionary<Guid, ChunkNode> Chunks { get; }
    public IReadOnlyDictionary<Guid, EntityNode> Entities { get; }
    public IReadOnlyDictionary<Guid, TopicNode> Topics { get; }
    public IReadOnlyList<GraphEdge> Edges { get; }
    /// <summary>Folders the user created explicitly (<see cref="KnowledgeMeta.Folders"/>).</summary>
    public IReadOnlyList<string> Folders { get; }

    private readonly ILookup<Guid, GraphEdge> _out;
    private readonly ILookup<Guid, GraphEdge> _in;

    public KnowledgeSnapshot(
        long version,
        IEnumerable<NoteNode> notes,
        IEnumerable<ChunkNode> chunks,
        IEnumerable<EntityNode> entities,
        IEnumerable<TopicNode> topics,
        IEnumerable<GraphEdge> edges,
        IEnumerable<string>? folders = null)
    {
        Folders = folders?.ToList() ?? [];
        Version = version;
        Notes = notes.ToDictionary(n => n.Id);
        Chunks = chunks.ToDictionary(n => n.Id);
        Entities = entities.ToDictionary(n => n.Id);
        Topics = topics.ToDictionary(n => n.Id);
        Edges = edges.ToList();
        _out = Edges.ToLookup(e => e.From);
        _in = Edges.ToLookup(e => e.To);
    }

    public IEnumerable<GraphEdge> Out(Guid id, string? type = null) =>
        type is null ? _out[id] : _out[id].Where(e => e.Type == type);

    public IEnumerable<GraphEdge> In(Guid id, string? type = null) =>
        type is null ? _in[id] : _in[id].Where(e => e.Type == type);

    public Guid? TopicOf(Guid noteId) => Out(noteId, Rel.InTopic).Select(e => (Guid?)e.To).FirstOrDefault();

    public Guid? ParentTopicOf(Guid topicId) => Out(topicId, Rel.SubtopicOf).Select(e => (Guid?)e.To).FirstOrDefault();

    /// <summary>Topic names from the root down to (and including) the given topic.</summary>
    public IReadOnlyList<TopicNode> TopicPath(Guid topicId)
    {
        var path = new List<TopicNode>();
        var seen = new HashSet<Guid>();
        Guid? current = topicId;
        while (current is { } id && seen.Add(id) && Topics.TryGetValue(id, out var t))
        {
            path.Insert(0, t);
            current = ParentTopicOf(id);
        }
        return path;
    }

    public NoteNode? FindNoteByTitle(string title) =>
        Notes.Values.FirstOrDefault(n => string.Equals(n.Data.Title.Trim(), title.Trim(), StringComparison.OrdinalIgnoreCase));

    public const string ImportSourcePrefix = "import:";

    /// <summary>Original file name of an imported note (from its <c>import:</c> source), or null for regular notes.</summary>
    public static string? FileNameOf(NoteNode n) =>
        n.Data.FileName ?? (n.Data.Source.StartsWith(ImportSourcePrefix, StringComparison.Ordinal) ? n.Data.Source[ImportSourcePrefix.Length..] : null);

    /// <summary>Most recently updated note imported from a file with this name.</summary>
    public NoteNode? FindNoteByFileName(string fileName) =>
        Notes.Values
            .Where(n => string.Equals(FileNameOf(n), fileName.Trim(), StringComparison.OrdinalIgnoreCase))
            .MaxBy(n => n.Data.UpdatedUtc);

    /// <summary>The note saved from this item of a connected service (see <see cref="NoteOrigin.Ref"/>).</summary>
    public NoteNode? FindNoteByOrigin(string itemRef) =>
        Notes.Values.Where(n => n.Data.Origin?.Ref == itemRef).MaxBy(n => n.Data.UpdatedUtc);

    public Note ToNote(NoteNode n) => new(
        n.Id, n.Data.Title, n.Data.Markdown, n.Data.FolderPath, n.Data.Tags, n.Data.Canvas, n.Data.Source,
        n.Data.CreatedUtc, n.Data.UpdatedUtc, TopicOf(n.Id), n.Data.IngestError,
        n.Data is { HasBlob: true, FileName: { } file }
            ? new NoteFile(file, Ingest.DocumentImporter.ContentType(file), n.Data.FileSize ?? 0, n.Data.ExtractionPending, n.Data.ExtractedBy)
            : null,
        n.Data.Origin);

    public NoteSummary ToSummary(NoteNode n) => new(
        n.Id, n.Data.Title, Snippet(n.Data.Markdown), n.Data.FolderPath, TopicOf(n.Id), n.Data.UpdatedUtc, FileNameOf(n));

    public Topic ToTopic(TopicNode t) => new(t.Id, t.Data.Name, t.Data.Summary, t.Data.Level, t.Data.Locked, ParentTopicOf(t.Id));

    public static string Snippet(string markdown, int max = 160)
    {
        var text = string.Join(' ', markdown
            .Split('\n')
            .Select(l => l.Trim().TrimStart('#', '>', '-', '*', ' '))
            .Where(l => l.Length > 0));
        return text.Length <= max ? text : text[..max].TrimEnd() + "…";
    }
}
