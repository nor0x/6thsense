namespace SixthSense.Sync;

/// <summary>Lookup helpers over a <see cref="SyncTree"/>: items by id, children, and relative paths.</summary>
public sealed class TreeIndex
{
    private readonly Dictionary<string, SyncItem> _items;
    private readonly ILookup<string?, SyncItem> _children;
    private readonly Dictionary<string, string> _paths = [];

    public SyncTree Tree { get; }

    public TreeIndex(SyncTree tree)
    {
        Tree = tree;
        _items = tree.Items.ToDictionary(i => i.Id);
        _children = tree.Items.ToLookup(i => i.ParentId);
    }

    public IEnumerable<SyncItem> Items => Tree.Items;
    public bool Contains(string id) => _items.ContainsKey(id);
    public SyncItem? Get(string id) => _items.GetValueOrDefault(id);
    public IEnumerable<SyncItem> Children(string id) => _children[id];

    /// <summary>Path relative to the sync root using the OS separator ("" for the root; null if the item is unknown or detached).</summary>
    public string? RelativePath(string id)
    {
        if (id == SyncIds.Root) return "";
        if (_paths.TryGetValue(id, out var cached)) return cached;
        var segments = new List<string>();
        var seen = new HashSet<string>();
        var current = Get(id);
        while (current is not null && current.Id != SyncIds.Root)
        {
            if (!seen.Add(current.Id)) return null;
            segments.Insert(0, current.Name);
            current = current.ParentId is { } p ? Get(p) : null;
        }
        if (current is null) return null;
        return _paths[id] = string.Join(Path.DirectorySeparatorChar, segments);
    }

    public int Depth(string id) => RelativePath(id) is { Length: > 0 } p ? p.Split(Path.DirectorySeparatorChar).Length : 0;

    /// <summary>Folders ordered parents-first, then files: the order in which they can be created on disk.</summary>
    public IEnumerable<SyncItem> CreationOrder() =>
        Items.Where(i => i.Id != SyncIds.Root && RelativePath(i.Id) is not null)
            .OrderBy(i => i.IsFolder ? 0 : 1)
            .ThenBy(i => Depth(i.Id));
}
