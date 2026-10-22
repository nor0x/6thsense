using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using SixthSense.Core.Connectors;
using SixthSense.Core.Gateway;
using SixthSense.Core.Storage;
using SixthSense.Endpoints;
using SixthSense.Hosting;

namespace SixthSense.Gateway;

/// <summary>
/// A server to add or change. On change, a header / environment variable given with an empty value keeps its stored value,
/// and one left out is removed; the same for <see cref="OAuthClientSecret"/> (null keeps it).
/// </summary>
public sealed record McpServerInput(
    string Name,
    string? Id = null,
    McpTransportKind Transport = McpTransportKind.Http,
    string? Url = null,
    string? Command = null,
    IReadOnlyList<string>? Args = null,
    string? WorkingDirectory = null,
    McpAuthKind Auth = McpAuthKind.None,
    Dictionary<string, string?>? Headers = null,
    Dictionary<string, string?>? Env = null,
    string? TokenEnvVar = null,
    string? OAuthClientId = null,
    string? OAuthClientSecret = null,
    string? OAuthScopes = null,
    bool Enabled = true,
    McpExposure Exposure = McpExposure.Tools,
    IReadOnlyList<string>? DisabledTools = null);

public sealed record McpToolView(string Name, string ExposedAs, string? Title, string? Description, bool Enabled, bool? ReadOnly, bool? Destructive);

/// <param name="Status"><c>ready</c>, <c>off</c>, <c>error</c>, <c>signin</c> (needs an OAuth sign-in) or <c>new</c> (not listed yet).</param>
/// <param name="HeaderNames">Names only: values are never sent back.</param>
public sealed record McpServerView(
    string Id, string Name, McpTransportKind Transport, string? Url, string? Command, IReadOnlyList<string> Args, string? WorkingDirectory,
    McpAuthKind Auth, string? TokenEnvVar, string? OAuthClientId, string? OAuthScopes, bool HasOAuthClientSecret, bool SignedIn,
    bool Enabled, McpExposure Exposure, IReadOnlyList<string> HeaderNames, IReadOnlyList<string> EnvNames,
    IReadOnlyList<McpToolView> Tools, DateTime? ToolsUtc, string Status, string? LastError, DateTime CreatedUtc, DateTime UpdatedUtc);

public sealed record McpServersResponse(bool LocalCommands, IReadOnlyList<McpServerView> Servers);
public sealed record McpToolsUpdate(IReadOnlyList<string> Disabled);
public sealed record SignInResponse(string? Url);

/// <summary>Managing the user's MCP servers. Browser session only when hosted: they hold the user's credentials for other services.</summary>
public static partial class GatewayEndpoints
{
    public static RouteGroupBuilder MapGatewayApi(this RouteGroupBuilder api)
    {
        var group = api.MapGroup("/mcp-servers");

        group.MapGet("", (CurrentKnowledge k, McpGateway gateway) =>
            new McpServersResponse(gateway.LocalCommandsAllowed, gateway.Store.List(k.UserKey).Select(r => View(gateway, k.UserKey, r)).ToList()));

        group.MapPost("", async (McpServerInput input, CurrentKnowledge k, McpGateway gateway, IOptions<GatewayOptions> options, CancellationToken ct) =>
        {
            var store = gateway.Store;
            var id = string.IsNullOrWhiteSpace(input.Id) ? Unique(store, k.UserKey, McpServerStore.SuggestId(input.Name)) : input.Id.Trim();
            if (store.Get(k.UserKey, id) is not null) return Problem($"There is already a server with the id '{id}'.");
            if (store.List(k.UserKey).Count >= options.Value.MaxServers) return Problem($"You can add up to {options.Value.MaxServers} servers.");
            if (Validate(input, id, gateway.LocalCommandsAllowed) is { } error) return Problem(error);
            var (config, secrets) = Build(input, id, null, null);
            store.Save(k.UserKey, config, secrets);
            // Servers that need a sign-in connect once the user signed in.
            var record = config.Auth == McpAuthKind.OAuth ? store.Get(k.UserKey, id)! : await gateway.RefreshAsync(k.UserKey, id, ct);
            return Results.Created($"/api/v1/mcp-servers/{id}", View(gateway, k.UserKey, record));
        });

        group.MapPut("/{id}", async (string id, McpServerInput input, CurrentKnowledge k, McpGateway gateway, CancellationToken ct) =>
        {
            var store = gateway.Store;
            if (store.GetWithSecrets(k.UserKey, id) is not { } existing) return Results.NotFound();
            if (Validate(input, id, gateway.LocalCommandsAllowed) is { } error) return Problem(error);
            var (config, secrets) = Build(input, id, existing.Record.Config, existing.Secrets);
            store.Save(k.UserKey, config, secrets);
            // Renaming it or changing how its tools are shown keeps the connection (and a local server's process).
            var reconnect = McpGateway.ConnectionVersion(config, secrets) != McpGateway.ConnectionVersion(existing.Record.Config, existing.Secrets);
            if (reconnect || !config.Enabled) await gateway.ForgetAsync(k.UserKey, id);
            var connects = config.Enabled && !(config.Auth == McpAuthKind.OAuth && secrets.OAuthTokens is null)
                           && (reconnect || !existing.Record.Config.Enabled || existing.Record.ToolsUtc is null);
            var record = connects ? await gateway.RefreshAsync(k.UserKey, id, ct) : store.Get(k.UserKey, id)!;
            return Results.Ok(View(gateway, k.UserKey, record));
        });

        // Turning single tools off (and on): only enabled tools are offered to agents.
        group.MapPut("/{id}/tools", (string id, McpToolsUpdate update, CurrentKnowledge k, McpGateway gateway) =>
        {
            if (gateway.Store.GetWithSecrets(k.UserKey, id) is not { } existing) return Results.NotFound();
            existing.Record.Config.DisabledTools = update.Disabled.Distinct().ToList();
            gateway.Store.Save(k.UserKey, existing.Record.Config, existing.Secrets);
            return Results.Ok(View(gateway, k.UserKey, gateway.Store.Get(k.UserKey, id)!));
        });

        group.MapPost("/{id}/refresh", async (string id, CurrentKnowledge k, McpGateway gateway, CancellationToken ct) =>
            gateway.Store.Get(k.UserKey, id) is null ? Results.NotFound() : Results.Ok(View(gateway, k.UserKey, await gateway.RefreshAsync(k.UserKey, id, ct))));

        group.MapDelete("/{id}", async (string id, CurrentKnowledge k, McpGateway gateway) =>
        {
            await gateway.ForgetAsync(k.UserKey, id);
            return gateway.Store.Delete(k.UserKey, id) ? Results.NoContent() : Results.NotFound();
        });

        // OAuth: the browser goes to the returned URL and comes back to /oauth/callback.
        group.MapPost("/{id}/sign-in", async (string id, HttpContext http, CurrentKnowledge k, McpGateway gateway, IOptions<StorageOptions> storage,
            IWebHostEnvironment env, CancellationToken ct) =>
        {
            if (gateway.Store.Get(k.UserKey, id) is null) return Results.NotFound();
            var (origin, redirectBase) = ConnectorEndpoints.Origins(http, storage.Value.IsLocal, env);
            try { return Results.Ok(new SignInResponse(await gateway.StartSignInAsync(k.UserKey, id, $"{redirectBase}/api/v1/mcp-servers/oauth/callback", origin, ct))); }
            catch (GatewayException e) { return Problem(e.Message, StatusCodes.Status502BadGateway); }
        });

        group.MapGet("/oauth/callback", async (string? code, string? state, string? iss, string? error, string? error_description, CurrentKnowledge k, McpGateway gateway) =>
        {
            var (returnTo, server, failure) = await gateway.CompleteSignInAsync(k.UserKey, code, state, iss, error, error_description);
            return Results.Redirect(failure is null
                ? $"{returnTo}/?mcp_signed_in={Uri.EscapeDataString(server!)}#/mcp"
                : $"{returnTo}/?mcp_error={Uri.EscapeDataString(failure)}#/mcp");
        });

        return group;
    }

    private static McpServerView View(McpGateway gateway, string userKey, McpServerRecord r)
    {
        var c = r.Config;
        var secrets = gateway.Store.GetWithSecrets(userKey, c.Id)?.Secrets ?? new McpServerSecrets();
        var tools = McpGateway.CachedTools(r)
            .Select(t => new McpToolView(t.Name, McpGateway.ExposedName(c.Id, t.Name), t.Title, t.Description, !c.DisabledTools.Contains(t.Name),
                t.Annotations?.ReadOnlyHint, t.Annotations?.DestructiveHint))
            .ToList();
        var signedIn = c.Auth == McpAuthKind.OAuth && secrets.OAuthTokens is not null;
        var status = !c.Enabled ? "off"
            : c.Auth == McpAuthKind.OAuth && !signedIn ? "signin"
            : r.LastError is not null ? (r.LastError.Contains("sign in", StringComparison.OrdinalIgnoreCase) ? "signin" : "error")
            : r.ToolsUtc is null ? "new"
            : "ready";
        return new McpServerView(c.Id, c.Name, c.Transport, c.Url, c.Command, c.Args, c.WorkingDirectory, c.Auth, c.TokenEnvVar, c.OAuthClientId,
            c.OAuthScopes, secrets.OAuthClientSecret is not null, signedIn, c.Enabled, c.Exposure,
            [.. secrets.Headers.Keys.Order()], [.. secrets.Env.Keys.Order()], tools, r.ToolsUtc, status, r.LastError, r.CreatedUtc, r.UpdatedUtc);
    }

    [GeneratedRegex("^[A-Za-z0-9!#$%&'*+.^_`|~-]+$")]
    private static partial Regex HeaderName();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex EnvName();

    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
        { "Host", "Content-Length", "Content-Type", "Accept", "Connection", "Transfer-Encoding", "Mcp-Session-Id", "Mcp-Protocol-Version" };

    private static string? Validate(McpServerInput input, string id, bool local)
    {
        if (string.IsNullOrWhiteSpace(input.Name) || input.Name.Trim().Length > 60) return "Give the server a name (up to 60 characters).";
        if (!McpServerStore.IsValidId(id)) return "The id may only have lowercase letters, digits and dashes (up to 24), e.g. 'github'.";
        if (input.Transport == McpTransportKind.Stdio)
        {
            if (!local) return "Local commands only run when SixthSense runs on your computer. Add the server by its URL instead.";
            if (string.IsNullOrWhiteSpace(input.Command)) return "Give the command that starts the server, e.g. npx.";
            if (input.Auth is McpAuthKind.OAuth or McpAuthKind.Headers) return "Local commands get credentials through environment variables.";
        }
        else
        {
            if (!Uri.TryCreate(input.Url?.Trim(), UriKind.Absolute, out var url) || url.Scheme is not ("https" or "http"))
                return "Give the server's URL, e.g. https://example.com/mcp.";
            // Credentials only travel encrypted, except to this computer.
            if (url.Scheme == "http" && (!local || !url.IsLoopback)) return "Use an https:// URL (http:// only works for servers on this computer).";
            if (input.Env is { Count: > 0 }) return "Environment variables are for local commands; remote servers get headers.";
        }
        if (input.Headers?.Keys.FirstOrDefault(h => !HeaderName().IsMatch(h) || ReservedHeaders.Contains(h)) is { } badHeader) return $"'{badHeader}' can't be used as a header.";
        if (input.Env?.Keys.FirstOrDefault(e => !EnvName().IsMatch(e)) is { } badEnv) return $"'{badEnv}' isn't a valid environment variable name.";
        if (input.TokenEnvVar is { Length: > 0 } tokenVar && !EnvName().IsMatch(tokenVar)) return $"'{tokenVar}' isn't a valid environment variable name.";
        return null;
    }

    private static (McpServerConfig, McpServerSecrets) Build(McpServerInput input, string id, McpServerConfig? old, McpServerSecrets? oldSecrets)
    {
        var stdio = input.Transport == McpTransportKind.Stdio;
        var config = new McpServerConfig
        {
            Id = id,
            Name = input.Name.Trim(),
            Transport = input.Transport,
            Url = stdio ? null : input.Url?.Trim(),
            Command = stdio ? input.Command?.Trim() : null,
            Args = stdio ? input.Args?.Where(a => a.Length > 0).ToList() ?? [] : [],
            WorkingDirectory = stdio && !string.IsNullOrWhiteSpace(input.WorkingDirectory) ? input.WorkingDirectory.Trim() : null,
            Auth = input.Auth,
            TokenEnvVar = stdio && input.Auth == McpAuthKind.Microsoft && !string.IsNullOrWhiteSpace(input.TokenEnvVar) ? input.TokenEnvVar.Trim() : null,
            OAuthClientId = input.Auth == McpAuthKind.OAuth && !string.IsNullOrWhiteSpace(input.OAuthClientId) ? input.OAuthClientId.Trim() : null,
            OAuthScopes = input.Auth == McpAuthKind.OAuth && !string.IsNullOrWhiteSpace(input.OAuthScopes) ? input.OAuthScopes.Trim() : null,
            Enabled = input.Enabled,
            Exposure = input.Exposure,
            DisabledTools = input.DisabledTools?.ToList() ?? old?.DisabledTools ?? [],
        };
        oldSecrets ??= new McpServerSecrets();
        var secrets = new McpServerSecrets
        {
            Headers = Merge(input.Auth == McpAuthKind.Headers ? input.Headers : null, oldSecrets.Headers, StringComparer.OrdinalIgnoreCase),
            Env = Merge(stdio ? input.Env : null, oldSecrets.Env, StringComparer.Ordinal),
            OAuthClientSecret = input.Auth != McpAuthKind.OAuth ? null : input.OAuthClientSecret is null ? oldSecrets.OAuthClientSecret : input.OAuthClientSecret.Length == 0 ? null : input.OAuthClientSecret,
        };
        // A sign-in belongs to the server and client it was made with.
        var sameSignIn = old is not null && old.Auth == McpAuthKind.OAuth && config.Auth == McpAuthKind.OAuth && old.Url == config.Url && old.OAuthClientId == config.OAuthClientId;
        if (sameSignIn)
        {
            secrets.OAuthTokens = oldSecrets.OAuthTokens;
            secrets.OAuthRedirectUri = oldSecrets.OAuthRedirectUri;
        }
        return (config, secrets);
    }

    /// <summary>The given names with their new values; an empty value keeps the stored one.</summary>
    private static Dictionary<string, string> Merge(Dictionary<string, string?>? given, Dictionary<string, string> stored, StringComparer comparer)
    {
        var result = new Dictionary<string, string>(comparer);
        foreach (var (name, value) in given ?? [])
        {
            var key = name.Trim();
            if (!string.IsNullOrEmpty(value)) result[key] = value;
            else if (stored.TryGetValue(key, out var kept)) result[key] = kept;
        }
        return result;
    }

    private static string Unique(McpServerStore store, string userKey, string id)
    {
        var candidate = id;
        for (var i = 2; store.Get(userKey, candidate) is not null; i++)
            candidate = $"{(id.Length > 21 ? id[..21] : id)}-{i}";
        return candidate;
    }

    private static IResult Problem(string message, int status = StatusCodes.Status400BadRequest) => Results.Problem(message, statusCode: status);
}
