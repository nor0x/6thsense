using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SixthSense.Core.Connectors;
using SixthSense.Core.Model;
using SixthSense.Endpoints;

namespace SixthSense.Api.Tests;

/// <summary>Connecting Microsoft 365 through the sign-in flow, then searching, reading and saving its items as an agent (MCP, REST) and in the UI's API.</summary>
public sealed class ConnectorTests : IAsyncLifetime
{
    private const string MailRef = "microsoft:mail:msg-1";
    private const string FileRef = "microsoft:files:drive-1|file-1";

    private readonly FakeMicrosoft _microsoft = new();
    private HostedApp _app = null!;
    private string _cookie = null!;
    private string _key = null!;

    public async Task InitializeAsync()
    {
        _app = await HostedApp.StartAsync(b =>
        {
            b.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Connectors:Microsoft:ClientId"] = "test-client",
                ["Connectors:Microsoft:ClientSecret"] = "test-secret",
                ["Connectors:Microsoft:Authority"] = FakeMicrosoft.Authority,
                ["Connectors:Microsoft:GraphUrl"] = FakeMicrosoft.Graph,
            });
            b.Services.AddSingleton(new ConnectorHttp(_microsoft));
        });
        _cookie = await _app.SignInAsync("ada@example.com");
        _key = (await (await _app.Post("/api/v1/keys", new { label = "agent" }, _cookie)).Content.ReadFromJsonAsync<CreatedKey>())!.ApiKey;
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    /// <summary>Runs the OAuth flow as the browser would: connect, (sign in at Microsoft), callback.</summary>
    private async Task<HttpResponseMessage> ConnectAsync(string? cookie = null, string code = FakeMicrosoft.Code, Func<string, string>? state = null, string extra = "")
    {
        var start = await _app.Send(HttpMethod.Post, "/api/v1/connectors/microsoft/connect", cookie ?? _cookie);
        start.EnsureSuccessStatusCode();
        var url = new Uri((await start.Content.ReadFromJsonAsync<ConnectResponse>())!.Url);
        var query = System.Web.HttpUtility.ParseQueryString(url.Query);
        var s = state is null ? query["state"]! : state(query["state"]!);
        return await _app.Get($"/api/v1/connectors/microsoft/callback?code={code}&state={Uri.EscapeDataString(s)}{extra}", cookie ?? _cookie);
    }

    private async Task<string> CallTool(string name, object arguments)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments } }),
        };
        request.Headers.Authorization = new("Bearer", _key);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        var response = await _app.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();
        var json = body.Split('\n').FirstOrDefault(l => l.StartsWith("data: "))?[6..] ?? body;
        return string.Join("\n", JsonNode.Parse(json)!["result"]!["content"]!.AsArray().Select(c => c!["text"]?.GetValue<string>()));
    }

    private async Task<JsonArray> Connectors() => (await (await _app.Get("/api/v1/connectors", _cookie)).Content.ReadFromJsonAsync<JsonArray>())!;

    [Fact]
    public async Task Connecting_runs_authorization_code_with_pkce_and_stores_the_account()
    {
        var start = await _app.Send(HttpMethod.Post, "/api/v1/connectors/microsoft/connect", _cookie);
        var url = new Uri((await start.Content.ReadFromJsonAsync<ConnectResponse>())!.Url);
        Assert.Equal("https://login.test/common/oauth2/v2.0/authorize", url.GetLeftPart(UriPartial.Path));
        var query = System.Web.HttpUtility.ParseQueryString(url.Query);
        Assert.Equal("test-client", query["client_id"]);
        Assert.Equal($"{HostedApp.PublicUrl}/api/v1/connectors/microsoft/callback", query["redirect_uri"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Contains("Mail.Read", query["scope"]);
        Assert.Contains("offline_access", query["scope"]);

        var callback = await _app.Get($"/api/v1/connectors/microsoft/callback?code={FakeMicrosoft.Code}&state={Uri.EscapeDataString(query["state"]!)}", _cookie);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal($"{HostedApp.PublicUrl}/?connected=microsoft#/connectors", callback.Headers.Location!.ToString());

        // The verifier sent with the code matches the challenge in the authorize URL.
        var redeem = _microsoft.TokenRequests.Single();
        var challenge = Pkce.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(redeem["code_verifier"])));
        Assert.Equal(query["code_challenge"], challenge);
        Assert.Equal("test-secret", redeem["client_secret"]);

        var microsoft = (await Connectors()).Single(c => c!["id"]!.GetValue<string>() == "microsoft")!;
        Assert.True(microsoft["configured"]!.GetValue<bool>());
        Assert.Equal("ada@contoso.com", microsoft["connection"]!["account"]!.GetValue<string>());
        Assert.Contains(microsoft["sources"]!.AsArray(), s => s!["id"]!.GetValue<string>() == "mail");

        // Tokens are encrypted at rest, and never written into the knowledge file.
        (await _app.Get("/api/v1/notes", _cookie)).EnsureSuccessStatusCode();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var connections = await File.ReadAllBytesAsync(Path.Combine(_app.Directory, "connections.db"));
        Assert.DoesNotContain("rt-1", Encoding.UTF8.GetString(connections));
        foreach (var db in Directory.GetFiles(Path.Combine(_app.Directory, "users"), "*.db"))
            Assert.DoesNotContain("rt-1", Encoding.UTF8.GetString(await File.ReadAllBytesAsync(db)));
    }

    [Fact]
    public async Task Callback_rejects_tampered_or_foreign_state_and_reports_cancelled_sign_in()
    {
        var tampered = await ConnectAsync(state: s => s[..^4] + "AAAA");
        Assert.Contains("connector_error=", tampered.Headers.Location!.ToString());

        // A sign-in started by another user can't attach Microsoft to this account.
        var other = await _app.SignInAsync("eve@example.com");
        var start = await _app.Send(HttpMethod.Post, "/api/v1/connectors/microsoft/connect", other);
        var state = System.Web.HttpUtility.ParseQueryString(new Uri((await start.Content.ReadFromJsonAsync<ConnectResponse>())!.Url).Query)["state"]!;
        var foreign = await _app.Get($"/api/v1/connectors/microsoft/callback?code={FakeMicrosoft.Code}&state={Uri.EscapeDataString(state)}", _cookie);
        Assert.Contains("another account", Uri.UnescapeDataString(foreign.Headers.Location!.ToString()));

        var denied = await ConnectAsync(code: "", extra: "&error=access_denied&error_description=AADSTS65004%3A%20User%20declined");
        Assert.Contains("cancelled", Uri.UnescapeDataString(denied.Headers.Location!.ToString()));

        Assert.Empty(_microsoft.TokenRequests);
        Assert.Null((await Connectors())[0]!["connection"]);
    }

    [Fact]
    public async Task Api_keys_can_search_but_not_connect_or_disconnect()
    {
        // Like /keys: these endpoints only accept a browser session, so an API key isn't authenticated there at all.
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Send(HttpMethod.Post, "/api/v1/connectors/microsoft/connect", bearer: _key)).StatusCode);
        await ConnectAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Send(HttpMethod.Delete, "/api/v1/connectors/microsoft", bearer: _key)).StatusCode);

        var search = await _app.Get("/api/v1/connectors/microsoft/search?q=budget&source=mail&format=markdown", bearer: _key);
        search.EnsureSuccessStatusCode();
        Assert.Contains("Q3 budget review", await search.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.NoContent, (await _app.Send(HttpMethod.Delete, "/api/v1/connectors/microsoft", _cookie)).StatusCode);
        var after = await _app.Get("/api/v1/connectors/microsoft/search?q=budget", bearer: _key);
        Assert.Equal(HttpStatusCode.Conflict, after.StatusCode);
    }

    [Fact]
    public async Task Agents_list_search_read_and_save_through_mcp()
    {
        Assert.Contains("Nothing is connected", await CallTool("list_connections", new { }));
        Assert.Contains("connect one in SixthSense", await CallTool("search_connected", new { query = "budget" }));
        await ConnectAsync();

        var connections = await CallTool("list_connections", new { });
        Assert.Contains("ada@contoso.com", connections);
        Assert.Contains("`calendar` Outlook calendar", connections);

        var results = await CallTool("search_connected", new { query = "budget", sources = new[] { "mail" }, since = "2026-10-01" });
        Assert.Contains("**Q3 budget review** — Bob Smith · 2026-10-12 14:03 UTC · has attachments", results);
        Assert.Contains($"ref: `{MailRef}`", results);
        Assert.Contains("cursor=", results);
        // Dates are applied to the results, not put into the search (personal mailboxes ignore them there).
        Assert.Contains(_microsoft.GraphRequests, r => r.StartsWith("/me/messages?$search=\"budget\"&$top=50"));

        var mail = await CallTool("read_connected", new { @ref = MailRef });
        Assert.Contains("source: Outlook mail (ada@contoso.com)", mail);
        Assert.Contains("url: https://outlook.test/mail/msg-1", mail);
        Assert.Contains("**From:** Bob Smith <bob@contoso.com>", mail);
        Assert.Contains("**Attachments:** budget.xlsx (2 KB)", mail);
        Assert.Contains("Marketing is 12% over.", mail);
        Assert.Contains("saved: no", mail);

        var saved = await CallTool("save_connected", new { refs = new[] { MailRef, FileRef }, folder = "Finance" });
        Assert.Contains("Saved 'Q3 budget review'", saved);
        Assert.Contains("Saved 'Launch plan'", saved);

        Assert.Contains("saved as note:", await CallTool("search_connected", new { query = "budget", sources = new[] { "mail" } }));
        var note = await CallTool("read_note", new { note = "Q3 budget review" });
        Assert.Contains("source: Outlook mail (ada@contoso.com)", note);
        Assert.Contains($"source_ref: {MailRef}", note);
        Assert.Contains("source_url: https://outlook.test/mail/msg-1", note);

        // Saving again updates the same note.
        Assert.Contains("Updated 'Q3 budget review'", await CallTool("save_connected", new { refs = new[] { MailRef } }));
        var notes = (await (await _app.Get("/api/v1/notes", _cookie)).Content.ReadFromJsonAsync<JsonArray>())!;
        Assert.Single(notes, n => n!["title"]!.GetValue<string>() == "Q3 budget review");
    }

    [Fact]
    public async Task Saved_items_remember_their_origin_and_can_be_refreshed()
    {
        await ConnectAsync();
        var save = await _app.Send(HttpMethod.Post, "/api/v1/connectors/save", _cookie, body: new { refs = new[] { MailRef, FileRef, "microsoft:calendar:evt-1", "microsoft:todo:list-1|task-1", "microsoft:onenote:page-1" } });
        var results = (await save.Content.ReadFromJsonAsync<List<SaveResult>>())!;
        Assert.All(results, r => Assert.Null(r.Error));

        var mail = (await (await _app.Get($"/api/v1/notes/{results[0].NoteId}", _cookie)).Content.ReadFromJsonAsync<Note>(JsonOptions))!;
        Assert.Equal("Q3 budget review", mail.Title);
        Assert.Equal("Outlook mail", mail.Origin!.SourceName);
        Assert.Equal(MailRef, mail.Origin.Ref);
        Assert.Equal("ada@contoso.com", mail.Origin.Account);
        Assert.Equal("Bob Smith", mail.Origin.Author);
        Assert.Equal(new DateTime(2026, 10, 12, 14, 3, 0, DateTimeKind.Utc), mail.Origin.DateUtc);

        // Files keep their original, like any import.
        var file = (await (await _app.Get($"/api/v1/notes/{results[1].NoteId}", _cookie)).Content.ReadFromJsonAsync<Note>(JsonOptions))!;
        Assert.Equal("Launch plan", file.Title);
        Assert.Contains("November 3", file.Markdown);
        Assert.Equal("OneDrive", file.Origin!.SourceName);
        Assert.Equal("https://onedrive.test/file-1", file.Origin.Url);

        var evt = (await (await _app.Get($"/api/v1/notes/{results[2].NoteId}", _cookie)).Content.ReadFromJsonAsync<Note>(JsonOptions))!;
        Assert.Contains("**When:** Tue 2026-10-20 09:00–10:00 UTC", evt.Markdown);
        Assert.Contains("Ada Lovelace (accepted)", evt.Markdown);
        var task = (await (await _app.Get($"/api/v1/notes/{results[3].NoteId}", _cookie)).Content.ReadFromJsonAsync<Note>(JsonOptions))!;
        Assert.Contains("- [x] Read the sheet", task.Markdown);
        var page = (await (await _app.Get($"/api/v1/notes/{results[4].NoteId}", _cookie)).Content.ReadFromJsonAsync<Note>(JsonOptions))!;
        Assert.Contains("Gödel, Escher, Bach", page.Markdown);
        Assert.Contains("**Notebook:** Personal › Books", page.Markdown);

        _microsoft.MailBody = "Update: marketing is back on budget.";
        var refreshed = await _app.Send(HttpMethod.Post, $"/api/v1/notes/{results[0].NoteId}/refresh", _cookie);
        refreshed.EnsureSuccessStatusCode();
        Assert.Contains("back on budget", (await refreshed.Content.ReadFromJsonAsync<Note>(JsonOptions))!.Markdown);

        // Exports carry the origin too.
        var zip = await _app.Get("/api/v1/export/markdown", _cookie);
        using var archive = new System.IO.Compression.ZipArchive(await zip.Content.ReadAsStreamAsync());
        var exported = archive.Entries.Select(e => new StreamReader(e.Open()).ReadToEnd()).Single(t => t.Contains("Q3 budget review"));
        Assert.Contains($"source_ref: \"{MailRef}\"", exported);
    }

    [Fact]
    public async Task Expired_tokens_are_refreshed_and_a_revoked_sign_in_asks_to_reconnect()
    {
        await ConnectAsync();
        _microsoft.ExpireTokens();
        var search = await CallTool("search_connected", new { sources = new[] { "calendar" } });
        Assert.Contains("Budget planning", search);
        Assert.Contains("**Budget planning** — Bob Smith · Tue 2026-10-20 · 09:00–10:00 UTC · Room 4 · 1 attendee", search);
        Assert.Equal("refresh_token", _microsoft.TokenRequests[^1]["grant_type"]);
        Assert.Equal("rt-1", _microsoft.TokenRequests[^1]["refresh_token"]);

        _microsoft.ExpireTokens(refresh: true);
        Assert.Contains("needs to be connected again", await CallTool("search_connected", new { query = "budget" }));
        var connection = (await Connectors())[0]!["connection"]!;
        Assert.NotNull(connection["lastError"]);

        // Connecting again clears it.
        await ConnectAsync();
        Assert.Null((await Connectors())[0]!["connection"]!["lastError"]);
    }

    [Fact]
    public async Task Searching_everything_reports_sources_that_fail_and_keeps_the_rest()
    {
        await ConnectAsync();
        _microsoft.Forbidden.Add("/me/onenote");
        var all = await (await _app.Get("/api/v1/connectors/microsoft/search", _cookie)).Content.ReadFromJsonAsync<ExternalPage>(JsonOptions);
        Assert.Contains(all!.Items, i => i.Source == "mail");
        Assert.Contains(all.Items, i => i.Source == "calendar");
        Assert.Contains(all.Items, i => i.Source == "files" && i.FileName == "Launch plan.md" && i.Details == "Projects · 1.2 KB");
        Assert.DoesNotContain(all.Items, i => i.Title == "Projects"); // folders aren't items
        Assert.Contains(all.Items, i => i.Source == "todo" && i.Details == "Work · due 2026-10-22 · important · not started");
        Assert.Contains(all.Warnings!, w => w.StartsWith("OneNote: No permission"));

        var unknown = await _app.Get("/api/v1/connectors/microsoft/search?source=dropbox", _cookie);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
    }

    [Fact]
    public async Task Personal_microsoft_accounts_work_too()
    {
        _microsoft.Personal = true;
        await ConnectAsync();
        Assert.Equal("ada@outlook.com", (await Connectors())[0]!["connection"]!["account"]!.GetValue<string>());

        // Mail: Outlook syntax finds nothing in a personal mailbox, plain words with dates do.
        var mail = await CallTool("search_connected", new { query = "budget", sources = new[] { "mail" }, since = "2026-10-01", until = "2026-10-31" });
        Assert.Contains("Q3 budget review", mail);
        Assert.Contains("_Nothing found._", await CallTool("search_connected", new { query = "budget", sources = new[] { "mail" }, since = "2026-10-13" }));

        // Files: no "recent" list any more, so the newest files in OneDrive; their ids contain '!'.
        var files = await CallTool("search_connected", new { sources = new[] { "files" } });
        const string personalFile = "microsoft:files:d4648f06c91d9d3d|D4648F06C91D9D3D!103";
        Assert.Contains($"ref: `{personalFile}`", files);
        Assert.DoesNotContain("Documents", files);
        Assert.Contains("November 3", await CallTool("read_connected", new { @ref = personalFile }));

        // OneNote and To Do filters are rejected: matched here instead.
        Assert.Contains("Reading list", await CallTool("search_connected", new { query = "reading", sources = new[] { "onenote" } }));
        Assert.Contains("_Nothing found._", await CallTool("search_connected", new { query = "groceries", sources = new[] { "onenote" } }));
        Assert.Contains("Send budget feedback", await CallTool("search_connected", new { sources = new[] { "todo" } }));

        var saved = await CallTool("save_connected", new { refs = new[] { MailRef, personalFile } });
        Assert.DoesNotContain("Could not save", saved);
        Assert.Contains("source: OneDrive (ada@outlook.com)", await CallTool("read_note", new { note = "Launch plan" }));
    }

    [Fact]
    public async Task Agents_call_microsoft_graph_directly_with_the_connection()
    {
        Assert.Contains("isn't connected", await CallTool("microsoft_graph_get", new { path = "me" }));
        await ConnectAsync();
        Assert.Contains("Direct API: Microsoft Graph v1.0", await CallTool("list_connections", new { }));

        var json = await CallTool("microsoft_graph_get", new { path = "/me/mailFolders/inbox/messages?$filter=isRead eq false&$select=subject,isRead" });
        var page = JsonNode.Parse(json)!;
        Assert.Equal("Q3 budget review", page["value"]![0]!["subject"]!.GetValue<string>());
        Assert.Null(page["@odata.context"]);
        Assert.Null(page["value"]![0]!["@odata.etag"]);
        Assert.Equal("me/mailFolders/inbox/messages?$skip=1", page["@odata.nextLink"]!.GetValue<string>());
        Assert.Contains("/me/mailFolders/inbox/messages?$filter=isRead eq false&$select=subject,isRead", _microsoft.GraphRequests);
        Assert.Equal("outlook.body-content-type=\"text\", outlook.timezone=\"UTC\" | ", _microsoft.GraphHeaders[^1]);

        // The nextLink goes back in as the path, absolute or relative; versions and leading slashes are fine too.
        await CallTool("microsoft_graph_get", new { path = page["@odata.nextLink"]!.GetValue<string>() });
        await CallTool("microsoft_graph_get", new { path = $"{FakeMicrosoft.Graph}/me/mailFolders/inbox/messages?$skip=1" });
        Assert.Equal(2, _microsoft.GraphRequests.Count(r => r == "/me/mailFolders/inbox/messages?$skip=1"));
        Assert.Contains("Ada Lovelace", await CallTool("microsoft_graph_get", new { path = "v1.0/me" }));

        Assert.Equal("42", await CallTool("microsoft_graph_get", new { path = "users/$count" }));
        Assert.EndsWith("| eventual", _microsoft.GraphHeaders[^1]);
        Assert.Contains("Binary content", await CallTool("microsoft_graph_get", new { path = "drives/drive-1/items/file-1/content" }));
        _microsoft.MailBody = new string('x', 3000);
        var cut = await CallTool("microsoft_graph_get", new { path = "me/messages/msg-1", maxChars = 1000 });
        Assert.Contains("cut at 1,000 of ", cut);

        // Graph's own errors come back as they are; the token never leaves Graph.
        _microsoft.Forbidden.Add("/me/contacts");
        Assert.Contains("No permission (Access is denied.)", await CallTool("microsoft_graph_get", new { path = "me/contacts" }));
        foreach (var evil in new[] { "https://evil.test/steal", "//evil.test/steal", "me/../../oauth2/token", "me\\..\\x", "" })
            Assert.DoesNotContain("Ada", await CallTool("microsoft_graph_get", new { path = evil }));
        Assert.Empty(_microsoft.ElsewhereRequests);
        Assert.DoesNotContain(_microsoft.GraphRequests, r => r.Contains("oauth2") || r.Contains('\\'));

        // REST, for agents without MCP.
        var rest = await _app.Get("/api/v1/connectors/microsoft/api?path=" + Uri.EscapeDataString("me?$select=displayName"), bearer: _key);
        rest.EnsureSuccessStatusCode();
        Assert.Equal("application/json", rest.Content.Headers.ContentType!.MediaType);
        Assert.Contains("Ada Lovelace", await rest.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await _app.Get("/api/v1/connectors/microsoft/api?path=" + Uri.EscapeDataString("https://evil.test/"), bearer: _key)).StatusCode);
    }

    [Fact]
    public async Task Cursors_only_follow_links_into_graph()
    {
        await ConnectAsync();
        var evil = Pkce.Base64Url(Encoding.UTF8.GetBytes("mail|https://evil.test/steal"));
        var response = await _app.Get($"/api/v1/connectors/microsoft/search?cursor={evil}", _cookie);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain(_microsoft.GraphRequests, r => r.Contains("steal"));

        var first = await (await _app.Get("/api/v1/connectors/microsoft/search?source=mail", _cookie)).Content.ReadFromJsonAsync<ExternalPage>(JsonOptions);
        var next = await _app.Get($"/api/v1/connectors/microsoft/search?cursor={first!.Next}", _cookie);
        next.EnsureSuccessStatusCode();
        Assert.Contains("/me/messages?$skiptoken=page2", _microsoft.GraphRequests);
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };
}
