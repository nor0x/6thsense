using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol.Protocol;
using SixthSense.Core.AI;
using SixthSense.Core.Storage;
using SixthSense.Hosting;

namespace SixthSense.Mcp;

/// <summary>Logs every MCP tool call to the user's activity, so they can see what agents read and wrote.</summary>
public static partial class ActivityFilter
{
    private const int PreviewChars = 500;

    public static IMcpServerBuilder WithActivityLog(this IMcpServerBuilder builder) =>
        builder.WithRequestFilters(f => f.AddCallToolFilter(next => async (context, ct) =>
        {
            var services = context.Services;
            var knowledge = services?.GetService<CurrentKnowledge>();
            KnowledgeStore? store = null;
            try { if (knowledge is not null) store = await knowledge.StoreAsync(); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException) { /* the tool will fail the same way */ }
            if (store is null || !store.Activity.Enabled) return await next(context, ct);

            var id = Guid.NewGuid().ToString("n");
            var started = DateTime.UtcNow;
            var sw = Stopwatch.StartNew();
            CallToolResult? result = null;
            Exception? error = null;
            try
            {
                using (AiActivity.BeginParent(id))
                    result = await next(context, ct);
                return result;
            }
            catch (Exception ex)
            {
                error = ex;
                throw;
            }
            finally
            {
                var http = services?.GetService<IHttpContextAccessor>()?.HttpContext;
                var user = context.User ?? http?.User;
                var client = context.Server.ClientInfo is { } info ? $"{info.Name} {info.Version}".Trim() : null;
                if (client is null && http?.Request.Headers.UserAgent.ToString() is { Length: > 0 } ua) client = ua;
                var text = result is null ? null : string.Join("\n", result.Content.OfType<TextContentBlock>().Select(b => b.Text));
                var failed = error is not null || result?.IsError == true;

                store.Activity.Add(new ActivityEntry
                {
                    Id = id,
                    TimestampUtc = started,
                    Kind = ActivityKinds.Mcp,
                    Name = context.Params?.Name ?? "unknown",
                    Client = client is null ? null : Truncate(client, 120),
                    Transport = http is null ? "stdio" : "http",
                    KeyId = user?.FindFirstValue(ApiKeyAuthHandler.KeyIdClaim),
                    KeyLabel = user?.FindFirstValue(ApiKeyAuthHandler.KeyLabelClaim),
                    DurationMs = sw.ElapsedMilliseconds,
                    Status = failed ? "error" : "ok",
                    Error = error?.Message ?? (failed ? Truncate(text ?? "", PreviewChars) : null),
                    ArgsJson = RedactArguments(context.Params?.Arguments),
                    ResultChars = text?.Length,
                    ResultPreview = text is null ? null : Truncate(text, PreviewChars),
                    NoteIds = text is null ? [] : NoteIds(text),
                });
            }
        }));

    /// <summary>Tool arguments as JSON, with file contents replaced by their size and long strings shortened.</summary>
    public static string? RedactArguments(IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null || arguments.Count == 0) return null;
        return ActivityLog.SerializeArgs(arguments.ToDictionary(a => a.Key, a => Redact(a.Key, a.Value)));
    }

    /// <summary>Strings longer than this are cut, so logs show what was asked without storing whole documents.</summary>
    public const int MaxArgChars = 2000;

    /// <summary>File contents (any "…base64" key, also inside lists like save_skill's files) become their size.</summary>
    internal static object? Redact(string key, JsonElement value) =>
        key.Contains("base64", StringComparison.OrdinalIgnoreCase) && value.ValueKind == JsonValueKind.String
            ? $"<base64, {value.GetString()!.Length / 4 * 3} bytes>"
            : Shorten(value);

    private static object? Shorten(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => Truncate(value.GetString()!, MaxArgChars),
        JsonValueKind.Array => value.EnumerateArray().Take(50).Select(Shorten).ToList(),
        JsonValueKind.Object => value.EnumerateObject().ToDictionary(p => p.Name, p => Redact(p.Name, p.Value)),
        _ => value,
    };

    /// <summary>Notes a tool result referred to (<c>note:&lt;id&gt;</c>, or <c>id: &lt;id&gt;</c> in read_note's header).</summary>
    public static IReadOnlyList<Guid> NoteIds(string text) =>
        NoteRef().Matches(text).Select(m => Guid.TryParse(m.Groups[1].Value, out var g) ? g : Guid.Empty)
            .Where(g => g != Guid.Empty).Distinct().Take(100).ToList();

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + $"… (+{s.Length - max} chars)";

    [GeneratedRegex(@"(?:note:|^id: )([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})", RegexOptions.Multiline)]
    private static partial Regex NoteRef();
}
