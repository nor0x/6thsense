using SixthSense.Core.Model;
using SixthSense.Core.Storage;

namespace SixthSense.Core.Views;

public sealed record TreeNode(
    string Id,
    string Name,
    string Kind,          // "folder" | "note"
    string Path,
    Guid? NoteId,
    Guid? TopicId,
    bool Derived,         // folder comes from a topic, not from an explicit folder path
    List<TreeNode> Children);

public sealed record TopicTreeNode(
    Guid? Id,
    string Name,
    string Summary,
    bool Locked,
    int NoteCount,
    List<TopicTreeNode> Children,
    List<NoteRefDto> Notes);

public sealed record NoteRefDto(Guid Id, string Title);

public sealed record GraphNodeDto(Guid Id, string Label, string Type, string? SubType, Guid? TopicId, int Degree);
public sealed record GraphEdgeDto(Guid Id, Guid Source, Guid Target, string Type, string? Label);
public sealed record GraphView(IReadOnlyList<GraphNodeDto> Nodes, IReadOnlyList<GraphEdgeDto> Edges);

public sealed record CanvasCard(Guid Id, string Title, string Snippet, Guid? TopicId, CanvasPosition? Position);
public sealed record CanvasView(IReadOnlyList<CanvasCard> Cards, IReadOnlyList<GraphEdgeDto> Links, IReadOnlyList<NoteRefDto> Topics);

/// <summary>Projects a knowledge snapshot into the four human-facing views.</summary>
public static class ViewService
{
    public static TreeNode Tree(KnowledgeSnapshot s)
    {
        var root = new TreeNode("root", "Knowledge", "folder", "", null, null, true, []);
        var folders = new Dictionary<string, TreeNode>(StringComparer.OrdinalIgnoreCase) { [""] = root };

        TreeNode Folder(IReadOnlyList<(string Name, Guid? TopicId)> segments, bool derived)
        {
            var current = root;
            var path = "";
            foreach (var (name, topicId) in segments)
            {
                path = path.Length == 0 ? name : $"{path}/{name}";
                if (!folders.TryGetValue(path, out var folder))
                {
                    folder = new TreeNode("folder:" + path, name, "folder", path, null, topicId, derived, []);
                    folders[path] = folder;
                    current.Children.Add(folder);
                }
                current = folder;
            }
            return current;
        }

        // Topics first so empty ones still appear as folders.
        foreach (var t in s.Topics.Keys) Folder(TopicSegments(s, t), derived: true);
        foreach (var f in s.Folders) Folder(FolderSegments(f), derived: false);

        foreach (var n in s.Notes.Values)
        {
            var segments = NoteFolder(s, n);
            var parent = segments is null ? root : Folder(segments, derived: n.Data.FolderPath is not { Length: > 0 });
            parent.Children.Add(new TreeNode("note:" + n.Id, n.Data.Title, "note", parent.Path, n.Id, s.TopicOf(n.Id), false, []));
        }

        Sort(root);
        return root;
    }

    private static string Safe(string name) => name.Replace('/', '∕').Trim();

    internal static IReadOnlyList<(string Name, Guid? TopicId)> TopicSegments(KnowledgeSnapshot s, Guid topicId) =>
        s.TopicPath(topicId).Select(t => (Safe(t.Data.Name), (Guid?)t.Id)).ToList();

    internal static IReadOnlyList<(string Name, Guid? TopicId)> FolderSegments(string path) =>
        path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(p => (p, (Guid?)null)).ToList();

    /// <summary>The folder a note lives in: its pinned folder, else its topic's path; null when it has neither.</summary>
    internal static IReadOnlyList<(string Name, Guid? TopicId)>? NoteFolder(KnowledgeSnapshot s, NoteNode n)
    {
        if (n.Data.FolderPath is { Length: > 0 } fp) return FolderSegments(fp);
        if (s.TopicOf(n.Id) is { } topic && s.Topics.ContainsKey(topic)) return TopicSegments(s, topic);
        return null;
    }

    private static void Sort(TreeNode node)
    {
        node.Children.Sort((a, b) => a.Kind != b.Kind
            ? a.Kind == "folder" ? -1 : 1
            : string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
        foreach (var c in node.Children) Sort(c);
    }

    public static TopicTreeNode Topics(KnowledgeSnapshot s)
    {
        TopicTreeNode Build(TopicNode t)
        {
            var children = s.In(t.Id, Rel.SubtopicOf).Where(e => s.Topics.ContainsKey(e.From)).Select(e => Build(s.Topics[e.From])).ToList();
            var notes = s.In(t.Id, Rel.InTopic).Where(e => s.Notes.ContainsKey(e.From)).Select(e => new NoteRefDto(e.From, s.Notes[e.From].Data.Title)).ToList();
            return new TopicTreeNode(t.Id, t.Data.Name, t.Data.Summary, t.Data.Locked, notes.Count + children.Sum(c => c.NoteCount), children, notes);
        }

        var roots = s.Topics.Values.Where(t => s.ParentTopicOf(t.Id) is not { } p || !s.Topics.ContainsKey(p)).Select(Build).ToList();
        var unsorted = s.Notes.Values
            .Where(n => s.TopicOf(n.Id) is not { } t || !s.Topics.ContainsKey(t))
            .Select(n => new NoteRefDto(n.Id, n.Data.Title))
            .ToList();
        if (unsorted.Count > 0)
            roots.Add(new TopicTreeNode(null, "Unsorted", "Notes not yet assigned to a topic.", false, unsorted.Count, [], unsorted));

        return new TopicTreeNode(null, "Knowledge", "", false, s.Notes.Count, roots, []);
    }

    public static GraphView Graph(KnowledgeSnapshot s, bool notes = true, bool entities = true, bool topics = false)
    {
        var nodes = new List<GraphNodeDto>();
        var include = new HashSet<Guid>();
        int Degree(Guid id) => s.Out(id).Count() + s.In(id).Count();

        if (notes)
            foreach (var n in s.Notes.Values)
            {
                nodes.Add(new(n.Id, n.Data.Title, "note", null, s.TopicOf(n.Id), Degree(n.Id) - s.In(n.Id, Rel.PartOf).Count()));
                include.Add(n.Id);
            }
        if (entities)
            foreach (var e in s.Entities.Values)
            {
                nodes.Add(new(e.Id, e.Data.Name, "entity", e.Data.Type, null, Degree(e.Id)));
                include.Add(e.Id);
            }
        if (topics)
            foreach (var t in s.Topics.Values)
            {
                nodes.Add(new(t.Id, t.Data.Name, "topic", null, t.Id, Degree(t.Id)));
                include.Add(t.Id);
            }

        var edges = s.Edges
            .Where(e => e.Type != Rel.PartOf && include.Contains(e.From) && include.Contains(e.To))
            .Select(e => new GraphEdgeDto(e.Id, e.From, e.To, e.Type, e.Description))
            .ToList();
        return new GraphView(nodes, edges);
    }

    public static CanvasView Canvas(KnowledgeSnapshot s)
    {
        var cards = s.Notes.Values
            .OrderBy(n => n.Data.CreatedUtc)
            .Select(n => new CanvasCard(n.Id, n.Data.Title, KnowledgeSnapshot.Snippet(n.Data.Markdown, 220), s.TopicOf(n.Id), n.Data.Canvas))
            .ToList();
        var links = s.Edges
            .Where(e => e.Type == Rel.LinksTo)
            .Select(e => new GraphEdgeDto(e.Id, e.From, e.To, e.Type, null))
            .ToList();
        var topics = s.Topics.Values.Select(t => new NoteRefDto(t.Id, t.Data.Name)).ToList();
        return new CanvasView(cards, links, topics);
    }
}
