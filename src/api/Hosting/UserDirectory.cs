using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace SixthSense.Hosting;

public sealed class HostedOptions
{
    /// <summary>SQLite file holding hosted users, their API key hashes and pending login tokens.</summary>
    public string UsersFile { get; set; } = "data/users.db";

    /// <summary>Where ASP.NET data-protection keys (which encrypt session cookies) are persisted.</summary>
    public string KeysDir { get; set; } = "data/keys";

    /// <summary>Public base URL (e.g. https://6thsen.se) used to build magic links. Falls back to the request's own origin.</summary>
    public string? PublicUrl { get; set; }

    /// <summary>Trust X-Forwarded-For/Proto from any proxy (set when running behind a reverse proxy or PaaS router).</summary>
    public bool TrustProxy { get; set; }

    /// <summary>Desktop app and command-line builds, served at /downloads for the download page. The release workflow uploads them with a <c>latest.json</c>.</summary>
    public string DownloadsDir { get; set; } = "data/downloads";
}

public sealed record HostedUser(string Id, string Name, string? Email, DateTime CreatedUtc);

public sealed record ApiKeyInfo(string Id, string Label, string Hint, DateTime CreatedUtc, DateTime? LastUsedUtc);

/// <summary>Hosted-mode user store: users, hashed API keys and single-use login tokens. Only hashes of secrets are stored.</summary>
public sealed class UserDirectory
{
    private readonly string _connectionString;

    public UserDirectory(IOptions<HostedOptions> options)
    {
        var path = Path.GetFullPath(options.Value.UsersFile);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        using var c = Open();
        MigrateLegacyUsers(c);
        Execute(c, "CREATE TABLE IF NOT EXISTS users (id TEXT PRIMARY KEY, name TEXT NOT NULL, email TEXT UNIQUE, created_utc TEXT NOT NULL)");
        Execute(c, "CREATE TABLE IF NOT EXISTS api_keys (id TEXT PRIMARY KEY, user_id TEXT NOT NULL, key_hash TEXT NOT NULL UNIQUE, label TEXT NOT NULL, hint TEXT NOT NULL, created_utc TEXT NOT NULL, last_used_utc TEXT)");
        Execute(c, "CREATE INDEX IF NOT EXISTS ix_api_keys_user ON api_keys (user_id)");
        Execute(c, "CREATE TABLE IF NOT EXISTS login_tokens (token_hash TEXT PRIMARY KEY, email TEXT NOT NULL, created_utc TEXT NOT NULL, expires_utc TEXT NOT NULL, used_utc TEXT)");
        Execute(c, "CREATE INDEX IF NOT EXISTS ix_login_tokens_email ON login_tokens (email, created_utc)");
    }

    // ---- users

    /// <summary>Creates a user with one API key and returns the plaintext key (shown once).</summary>
    public (HostedUser User, string ApiKey) Create(string name, string? email = null)
    {
        var user = new HostedUser(NewId(), name, email is null ? null : NormalizeEmail(email), DateTime.UtcNow);
        using var c = Open();
        Execute(c, "INSERT INTO users (id, name, email, created_utc) VALUES ($id, $name, $email, $created)",
            ("$id", user.Id), ("$name", name), ("$email", (object?)user.Email ?? DBNull.Value), ("$created", Iso(user.CreatedUtc)));
        var (key, _) = CreateApiKey(user.Id, "cli");
        return (user, key);
    }

    /// <summary>Returns the user for an email address, creating one on first sign-in.</summary>
    public HostedUser FindOrCreateByEmail(string email)
    {
        email = NormalizeEmail(email);
        using var c = Open();
        Execute(c, "INSERT OR IGNORE INTO users (id, name, email, created_utc) VALUES ($id, $name, $email, $created)",
            ("$id", NewId()), ("$name", email.Split('@')[0]), ("$email", email), ("$created", Iso(DateTime.UtcNow)));
        return QueryUsers(c, "SELECT id, name, email, created_utc FROM users WHERE email = $email", ("$email", email)).Single();
    }

    public HostedUser? Find(string id)
    {
        using var c = Open();
        return QueryUsers(c, "SELECT id, name, email, created_utc FROM users WHERE id = $id", ("$id", id)).SingleOrDefault();
    }

    public IReadOnlyList<HostedUser> List()
    {
        using var c = Open();
        return QueryUsers(c, "SELECT id, name, email, created_utc FROM users ORDER BY created_utc");
    }

    // ---- API keys

    public (string ApiKey, ApiKeyInfo Info) CreateApiKey(string userId, string label)
    {
        var key = "ss_" + RandomToken(24);
        var info = new ApiKeyInfo(NewId(), label, key[..7] + "…", DateTime.UtcNow, null);
        using var c = Open();
        Execute(c, "INSERT INTO api_keys (id, user_id, key_hash, label, hint, created_utc) VALUES ($id, $user, $hash, $label, $hint, $created)",
            ("$id", info.Id), ("$user", userId), ("$hash", Hash(key)), ("$label", label), ("$hint", info.Hint), ("$created", Iso(info.CreatedUtc)));
        return (key, info);
    }

    public IReadOnlyList<ApiKeyInfo> ListApiKeys(string userId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id, label, hint, created_utc, last_used_utc FROM api_keys WHERE user_id = $user ORDER BY created_utc";
        cmd.Parameters.AddWithValue("$user", userId);
        using var r = cmd.ExecuteReader();
        var list = new List<ApiKeyInfo>();
        while (r.Read())
            list.Add(new ApiKeyInfo(r.GetString(0), r.GetString(1), r.GetString(2), ParseIso(r.GetString(3)), r.IsDBNull(4) ? null : ParseIso(r.GetString(4))));
        return list;
    }

    public bool RevokeApiKey(string userId, string keyId)
    {
        using var c = Open();
        return Execute(c, "DELETE FROM api_keys WHERE id = $id AND user_id = $user", ("$id", keyId), ("$user", userId)) > 0;
    }

    public HostedUser? FindByKey(string apiKey) => FindKey(apiKey)?.User;

    /// <summary>The user an API key belongs to, plus the key's id and label (so activity can show which agent made a call).</summary>
    public (HostedUser User, string KeyId, string KeyLabel)? FindKey(string apiKey)
    {
        var hash = Hash(apiKey);
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT u.id, u.name, u.email, u.created_utc, k.id, k.label FROM api_keys k JOIN users u ON u.id = k.user_id WHERE k.key_hash = $hash";
        cmd.Parameters.AddWithValue("$hash", hash);
        (HostedUser, string, string)? found = null;
        using (var r = cmd.ExecuteReader())
        {
            if (r.Read())
                found = (new HostedUser(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), ParseIso(r.GetString(3))), r.GetString(4), r.GetString(5));
        }
        if (found is not null)
        {
            // Coarse "last used" tracking: at most one write per key per minute.
            var now = DateTime.UtcNow;
            Execute(c, "UPDATE api_keys SET last_used_utc = $now WHERE key_hash = $hash AND (last_used_utc IS NULL OR last_used_utc < $cutoff)",
                ("$now", Iso(now)), ("$hash", hash), ("$cutoff", Iso(now.AddMinutes(-1))));
        }
        return found;
    }

    // ---- magic-link login tokens

    /// <summary>Creates a single-use login token for an email and returns the plaintext token.</summary>
    public string CreateLoginToken(string email, TimeSpan ttl)
    {
        var token = RandomToken(32);
        var now = DateTime.UtcNow;
        using var c = Open();
        Execute(c, "DELETE FROM login_tokens WHERE expires_utc < $cutoff", ("$cutoff", Iso(now.AddDays(-1))));
        Execute(c, "INSERT INTO login_tokens (token_hash, email, created_utc, expires_utc) VALUES ($hash, $email, $created, $expires)",
            ("$hash", Hash(token)), ("$email", NormalizeEmail(email)), ("$created", Iso(now)), ("$expires", Iso(now + ttl)));
        return token;
    }

    /// <summary>Marks a token used and returns its email, or null if it is unknown, expired or already used.</summary>
    public string? ConsumeLoginToken(string token)
    {
        var now = Iso(DateTime.UtcNow);
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE login_tokens SET used_utc = $now WHERE token_hash = $hash AND used_utc IS NULL AND expires_utc > $now RETURNING email";
        cmd.Parameters.AddWithValue("$now", now);
        cmd.Parameters.AddWithValue("$hash", Hash(token));
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>How many login links were requested for an email within the window (for throttling).</summary>
    public int CountRecentTokens(string email, TimeSpan window)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM login_tokens WHERE email = $email AND created_utc > $since";
        cmd.Parameters.AddWithValue("$email", NormalizeEmail(email));
        cmd.Parameters.AddWithValue("$since", Iso(DateTime.UtcNow - window));
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();

    // ---- helpers

    /// <summary>Early builds stored one key per user in <c>users.key_hash</c>; move those into <c>api_keys</c>.</summary>
    private static void MigrateLegacyUsers(SqliteConnection c)
    {
        using (var info = c.CreateCommand())
        {
            info.CommandText = "SELECT COUNT(*) FROM pragma_table_info('users') WHERE name = 'key_hash'";
            if (Convert.ToInt32(info.ExecuteScalar()) == 0) return;
        }
        Execute(c, """
            BEGIN;
            CREATE TABLE api_keys (id TEXT PRIMARY KEY, user_id TEXT NOT NULL, key_hash TEXT NOT NULL UNIQUE, label TEXT NOT NULL, hint TEXT NOT NULL, created_utc TEXT NOT NULL, last_used_utc TEXT);
            INSERT INTO api_keys (id, user_id, key_hash, label, hint, created_utc) SELECT lower(hex(randomblob(8))), id, key_hash, 'cli', 'ss_…', created_utc FROM users;
            CREATE TABLE users_new (id TEXT PRIMARY KEY, name TEXT NOT NULL, email TEXT UNIQUE, created_utc TEXT NOT NULL);
            INSERT INTO users_new (id, name, created_utc) SELECT id, name, created_utc FROM users;
            DROP TABLE users;
            ALTER TABLE users_new RENAME TO users;
            COMMIT;
            """);
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        return c;
    }

    private static int Execute(SqliteConnection c, string sql, params (string Name, object Value)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        return cmd.ExecuteNonQuery();
    }

    private static List<HostedUser> QueryUsers(SqliteConnection c, string sql, params (string Name, object Value)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        using var r = cmd.ExecuteReader();
        var list = new List<HostedUser>();
        while (r.Read()) list.Add(new HostedUser(r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), ParseIso(r.GetString(3))));
        return list;
    }

    private static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
    private static string RandomToken(int bytes) => Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    private static string Iso(DateTime utc) => utc.ToUniversalTime().ToString("O");
    private static DateTime ParseIso(string s) => DateTime.Parse(s, null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime();
    internal static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
}
