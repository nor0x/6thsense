using SixthSense.Core.Storage;
using SixthSense.Hosting;

namespace SixthSense.Endpoints;

/// <summary>The activity log: what agents (MCP, API keys) and the AI provider did with the user's knowledge.</summary>
public static class ActivityEndpoints
{
    public static RouteGroupBuilder MapActivityApi(this RouteGroupBuilder api)
    {
        var activity = api.MapGroup("/activity");

        activity.MapGet("", async (string? kind, string? client, string? q, long? before, int? limit, CurrentKnowledge k) =>
            (await k.StoreAsync()).Activity.Query(new ActivityQuery(kind, client, q, before, limit ?? 50)));

        activity.MapGet("/{id}/children", async (string id, CurrentKnowledge k) => (await k.StoreAsync()).Activity.Children(id));

        activity.MapGet("/summary", async (int? days, CurrentKnowledge k) =>
            (await k.StoreAsync()).Activity.Summary(DateTime.UtcNow.AddDays(-Math.Clamp(days ?? 7, 1, 365))));

        activity.MapDelete("", async (CurrentKnowledge k) =>
        {
            (await k.StoreAsync()).Activity.Clear();
            return TypedResults.NoContent();
        });

        return activity;
    }
}
