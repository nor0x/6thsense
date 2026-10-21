using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using SixthSense.Core.Connectors;
using SixthSense.Core.Storage;
using SixthSense.Hosting;

namespace SixthSense.Endpoints;

public sealed record ConnectResponse(string Url);
public sealed record SaveItemsRequest(IReadOnlyList<string>? Refs, string? FolderPath);
/// <summary>An item with its full content as markdown (files converted).</summary>
public sealed record ExternalItemContent(ExternalItem Item, string Markdown);

/// <summary>
/// Connected services (Microsoft 365, …): connect with OAuth, search and read their content, save items as notes.
/// Searching, reading and saving work with API keys too, so agents without MCP can use them; add <c>format=markdown</c>
/// for the same compact text the MCP tools return.
/// </summary>
public static class ConnectorEndpoints
{
    private static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(15);
    private const string MarkdownType = "text/markdown; charset=utf-8";
    private const int MaxSaveItems = 50;

    /// <summary>Maps the API; returns the group of account endpoints (connect, callback, disconnect), which hosted mode limits to browser sessions.</summary>
    public static RouteGroupBuilder MapConnectorApi(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/connectors");

        group.MapGet("", (string? format, CurrentKnowledge k, ConnectorService connectors) =>
        {
            var list = connectors.List(k.UserKey);
            return IsMarkdown(format) ? Results.Text(ConnectorMarkdown.Connections(list), MarkdownType) : Results.Ok(list);
        });

        // ?q=budget&source=mail,files&since=30d&until=2026-10-31&top=10&cursor=…&format=markdown
        group.MapGet("/{id}/search", (string id, string? q, string? source, string? since, string? until, int? top, string? cursor, string? format,
            CurrentKnowledge k, ConnectorService connectors, CancellationToken ct) => Run(async () =>
        {
            var query = new ExternalQuery(q, SplitList(source), ConnectorDates.Parse(since), ConnectorDates.Parse(until, endOfDay: true), top ?? 10, cursor);
            var page = await connectors.SearchAsync(await k.StoreAsync(), k.UserKey, id, query, ct);
            return IsMarkdown(format)
                ? Results.Text(ConnectorMarkdown.Results(Status(connectors, k, id), query, page), MarkdownType)
                : Results.Ok(page);
        }));

        group.MapGet("/item", (string @ref, int? offset, int? maxChars, string? format, CurrentKnowledge k, ConnectorService connectors, CancellationToken ct) => Run(async () =>
        {
            var doc = await connectors.ReadAsync(await k.StoreAsync(), k.UserKey, @ref, ct);
            return IsMarkdown(format)
                ? Results.Text(ConnectorMarkdown.Document(doc, Status(connectors, k, doc.Item.Connector), offset ?? 0, maxChars ?? 20_000), MarkdownType)
                : Results.Ok(new ExternalItemContent(doc.Item, doc.Markdown));
        }));

        // A read-only call to the service's own API as the user (Microsoft Graph): ?path=me/messages?$top=5 (URL-encoded)
        group.MapGet("/{id}/api", (string id, string path, int? maxChars, HttpContext http, CurrentKnowledge k, ConnectorService connectors, CancellationToken ct) => Run(async () =>
        {
            var r = await connectors.ApiGetAsync(k.UserKey, id, path, maxChars ?? 200_000, ct);
            if (r.Truncated) http.Response.Headers["X-Truncated"] = $"{r.Body.Length} of {r.TotalChars}";
            return Results.Text(r.Body, r.ContentType.Contains("json", StringComparison.OrdinalIgnoreCase) ? "application/json; charset=utf-8" : "text/plain; charset=utf-8");
        }));

        group.MapPost("/save", async (SaveItemsRequest request, CurrentKnowledge k, ConnectorService connectors, CancellationToken ct) =>
        {
            var refs = request.Refs?.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct().ToList() ?? [];
            if (refs.Count is 0 or > MaxSaveItems) return Results.Problem($"Give 1 to {MaxSaveItems} refs.", statusCode: StatusCodes.Status400BadRequest);
            var store = await k.StoreAsync();
            var results = new List<SaveResult>();
            foreach (var r in refs) results.Add(await connectors.SaveAsync(store, k.UserKey, r, request.FolderPath, ct));
            return Results.Ok(results);
        });

        // Replaces a saved note's text with the current version from its source.
        api.MapPost("/notes/{id:guid}/refresh", (Guid id, CurrentKnowledge k, ConnectorService connectors, CancellationToken ct) => Run(async () =>
        {
            var store = await k.StoreAsync();
            if (await store.GetNoteAsync(id, ct) is not { } note) return Results.NotFound();
            if (note.Origin is null) return Results.Problem("This note wasn't saved from a connected service.", statusCode: StatusCodes.Status400BadRequest);
            var result = (await connectors.RefreshNoteAsync(store, k.UserKey, id, ct))!;
            return result.Error is { } error ? Results.Problem(error, statusCode: StatusCodes.Status502BadGateway) : Results.Ok(await store.GetNoteAsync(id, ct));
        }));

        // ---- the user's own connections (browser only when hosted)
        var account = group.MapGroup("");

        account.MapPost("/{id}/connect", (string id, HttpContext http, CurrentKnowledge k, ConnectorService connectors, IDataProtectionProvider dp,
            IOptions<StorageOptions> storage, IWebHostEnvironment env) => Run(() =>
        {
            if (connectors.Find(id) is not { } connector) return Task.FromResult(Results.NotFound());
            var (redirectUri, returnTo) = Urls(http, connector, storage.Value.IsLocal, env);
            var (verifier, challenge) = Pkce.Create();
            var state = StateProtector(dp).Protect(JsonSerializer.Serialize(new OAuthState(k.UserKey, connector.Id, verifier, redirectUri, returnTo)), StateLifetime);
            return Task.FromResult(Results.Ok(new ConnectResponse(connectors.AuthorizeUrl(connector.Id, redirectUri, state, challenge))));
        }));

        // The service sends the browser back here with ?code&state (or ?error).
        account.MapGet("/{id}/callback", async (string id, string? code, string? state, string? error, string? error_description,
            CurrentKnowledge k, ConnectorService connectors, IDataProtectionProvider dp, CancellationToken ct) =>
        {
            OAuthState? s = null;
            try { s = JsonSerializer.Deserialize<OAuthState>(StateProtector(dp).Unprotect(state ?? "")); }
            catch (Exception e) when (e is CryptographicException or JsonException) { /* expired, tampered with or from another server */ }
            if (s is null) return Back("", null, "The sign-in took too long or its link is invalid. Connect again.");
            if (!string.Equals(s.Connector, id, StringComparison.OrdinalIgnoreCase) || s.User != k.UserKey)
                return Back(s.ReturnTo, null, "This sign-in was started from another account. Connect again.");
            if (error is not null)
                return Back(s.ReturnTo, null, error == "access_denied" ? "Sign-in was cancelled." : (error_description ?? error).Split('\n')[0].Trim());
            if (string.IsNullOrEmpty(code)) return Back(s.ReturnTo, null, "The service sent no authorization code.");
            try
            {
                await connectors.CompleteConnectAsync(k.UserKey, s.Connector, code, s.RedirectUri, s.Verifier, ct);
                return Back(s.ReturnTo, s.Connector, null);
            }
            catch (ConnectorException e)
            {
                return Back(s.ReturnTo, null, e.Message);
            }
        });

        account.MapDelete("/{id}", (string id, CurrentKnowledge k, ConnectorService connectors) => Run(() =>
            Task.FromResult(connectors.Disconnect(k.UserKey, id) ? Results.NoContent() : Results.NotFound())));

        return account;
    }

    /// <summary>Travels through the sign-in as the OAuth state, encrypted and time-limited, so the callback needs no server-side session.</summary>
    private sealed record OAuthState(string User, string Connector, string Verifier, string RedirectUri, string ReturnTo);

    private static ITimeLimitedDataProtector StateProtector(IDataProtectionProvider dp) =>
        dp.CreateProtector("SixthSense.Connectors.OAuthState.v1").ToTimeLimitedDataProtector();

    /// <summary>
    /// The callback URL registered with the service, and where the user returns afterwards. Hosted: the public URL.
    /// Local: this server's own address, with 127.0.0.1 as localhost (the form Microsoft accepts for loopback redirects).
    /// In development the page's origin, as the Vite dev server proxies the API under another host.
    /// </summary>
    private static (string RedirectUri, string ReturnTo) Urls(HttpContext http, IConnector connector, bool local, IWebHostEnvironment env)
    {
        var origin = !local
            ? AuthEndpoints.BaseUrl(http.RequestServices.GetRequiredService<IOptions<HostedOptions>>().Value, env, http.Request)
            : env.IsDevelopment() && http.Request.Headers.Origin.ToString() is { Length: > 0 } page ? page
            : $"{http.Request.Scheme}://{http.Request.Host}";
        var redirectBase = local ? origin.Replace("://127.0.0.1", "://localhost", StringComparison.Ordinal) : origin;
        return (connector.ConfiguredRedirectUri ?? $"{redirectBase}/api/v1/connectors/{connector.Id}/callback", origin);
    }

    private static IResult Back(string origin, string? connected, string? error) => Results.Redirect(error is null
        ? $"{origin}/?connected={Uri.EscapeDataString(connected ?? "")}#/connectors"
        : $"{origin}/?connector_error={Uri.EscapeDataString(error)}#/connectors");

    private static ConnectorStatus Status(ConnectorService connectors, CurrentKnowledge k, string id) =>
        connectors.List(k.UserKey).First(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));

    private static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (ConnectorException e)
        {
            return Results.Problem(e.Message, statusCode: e.Kind switch
            {
                ConnectorErrorKind.NotConnected or ConnectorErrorKind.Reconnect => StatusCodes.Status409Conflict,
                ConnectorErrorKind.Forbidden => StatusCodes.Status403Forbidden,
                ConnectorErrorKind.NotFound => StatusCodes.Status404NotFound,
                ConnectorErrorKind.BadRequest => StatusCodes.Status400BadRequest,
                _ => StatusCodes.Status502BadGateway,
            }, extensions: new Dictionary<string, object?> { ["kind"] = e.Kind.ToString() });
        }
    }

    private static bool IsMarkdown(string? format) => format is not null && (format.Equals("markdown", StringComparison.OrdinalIgnoreCase) || format.Equals("md", StringComparison.OrdinalIgnoreCase));

    private static List<string> SplitList(string? value) =>
        value?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList() ?? [];
}
