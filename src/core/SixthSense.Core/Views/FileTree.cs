using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SixthSense.Core.Storage;

namespace SixthSense.Core.Views;

/// <param name="Id">Stable id: <c>root</c>, <c>topic:&lt;guid&gt;</c>, <c>folder:&lt;path&gt;</c>, <c>special:inbox|unsorted</c> or <c>note:&lt;guid&gt;</c>.</param>
/// <param name="Path">Logical folder path (folders only); what a note is pinned to when moved here.</param>
/// <param name="State"><c>ready</c>, <c>processing</c> (being analyzed / placed) or <c>error</c>.</param>
public sealed record SyncItem(
    string Id,
    string? ParentId,
    string Name,
    string Kind,
    long Size,
    string? ContentHash,
    DateTime ModifiedUtc,
    Guid? NoteId,
    Guid? TopicId,
    string? Path,
    string State,
    string? Error);

/// <param name="Version">Hash of the items; changes whenever anything a file system would show changes.</param>
/// <param name="Cursor">Store change cursor for <c>/sync/wait</c>.</param>
public sealed record SyncTree(string Version, string Cursor, IReadOnlyList<SyncItem> Items);

/// <summary>
/// Projects a knowledge snapshot into a file system for the desktop folders (Explorer / Finder):
/// folders from topics and user folders, one file per note (the original import, or markdown).
/// Files never sit at the root; unplaced notes live in <c>Inbox</c> (being analyzed) or <c>Unsorted</c>.
/// </summary>
public static partial class FileTree
{
    public const string RootId = "root";
    public const string InboxId = "special:inbox";
    public const string UnsortedId = "special:unsorted";
    public const string Folder = "folder";
    public const string File = "file";

    private sealed class FolderEntry(string id, string? parentId, string name, string path, Guid? topicId)
    {
        public string Id { get; } = id;
        public string? ParentId { get; } = parentId;
        public string Name { get; } = name;
        public string Path { get; } = path;
        public Guid? TopicId { get; } = topicId;
        public DateTime ModifiedUtc { get; set; } = DateTime.UnixEpoch;
    }

    public static string FolderId(string path) => "folder:" + path.ToLowerInvariant();
    public static string NoteItemId(Guid noteId) => "note:" + noteId.ToString("D");
    public static string TopicItemId(Guid topicId) => "topic:" + topicId.ToString("D");

    public static bool IsProcessing(NoteNode n) => n.Data.PlacementPending || (n.Data.IngestHash is null && n.Data.IngestError is null);

    /// <summary>File name shown for a note: the original file name, or the title as markdown.</summary>
    public static string FileNameOf(NoteNode n) => n.Data.FileName is { Length: > 0 } f ? f : n.Data.Title + ".md";

    public static SyncTree Build(KnowledgeSnapshot s, string cursor)
    {
        var folders = new Dictionary<string, FolderEntry>(StringComparer.OrdinalIgnoreCase);
        var root = new FolderEntry(RootId, null, "", "", null);

        FolderEntry Ensure(IReadOnlyList<(string Name, Guid? TopicId)> segments)
        {
            var current = root;
            var path = "";
            foreach (var (name, topicId) in segments)
            {
                path = path.Length == 0 ? name : $"{path}/{name}";
                if (!folders.TryGetValue(path, out var folder))
                {
                    var id = topicId is { } t ? TopicItemId(t) : FolderId(path);
                    folder = new FolderEntry(id, current.Id, name, path, topicId);
                    folders[path] = folder;
                }
                current = folder;
            }
            return current;
        }

        foreach (var t in s.Topics.Keys) Ensure(ViewService.TopicSegments(s, t));
        foreach (var f in s.Folders) Ensure(ViewService.FolderSegments(f));

        var items = new List<SyncItem>();
        var specials = new Dictionary<string, FolderEntry>();
        foreach (var n in s.Notes.Values.OrderBy(n => n.Data.CreatedUtc).ThenBy(n => n.Id))
        {
            FolderEntry parent;
            if (ViewService.NoteFolder(s, n) is { } segments) parent = Ensure(segments);
            else
            {
                var (id, name) = IsProcessing(n) ? (InboxId, "Inbox") : (UnsortedId, "Unsorted");
                if (!specials.TryGetValue(id, out parent!)) specials[id] = parent = new FolderEntry(id, RootId, name, "", null);
            }
            if (n.Data.UpdatedUtc > parent.ModifiedUtc) parent.ModifiedUtc = n.Data.UpdatedUtc;

            var (size, hash) = n.Data.HasBlob && n.Data.FileHash is { } h
                ? (n.Data.FileSize ?? 0, h)
                : MarkdownStats(n.Data.Markdown);
            items.Add(new SyncItem(NoteItemId(n.Id), parent.Id, FileNameOf(n), File, size, hash, n.Data.UpdatedUtc,
                n.Id, s.TopicOf(n.Id), null,
                n.Data.IngestError is not null ? "error" : IsProcessing(n) ? "processing" : "ready",
                n.Data.IngestError));
        }

        foreach (var f in folders.Values.Concat(specials.Values))
            items.Add(new SyncItem(f.Id, f.ParentId, f.Name, Folder, 0, null, f.ModifiedUtc, null, f.TopicId,
                f.Path.Length == 0 ? null : f.Path, "ready", null));

        items = UniqueNames(items);
        items.Insert(0, new SyncItem(RootId, null, "", Folder, 0, null, DateTime.UnixEpoch, null, null, null, "ready", null));
        return new SyncTree(VersionOf(items), cursor, items);
    }

    /// <summary>Makes names valid on Windows and macOS and unique (case-insensitively) among siblings.</summary>
    private static List<SyncItem> UniqueNames(List<SyncItem> items)
    {
        var result = new List<SyncItem>(items.Count);
        foreach (var siblings in items.GroupBy(i => i.ParentId))
        {
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // Folders claim names first (in id order, so the outcome is stable), then files in creation order.
            var ordered = siblings.Where(i => i.Kind == Folder).OrderBy(i => i.Id, StringComparer.Ordinal)
                .Concat(siblings.Where(i => i.Kind == File));
            foreach (var item in ordered)
            {
                var name = SanitizeName(item.Name, item.Kind == File);
                var stem = item.Kind == File ? System.IO.Path.GetFileNameWithoutExtension(name) : name;
                var ext = item.Kind == File ? System.IO.Path.GetExtension(name) : "";
                for (var i = 2; !taken.Add(name); i++) name = $"{stem} ({i}){ext}";
                result.Add(item with { Name = name });
            }
        }
        return result;
    }

    [GeneratedRegex(@"[<>:""/\\|?*\x00-\x1F]")]
    private static partial Regex InvalidChars();

    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\..*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex ReservedNames();

    public static string SanitizeName(string name, bool isFile)
    {
        name = InvalidChars().Replace(name.Replace('/', '∕'), "_").Trim().TrimEnd('.', ' ');
        if (name.Length > 200)
        {
            var ext = isFile ? System.IO.Path.GetExtension(name) : "";
            name = name[..(200 - ext.Length)].TrimEnd('.', ' ') + ext;
        }
        if (name.Length == 0) name = "Untitled";
        if (ReservedNames().IsMatch(name)) name = "_" + name;
        return name;
    }

    private static (long Size, string Hash) MarkdownStats(string markdown)
    {
        var bytes = Encoding.UTF8.GetBytes(markdown);
        return (bytes.LongLength, KnowledgeStore.Sha256(bytes));
    }

    private static string VersionOf(IReadOnlyList<SyncItem> items) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(items)))[..16];
}
