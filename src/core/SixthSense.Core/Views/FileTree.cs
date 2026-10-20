using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SixthSense.Core.Skills;
using SixthSense.Core.Storage;

namespace SixthSense.Core.Views;

/// <param name="Id">
/// Stable id: <c>root</c>, <c>topic:&lt;guid&gt;</c>, <c>folder:&lt;path&gt;</c>, <c>special:inbox|unsorted|skills</c>, <c>note:&lt;guid&gt;</c>;
/// in Skills <c>skill:&lt;name&gt;[/&lt;dir&gt;]</c> and <c>skillfile:&lt;name&gt;/&lt;path&gt;</c>, for drafts <c>skilldraft:</c> and <c>skilldraftfile:</c>.
/// </param>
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
/// <c>Skills</c> holds the user's Agent Skills as folders laid out like a skills directory (<c>&lt;name&gt;/SKILL.md</c>, …), plus
/// drafts: folders put there that don't have a valid SKILL.md yet.
/// </summary>
public static partial class FileTree
{
    public const string RootId = "root";
    public const string InboxId = "special:inbox";
    public const string UnsortedId = "special:unsorted";
    public const string SkillsId = "special:skills";
    public const string SkillPrefix = "skill:";
    public const string SkillFilePrefix = "skillfile:";
    public const string DraftPrefix = "skilldraft:";
    public const string DraftFilePrefix = "skilldraftfile:";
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

    /// <summary>A skill (or draft) folder, or a folder inside one: <c>skill:pdf</c>, <c>skill:pdf/scripts</c>.</summary>
    public static string SkillItemId(string skill, string? dir = null) => SkillPrefix + skill + (dir is null ? "" : "/" + dir);
    public static string SkillFileItemId(string skill, string path) => SkillFilePrefix + skill + "/" + path;
    public static string DraftItemId(string folder, string? dir = null) => DraftPrefix + folder + (dir is null ? "" : "/" + dir);
    public static string DraftFileItemId(string folder, string path) => DraftFilePrefix + folder + "/" + path;

    public static bool IsProcessing(NoteNode n) => n.Data.PlacementPending || (n.Data.IngestHash is null && n.Data.IngestError is null);

    /// <summary>File name shown for a note: the original file name, or the title as markdown.</summary>
    public static string FileNameOf(NoteNode n) => n.Data.FileName is { Length: > 0 } f ? f : n.Data.Title + ".md";

    public static SyncTree Build(KnowledgeSnapshot s, string cursor, IReadOnlyList<SkillListing>? skills = null, IReadOnlyList<SkillDraft>? drafts = null)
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

        AddSkills(items, skills ?? [], drafts ?? []);
        items = UniqueNames(items);
        items.Insert(0, new SyncItem(RootId, null, "", Folder, 0, null, DateTime.UnixEpoch, null, null, null, "ready", null));
        return new SyncTree(VersionOf(items), cursor, items);
    }

    /// <summary>The Skills folder (always there, so skills can be dropped into it), each skill and draft with its files.</summary>
    private static void AddSkills(List<SyncItem> items, IReadOnlyList<SkillListing> skills, IReadOnlyList<SkillDraft> drafts)
    {
        var modified = DateTime.UnixEpoch;
        foreach (var k in skills)
        {
            Add(SkillItemId(k.Skill.Name), k.Skill.Name, k.Skill.UpdatedUtc, k.Files, d => SkillItemId(k.Skill.Name, d), p => SkillFileItemId(k.Skill.Name, p), "ready", null);
            if (k.Skill.UpdatedUtc > modified) modified = k.Skill.UpdatedUtc;
        }
        foreach (var d in drafts)
        {
            // Waiting for its SKILL.md, or the SKILL.md it has isn't valid yet.
            var state = d.Files.Any(f => f.Path == SkillMarkdown.FileName) ? "error" : "processing";
            Add(DraftItemId(d.Folder), d.Folder, d.ModifiedUtc, d.Files, dir => DraftItemId(d.Folder, dir), p => DraftFileItemId(d.Folder, p), state, d.Error);
            if (d.ModifiedUtc > modified) modified = d.ModifiedUtc;
        }
        items.Add(new SyncItem(SkillsId, RootId, "Skills", Folder, 0, null, modified, null, null, null, "ready", null));

        void Add(string id, string name, DateTime updated, IReadOnlyList<SkillFile> files, Func<string, string> dirId, Func<string, string> fileId, string state, string? error)
        {
            items.Add(new SyncItem(id, SkillsId, name, Folder, 0, null, updated, null, null, null, state, error));
            var dirs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in files)
            {
                var segments = f.Path.Split('/');
                for (var i = 1; i < segments.Length; i++)
                {
                    var dir = string.Join('/', segments[..i]);
                    if (dirs.Add(dir))
                        items.Add(new SyncItem(dirId(dir), i == 1 ? id : dirId(string.Join('/', segments[..(i - 1)])), segments[i - 1], Folder, 0, null, f.ModifiedUtc,
                            null, null, null, "ready", null));
                }
                var parent = segments.Length == 1 ? id : dirId(string.Join('/', segments[..^1]));
                items.Add(new SyncItem(fileId(f.Path), parent, segments[^1], File, f.Size, f.Sha256, f.ModifiedUtc, null, null, null, state, error));
            }
        }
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
