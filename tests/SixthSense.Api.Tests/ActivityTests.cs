using System.Net;
using System.Net.Http.Json;
using SixthSense.Core.Storage;
using SixthSense.Endpoints;

namespace SixthSense.Api.Tests;

public sealed class ActivityTests : IAsyncLifetime
{
    private HostedApp _app = null!;
    private string _cookie = null!;
    private string _key = null!;

    public async Task InitializeAsync()
    {
        _app = await HostedApp.StartAsync();
        _cookie = await _app.SignInAsync("ada@example.com");
        _key = (await (await _app.Post("/api/v1/keys", new { label = "Claude Code on laptop" }, _cookie)).Content.ReadFromJsonAsync<CreatedKey>())!.ApiKey;
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    private async Task<HttpResponseMessage> CallTool(string name, object arguments)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments } }),
        };
        request.Headers.Authorization = new("Bearer", _key);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.UserAgent.ParseAdd("claude-code/2.1");
        var response = await _app.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return response;
    }

    private async Task<ActivityPage> Activity(string query = "") =>
        (await (await _app.Get("/api/v1/activity" + query, _cookie)).Content.ReadFromJsonAsync<ActivityPage>())!;

    [Fact]
    public async Task Mcp_tool_calls_are_logged_with_key_client_and_notes()
    {
        await CallTool("remember", new { title = "Sourdough", content = "Feed the starter daily." });
        await CallTool("search_knowledge", new { query = "starter" });

        var items = (await Activity()).Items;
        var search = items[0];
        Assert.Equal("search_knowledge", search.Name);
        Assert.Equal(ActivityKinds.Mcp, search.Kind);
        Assert.Equal("Claude Code on laptop", search.KeyLabel);
        Assert.Equal("http", search.Transport);
        Assert.NotNull(search.Client);
        Assert.Contains("\"query\":\"starter\"", search.ArgsJson);
        Assert.Equal("ok", search.Status);

        var remember = items[1];
        Assert.Equal("remember", remember.Name);
        Assert.Single(remember.NoteIds);
        Assert.Contains(remember.NoteIds[0], search.NoteIds);
    }

    [Fact]
    public async Task Imported_file_content_is_not_stored()
    {
        var payload = Convert.ToBase64String("# Secret plan\nDetails nobody should see in a log."u8.ToArray());
        await CallTool("import_file", new { fileName = "plan.md", contentBase64 = payload });

        var entry = Assert.Single((await Activity()).Items);
        Assert.Equal("import_file", entry.Name);
        Assert.DoesNotContain(payload, entry.ArgsJson);
        Assert.Contains("<base64,", entry.ArgsJson);
    }

    [Fact]
    public async Task Delete_note_removes_the_note()
    {
        await CallTool("remember", new { title = "Sourdough", content = "Feed the starter daily." });
        await CallTool("delete_note", new { note = "Sourdough" });

        var entry = (await Activity()).Items[0];
        Assert.Equal("delete_note", entry.Name);
        Assert.Equal("ok", entry.Status);
        Assert.Single(entry.NoteIds);
        Assert.Equal("[]", await (await _app.Get("/api/v1/notes", _cookie)).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Rest_calls_with_a_key_are_logged_but_sync_and_browser_calls_are_not()
    {
        Assert.Equal(HttpStatusCode.OK, (await _app.Get("/api/v1/search?q=starter", bearer: _key)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _app.Get("/api/v1/sync/tree", bearer: _key)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _app.Get("/api/v1/notes", _cookie)).StatusCode);

        var entry = Assert.Single((await Activity()).Items);
        Assert.Equal(ActivityKinds.Api, entry.Kind);
        Assert.Equal("GET /api/v1/search", entry.Name);
        Assert.Contains("\"q\":\"starter\"", entry.ArgsJson);
        Assert.Equal("Claude Code on laptop", entry.KeyLabel);
        Assert.True(entry.ResultChars > 0);
    }

    [Fact]
    public async Task Api_keys_cannot_read_or_clear_the_log()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Get("/api/v1/activity", bearer: _key)).StatusCode);
        var clear = new HttpRequestMessage(HttpMethod.Delete, "/api/v1/activity");
        clear.Headers.Authorization = new("Bearer", _key);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Client.SendAsync(clear)).StatusCode);
    }

    [Fact]
    public async Task Summary_and_clear()
    {
        await CallTool("list_topics", new { });
        var summary = (await (await _app.Get("/api/v1/activity/summary?days=7", _cookie)).Content.ReadFromJsonAsync<ActivitySummary>())!;
        Assert.Equal(1, summary.AgentCalls);
        Assert.Equal("Claude Code on laptop", Assert.Single(summary.Clients).Name);

        var clear = new HttpRequestMessage(HttpMethod.Delete, "/api/v1/activity");
        clear.Headers.Add("Cookie", _cookie);
        clear.Headers.Add(Hosting.HostedAuth.CsrfHeader, "sixthsense");
        Assert.Equal(HttpStatusCode.NoContent, (await _app.Client.SendAsync(clear)).StatusCode);
        Assert.Empty((await Activity()).Items);
    }
}
