using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SixthSense.Core.Connectors;

public sealed class ConnectorOptions
{
    /// <summary>
    /// SQLite file holding every user's connections (OAuth tokens, encrypted). Deliberately not the knowledge file:
    /// that one is exported, copied and synced, and must never carry credentials.
    /// </summary>
    public string? File { get; set; }

    public MicrosoftConnectorOptions Microsoft { get; set; } = new();
}

/// <summary>An app registration in Microsoft Entra ID (see docs/configuration.md#connectors).</summary>
public sealed class MicrosoftConnectorOptions
{
    public string? ClientId { get; set; }
    /// <summary>Empty for a public client ("Mobile and desktop" redirect URI, PKCE only).</summary>
    public string? ClientSecret { get; set; }
    /// <summary><c>common</c> (work, school and personal accounts), <c>organizations</c>, <c>consumers</c> or a tenant id.</summary>
    public string Tenant { get; set; } = "common";
    public string Authority { get; set; } = "https://login.microsoftonline.com";
    public string GraphUrl { get; set; } = "https://graph.microsoft.com/v1.0";
    /// <summary>Overrides the redirect URI SixthSense derives from its own address.</summary>
    public string? RedirectUri { get; set; }
    public string Scopes { get; set; } = "offline_access openid profile email User.Read Mail.Read Calendars.Read Files.Read.All Notes.Read Tasks.Read";
}

/// <summary>Kind of content inside a connected service, e.g. Outlook mail or OneDrive files.</summary>
/// <param name="Hint">For agents: what it holds and how searching it works.</param>
public sealed record ConnectorSource(string Id, string Name, string Hint);

/// <summary>One thing in a connected service: an email, an event, a file, a page, a task.</summary>
/// <param name="Ref">Stable reference, <c>&lt;connector&gt;:&lt;source&gt;:&lt;id&gt;</c>; pass it to read or save the item.</param>
/// <param name="Author">Sender, organizer or last editor.</param>
/// <param name="DateUtc">When it was sent / starts / was last changed.</param>
/// <param name="Details">Short extra facts, e.g. "Room 4 · 5 attendees" or "Documents/Plans · 240 KB".</param>
/// <param name="FileName">Set for files: name incl. extension.</param>
/// <param name="NoteId">The note it was saved as, if it is already in the knowledge.</param>
public sealed record ExternalItem(
    string Ref,
    string Connector,
    string Source,
    string Title,
    string? Snippet,
    string? Author,
    DateTime? DateUtc,
    string? Url,
    string? Details = null,
    string? FileName = null,
    long? Size = null,
    Guid? NoteId = null);

/// <param name="Next">Cursor for the next page (one source only).</param>
/// <param name="Warnings">Sources that failed, e.g. a missing permission; the others are still returned.</param>
public sealed record ExternalPage(IReadOnlyList<ExternalItem> Items, string? Next = null, IReadOnlyList<string>? Warnings = null);

/// <summary>An item with its full content as markdown; files also carry their bytes.</summary>
public sealed record ExternalDocument(ExternalItem Item, string Markdown, byte[]? File = null);

/// <param name="Text">Keywords; empty lists the newest items (upcoming events for calendars).</param>
/// <param name="Sources">Source ids to search; empty searches all of them.</param>
public sealed record ExternalQuery(string? Text = null, IReadOnlyList<string>? Sources = null, DateTime? Since = null, DateTime? Until = null, int Top = 10, string? Cursor = null);

public sealed record OAuthTokens(string AccessToken, string? RefreshToken, DateTime ExpiresUtc);

public sealed record ConnectedAccount(string Account, string? DisplayName);

/// <summary>Hands a connector a valid access token for the current user's connection, refreshing it when needed.</summary>
public interface IConnectorSession
{
    Task<string> AccessTokenAsync(bool forceRefresh, CancellationToken ct);
}

/// <summary>
/// A third-party service SixthSense can read from on the user's behalf (Microsoft 365 today; Gmail, GitHub … later).
/// Connectors sign in with OAuth 2 (authorization code + PKCE), search their sources and fetch single items.
/// </summary>
public interface IConnector
{
    string Id { get; }
    string Name { get; }
    string Description { get; }
    IReadOnlyList<ConnectorSource> Sources { get; }
    /// <summary>The server has credentials (an app registration) for this service.</summary>
    bool IsConfigured { get; }
    /// <summary>A fixed redirect URI from the configuration, if any.</summary>
    string? ConfiguredRedirectUri { get; }

    string AuthorizeUrl(string redirectUri, string state, string codeChallenge);
    Task<OAuthTokens> RedeemCodeAsync(string code, string redirectUri, string codeVerifier, CancellationToken ct);
    Task<OAuthTokens> RefreshAsync(string refreshToken, CancellationToken ct);
    Task<ConnectedAccount> GetAccountAsync(string accessToken, CancellationToken ct);

    Task<ExternalPage> SearchAsync(IConnectorSession session, ExternalQuery query, CancellationToken ct);
    /// <param name="id">The id part of the item's ref.</param>
    Task<ExternalDocument> FetchAsync(IConnectorSession session, string source, string id, CancellationToken ct);
}

/// <summary>What a direct API call returned: text (JSON as is), or a note when the content is binary.</summary>
/// <param name="TotalChars">Length of the whole body; larger than <c>Body.Length</c> when it was cut.</param>
public sealed record ApiResponse(string ContentType, string Body, bool Truncated = false, int TotalChars = 0);

/// <summary>
/// A connector whose own API agents may call directly (read-only, as the user, with the user's connection), for anything
/// its sources don't cover. Microsoft Graph today.
/// </summary>
public interface IApiConnector : IConnector
{
    /// <summary>E.g. <c>Microsoft Graph v1.0</c>.</summary>
    string ApiName { get; }
    /// <summary>What the connection was granted, i.e. what direct calls can reach.</summary>
    string ApiPermissions { get; }
    /// <param name="path">Relative to the API root, with its query, e.g. <c>me/messages?$top=5</c>.</param>
    Task<ApiResponse> ApiGetAsync(IConnectorSession session, string path, int maxChars, CancellationToken ct);
}

public enum ConnectorErrorKind
{
    /// <summary>The service isn't connected (or not set up on this server).</summary>
    NotConnected,
    /// <summary>The sign-in expired or was revoked: connect again.</summary>
    Reconnect,
    /// <summary>A permission is missing for this source.</summary>
    Forbidden,
    NotFound,
    BadRequest,
    /// <summary>The service failed or is unreachable.</summary>
    Upstream,
}

public sealed class ConnectorException(ConnectorErrorKind kind, string message, Exception? inner = null) : Exception(message, inner)
{
    public ConnectorErrorKind Kind { get; } = kind;
}

/// <summary>Item references: <c>&lt;connector&gt;:&lt;source&gt;:&lt;id&gt;</c>. The id is opaque and may contain colons.</summary>
public static partial class ItemRef
{
    public static string Create(string connector, string source, string id) => $"{connector}:{source}:{id}";

    public static bool TryParse(string? value, out string connector, out string source, out string id)
    {
        connector = source = id = "";
        var parts = value?.Trim().Split(':', 3);
        if (parts is not { Length: 3 } || parts.Any(p => p.Length == 0) || !Segment().IsMatch(parts[0]) || !Segment().IsMatch(parts[1])) return false;
        (connector, source, id) = (parts[0], parts[1], parts[2]);
        return true;
    }

    [GeneratedRegex("^[a-z0-9_-]{1,32}$")]
    private static partial Regex Segment();
}

/// <summary>PKCE (RFC 7636) verifier and S256 challenge.</summary>
public static class Pkce
{
    public static (string Verifier, string Challenge) Create()
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        return (verifier, Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }

    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>
/// Parses the dates agents and the UI pass: ISO dates / times, or relative ones: <c>7d</c>, <c>2w</c>, <c>3m</c>, <c>1y</c> ago,
/// or ahead with a plus (<c>+14d</c>, for calendars).
/// </summary>
public static partial class ConnectorDates
{
    /// <param name="endOfDay">For an upper bound: a bare date means the end of that day.</param>
    public static DateTime? Parse(string? value, DateTime? now = null, bool endOfDay = false)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();
        var m = Relative().Match(v);
        if (m.Success)
        {
            var n = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) * (m.Groups[1].Value == "+" ? -1 : 1);
            var at = now ?? DateTime.UtcNow;
            return m.Groups[3].Value.ToLowerInvariant() switch
            {
                "h" => at.AddHours(-n),
                "d" => at.AddDays(-n),
                "w" => at.AddDays(-7 * n),
                "m" => at.AddMonths(-n),
                _ => at.AddYears(-n),
            };
        }
        return DateTime.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d)
            ? endOfDay && BareDate().IsMatch(v) ? d.AddDays(1).AddTicks(-1) : d
            : throw new ConnectorException(ConnectorErrorKind.BadRequest, $"'{value}' is not a date (use e.g. 2026-10-01 or 7d).");
    }

    [GeneratedRegex(@"^([+-]?)(\d{1,4})\s*([hdwmy])$", RegexOptions.IgnoreCase)]
    private static partial Regex Relative();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$")]
    private static partial Regex BareDate();
}
