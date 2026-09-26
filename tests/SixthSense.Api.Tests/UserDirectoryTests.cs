using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using SixthSense.Hosting;

namespace SixthSense.Api.Tests;

public sealed class UserDirectoryTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"sixthsense-users-{Guid.NewGuid():n}.db");

    private UserDirectory Open() => new(Options.Create(new HostedOptions { UsersFile = _file }));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_file); } catch { /* best effort */ }
    }

    [Fact]
    public void Login_token_is_single_use()
    {
        var users = Open();
        var token = users.CreateLoginToken("Ada@Example.com ", TimeSpan.FromMinutes(15));

        Assert.Equal("ada@example.com", users.ConsumeLoginToken(token));
        Assert.Null(users.ConsumeLoginToken(token));
        Assert.Null(users.ConsumeLoginToken("not-a-token"));
    }

    [Fact]
    public void Expired_login_token_is_rejected()
    {
        var users = Open();
        var token = users.CreateLoginToken("ada@example.com", TimeSpan.FromSeconds(-1));
        Assert.Null(users.ConsumeLoginToken(token));
    }

    [Fact]
    public void Same_email_maps_to_same_user()
    {
        var users = Open();
        var first = users.FindOrCreateByEmail("Ada@Example.com");
        var second = users.FindOrCreateByEmail(" ada@example.com");

        Assert.Equal(first.Id, second.Id);
        Assert.Equal("ada", first.Name);
        Assert.Equal("ada@example.com", first.Email);
    }

    [Fact]
    public void Counts_recent_tokens_per_email()
    {
        var users = Open();
        for (var i = 0; i < 3; i++) users.CreateLoginToken("ada@example.com", TimeSpan.FromMinutes(15));
        users.CreateLoginToken("bob@example.com", TimeSpan.FromMinutes(15));

        Assert.Equal(3, users.CountRecentTokens("ADA@example.com", TimeSpan.FromHours(1)));
    }

    [Fact]
    public void Api_keys_authenticate_until_revoked()
    {
        var users = Open();
        var user = users.FindOrCreateByEmail("ada@example.com");
        var (key, info) = users.CreateApiKey(user.Id, "laptop");

        Assert.Equal(user.Id, users.FindByKey(key)?.Id);
        Assert.Equal(info.Id, Assert.Single(users.ListApiKeys(user.Id)).Id);
        Assert.False(users.RevokeApiKey("someone-else", info.Id));
        Assert.True(users.RevokeApiKey(user.Id, info.Id));
        Assert.Null(users.FindByKey(key));
    }

    [Fact]
    public void Only_hashes_of_secrets_are_stored()
    {
        var users = Open();
        var (_, key) = users.Create("ada", "ada@example.com");
        var token = users.CreateLoginToken("ada@example.com", TimeSpan.FromMinutes(15));
        SqliteConnection.ClearAllPools();

        var bytes = File.ReadAllText(_file);
        Assert.DoesNotContain(key, bytes);
        Assert.DoesNotContain(token, bytes);
    }

    [Fact]
    public void Migrates_legacy_users_table()
    {
        using (var c = new SqliteConnection($"Data Source={_file}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"""
                CREATE TABLE users (id TEXT PRIMARY KEY, name TEXT NOT NULL, key_hash TEXT NOT NULL UNIQUE, created_utc TEXT NOT NULL);
                INSERT INTO users VALUES ('abc', 'legacy', '{UserDirectory.Hash("ss_legacy")}', '{DateTime.UtcNow:O}');
                """;
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        var users = Open();
        Assert.Equal("abc", users.FindByKey("ss_legacy")?.Id);
        Assert.Null(Assert.Single(users.List()).Email);
        // Re-opening must not migrate again.
        Assert.Single(Open().List());
    }
}
