using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SixthSense.Core.Ingest;
using SixthSense.Core.Model;
using SixthSense.Endpoints;

namespace SixthSense.Api.Tests;

public sealed class FileApiTests : IAsyncLifetime
{
    // 1×1 transparent PNG
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    private HostedApp _app = null!;
    private string _cookie = null!;
    private string _key = null!;

    public async Task InitializeAsync()
    {
        _app = await HostedApp.StartAsync();
        _cookie = await _app.SignInAsync("ada@example.com");
        _key = (await (await _app.Post("/api/v1/keys", new { label = "agent" }, _cookie)).Content.ReadFromJsonAsync<CreatedKey>())!.ApiKey;
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    /// <summary>Calls an MCP tool; returns its result as unescaped JSON, so texts and base64 data can be matched.</summary>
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
        var result = JsonNode.Parse(json)!["result"]!;
        return result.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    private async Task<ImportResult> UploadAsync(string name, byte[] content, string? description = null)
    {
        var form = new MultipartFormDataContent { { new ByteArrayContent(content), "files", name } };
        if (description is not null) form.Add(new StringContent(description), "description");
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/notes/import") { Content = form };
        request.Headers.Authorization = new("Bearer", _key);
        var response = await _app.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var result = Assert.Single((await response.Content.ReadFromJsonAsync<List<ImportResult>>())!);
        Assert.Null(result.Error);
        return result;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new("Bearer", _key);
        return await _app.Client.SendAsync(request);
    }

    [Fact]
    public async Task Get_file_returns_images_so_agents_can_see_them()
    {
        var imported = await CallTool("import_file", new { fileName = "dot.png", contentBase64 = Convert.ToBase64String(Png), description = "A single pixel." });
        Assert.Contains("Imported 'dot.png'", imported);

        var result = await CallTool("get_file", new { file = "dot.png" });
        Assert.Contains("\"type\":\"image\"", result);
        Assert.Contains("\"mimeType\":\"image/png\"", result);
        Assert.Contains(Convert.ToBase64String(Png), result);
        Assert.Contains("dot.png — image/png", result);

        var note = await CallTool("read_note", new { note = "dot.png" });
        Assert.Contains("file_type: image/png", note);
        Assert.Contains("A single pixel.", note);
        Assert.Contains("described by an agent", note);
    }

    [Fact]
    public async Task Get_file_embeds_other_files_and_only_saves_to_disk_locally()
    {
        var html = "<html><body><h1>Report</h1><p>All good.</p></body></html>"u8.ToArray();
        await CallTool("import_file", new { fileName = "report.html", contentBase64 = Convert.ToBase64String(html) });

        var result = await CallTool("get_file", new { file = "report.html" });
        Assert.Contains("\"type\":\"resource\"", result);
        Assert.Contains("\"mimeType\":\"text/html\"", result);
        Assert.Contains(Convert.ToBase64String(html), result);

        var save = await CallTool("get_file", new { file = "report.html", saveTo = Path.GetTempPath() });
        Assert.Contains("\"isError\":true", save);
        Assert.Contains("only available when SixthSense runs locally", save);

        Assert.Contains("\"isError\":true", await CallTool("get_file", new { file = "nothing.pdf" }));
    }

    [Fact]
    public async Task Uploaded_html_is_shown_inline_only_in_a_sandbox()
    {
        var r = await UploadAsync("page.html", "<html><script>alert(document.cookie)</script><p>Hi</p></html>"u8.ToArray());

        var inline = await _app.Get($"/api/v1/notes/{r.NoteId}/file?inline=true", bearer: _key);
        inline.EnsureSuccessStatusCode();
        Assert.Equal("sandbox allow-scripts", inline.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", inline.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("inline", inline.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("text/html", inline.Content.Headers.ContentType!.MediaType);

        var download = await _app.Get($"/api/v1/notes/{r.NoteId}/file", bearer: _key);
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("sandbox allow-scripts", download.Headers.GetValues("Content-Security-Policy").Single());

        // Images are not scriptable: no sandbox needed.
        var png = await UploadAsync("dot.png", Png);
        var image = await _app.Get($"/api/v1/notes/{png.NoteId}/file?inline=true", bearer: _key);
        Assert.False(image.Headers.Contains("Content-Security-Policy"));
    }

    [Fact]
    public async Task Describe_queues_a_file_for_the_vision_model_and_editing_the_text_keeps_it()
    {
        var page = await UploadAsync("page.html", "<html><p>Hello there</p></html>"u8.ToArray());
        var note = (await (await SendAsync(HttpMethod.Get, $"/api/v1/notes/{page.NoteId}")).Content.ReadFromJsonAsync<Note>())!;
        Assert.Equal(new NoteFile("page.html", "text/html", 31, false, "text"), note.File);

        var describe = await SendAsync(HttpMethod.Post, $"/api/v1/notes/{page.NoteId}/describe");
        Assert.Equal(HttpStatusCode.OK, describe.StatusCode);
        Assert.True((await describe.Content.ReadFromJsonAsync<Note>())!.File!.ExtractionPending);

        // Text the user writes is theirs: the vision model won't replace it.
        var patched = await SendAsync(HttpMethod.Patch, $"/api/v1/notes/{page.NoteId}", new { markdown = "# My own notes" });
        Assert.False((await patched.Content.ReadFromJsonAsync<Note>())!.File!.ExtractionPending);

        var md = (await (await SendAsync(HttpMethod.Post, "/api/v1/notes", new { title = "Plain", markdown = "text" })).Content.ReadFromJsonAsync<Note>())!;
        Assert.Null(md.File);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Post, $"/api/v1/notes/{md.Id}/describe")).StatusCode);
    }

    [Fact]
    public async Task Rest_import_takes_a_description()
    {
        var r = await UploadAsync("chart.png", Png, "# Revenue chart\nRevenue by quarter, rising from 1.2M to 2M.");
        Assert.Equal("Revenue chart", r.Title);
        var note = (await (await SendAsync(HttpMethod.Get, $"/api/v1/notes/{r.NoteId}")).Content.ReadFromJsonAsync<Note>())!;
        Assert.Contains("rising from 1.2M to 2M", note.Markdown);
        Assert.Equal("agent", note.File!.ExtractedBy);
        Assert.Equal(Encoding.UTF8.GetString(Png), Encoding.UTF8.GetString(await (await _app.Get($"/api/v1/notes/{r.NoteId}/file", bearer: _key)).Content.ReadAsByteArrayAsync()));
    }
}
