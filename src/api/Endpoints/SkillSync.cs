using Microsoft.AspNetCore.Http.HttpResults;
using SixthSense.Core.Ingest;
using SixthSense.Core.Skills;
using SixthSense.Core.Storage;
using SixthSense.Core.Views;

namespace SixthSense.Endpoints;

/// <summary>
/// The desktop folder's <c>Skills</c>: skills as folders (<c>&lt;name&gt;/SKILL.md</c>, <c>&lt;name&gt;/scripts/…</c>) that are edited,
/// added to, renamed and deleted like any files. A folder put there becomes a draft until it holds a valid SKILL.md (its files can
/// arrive in any order), then a skill. Used by <see cref="SyncEndpoints"/> for every item whose id says it belongs to Skills.
/// </summary>
internal static class SkillSync
{
    /// <summary>A skill or draft item: <paramref name="Owner"/> is the skill name or draft folder, <paramref name="Path"/> the file or folder inside it.</summary>
    internal sealed record Ref(bool Draft, bool IsFile, string Owner, string? Path);

    public static Ref? Parse(string id)
    {
        foreach (var (prefix, draft, isFile) in Prefixes)
        {
            if (!id.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var rest = id[prefix.Length..];
            var slash = rest.IndexOf('/');
            var (owner, path) = slash < 0 ? (rest, null) : (rest[..slash], rest[(slash + 1)..]);
            if (owner.Length == 0 || (isFile && string.IsNullOrEmpty(path))) return null;
            return new Ref(draft, isFile, owner, path);
        }
        return null;
    }

    private static readonly (string, bool, bool)[] Prefixes =
    [
        (FileTree.SkillFilePrefix, false, true), (FileTree.DraftFilePrefix, true, true),
        (FileTree.SkillPrefix, false, false), (FileTree.DraftPrefix, true, false),
    ];

    /// <summary>Skills itself or anything in it.</summary>
    public static bool InSkills(string id) => id == FileTree.SkillsId || Parse(id) is not null;

    public static FileContentHttpResult? Content(KnowledgeStore store, Ref r, HttpContext http)
    {
        var data = r.Draft ? store.Skills.GetDraftFile(r.Owner, r.Path!) : store.Skills.GetFile(r.Owner, r.Path!)?.Data;
        if (data is null) return null;
        var name = r.Path![(r.Path!.LastIndexOf('/') + 1)..];
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers.ContentSecurityPolicy = "sandbox";
        return TypedResults.File(data, DocumentImporter.ContentType(name), name, enableRangeProcessing: true);
    }

    /// <summary>
    /// A file put somewhere in Skills (its <paramref name="hint"/> is where): into a skill, into a draft, or into a new folder
    /// (a new draft). Null if the hint isn't in Skills, so the file is imported as a note as usual.
    /// </summary>
    public static async Task<Results<Created<SyncItem>, BadRequest<SyncError>>?> UploadAsync(KnowledgeStore store, IFormFile file, string? hint, CancellationToken ct)
    {
        if (hint is null) return null;
        var segments = hint.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var tree = await SyncEndpoints.TreeAsync(store, ct);
        var skills = tree.Items.First(i => i.Id == FileTree.SkillsId);
        if (segments.Length < 2 || !string.Equals(segments[0], skills.Name, StringComparison.OrdinalIgnoreCase)) return null;
        if (segments.Length == 2)
            return TypedResults.BadRequest(new SyncError("not_in_skill", "Put each skill in its own folder in Skills: a folder with a SKILL.md and the skill's other files."));
        if (file.Length > SkillStore.MaxFileBytes)
            return TypedResults.BadRequest(new SyncError("too_large", $"Files in skills can be at most {SkillStore.MaxFileBytes / 1_000_000} MB."));

        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        var folder = tree.Items.FirstOrDefault(i => i.ParentId == FileTree.SkillsId && string.Equals(i.Name, segments[1], StringComparison.OrdinalIgnoreCase));
        try
        {
            var path = SkillStore.NormalizePath(string.Join('/', segments[2..]));
            string id;
            if (folder is not null && Parse(folder.Id) is { Draft: false } skill)
            {
                var d = store.Skills.Update(skill.Owner, new SkillChange(Files: [new SkillFileContent(path, ms.ToArray())]));
                id = FileTree.SkillFileItemId(d.Skill.Name, path);
            }
            else
            {
                var draft = folder is not null && Parse(folder.Id) is { Draft: true } existing ? existing.Owner : FileTree.SanitizeName(segments[1], isFile: false);
                id = store.Skills.PutDraftFile(draft, path, ms.ToArray()) is { } promoted
                    ? FileTree.SkillFileItemId(promoted.Skill.Name, path)
                    : FileTree.DraftFileItemId(draft, path);
            }
            var item = (await SyncEndpoints.TreeAsync(store, ct)).Items.First(i => i.Id == id);
            return TypedResults.Created($"/api/v1/sync/items/{item.Id}", item);
        }
        catch (SkillException e) { return TypedResults.BadRequest(new SyncError("invalid_skill", e.Message)); }
    }

    /// <summary>A skill file edited in place.</summary>
    public static async Task<Results<Ok<SyncItem>, NotFound, BadRequest<SyncError>>> ReplaceAsync(KnowledgeStore store, Ref r, IFormFile file, CancellationToken ct)
    {
        if (!r.IsFile) return TypedResults.NotFound();
        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        try
        {
            string id;
            if (r.Draft) id = store.Skills.PutDraftFile(r.Owner, r.Path!, ms.ToArray()) is { } promoted ? FileTree.SkillFileItemId(promoted.Skill.Name, r.Path!) : FileTree.DraftFileItemId(r.Owner, r.Path!);
            else
            {
                if (!store.Skills.Exists(r.Owner)) return TypedResults.NotFound();
                var d = store.Skills.Update(r.Owner, new SkillChange(Files: [new SkillFileContent(r.Path!, ms.ToArray())]));
                id = FileTree.SkillFileItemId(d.Skill.Name, r.Path!);
            }
            return (await SyncEndpoints.TreeAsync(store, ct)).Items.FirstOrDefault(i => i.Id == id) is { } item ? TypedResults.Ok(item) : TypedResults.NotFound();
        }
        catch (SkillException e) { return TypedResults.BadRequest(new SyncError("invalid_skill", e.Message)); }
    }

    /// <summary>Renames a skill or draft; moves and renames files and folders within their skill.</summary>
    public static async Task<Results<Ok<SyncItem>, NotFound, Conflict<SyncError>>> PatchAsync(KnowledgeStore store, Ref r, SyncItem? target, string? name, CancellationToken ct)
    {
        try
        {
            string id;
            if (r.Path is null)
            {
                if (target is not null && target.Id != FileTree.SkillsId) return Conflict("unsupported_move", "Skill folders stay in Skills.");
                if (name is null) id = r.Draft ? FileTree.DraftItemId(r.Owner) : FileTree.SkillItemId(r.Owner);
                else if (r.Draft)
                {
                    var folder = FileTree.SanitizeName(name, isFile: false);
                    store.Skills.RenameDraft(r.Owner, folder);
                    id = FileTree.DraftItemId(folder);
                }
                else
                {
                    // The folder name is the skill's name, which lives in SKILL.md.
                    if (!SkillMarkdown.IsValidName(name)) return Conflict("invalid_name", $"'{name}' isn't a valid skill name: use {SkillMarkdown.NameRules}.");
                    var skill = store.Skills.Get(r.Owner) ?? throw SkillException.NotFound(r.Owner);
                    store.Skills.Update(r.Owner, new SkillChange(SkillMarkdown.With(skill.SkillMd, name: name)));
                    id = FileTree.SkillItemId(name);
                }
            }
            else
            {
                string dir;
                if (target is null) dir = Parent(r.Path);
                else if (Parse(target.Id) is { IsFile: false } t && t.Draft == r.Draft && t.Owner == r.Owner) dir = t.Path ?? "";
                else return Conflict("unsupported_move", "Files and folders in a skill can only be moved within that skill.");
                var leaf = name ?? r.Path[(r.Path.LastIndexOf('/') + 1)..];
                var to = SkillStore.NormalizePath(dir.Length == 0 ? leaf : $"{dir}/{leaf}");
                if (r.Path == SkillMarkdown.FileName && to != r.Path) return Conflict("unsupported_move", "SKILL.md stays at the top of its skill.");
                if (to.StartsWith(r.Path + "/", StringComparison.Ordinal)) return Conflict("unsupported_move", "A folder can't be moved into itself.");
                if (r.Draft) store.Skills.MoveDraftPath(r.Owner, r.Path, to);
                else
                {
                    var files = store.Skills.GetAllFiles(r.Owner) ?? throw SkillException.NotFound(r.Owner);
                    var moving = files.Where(f => r.IsFile ? f.Path == r.Path : f.Path.StartsWith(r.Path + "/", StringComparison.Ordinal)).ToList();
                    store.Skills.Update(r.Owner, new SkillChange(
                        Files: moving.Select(f => new SkillFileContent(to + f.Path[r.Path.Length..], f.Data)).ToList(),
                        DeleteFiles: moving.Select(f => f.Path).ToList()));
                }
                id = r.IsFile
                    ? (r.Draft ? FileTree.DraftFileItemId(r.Owner, to) : FileTree.SkillFileItemId(r.Owner, to))
                    : (r.Draft ? FileTree.DraftItemId(r.Owner, to) : FileTree.SkillItemId(r.Owner, to));
            }
            return (await SyncEndpoints.TreeAsync(store, ct)).Items.FirstOrDefault(i => i.Id == id) is { } item ? TypedResults.Ok(item) : TypedResults.NotFound();
        }
        catch (SkillException e) when (e.Kind == SkillError.NotFound) { return TypedResults.NotFound(); }
        catch (SkillException e) { return Conflict("invalid_skill", e.Message); }
    }

    /// <summary>A folder made directly in Skills is a new (empty) draft; inside a skill, folders appear once a file is put in them.</summary>
    public static async Task<Results<Created<SyncItem>, NotFound, Conflict<SyncError>>> CreateFolderAsync(KnowledgeStore store, SyncItem parent, string name, CancellationToken ct)
    {
        if (parent.Id != FileTree.SkillsId)
            return Conflict("unsupported", "Folders inside a skill are kept once there is a file in them.");
        var folder = FileTree.SanitizeName(name, isFile: false);
        if (store.Skills.Exists(folder) || store.Skills.DraftExists(folder)) return Conflict("exists", $"'{folder}' already exists in Skills.");
        try { store.Skills.CreateDraft(folder); }
        catch (SkillException e) { return Conflict("invalid_skill", e.Message); }
        var item = (await SyncEndpoints.TreeAsync(store, ct)).Items.First(i => i.Id == FileTree.DraftItemId(folder));
        return TypedResults.Created($"/api/v1/sync/items/{item.Id}", item);
    }

    public static Results<NoContent, NotFound, Conflict<SyncError>> Delete(KnowledgeStore store, string id)
    {
        if (id == FileTree.SkillsId) return Conflict("read_only_folder", "'Skills' is managed by SixthSense; delete the skills in it instead.");
        if (Parse(id) is not { } r) return TypedResults.NotFound();
        try
        {
            if (r.Draft)
            {
                var deleted = r.Path is null ? store.Skills.DeleteDraft(r.Owner) : r.IsFile ? store.Skills.DeleteDraftFile(r.Owner, r.Path) : store.Skills.DeleteDraft(r.Owner, r.Path);
                return deleted ? TypedResults.NoContent() : TypedResults.NotFound();
            }
            if (r.Path is null) return store.Skills.Delete(r.Owner) ? TypedResults.NoContent() : TypedResults.NotFound();
            if (r.Path == SkillMarkdown.FileName)
                return Conflict("skill_md_required", "A skill needs its SKILL.md; delete the skill's folder to remove the skill.");
            var files = store.Skills.GetAllFiles(r.Owner)?.Select(f => f.Path)
                .Where(p => r.IsFile ? p == r.Path : p.StartsWith(r.Path + "/", StringComparison.Ordinal)).ToList();
            if (files is not { Count: > 0 }) return TypedResults.NotFound();
            store.Skills.Update(r.Owner, new SkillChange(DeleteFiles: files));
            return TypedResults.NoContent();
        }
        catch (SkillException e) { return Conflict("invalid_skill", e.Message); }
    }

    private static string Parent(string path) => path.LastIndexOf('/') is var i and > 0 ? path[..i] : "";

    private static Conflict<SyncError> Conflict(string code, string message) => TypedResults.Conflict(new SyncError(code, message));
}
