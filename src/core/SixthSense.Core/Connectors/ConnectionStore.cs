using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace SixthSense.Core.Connectors;

/// <summary>Encrypts connection secrets at rest (ASP.NET Data Protection in the app).</summary>
public interface ISecretProtector
{
    string Protect(string plaintext);
    string Unprotect(string protectedText);
}

/// <summary>A user's connection to a service, without its secrets.</summary>
/// <param name="LastError">Set when the service rejected the sign-in (e.g. it was revoked): the user has to connect again.</param>
public sealed record Connection(string Connector, string Account, string? DisplayName, DateTime CreatedUtc, DateTime UpdatedUtc, string? LastError);

/// <summary>
/// Who is connected to which service, with their OAuth tokens encrypted by <see cref="ISecretProtector"/>. One SQLite file
/// for all users (see <see cref="ConnectorOptions.File"/>); one connection per user and service.
/// </summary>
public sealed class ConnectionStore
{
    private readonly string _connectionString;
    private readonly ISecretProtector _protector;

    public ConnectionStore(IOptions<ConnectorOptions> options, ISecretProtector protector)
    {
        _protector = protector;
        var path = Path.GetFullPath(options.Value.File ?? throw new InvalidOperationException("Connectors:File is not set."));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 30 }.ToString();
        Execute("""
            CREATE TABLE IF NOT EXISTS connections (
              user_key TEXT NOT NULL, connector TEXT NOT NULL, account TEXT NOT NULL, display_name TEXT,
              secret TEXT NOT NULL, created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL, last_error TEXT,
              PRIMARY KEY (user_key, connector))
            """);
    }

    public IReadOnlyList<Connection> List(string userKey)
    {
        using var c = Open();
        using var cmd = Command(c, "SELECT connector, account, display_name, created_utc, updated_utc, last_error FROM connections WHERE user_key = $user", ("$user", userKey));
        using var r = cmd.ExecuteReader();
        var list = new List<Connection>();
        while (r.Read()) list.Add(Read(r));
        return list;
    }

    public (Connection Connection, OAuthTokens Tokens)? Get(string userKey, string connector)
    {
        using var c = Open();
        using var cmd = Command(c, "SELECT connector, account, display_name, created_utc, updated_utc, last_error, secret FROM connections WHERE user_key = $user AND connector = $connector",
            ("$user", userKey), ("$connector", connector));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var connection = Read(r);
        try
        {
            var tokens = JsonSerializer.Deserialize<OAuthTokens>(_protector.Unprotect(r.GetString(6)))!;
            return (connection, tokens);
        }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or JsonException)
        {
            // The keys that encrypted it are gone (e.g. a new server): the user has to sign in again.
            return (connection with { LastError = "The stored sign-in can't be read any more. Connect again." }, new OAuthTokens("", null, DateTime.MinValue));
        }
    }

    /// <summary>Adds or replaces the user's connection to a service.</summary>
    public Connection Save(string userKey, string connector, ConnectedAccount account, OAuthTokens tokens)
    {
        var now = Iso(DateTime.UtcNow);
        Execute("""
            INSERT INTO connections (user_key, connector, account, display_name, secret, created_utc, updated_utc, last_error)
            VALUES ($user, $connector, $account, $name, $secret, $now, $now, NULL)
            ON CONFLICT (user_key, connector) DO UPDATE SET account = $account, display_name = $name, secret = $secret, updated_utc = $now, last_error = NULL,
              created_utc = CASE WHEN account = $account THEN created_utc ELSE $now END
            """,
            ("$user", userKey), ("$connector", connector), ("$account", account.Account), ("$name", (object?)account.DisplayName ?? DBNull.Value),
            ("$secret", Protect(tokens)), ("$now", now));
        return Get(userKey, connector)!.Value.Connection;
    }

    public void UpdateTokens(string userKey, string connector, OAuthTokens tokens) =>
        Execute("UPDATE connections SET secret = $secret, updated_utc = $now, last_error = NULL WHERE user_key = $user AND connector = $connector",
            ("$secret", Protect(tokens)), ("$now", Iso(DateTime.UtcNow)), ("$user", userKey), ("$connector", connector));

    public void SetError(string userKey, string connector, string error) =>
        Execute("UPDATE connections SET last_error = $error, updated_utc = $now WHERE user_key = $user AND connector = $connector",
            ("$error", error), ("$now", Iso(DateTime.UtcNow)), ("$user", userKey), ("$connector", connector));

    public bool Delete(string userKey, string connector) =>
        Execute("DELETE FROM connections WHERE user_key = $user AND connector = $connector", ("$user", userKey), ("$connector", connector)) > 0;

    private string Protect(OAuthTokens tokens) => _protector.Protect(JsonSerializer.Serialize(tokens));

    private static Connection Read(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), ParseIso(r.GetString(3)), ParseIso(r.GetString(4)), r.IsDBNull(5) ? null : r.GetString(5));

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
