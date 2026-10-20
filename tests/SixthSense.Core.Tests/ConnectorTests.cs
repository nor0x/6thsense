using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using SixthSense.Core.Connectors;

namespace SixthSense.Core.Tests;

public sealed class ConnectorTests
{
    private static readonly DateTime Now = new(2026, 10, 19, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("7d", "2026-10-12T12:00:00Z")]
    [InlineData("2w", "2026-10-05T12:00:00Z")]
    [InlineData("1m", "2026-09-19T12:00:00Z")]
    [InlineData("+14d", "2026-11-02T12:00:00Z")]
    [InlineData("2026-10-01", "2026-10-01T00:00:00Z")]
    [InlineData("2026-10-01T08:30:00+02:00", "2026-10-01T06:30:00Z")]
    public void Dates_are_iso_or_relative(string value, string expected) =>
        Assert.Equal(DateTime.Parse(expected).ToUniversalTime(), ConnectorDates.Parse(value, Now));

    [Fact]
    public void A_bare_date_as_upper_bound_includes_that_day()
    {
        Assert.Equal(new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(-1), ConnectorDates.Parse("2026-10-31", Now, endOfDay: true));
        Assert.Null(ConnectorDates.Parse(" ", Now));
        Assert.Throws<ConnectorException>(() => ConnectorDates.Parse("next tuesday", Now));
    }

    [Fact]
    public void Item_refs_keep_colons_inside_the_id()
    {
        Assert.True(ItemRef.TryParse("microsoft:files:b!x:y|01ABC", out var connector, out var source, out var id));
        Assert.Equal(("microsoft", "files", "b!x:y|01ABC"), (connector, source, id));
        Assert.False(ItemRef.TryParse("microsoft:mail", out _, out _, out _));
        Assert.False(ItemRef.TryParse("Microsoft Mail:x:y", out _, out _, out _));
        Assert.False(ItemRef.TryParse(null, out _, out _, out _));
    }

    [Fact]
    public void Connections_are_encrypted_and_ask_to_reconnect_when_the_keys_are_gone()
    {
        var file = Path.Combine(Path.GetTempPath(), "sixthsense-tests", Guid.NewGuid().ToString("n"), "connections.db");
        var options = Options.Create(new ConnectorOptions { File = file });
        var tokens = new OAuthTokens("access", "refresh", Now);

        var store = new ConnectionStore(options, new XorProtector(1));
        store.Save("u1", "microsoft", new ConnectedAccount("ada@contoso.com", "Ada"), tokens);
        Assert.Equal(tokens, store.Get("u1", "microsoft")!.Value.Tokens);
        Assert.Null(store.Get("u2", "microsoft"));

        var other = new ConnectionStore(options, new XorProtector(2)).Get("u1", "microsoft")!.Value;
        Assert.NotNull(other.Connection.LastError);
        Assert.Equal("", other.Tokens.AccessToken);

        store.SetError("u1", "microsoft", "revoked");
        Assert.Equal("revoked", store.List("u1").Single().LastError);
        store.UpdateTokens("u1", "microsoft", tokens);
        Assert.Null(store.List("u1").Single().LastError);
        Assert.True(store.Delete("u1", "microsoft"));
        Assert.Empty(store.List("u1"));
    }

    /// <summary>Stands in for Data Protection: a different key can't read what another one wrote.</summary>
    private sealed class XorProtector(byte key) : ISecretProtector
    {
        public string Protect(string plaintext) => key + ":" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(plaintext).Select(b => (byte)(b ^ key)).ToArray());

        public string Unprotect(string protectedText) =>
            protectedText.StartsWith(key + ":", StringComparison.Ordinal)
                ? System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(protectedText[2..]).Select(b => (byte)(b ^ key)).ToArray())
                : throw new CryptographicException("wrong key");
    }
}
