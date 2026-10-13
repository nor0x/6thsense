using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using SixthSense.Core.AI;
using SixthSense.Core.Storage;
using SixthSense.Mcp;

namespace SixthSense.Hosting;

/// <summary>
/// Hosted mode: logs REST calls made with an API key to the caller's activity. Browser sessions (the user themself),
/// desktop sync traffic and the activity endpoints are not logged; MCP calls are logged by <see cref="ActivityFilter"/>.
/// </summary>
public static class ApiActivityMiddleware
{
    private const int MaxBodyBytes = 16 * 1024;

    public static void UseApiActivity(this WebApplication app) => app.Use(async (ctx, next) =>
    {
        var req = ctx.Request;
        if (ctx.User.Identity?.AuthenticationType != ApiKeyAuthHandler.SchemeName
            || !req.Path.StartsWithSegments("/api/v1", out var rest)
            || rest.StartsWithSegments("/sync") || rest.StartsWithSegments("/activity"))
        {
            await next();
            return;
        }

        KnowledgeStore store;
        try { store = await ctx.RequestServices.GetRequiredService<CurrentKnowledge>().StoreAsync(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException) { await next(); return; }
        if (!store.Activity.Enabled) { await next(); return; }

        var args = await ArgumentsAsync(req);
        var id = Guid.NewGuid().ToString("n");
        var started = DateTime.UtcNow;
        var sw = Stopwatch.StartNew();
        var counting = new CountingStream(ctx.Response.Body);
        ctx.Response.Body = counting;
        Exception? error = null;
        try
        {
            using (AiActivity.BeginParent(id))
                await next();
        }
        catch (Exception ex)
        {
            error = ex;
            throw;
        }
        finally
        {
            ctx.Response.Body = counting.Inner;
            var status = error is null ? ctx.Response.StatusCode : StatusCodes.Status500InternalServerError;
            var route = (ctx.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? req.Path.Value ?? "";
            store.Activity.Add(new ActivityEntry
            {
                Id = id,
                TimestampUtc = started,
                Kind = ActivityKinds.Api,
                Name = $"{req.Method} {route}",
                Client = req.Headers.UserAgent.ToString() is { Length: > 0 } ua ? (ua.Length > 120 ? ua[..120] : ua) : null,
                Transport = "http",
                KeyId = ctx.User.FindFirstValue(ApiKeyAuthHandler.KeyIdClaim),
                KeyLabel = ctx.User.FindFirstValue(ApiKeyAuthHandler.KeyLabelClaim),
                DurationMs = sw.ElapsedMilliseconds,
                Status = status < 400 ? "ok" : "error",
                Error = error?.Message ?? (status >= 400 ? $"HTTP {status}" : null),
                ArgsJson = args,
                ResultChars = counting.Written,
                NoteIds = NoteIdsOf(ctx),
            });
        }
    });

    /// <summary>Path, query and (small) JSON body of the request; for uploads only file names and sizes.</summary>
    private static async Task<string?> ArgumentsAsync(HttpRequest req)
    {
        var args = new Dictionary<string, object?>();
        foreach (var (key, value) in req.RouteValues) args[key] = value?.ToString();
        foreach (var (key, value) in req.Query) args[key] = value.Count == 1 ? Truncate(value.ToString()) : value.Select(v => Truncate(v ?? "")).ToList();

        if (req.HasFormContentType && req.ContentType?.Contains("multipart", StringComparison.OrdinalIgnoreCase) == true)
        {
            var form = await req.ReadFormAsync();
            args["files"] = form.Files.Select(f => $"{f.FileName} ({f.Length} bytes)").ToList();
            foreach (var (key, value) in form) args[key] = Truncate(value.ToString());
        }
        else if (req.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true && req.ContentLength is > 0 and <= MaxBodyBytes)
        {
            req.EnableBuffering();
            using var reader = new StreamReader(req.Body, Encoding.UTF8, leaveOpen: true);
            var body = await reader.ReadToEndAsync();
            req.Body.Position = 0;
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    foreach (var p in doc.RootElement.EnumerateObject())
                        args[p.Name] = p.Value.ValueKind == JsonValueKind.String ? Truncate(p.Value.GetString()!)
                            : p.Value.GetRawText().Length <= ActivityFilter.MaxArgChars ? p.Value.Clone() : Truncate(p.Value.GetRawText());
            }
            catch (JsonException) { args["body"] = Truncate(body); }
        }
        else if (req.ContentLength is > 0 and var length) args["body"] = $"<{length} bytes>";

        return args.Count == 0 ? null : ActivityLog.SerializeArgs(args);
    }

    private static IReadOnlyList<Guid> NoteIdsOf(HttpContext ctx) =>
        ctx.Request.RouteValues.TryGetValue("id", out var v) && Guid.TryParse(v?.ToString(), out var id) && ctx.Request.Path.StartsWithSegments("/api/v1/notes")
            ? [id]
            : [];

    private static string Truncate(string s) => s.Length <= ActivityFilter.MaxArgChars ? s : s[..ActivityFilter.MaxArgChars] + "…";

    /// <summary>Passes the response through and counts its bytes.</summary>
    private sealed class CountingStream(Stream inner) : Stream
    {
        public Stream Inner => inner;
        public long Written { get; private set; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            Written += count;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            await inner.WriteAsync(buffer, ct);
            Written += buffer.Length;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
    }
}
