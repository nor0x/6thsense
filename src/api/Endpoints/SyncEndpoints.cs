using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Net.Http.Headers;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using SixthSense.Core.Ingest;
using SixthSense.Core.Model;
using SixthSense.Core.Storage;
using SixthSense.Core.Topics;
using SixthSense.Core.Views;
using SixthSense.Hosting;

namespace SixthSense.Endpoints;

public sealed record SyncWaitResponse(bool Changed, string Version);
public sealed record SyncPatch(string? ParentId, string? Name);
public sealed record SyncNewFolder(string ParentId, string Name);
public sealed record SyncError(string Code, string Message);

/// <summary>
/// The file-system view of a knowledge file for the desktop integrations (Windows Cloud Files, macOS File Provider).
/// Clients fetch the whole tree, diff it against what they have, and long-poll <c>/wait</c> for changes.
/// Files dropped into the desktop folder are uploaded here and placed by the server; files are never kept at the root.
/// </summary>
public static class SyncEndpoints
{
    private static readonly ConditionalWeakTable<KnowledgeSnapshot, SyncTree> Trees = new();
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(55);

    public static async Task<SyncTree> TreeAsync(KnowledgeStore store, CancellationToken ct)
    {
        var cursor = store.Cursor;
        var snapshot = await store.GetSnapshotAsync(ct);
        // Skill changes invalidate the snapshot too, so a tree cached for it has current skills.
        return Trees.GetValue(snapshot, s => FileTree.Build(s, cursor, store.Skills.ListWithFiles(), store.Skills.ListDrafts()));
    }

    public static RouteGroupBuilder MapSyncApi(this RouteGroupBuilder api)
    {
        var sync = api.MapGroup("/sync");

        sync.MapGet("/tree", async (CurrentKnowledge k, HttpContext http, CancellationToken ct) =>
        {
            var tree = await TreeAsync(await k.StoreAsync(), ct);
            var etag = $"\"{tree.Version}\"";
            if (http.Request.Headers.IfNoneMatch.ToString() == etag) return Results.StatusCode(StatusCodes.Status304NotModified);
            http.Response.Headers.ETag = etag;
            return Results.Ok(tree);
        });

        // Long-poll: returns as soon as the tree differs from `version`, or after ~55s with changed=false.
        sync.MapGet("/wait", async (string? version, CurrentKnowledge k, CancellationToken ct) =>
        {
            var store = await k.StoreAsync();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(MaxWait);
            while (true)
            {
                var cursor = store.Cursor;
                var tree = await TreeAsync(store, ct);
                if (tree.Version != version) return new SyncWaitResponse(true, tree.Version);
                try { await store.WaitForChangeAsync(cursor, timeout.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new SyncWaitResponse(false, tree.Version); }
            }
        });

        sync.MapGet("/items/{id}/content", async Task<Results<FileContentHttpResult, NotFound>> (string id, HttpContext http, CurrentKnowledge k, CancellationToken ct) =>
        {
            id = ItemId(id);
            var store = await k.StoreAsync();
            if (SkillSync.Parse(id) is { IsFile: true } skillFile)
                return SkillSync.Content(store, skillFile, http) is { } file ? file : TypedResults.NotFound();
            if (NoteId(id) is not { } noteId || !(await store.GetSnapshotAsync(ct)).Notes.TryGetValue(noteId, out var note)) return TypedResults.NotFound();
            return Content(store, note, http);
        });

        // A file dropped anywhere in the desktop folder: import it and let the server place it.
        sync.MapPost("/items", async Task<Results<Created<SyncItem>, BadRequest<SyncError>>> (
            IFormFile file, [FromForm] string? hint, [FromForm] string? clientId, CurrentKnowledge k, FileImportService importer, CancellationToken ct) =>
        {
            var store = await k.StoreAsync();
            // Put into Skills: it belongs to a skill, not the notes.
            if (await SkillSync.UploadAsync(store, file, Clean(hint), ct) is { } skillResult) return skillResult;
            await using var content = file.OpenReadStream();
            var r = await importer.ImportAsync(store, k.UserKey, file.FileName, content,
                new ImportOptions(AutoPlace: true, Hint: Clean(hint), ClientId: Clean(clientId)), ct);
            if (r.NoteId is not { } noteId) return TypedResults.BadRequest(new SyncError("import_failed", r.Error ?? "Import failed."));
            var item = (await TreeAsync(store, ct)).Items.Single(i => i.NoteId == noteId);
            return TypedResults.Created($"/api/v1/sync/items/{item.Id}", item);
        })
        .DisableAntiforgery()
        .WithMetadata(new RequestSizeLimitAttribute(FileImportService.MaxFileSize + 1_000_000));

        // A file edited in place: new content, same note, same place.
        sync.MapPut("/items/{id}/content", async Task<Results<Ok<SyncItem>, NotFound, BadRequest<SyncError>>> (
            string id, IFormFile file, CurrentKnowledge k, FileImportService importer, CancellationToken ct) =>
        {
            id = ItemId(id);
            var store = await k.StoreAsync();
            if (SkillSync.Parse(id) is { } skillItem) return await SkillSync.ReplaceAsync(store, skillItem, file, ct);
            if (NoteId(id) is not { } noteId || !(await store.GetSnapshotAsync(ct)).Notes.TryGetValue(noteId, out var note)) return TypedResults.NotFound();
            await using var content = file.OpenReadStream();
            var r = await importer.ImportAsync(store, k.UserKey, FileTree.FileNameOf(note), content, new ImportOptions(ReplaceNoteId: noteId), ct);
            if (r.Error is not null) return TypedResults.BadRequest(new SyncError("import_failed", r.Error));
            return TypedResults.Ok((await TreeAsync(store, ct)).Items.Single(i => i.NoteId == noteId));
        })
        .DisableAntiforgery()
        .WithMetadata(new RequestSizeLimitAttribute(FileImportService.MaxFileSize + 1_000_000));

        // Moves and renames from Explorer / Finder. A file dropped on the root is filed again by the server (it can't stay there).
        sync.MapPatch("/items/{id}", async Task<Results<Ok<SyncItem>, NotFound, Conflict<SyncError>>> (string id, SyncPatch patch, CurrentKnowledge k, PlacementService placement, CancellationToken ct) =>
        {
            id = ItemId(id);
            var store = await k.StoreAsync();
            var tree = await TreeAsync(store, ct);
            var items = tree.Items.ToDictionary(i => i.Id);
            if (!items.TryGetValue(id, out var item) || id == FileTree.RootId) return TypedResults.NotFound();
            SyncItem? target = null;
            if (patch.ParentId is { } pid && pid != item.ParentId && !items.TryGetValue(pid, out target)) return TypedResults.NotFound();
            if (target is { Kind: not FileTree.Folder }) return Conflict("not_a_folder", "Items can only be moved into folders.");
            var name = patch.Name is { } n && !string.IsNullOrWhiteSpace(n) ? n.Trim() : null;

            if (SkillSync.Parse(item.Id) is { } skillItem) return await SkillSync.PatchAsync(store, skillItem, target, name, ct);
            if (target is not null && SkillSync.InSkills(target.Id)) return Conflict("skills_only", "Only skills go into Skills: a folder with a SKILL.md.");

            if (item.NoteId is { } noteId)
            {
                if (name is not null) await store.UpdateNoteDataAsync(noteId, d => d.FileName = name, ct);
                if (target?.Id == FileTree.RootId)
                {
                    await store.UpdateNoteAsync(noteId, new NotePatch(ClearFolderPath: true), ct);
                    await store.SetNoteTopicAsync(noteId, null, ct);
                    await placement.PlaceAsync(store, noteId, ct);
                }
                else if (target is not null)
                {
                    if (target.Id is FileTree.InboxId or FileTree.UnsortedId)
                    {
                        await store.UpdateNoteAsync(noteId, new NotePatch(ClearFolderPath: true), ct);
                        await store.SetNoteTopicAsync(noteId, null, ct);
                    }
                    else await store.UpdateNoteAsync(noteId, new NotePatch(FolderPath: target.Path), ct); // pinned, like dragging in the web app
                }
            }
            else if (item.Id.StartsWith("special:", StringComparison.Ordinal))
                return Conflict("read_only_folder", $"'{item.Name}' is managed by SixthSense.");
            else if (item.TopicId is { } topicId && item.Id == FileTree.TopicItemId(topicId))
            {
                if (target is not null && target.Id != FileTree.RootId && target.TopicId is null)
                    return Conflict("unsupported_move", "Topic folders can only be moved into other topic folders or the top level.");
                var parent = target is null ? null : target.Id == FileTree.RootId ? (Guid?)null : target.TopicId;
                await store.UpdateTopicAsync(topicId, new TopicPatch(
                    Name: name,
                    ParentId: target is not null ? parent : null,
                    ClearParent: target?.Id == FileTree.RootId), ct);
            }
            else if (item.Path is { } path)
            {
                if (target is { Id: FileTree.InboxId or FileTree.UnsortedId }) return Conflict("read_only_folder", $"'{target.Name}' is managed by SixthSense.");
                var parentPath = target is null ? ParentPath(path) : target.Path ?? "";
                var newPath = string.IsNullOrEmpty(parentPath) ? name ?? LastSegment(path) : $"{parentPath}/{name ?? LastSegment(path)}";
                if (newPath.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase)) return Conflict("unsupported_move", "A folder can't be moved into itself.");
                await store.MoveFolderAsync(path, newPath, ct);
                await store.AddFolderAsync(newPath, ct);
                var moved = (await TreeAsync(store, ct)).Items.FirstOrDefault(i => i.Id == FileTree.FolderId(newPath));
                return moved is null ? TypedResults.NotFound() : TypedResults.Ok(moved);
            }

            var updated = (await TreeAsync(store, ct)).Items.FirstOrDefault(i => i.Id == id);
            return updated is null ? TypedResults.NotFound() : TypedResults.Ok(updated);
        });

        sync.MapPost("/folders", async Task<Results<Created<SyncItem>, NotFound, Conflict<SyncError>>> (SyncNewFolder request, CurrentKnowledge k, CancellationToken ct) =>
        {
            var store = await k.StoreAsync();
            var tree = await TreeAsync(store, ct);
            if (tree.Items.FirstOrDefault(i => i.Id == request.ParentId) is not { Kind: FileTree.Folder } parent) return TypedResults.NotFound();
            if (SkillSync.InSkills(parent.Id)) return await SkillSync.CreateFolderAsync(store, parent, request.Name, ct);
            if (parent.Id is FileTree.InboxId or FileTree.UnsortedId) return Conflict("read_only_folder", $"'{parent.Name}' is managed by SixthSense.");
            var name = FileTree.SanitizeName(request.Name, isFile: false);
            var path = parent.Path is { Length: > 0 } p ? $"{p}/{name}" : name;
            await store.AddFolderAsync(path, ct);
            var folder = (await TreeAsync(store, ct)).Items.First(i => i.Kind == FileTree.Folder && string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase));
            return TypedResults.Created($"/api/v1/sync/items/{folder.Id}", folder);
        });

        sync.MapDelete("/items/{id}", async Task<Results<NoContent, NotFound, Conflict<SyncError>>> (string id, bool? recursive, CurrentKnowledge k, CancellationToken ct) =>
        {
            id = ItemId(id);
            var store = await k.StoreAsync();
            var tree = await TreeAsync(store, ct);
            if (tree.Items.FirstOrDefault(i => i.Id == id) is not { } item || id == FileTree.RootId) return TypedResults.NotFound();
            if (SkillSync.InSkills(id)) return SkillSync.Delete(store, id);
            if (item.NoteId is { } noteId)
            {
                await store.DeleteNoteAsync(noteId, ct);
                return TypedResults.NoContent();
            }

            var below = Descendants(tree, id);
            var notes = below.Where(i => i.NoteId is not null).Select(i => i.NoteId!.Value).ToList();
            if (notes.Count > 0 && recursive != true) return Conflict("folder_not_empty", "The folder isn't empty.");
            foreach (var n in notes) await store.DeleteNoteAsync(n, ct);
            var topics = below.Append(item).Where(i => i.TopicId is { } t && i.Id == FileTree.TopicItemId(t)).Select(i => i.TopicId!.Value).ToList();
            if (topics.Count > 0) await store.DeleteTopicsAsync(topics, ct);
            if (item.Path is { } path) await store.RemoveFolderAsync(path, ct);
            return TypedResults.NoContent();
        });

        return sync;
    }

    /// <summary>
    /// The original file (or the note's markdown), with range support for on-demand hydration. <paramref name="inline"/>
    /// serves it for display in the browser instead of as a download.
    /// </summary>
    public static FileContentHttpResult Content(KnowledgeStore store, NoteNode note, HttpContext? http = null, bool inline = false)
    {
        var name = FileTree.FileNameOf(note);
        var (data, contentType) = note.Data.HasBlob && store.GetBlob(note.Id) is { } blob
            ? (blob.Data, blob.Info.ContentType)
            : (Encoding.UTF8.GetBytes(note.Data.Markdown), "text/markdown; charset=utf-8");
        if (http is not null)
        {
            // Uploaded files come from anywhere (agents included): never let one run as part of the app.
            http.Response.Headers.XContentTypeOptions = "nosniff";
            if (IsScriptable(contentType)) http.Response.Headers.ContentSecurityPolicy = "sandbox allow-scripts";
            if (inline) http.Response.Headers.ContentDisposition = new ContentDispositionHeaderValue("inline") { FileNameStar = name }.ToString();
        }
        return TypedResults.File(data, contentType, inline ? null : name, lastModified: note.Data.UpdatedUtc, enableRangeProcessing: true);
    }

    private static bool IsScriptable(string contentType) =>
        contentType.Split(';')[0].Trim().ToLowerInvariant() is "text/html" or "image/svg+xml" or "application/xhtml+xml" or "text/xml" or "application/xml";

    private static List<SyncItem> Descendants(SyncTree tree, string id)
    {
        var children = tree.Items.ToLookup(i => i.ParentId);
        var result = new List<SyncItem>();
        var stack = new Stack<string>([id]);
        while (stack.TryPop(out var current))
            foreach (var child in children[current])
            {
                result.Add(child);
                stack.Push(child.Id);
            }
        return result;
    }

    /// <summary>
    /// Ids contain '/' (<c>folder:a/b</c>, <c>skillfile:pdf/scripts/x.py</c>) and clients escape it, but ASP.NET Core decodes every escape
    /// in a path except %2F.
    /// </summary>
    private static string ItemId(string raw) => raw.Replace("%2F", "/", StringComparison.OrdinalIgnoreCase);

    private static Guid? NoteId(string id) =>
        id.StartsWith("note:", StringComparison.Ordinal) && Guid.TryParse(id.AsSpan(5), out var g) ? g : null;

    private static string ParentPath(string path) => path.LastIndexOf('/') is var i and > 0 ? path[..i] : "";
    private static string LastSegment(string path) => path[(path.LastIndexOf('/') + 1)..];
    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static Conflict<SyncError> Conflict(string code, string message) => TypedResults.Conflict(new SyncError(code, message));
}
