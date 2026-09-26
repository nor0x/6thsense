using System.Net;
using System.Net.Http.Json;
using SixthSense.Endpoints;

namespace SixthSense.Api.Tests;

public sealed class AuthFlowTests : IAsyncLifetime
{
    private HostedApp _app = null!;

    public async Task InitializeAsync() => _app = await HostedApp.StartAsync();
    public async Task DisposeAsync() => await _app.DisposeAsync();

    [Fact]
    public async Task Anonymous_requests_are_rejected()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Get("/api/v1/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _app.Get("/healthz")).StatusCode);
    }

    [Fact]
    public async Task Magic_link_signs_in_and_creates_account()
    {
        var cookie = await _app.SignInAsync("Ada@Example.com");

        var mail = Assert.Single(_app.Mail.Sent);
        Assert.Equal("ada@example.com", mail.To);
        Assert.Contains($"{HostedApp.PublicUrl}/?login=", mail.Text);

        var me = await (await _app.Get("/api/v1/me", cookie)).Content.ReadFromJsonAsync<MeResponse>();
        Assert.Equal("hosted", me!.Mode);
        Assert.Equal("ada@example.com", me.Email);
    }

    [Fact]
    public async Task Link_can_only_be_used_once()
    {
        await _app.SignInAsync("ada@example.com");
        var replay = await _app.Post("/api/auth/verify", new { token = _app.Mail.LastToken() });
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
    }

    [Fact]
    public async Task Link_request_does_not_reveal_accounts_and_validates_input()
    {
        Assert.Equal(HttpStatusCode.Accepted, (await _app.Post("/api/auth/link", new { email = "nobody@example.com" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _app.Post("/api/auth/link", new { email = "not an email" })).StatusCode);
    }

    [Fact]
    public async Task Link_requests_are_throttled_per_email()
    {
        for (var i = 0; i < 5; i++) await _app.Post("/api/auth/link", new { email = "ada@example.com" });
        Assert.Equal(5, _app.Mail.Sent.Count);
        // Over the per-IP limit the limiter answers 429; either way no further mail goes out.
        await _app.Post("/api/auth/link", new { email = "ada@example.com" });
        Assert.Equal(5, _app.Mail.Sent.Count);
    }

    [Fact]
    public async Task Cookie_requests_without_csrf_header_are_rejected()
    {
        var cookie = await _app.SignInAsync("ada@example.com");
        var response = await _app.Post("/api/v1/keys", new { label = "x" }, cookie, csrf: false);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Session_can_mint_api_key_that_works_for_api_and_mcp()
    {
        var cookie = await _app.SignInAsync("ada@example.com");
        var created = await (await _app.Post("/api/v1/keys", new { label = "agent" }, cookie)).Content.ReadFromJsonAsync<CreatedKey>();
        Assert.StartsWith("ss_", created!.ApiKey);

        var me = await (await _app.Get("/api/v1/me", bearer: created.ApiKey)).Content.ReadFromJsonAsync<MeResponse>();
        Assert.Equal("ada@example.com", me!.Email);

        // An API key can't manage keys.
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Get("/api/v1/keys", bearer: created.ApiKey)).StatusCode);

        var mcp = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new
            {
                jsonrpc = "2.0", id = 1, method = "initialize",
                @params = new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "test", version = "1" } },
            }),
        };
        mcp.Headers.Authorization = new("Bearer", created.ApiKey);
        mcp.Headers.Accept.ParseAdd("application/json");
        mcp.Headers.Accept.ParseAdd("text/event-stream");
        Assert.Equal(HttpStatusCode.OK, (await _app.Client.SendAsync(mcp)).StatusCode);
    }

    [Fact]
    public async Task Logout_ends_the_session()
    {
        var cookie = await _app.SignInAsync("ada@example.com");
        var logout = await _app.Post("/api/auth/logout", new { }, cookie);
        var cleared = logout.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("ss_session=")).Split(';')[0];
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Get("/api/v1/me", cleared)).StatusCode);
    }
}
