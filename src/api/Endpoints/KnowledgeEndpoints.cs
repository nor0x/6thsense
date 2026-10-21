using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using SixthSense.Core.Answering;
using Microsoft.Extensions.Options;
using SixthSense.Core.AI;
using SixthSense.Core.Ingest;
using SixthSense.Core.Model;
using SixthSense.Core.Retrieval;
using SixthSense.Core.Storage;
using SixthSense.Core.Views;
using SixthSense.Hosting;

namespace SixthSense.Endpoints;

public sealed record MeResponse(string Mode, string User, string? Email, string? File, string? ChatModel, string? EmbeddingModel, string? VisionModel = null);
public sealed record StatusResponse(int Notes, int Chunks, int Entities, int Topics, int Edges, IngestStatus Ingest, int IngestErrors);
public sealed record CanvasUpdate(Dictionary<Guid, CanvasPosition> Positions);
public sealed record NoteContext(IReadOnlyList<NoteRefDto> Outgoing, IReadOnlyList<NoteRefDto> Incoming, IReadOnlyList<Entity> Entities, IReadOnlyList<NoteRefDto> TopicPath);
public sealed record EntityDetail(Entity Entity, IReadOnlyList<string> Aliases, IReadOnlyList<GraphEdge> Relations, IReadOnlyList<NoteSummary> Notes);

public static class KnowledgeEndpoints
{
    public static RouteGroupBuilder MapKnowledgeApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/v1");

        api.MapGet("/me", (CurrentKnowledge k, IOptions<StorageOptions> storage, AiServices ai, HttpContext http) =>
            new MeResponse(
                storage.Value.IsLocal ? "local" : "hosted",
                http.User.Identity?.Name ?? k.UserKey,
                http.User.FindFirst(System.Security.Claims.ClaimTypes.Email)?.Value,
                storage.Value.IsLocal ? Path.GetFileName(storage.Value.LocalFile) : null,
                ai.ChatModel,
                ai.EmbeddingModel,
                ai.VisionModel));

        api.MapGet("/status", async (CurrentKnowledge k, IngestQueue queue, CancellationToken ct) =>
        {
            var s = await (await k.StoreAsync()).GetSnapshotAsync(ct);
            return new StatusResponse(s.Notes.Count, s.Chunks.Count, s.Entities.Count, s.Topics.Count, s.Edges.Count,
                queue.GetStatus(k.UserKey), s.Notes.Values.Count(n => n.Data.IngestError is not null));
        });

        // ---- notes
        var notes = api.MapGroup("/notes");
        notes.MapGet("", async (CurrentKnowledge k, CancellationToken ct) =>
        {
            var s = await (await k.StoreAsync()).GetSnapshotAsync(ct);
            return s.Notes.Values.OrderByDescending(n => n.Data.UpdatedUtc).Select(s.ToSummary).ToList();
        });

        notes.MapGet("/{id:guid}", async Task<Results<Ok<Note>, NotFound>> (Guid id, CurrentKnowledge k, CancellationToken ct) =>
            await (await k.StoreAsync()).GetNoteAsync(id, ct) is { } n ? TypedResults.Ok(n) : TypedResults.NotFound());

        // The original imported file (or the note as markdown); ?inline=true to show it in the browser.
        notes.MapGet("/{id:guid}/file", async Task<Results<FileContentHttpResult, NotFound>> (Guid id, bool? inline, HttpContext http, CurrentKnowledge k, CancellationToken ct) =>
        {
            var store = await k.StoreAsync();
            return (await store.GetSnapshotAsync(ct)).Notes.TryGetValue(id, out var n) ? SyncEndpoints.Content(store, n, http, inline ?? false) : TypedResults.NotFound();
        });

        notes.MapGet("/{id:guid}/context", async Task<Results<Ok<NoteContext>, NotFound>> (Guid id, CurrentKnowledge k, CancellationToken ct) =>
        {
            var s = await (await k.StoreAsync()).GetSnapshotAsync(ct);
            if (!s.Notes.ContainsKey(id)) return TypedResults.NotFound();
            NoteRefDto Ref(Guid n) => new(n, s.Notes[n].Data.Title);
            return TypedResults.Ok(new NoteContext(
                s.Out(id, Rel.LinksTo).Select(e => e.To).Where(s.Notes.ContainsKey).Distinct().Select(Ref).ToList(),
                s.In(id, Rel.LinksTo).Select(e => e.From).Where(s.Notes.ContainsKey).Distinct().Select(Ref).ToList(),
                s.Out(id, Rel.Mentions).Where(e => s.Entities.ContainsKey(e.To))
                    .Select(e => s.Entities[e.To]).Select(e => new Entity(e.Id, e.Data.Name, e.Data.Type, e.Data.Description)).ToList(),
                s.TopicOf(id) is { } t ? s.TopicPath(t).Select(p => new NoteRefDto(p.Id, p.Data.Name)).ToList() : []));
        });

        notes.MapPost("", async (NoteInput input, CurrentKnowledge k, IngestQueue queue, CancellationToken ct) =>
        {
            var note = await (await k.StoreAsync()).CreateNoteAsync(input, ct);
            queue.EnqueueNote(k.UserKey, note.Id);
            return TypedResults.Created($"/api/v1/notes/{note.Id}", note);
        });

        // Dropped / uploaded files become notes (converted to markdown), then go through normal ingest.
        notes.MapPost("/import", async (IFormFileCollection files, [FromForm] string? folderPath, [FromForm] bool? replace, [FromForm] string? description,
            CurrentKnowledge k, FileImportService importer, CancellationToken ct) =>
        {
            var store = await k.StoreAsync();
            var results = new List<ImportResult>();
            foreach (var file in files)
            {
                await using var content = file.OpenReadStream();
                results.Add(await importer.ImportAsync(store, k.UserKey, file.FileName, content,
                    new ImportOptions(folderPath, replace ?? false, Description: description), ct));
            }
            return results;
        })
        .DisableAntiforgery()
        .WithMetadata(new RequestSizeLimitAttribute(100_000_000));

        notes.MapPatch("/{id:guid}", async Task<Results<Ok<Note>, NotFound>> (Guid id, NotePatch patch, CurrentKnowledge k, IngestQueue queue, CancellationToken ct) =>
        {
            var store = await k.StoreAsync();
            var note = await store.UpdateNoteAsync(id, patch, ct);
            if (note is null) return TypedResults.NotFound();
            // Edited text is the user's: a vision model no longer overwrites it (POST /describe asks for that explicitly).
            if (patch.Markdown is not null && note.File is { ExtractionPending: true })
            {
                await store.UpdateNoteDataAsync(id, d => d.ExtractionPending = false, ct);
                note = await store.GetNoteAsync(id, ct) ?? note;
            }
            if (patch.Title is not null || patch.Markdown is not null) queue.EnqueueNote(k.UserKey, id);
            return TypedResults.Ok(note);
        });

        // Describe the images of an imported file (again) with the vision model, replacing the note's text.
        notes.MapPost("/{id:guid}/describe", async Task<Results<Ok<Note>, NotFound, ProblemHttpResult>> (Guid id, CurrentKnowledge k, IngestQueue queue, CancellationToken ct) =>
        {
            var store = await k.StoreAsync();
            if (await store.GetNoteAsync(id, ct) is not { } note) return TypedResults.NotFound();
            if (note.File is not { } file || !DocumentImporter.IsConverted(file.Name))
                return TypedResults.Problem("Only imported documents and images can be described.", statusCode: StatusCodes.Status400BadRequest);
            await store.UpdateNoteDataAsync(id, d => { d.ExtractionPending = true; d.ImageDescriptions = null; }, ct);
            queue.EnqueueNote(k.UserKey, id);
            // Without a vision model the file stays pending and is described once one is configured.
            return TypedResults.Ok(await store.GetNoteAsync(id, ct) ?? note);
        });

        notes.MapDelete("/{id:guid}", async Task<Results<NoContent, NotFound>> (Guid id, CurrentKnowledge k, CancellationToken ct) =>
            await (await k.StoreAsync()).DeleteNoteAsync(id, ct) ? TypedResults.NoContent() : TypedResults.NotFound());

        // ---- retrieval
        api.MapGet("/search", async (string q, RetrievalMode? mode, int? topK, Guid[]? noteId, CurrentKnowledge k, HybridRetriever retriever, CancellationToken ct) =>
            await retriever.RetrieveAsync(await k.StoreAsync(), new RetrievalRequest(q, mode ?? RetrievalMode.Local, topK ?? 8, NoteIds: noteId is { Length: > 0 } ? noteId : null), ct));

        api.MapPost("/context", async (RetrievalRequest request, CurrentKnowledge k, HybridRetriever retriever, CancellationToken ct) =>
        {
            var result = await retriever.RetrieveAsync(await k.StoreAsync(), request, ct);
            return TypedResults.Text(result.Markdown, "text/markdown; charset=utf-8");
        });

        // Grounded answers as server-sent events: "sources", then "delta"s, then "done" | "error".
        api.MapPost("/ask", async (AskRequest request, CurrentKnowledge k, AnswerService answers, CancellationToken ct) =>
        {
            var store = await k.StoreAsync();
            return TypedResults.ServerSentEvents(Stream(store, request, answers, ct));

            static async IAsyncEnumerable<SseItem<AskEvent>> Stream(KnowledgeStore store, AskRequest request, AnswerService answers, [EnumeratorCancellation] CancellationToken ct)
            {
                await foreach (var e in answers.AskAsync(store, request, ct)) yield return new SseItem<AskEvent>(e, e.Type);
            }
        });

        // ---- views
        var views = api.MapGroup("/views");
        views.MapGet("/tree", async (CurrentKnowledge k, CancellationToken ct) => ViewService.Tree(await (await k.StoreAsync()).GetSnapshotAsync(ct)));
        views.MapGet("/topics", async (CurrentKnowledge k, CancellationToken ct) => ViewService.Topics(await (await k.StoreAsync()).GetSnapshotAsync(ct)));
        views.MapGet("/graph", async (bool? notes, bool? entities, bool? topics, CurrentKnowledge k, CancellationToken ct) =>
            ViewService.Graph(await (await k.StoreAsync()).GetSnapshotAsync(ct), notes ?? true, entities ?? true, topics ?? false));
        views.MapGet("/canvas", async (CurrentKnowledge k, CancellationToken ct) => ViewService.Canvas(await (await k.StoreAsync()).GetSnapshotAsync(ct)));
        views.MapPut("/canvas", async (CanvasUpdate update, CurrentKnowledge k, CancellationToken ct) =>
        {
            await (await k.StoreAsync()).SetCanvasPositionsAsync(update.Positions, ct);
            return TypedResults.NoContent();
        });

        // ---- topics & entities
        api.MapGet("/topics", async (CurrentKnowledge k, CancellationToken ct) =>
        {
            var s = await (await k.StoreAsync()).GetSnapshotAsync(ct);
            return s.Topics.Values.Select(s.ToTopic).ToList();
        });
        api.MapPatch("/topics/{id:guid}", async Task<Results<Ok<Topic>, NotFound>> (Guid id, TopicPatch patch, CurrentKnowledge k, CancellationToken ct) =>
            await (await k.StoreAsync()).UpdateTopicAsync(id, patch, ct) is { } t ? TypedResults.Ok(t) : TypedResults.NotFound());
        api.MapPost("/topics/reorganize", (CurrentKnowledge k, IngestQueue queue) =>
        {
            queue.EnqueueReorganize(k.UserKey);
            return TypedResults.Accepted("/api/v1/status");
        });

        api.MapGet("/entities/{id:guid}", async Task<Results<Ok<EntityDetail>, NotFound>> (Guid id, CurrentKnowledge k, CancellationToken ct) =>
        {
            var s = await (await k.StoreAsync()).GetSnapshotAsync(ct);
            if (!s.Entities.TryGetValue(id, out var e)) return TypedResults.NotFound();
            var relations = s.Out(id, Rel.RelatedTo).Concat(s.In(id, Rel.RelatedTo)).ToList();
            var mentionedBy = s.In(id, Rel.Mentions).Where(m => s.Notes.ContainsKey(m.From)).Select(m => s.ToSummary(s.Notes[m.From])).ToList();
            return TypedResults.Ok(new EntityDetail(new Entity(e.Id, e.Data.Name, e.Data.Type, e.Data.Description), e.Data.Aliases, relations, mentionedBy));
        });

        // ---- maintenance & export
        api.MapPost("/reindex", (bool? force, CurrentKnowledge k, IngestQueue queue) =>
        {
            queue.EnqueueReindex(k.UserKey, force ?? false);
            return TypedResults.Accepted("/api/v1/status");
        });

        api.MapGet("/export/db", async (CurrentKnowledge k, HttpContext http) =>
        {
            var store = await k.StoreAsync();
            var temp = ExportService.BackupToTemp(store);
            http.Response.RegisterForDispose(new TempFile(temp));
            return TypedResults.PhysicalFile(temp, "application/vnd.sqlite3", Path.GetFileName(store.FilePath));
        });

        api.MapGet("/export/markdown", async (CurrentKnowledge k, CancellationToken ct) =>
            TypedResults.File(await ExportService.MarkdownZipAsync(await k.StoreAsync(), ct), "application/zip", "knowledge-markdown.zip"));

        api.MapSkillApi();
        api.MapSyncApi();
        api.MapDevApi();
        return api;
    }

    private sealed class TempFile(string path) : IDisposable
    {
        public void Dispose()
        {
            try { File.Delete(path); } catch { /* best effort */ }
        }
    }
}
