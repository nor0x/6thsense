using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SixthSense.Core.Connectors;
using SixthSense.Endpoints;
using SixthSense.Gateway;
using SixthSense.Hosting;

namespace SixthSense.Api.Tests;

/// <summary>Users add their own MCP servers; agents reach them through SixthSense's MCP endpoint with the user's credentials.</summary>
public sealed class GatewayTests : IAsyncLifetime
{
    private readonly FakeMicrosoft _microsoft = new();
    private FakeMcpServer _tools = null!;
    private HostedApp _app = null!;
    private string _cookie = null!;
    private string _key = null!;

    public async Task InitializeAsync()
    {
        _tools = await FakeMcpServer.StartAsync();
        _app = await HostedApp.StartAsync(b =>
        {
            b.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Connectors:Microsoft:ClientId"] = "test-client",
                ["Connectors:Microsoft:Authority"] = FakeMicrosoft.Authority,
                ["Connectors:Microsoft:GraphUrl"] = FakeMicrosoft.Graph,
            });
            b.Services.AddSingleton(new ConnectorHttp(_microsoft));
            b.Services.AddSingleton(new GatewayHttp(_ => _tools.CreateHandler()));
        });
        _cookie = await _app.SignInAsync("ada@example.com");
        _key = (await (await _app.Post("/api/v1/keys", new { label = "agent" }, _cookie)).Content.ReadFromJsonAsync<CreatedKey>())!.ApiKey;
    }

    public async Task DisposeAsync()
    {
        await _app.DisposeAsync();
        await _tools.DisposeAsync();
    }

    private async Task<JsonNode> Mcp(string method, object? @params = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method, @params = @params ?? new { } }),
        };
        request.Headers.Authorization = new("Bearer", _key);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        var response = await _app.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();
        var json = JsonNode.Parse(body.Split('\n').FirstOrDefault(l => l.StartsWith("data: "))?[6..] ?? body)!;
        return json["result"] ?? throw new InvalidOperationException(json.ToJsonString());
    }

    private async Task<List<string>> ToolNames() => (await Mcp("tools/list"))["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToList();

    private async Task<(string Text, bool IsError)> Call(string name, object arguments)
    {
        var result = await Mcp("tools/call", new { name, arguments });
        return (string.Join("\n", result["content"]!.AsArray().Select(c => c!["text"]?.GetValue<string>())), result["isError"]?.GetValue<bool>() == true);
    }

    private async Task<McpServerView> AddAsync(object server)
    {
        var response = await _app.Send(HttpMethod.Post, "/api/v1/mcp-servers", _cookie, body: server);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<McpServerView>(Json))!;
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

    [Fact]
    public async Task A_servers_tools_appear_next_to_SixthSenses_own_and_calls_carry_its_headers()
    {
        _tools.RequiredBearer = "secret-1";
        var server = await AddAsync(new { name = "Team Tools", url = FakeMcpServer.Url, auth = "Headers", headers = new Dictionary<string, string> { ["Authorization"] = "Bearer secret-1" } });
        Assert.Equal("team-tools", server.Id);
        Assert.Equal("ready", server.Status);
        Assert.Equal(["Authorization"], server.HeaderNames);
        Assert.Contains(server.Tools, t => t is { Name: "echo", ExposedAs: "team-tools__echo", ReadOnly: true });
        var longName = server.Tools.Single(t => t.Name.StartsWith("a.tool")).ExposedAs;
        Assert.True(longName.Length <= 64 && longName.StartsWith("team-tools__a_tool_with"), longName);

        var names = await ToolNames();
        Assert.Contains("search_knowledge", names);
        Assert.Contains("team-tools__echo", names);
        Assert.Contains("team-tools__create_issue", names);
        var echo = (await Mcp("tools/list"))["tools"]!.AsArray().Single(t => t!["name"]!.GetValue<string>() == "team-tools__echo")!;
        Assert.Equal("[Team Tools] Repeats the text.", echo["description"]!.GetValue<string>());
        Assert.True(echo["annotations"]!["readOnlyHint"]!.GetValue<bool>());

        Assert.Equal(("echo: hi", false), await Call("team-tools__echo", new { text = "hi" }));
        Assert.Equal("long", (await Call(longName, new { })).Text);
        Assert.All(_tools.Authorizations, a => Assert.Equal("Bearer secret-1", a));

        // The agent's calls are in the user's activity log.
        var activity = await (await _app.Get("/api/v1/activity?kind=mcp", _cookie)).Content.ReadAsStringAsync();
        Assert.Contains("team-tools__echo", activity);

        // Secrets are never sent back, and are encrypted at rest.
        Assert.DoesNotContain("secret-1", await (await _app.Get("/api/v1/mcp-servers", _cookie)).Content.ReadAsStringAsync());
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Assert.DoesNotContain("secret-1", Encoding.UTF8.GetString(await File.ReadAllBytesAsync(Path.Combine(_app.Directory, "connections.db"))));

        // Agents use servers, they don't manage them.
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Get("/api/v1/mcp-servers", bearer: _key)).StatusCode);
    }

    [Fact]
    public async Task Users_turn_tools_off_and_keep_big_servers_on_demand()
    {
        _tools.RequiredBearer = "secret-1";
        await AddAsync(new { name = "Tools", url = FakeMcpServer.Url, auth = "Headers", headers = new Dictionary<string, string> { ["Authorization"] = "Bearer secret-1" } });

        var off = await _app.Send(HttpMethod.Put, "/api/v1/mcp-servers/tools/tools", _cookie, body: new { disabled = new[] { "create_issue" } });
        Assert.Contains(((await off.Content.ReadFromJsonAsync<McpServerView>(Json))!).Tools, t => t is { Name: "create_issue", Enabled: false });
        Assert.DoesNotContain("tools__create_issue", await ToolNames());
        var blocked = await Call("call_mcp_tool", new { server = "tools", tool = "create_issue", arguments = new { title = "x" } });
        Assert.True(blocked.IsError);
        Assert.Contains("turned off", blocked.Text);

        // On demand: out of the tool list, reachable through call_mcp_tool. An empty header value keeps the stored one.
        var update = await _app.Send(HttpMethod.Put, "/api/v1/mcp-servers/tools", _cookie,
            body: new { name = "Tools", url = FakeMcpServer.Url, auth = "Headers", headers = new Dictionary<string, string> { ["Authorization"] = "" }, exposure = "OnDemand" });
        Assert.Equal("ready", (await update.Content.ReadFromJsonAsync<McpServerView>(Json))!.Status);
        Assert.DoesNotContain("tools__echo", await ToolNames());
        var requests = _tools.Authorizations.Count;
        await _app.Send(HttpMethod.Put, "/api/v1/mcp-servers/tools", _cookie,
            body: new { name = "Renamed tools", url = FakeMcpServer.Url, auth = "Headers", headers = new Dictionary<string, string> { ["Authorization"] = "" }, exposure = "OnDemand" });
        Assert.Equal(requests, _tools.Authorizations.Count); // renaming doesn't reconnect

        var overview = (await Call("list_mcp_servers", new { })).Text;
        Assert.Contains("## Renamed tools (`tools`)", overview);
        Assert.Contains("on demand: call_mcp_tool with server=\"tools\"", overview);
        Assert.Contains("- `echo` (read-only): Repeats the text.", overview);
        Assert.Contains("Input schema: {", (await Call("list_mcp_servers", new { server = "tools" })).Text);
        Assert.Equal(("echo: on demand", false), await Call("call_mcp_tool", new { server = "tools", tool = "echo", arguments = new { text = "on demand" } }));
    }

    [Fact]
    public async Task OAuth_servers_are_signed_in_to_from_the_browser()
    {
        _tools.OAuth = true;
        _tools.RequiredBearer = FakeMcpServer.IssuedToken;
        var server = await AddAsync(new { name = "Notes", url = FakeMcpServer.Url, auth = "OAuth" });
        Assert.Equal("signin", server.Status);
        Assert.DoesNotContain("notes__echo", await ToolNames());

        var start = await _app.Send(HttpMethod.Post, "/api/v1/mcp-servers/notes/sign-in", _cookie);
        Assert.True(start.IsSuccessStatusCode, await start.Content.ReadAsStringAsync());
        var url = new Uri((await start.Content.ReadFromJsonAsync<SignInResponse>())!.Url!);
        Assert.Equal(FakeMcpServer.Origin + "/authorize", url.GetLeftPart(UriPartial.Path));
        var query = System.Web.HttpUtility.ParseQueryString(url.Query);
        var redirect = $"{HostedApp.PublicUrl}/api/v1/mcp-servers/oauth/callback";
        Assert.Equal(redirect, query["redirect_uri"]);
        Assert.Equal("registered-client", query["client_id"]);
        Assert.Contains(redirect, _tools.RegisteredRedirects);

        // A sign-in started by another account can't be finished here.
        var eve = await _app.SignInAsync("eve@example.com");
        var foreign = await _app.Get($"/api/v1/mcp-servers/oauth/callback?code={FakeMcpServer.Code}&state=nope", eve);
        Assert.Contains("mcp_error=", foreign.Headers.Location!.ToString());

        var back = await _app.Get($"/api/v1/mcp-servers/oauth/callback?code={FakeMcpServer.Code}&state={Uri.EscapeDataString(query["state"]!)}", _cookie);
        Assert.Equal($"{HostedApp.PublicUrl}/?mcp_signed_in=notes#/mcp", back.Headers.Location!.ToString());

        var list = (await (await _app.Get("/api/v1/mcp-servers", _cookie)).Content.ReadFromJsonAsync<McpServersResponse>(Json))!;
        Assert.True(list.Servers.Single().SignedIn);
        Assert.Equal("ready", list.Servers.Single().Status);
        Assert.Equal(("echo: signed in", false), await Call("notes__echo", new { text = "signed in" }));
        Assert.Equal("Bearer " + FakeMcpServer.IssuedToken, _tools.Authorizations[^1]);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Assert.DoesNotContain(FakeMcpServer.IssuedToken, Encoding.UTF8.GetString(await File.ReadAllBytesAsync(Path.Combine(_app.Directory, "connections.db"))));
    }

    [Fact]
    public async Task A_Microsoft_Graph_MCP_server_can_use_the_Microsoft_365_connection()
    {
        // Connect Microsoft 365 the usual way.
        var start = await _app.Send(HttpMethod.Post, "/api/v1/connectors/microsoft/connect", _cookie);
        var state = System.Web.HttpUtility.ParseQueryString(new Uri((await start.Content.ReadFromJsonAsync<ConnectResponse>())!.Url).Query)["state"]!;
        await _app.Get($"/api/v1/connectors/microsoft/callback?code={FakeMicrosoft.Code}&state={Uri.EscapeDataString(state)}", _cookie);

        // e.g. `npx @softeria/ms-365-mcp-server --http`, which takes a Graph token as bearer.
        _tools.RequiredBearer = "at-1";
        var server = await AddAsync(new { name = "Graph", url = FakeMcpServer.Url, auth = "Microsoft" });
        Assert.Equal("ready", server.Status);
        Assert.Equal(("echo: from graph", false), await Call("graph__echo", new { text = "from graph" }));
        Assert.All(_tools.Authorizations, a => Assert.Equal("Bearer at-1", a));
    }

    [Fact]
    public async Task Hosted_servers_are_validated_and_unreachable_ones_report_why()
    {
        async Task<string> Rejected(object server)
        {
            var response = await _app.Send(HttpMethod.Post, "/api/v1/mcp-servers", _cookie, body: server);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            return await response.Content.ReadAsStringAsync();
        }
        Assert.Contains("only run when SixthSense runs on your computer", await Rejected(new { name = "Local", transport = "Stdio", command = "npx" }));
        Assert.Contains("Use an https:// URL", await Rejected(new { name = "Plain", url = "http://tools.test/mcp" }));
        Assert.Contains("can't be used as a header", await Rejected(new { name = "Bad", url = FakeMcpServer.Url, auth = "Headers", headers = new Dictionary<string, string> { ["Host"] = "x" } }));
        await AddAsync(new { name = "Dup", url = FakeMcpServer.Url });
        Assert.Contains("already a server", await Rejected(new { name = "Dup", id = "dup", url = FakeMcpServer.Url }));

        // Without the header it needs, the server refuses: the error is kept and shown, and agents get it as a tool error.
        _tools.RequiredBearer = "secret-1";
        var broken = await (await _app.Send(HttpMethod.Post, "/api/v1/mcp-servers/dup/refresh", _cookie)).Content.ReadFromJsonAsync<McpServerView>(Json);
        Assert.Equal("error", broken!.Status);
        Assert.Contains("Couldn't reach Dup", broken.LastError);
        var call = await Call("call_mcp_tool", new { server = "dup", tool = "echo", arguments = new { text = "x" } });
        Assert.True(call.IsError);
        Assert.Contains("not working right now", (await Call("list_mcp_servers", new { })).Text);
    }

    [Fact]
    public async Task Locally_a_server_can_be_a_command_SixthSense_starts()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sixthsense-gateway-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        await using var local = AppFactory.CreateWeb(Path.Combine(dir, "local.db"), null, false, [], b =>
        {
            b.WebHost.UseTestServer();
            b.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Connectors:File"] = Path.Combine(dir, "connections.db"),
                ["Connectors:KeysDir"] = Path.Combine(dir, "keys"),
                ["Ai:Embeddings:Provider"] = "None",
            });
        });
        await local.StartAsync();
        var http = local.GetTestClient();

        // The command: another SixthSense, as an MCP server over stdio (`sixthsense mcp other.db`), configured through its environment.
        var response = await http.PostAsJsonAsync("/api/v1/mcp-servers", new
        {
            name = "Other SixthSense",
            transport = "Stdio",
            command = SixthSenseExecutable(),
            args = new[] { "mcp", Path.Combine(dir, "other.db") },
            env = new Dictionary<string, string>
            {
                ["SIXTHSENSE_Connectors__File"] = Path.Combine(dir, "other-connections.db"),
                ["SIXTHSENSE_Connectors__KeysDir"] = Path.Combine(dir, "other-keys"),
                ["SIXTHSENSE_Ai__Embeddings__Provider"] = "None",
            },
        });
        var server = (await response.Content.ReadFromJsonAsync<McpServerView>(Json))!;
        Assert.True(server.Status == "ready", server.LastError);
        Assert.Equal(["SIXTHSENSE_Ai__Embeddings__Provider", "SIXTHSENSE_Connectors__File", "SIXTHSENSE_Connectors__KeysDir"], server.EnvNames.Order());
        Assert.Contains(server.Tools, t => t.ExposedAs == "other-sixthsense__remember");

        var call = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "other-sixthsense__remember", arguments = new { title = "Via the gateway", content = "Hello" } } }),
        };
        call.Headers.Accept.ParseAdd("application/json");
        call.Headers.Accept.ParseAdd("text/event-stream");
        var body = await (await http.SendAsync(call)).Content.ReadAsStringAsync();
        var result = JsonNode.Parse(body.Split('\n').First(l => l.StartsWith("data: "))[6..])!["result"]!;
        Assert.Contains("Saved note 'Via the gateway'", result["content"]![0]!["text"]!.GetValue<string>());
        await local.StopAsync();
        try { Directory.Delete(dir, true); } catch { /* the child may still hold files */ }
    }

    /// <summary>The API project's own build of the executable (the copy next to the tests can't start on its own).</summary>
    private static string SixthSenseExecutable()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "SixthSense.slnx"))) root = root.Parent;
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name; // bin/<configuration>/net10.0
        var name = OperatingSystem.IsWindows() ? "sixthsense.exe" : "sixthsense";
        var bin = Path.Combine(root?.FullName ?? throw new InvalidOperationException("Repository root not found."), "src", "api", "bin", configuration);
        return Directory.EnumerateFiles(bin, name, SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
               ?? throw new InvalidOperationException($"No {name} under {bin}.");
    }

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("2606:4700:4700::1111", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.20.0.1", false)]
    [InlineData("192.168.1.10", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("0.0.0.0", false)]
    public void Only_public_addresses_count_as_public(string address, bool expected) =>
        Assert.Equal(expected, GatewayNetwork.IsPublic(IPAddress.Parse(address)));

    [Fact]
    public async Task The_hosted_network_guard_refuses_private_addresses_before_connecting()
    {
        using var client = new HttpClient(GatewayNetwork.CreateHandler(allowPrivateNetworks: false));
        var e = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("http://127.0.0.1:9/mcp"));
        Assert.Contains("private network", e.Message);
        var localhost = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("http://localhost:9/mcp"));
        Assert.Contains("private network", localhost.Message);
    }
}
