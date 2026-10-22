using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using SixthSense.Core.Connectors;

namespace SixthSense.Core.Gateway;

public sealed class GatewayOptions
{
    /// <summary>Most MCP servers one user can add.</summary>
    public int MaxServers { get; set; } = 25;
    /// <summary>Whether servers may be on private networks (localhost, 10.x, …). Default: yes locally, no when hosted.</summary>
    public bool? AllowPrivateNetworks { get; set; }
    /// <summary>Longest a forwarded tool call may take.</summary>
    public int CallTimeoutSeconds { get; set; } = 120;
    /// <summary>Connections (and local server processes) unused this long are closed.</summary>
    public int IdleMinutes { get; set; } = 10;
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum McpTransportKind { Http, Stdio }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum McpAuthKind
{
    None,
    /// <summary>Fixed headers, e.g. <c>Authorization: Bearer …</c> or an API key header.</summary>
    Headers,
    /// <summary>The server's own sign-in (MCP authorization: OAuth 2.1, dynamic client registration).</summary>
    OAuth,
    /// <summary>The user's Microsoft 365 connection: its access token as bearer (HTTP) or environment variable (local command).</summary>
    Microsoft,
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum McpExposure
{
    /// <summary>Every enabled tool is listed in SixthSense's MCP as <c>&lt;server&gt;__&lt;tool&gt;</c>.</summary>
    Tools,
    /// <summary>Tools stay out of the list (keeps agents' context small); reached through list_mcp_servers / call_mcp_tool.</summary>
    OnDemand,
}

/// <summary>An MCP server a user added to their gateway. Secrets live separately, in <see cref="McpServerSecrets"/>.</summary>
public sealed class McpServerConfig
{
    /// <summary>Short id, also the prefix of its tools (<c>github__create_issue</c>). Fixed once created.</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public McpTransportKind Transport { get; set; }
    public string? Url { get; set; }
    public string? Command { get; set; }
    public List<string> Args { get; set; } = [];
    public string? WorkingDirectory { get; set; }
    public McpAuthKind Auth { get; set; }
    /// <summary>Local command with <see cref="McpAuthKind.Microsoft"/>: the environment variable that receives the access token.</summary>
    public string? TokenEnvVar { get; set; }
    /// <summary>OAuth: a pre-registered client id (otherwise dynamic client registration) and fallback scopes.</summary>
    public string? OAuthClientId { get; set; }
    public string? OAuthScopes { get; set; }
    public bool Enabled { get; set; } = true;
    public McpExposure Exposure { get; set; } = McpExposure.Tools;
    public List<string> DisabledTools { get; set; } = [];
}

/// <summary>What a server needs that must never be shown or exported: encrypted at rest.</summary>
public sealed class McpServerSecrets
{
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Env { get; set; } = [];
    public string? OAuthClientSecret { get; set; }
    /// <summary>OAuth tokens and the registered client, as the MCP SDK's token container (JSON).</summary>
    public string? OAuthTokens { get; set; }
    /// <summary>The redirect URI the OAuth client was registered with.</summary>
    public string? OAuthRedirectUri { get; set; }
}

/// <param name="ToolsJson">The server's tools as last listed (MCP <c>Tool</c> objects, JSON array), or null if never listed.</param>
/// <param name="Version">Changes whenever the configuration or the user-entered secrets change.</param>
public sealed record McpServerRecord(
    McpServerConfig Config,
    string? ToolsJson,
    DateTime? ToolsUtc,
    string? LastError,
    DateTime CreatedUtc,
    DateTime UpdatedUtc,
    string Version);

/// <summary>
/// The MCP servers each user added to their gateway, in the same file as their connections (<see cref="ConnectorOptions.File"/>),
/// never in a knowledge file: their headers, environment variables and tokens are credentials.
/// </summary>
public sealed partial class McpServerStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _connectionString;
    private readonly ISecretProtector _protector;

    public McpServerStore(IOptions<ConnectorOptions> options, ISecretProtector protector)
    {
        _protector = protector;
        var path = Path.GetFullPath(options.Value.File ?? throw new InvalidOperationException("Connectors:File is not set."));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 30 }.ToString();
        Execute("""
            CREATE TABLE IF NOT EXISTS mcp_servers (
              user_key TEXT NOT NULL, id TEXT NOT NULL, config TEXT NOT NULL, secret TEXT,
              tools TEXT, tools_utc TEXT, last_error TEXT, created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL,
              PRIMARY KEY (user_key, id))
            """);
    }

    [GeneratedRegex("^[a-z0-9]([a-z0-9-]{0,22}[a-z0-9])?$")]
    private static partial Regex IdPattern();

    /// <summary>Ids are short slugs: lowercase letters, digits and dashes, up to 24 characters.</summary>
    public static bool IsValidId(string id) => IdPattern().IsMatch(id);

    /// <summary>A valid id from a name ("GitHub Work" → <c>github-work</c>).</summary>
    public static string SuggestId(string name)
    {
        var slug = SlugRegex().Replace(name.ToLowerInvariant(), "-").Trim('-');
        if (slug.Length > 24) slug = slug[..24].TrimEnd('-');
        return slug.Length == 0 ? "server" : slug;
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex SlugRegex();

    public IReadOnlyList<McpServerRecord> List(string userKey)
    {
        using var c = Open();
        using var cmd = Command(c, "SELECT config, tools, tools_utc, last_error, created_utc, updated_utc FROM mcp_servers WHERE user_key = $user ORDER BY created_utc", ("$user", userKey));
        using var r = cmd.ExecuteReader();
        var list = new List<McpServerRecord>();
        while (r.Read()) list.Add(Read(r));
        return list;
    }

    public McpServerRecord? Get(string userKey, string id) => GetWithSecrets(userKey, id)?.Record;

    public (McpServerRecord Record, McpServerSecrets Secrets)? GetWithSecrets(string userKey, string id)
    {
        using var c = Open();
        using var cmd = Command(c, "SELECT config, tools, tools_utc, last_error, created_utc, updated_utc, secret FROM mcp_servers WHERE user_key = $user AND id = $id",
            ("$user", userKey), ("$id", id));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return (Read(r), r.IsDBNull(6) ? new McpServerSecrets() : Unprotect(r.GetString(6)));
    }

    /// <summary>Adds a server, or replaces the configuration and secrets of an existing one (its cached tools stay until refreshed).</summary>
    public McpServerRecord Save(string userKey, McpServerConfig config, McpServerSecrets secrets)
    {
        var now = Iso(DateTime.UtcNow);
        Execute("""
            INSERT INTO mcp_servers (user_key, id, config, secret, created_utc, updated_utc) VALUES ($user, $id, $config, $secret, $now, $now)
            ON CONFLICT (user_key, id) DO UPDATE SET config = $config, secret = $secret, updated_utc = $now
            """,
            ("$user", userKey), ("$id", config.Id), ("$config", JsonSerializer.Serialize(config, JsonOptions)), ("$secret", _protector.Protect(JsonSerializer.Serialize(secrets, JsonOptions))), ("$now", now));
        return Get(userKey, config.Id)!;
    }

    /// <summary>Changes stored secrets without counting as a configuration change (OAuth tokens being refreshed).</summary>
    public void UpdateSecrets(string userKey, string id, Action<McpServerSecrets> update)
    {
        if (GetWithSecrets(userKey, id) is not { } entry) return;
        update(entry.Secrets);
        Execute("UPDATE mcp_servers SET secret = $secret WHERE user_key = $user AND id = $id",
            ("$secret", _protector.Protect(JsonSerializer.Serialize(entry.Secrets, JsonOptions))), ("$user", userKey), ("$id", id));
    }

    public void SetTools(string userKey, string id, string toolsJson) =>
        Execute("UPDATE mcp_servers SET tools = $tools, tools_utc = $now, last_error = NULL WHERE user_key = $user AND id = $id",
            ("$tools", toolsJson), ("$now", Iso(DateTime.UtcNow)), ("$user", userKey), ("$id", id));

    public void SetError(string userKey, string id, string? error) =>
        Execute("UPDATE mcp_servers SET last_error = $error WHERE user_key = $user AND id = $id",
            ("$error", (object?)error ?? DBNull.Value), ("$user", userKey), ("$id", id));

    public bool Delete(string userKey, string id) =>
        Execute("DELETE FROM mcp_servers WHERE user_key = $user AND id = $id", ("$user", userKey), ("$id", id)) > 0;

    private McpServerSecrets Unprotect(string value)
    {
        try { return JsonSerializer.Deserialize<McpServerSecrets>(_protector.Unprotect(value), JsonOptions) ?? new McpServerSecrets(); }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or JsonException)
        {
            // The keys that encrypted them are gone: the user enters them again (or signs in again).
            return new McpServerSecrets();
        }
    }

    private static McpServerRecord Read(SqliteDataReader r)
    {
        var config = JsonSerializer.Deserialize<McpServerConfig>(r.GetString(0), JsonOptions) ?? new McpServerConfig();
        var updated = r.GetString(5);
        return new McpServerRecord(config, r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : ParseIso(r.GetString(2)),
            r.IsDBNull(3) ? null : r.GetString(3), ParseIso(r.GetString(4)), ParseIso(updated), updated);
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        return c;
    }

    private static SqliteCommand Command(SqliteConnection c, string sql, params (string Name, object Value)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        return cmd;
    }

    private int Execute(string sql, params (string Name, object Value)[] args)
    {
        using var c = Open();
        using var cmd = Command(c, sql, args);
        return cmd.ExecuteNonQuery();
    }

    private static string Iso(DateTime utc) => utc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTime ParseIso(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
}
