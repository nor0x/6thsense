using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;
using SixthSense.Core.Storage;
using SixthSense.Hosting;

namespace SixthSense.Endpoints;

public sealed record DevQuery(string Sql);

/// <summary>Developer view: the knowledge file's raw tables and graph, read-only.</summary>
public static class DevEndpoints
{
    public static RouteGroupBuilder MapDevApi(this RouteGroupBuilder api)
    {
        var dev = api.MapGroup("/dev");

        dev.MapGet("/tables", async (CurrentKnowledge k) => RawDatabase.ListTables((await k.StoreAsync()).FilePath));

        dev.MapGet("/tables/{name}", async Task<Results<Ok<RawRows>, NotFound>> (string name, int? offset, int? limit, CurrentKnowledge k) =>
            RawDatabase.ReadTable((await k.StoreAsync()).FilePath, name, offset ?? 0, limit ?? 100) is { } rows ? TypedResults.Ok(rows) : TypedResults.NotFound());

        dev.MapGet("/graph", async (CurrentKnowledge k) => RawDatabase.Graph((await k.StoreAsync()).FilePath));

        // Free-form SQL only when serving a local file: in hosted mode other users' files sit next to this one.
        dev.MapPost("/query", async Task<Results<Ok<RawRows>, BadRequest<string>, ForbidHttpResult>> (DevQuery query, CurrentKnowledge k, IOptions<StorageOptions> storage) =>
        {
            if (!storage.Value.IsLocal) return TypedResults.Forbid();
            try { return TypedResults.Ok(RawDatabase.Query((await k.StoreAsync()).FilePath, query.Sql)); }
            catch (RawQueryException e) { return TypedResults.BadRequest(e.Message); }
        });

        return dev;
    }
}
