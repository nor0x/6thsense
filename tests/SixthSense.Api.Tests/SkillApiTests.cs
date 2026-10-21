using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using SixthSense.Core.Skills;
using SixthSense.Core.Storage;
using SixthSense.Endpoints;
using SixthSense.Hosting;
using SixthSense.Mcp;

namespace SixthSense.Api.Tests;

public sealed class SkillApiTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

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

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, object? body = null, string? cookie = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Add(HostedAuth.CsrfHeader, "sixthsense");
        request.Headers.Add("Cookie", cookie ?? _cookie);
        return await _app.Client.SendAsync(request);
    }

    /// <summary>Calls an MCP tool with the API key; returns the result's JSON, unescaped so texts can be matched.</summary>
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
        return JsonNode.Parse(json)!["result"]!.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    private static async Task<T> Read<T>(HttpResponseMessage r) => (await r.Content.ReadFromJsonAsync<T>(Web))!;

    [Fact]
    public async Task Rest_api_creates_renames_reads_zips_and_deletes_skills()
    {
        var created = await Send(HttpMethod.Post, "/api/v1/skills", new
        {
            name = "release-notes",
            description = "Writes release notes from merged PRs. Use when the user asks for a changelog.",
            instructions = "# Release notes\n\nRun scripts/collect.sh first.",
            files = new[] { new { path = "scripts/collect.sh", content = "git log --oneline" } },
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var detail = await Read<SkillDetail>(created);
        Assert.StartsWith("---\nname: release-notes\ndescription: Writes release notes", detail.SkillMd);

        var conflict = await Send(HttpMethod.Post, "/api/v1/skills", new { name = "release-notes", description = "Again." });
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        var invalid = await Send(HttpMethod.Post, "/api/v1/skills", new { name = "Release Notes", description = "Bad name." });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("not valid", await invalid.Content.ReadAsStringAsync());

        var renamed = await Read<SkillDetail>(await Send(HttpMethod.Put, "/api/v1/skills/release-notes", new
        {
            name = "changelog",
            files = new[] { new { path = "assets/template.md", content = "## {version}" } },
        }));
        Assert.Equal("changelog", renamed.Skill.Name);
        Assert.Contains("Run scripts/collect.sh first.", renamed.SkillMd);
        Assert.Equal(["SKILL.md", "assets/template.md", "scripts/collect.sh"], renamed.Files.Select(f => f.Path));
        Assert.Equal(HttpStatusCode.NotFound, (await _app.Get("/api/v1/skills/release-notes", _cookie)).StatusCode);

        var list = await Read<List<SkillSummary>>(await _app.Get("/api/v1/skills", _cookie));
        Assert.Equal("changelog", Assert.Single(list).Name);

        var file = await _app.Get("/api/v1/skills/changelog/files/scripts/collect.sh?inline=true", _cookie);
        Assert.Equal("git log --oneline", await file.Content.ReadAsStringAsync());
        Assert.Equal("text/plain", file.Content.Headers.ContentType!.MediaType);
        Assert.Equal("sandbox", file.Headers.GetValues("Content-Security-Policy").Single());

        using (var zip = new ZipArchive(await (await _app.Get("/api/v1/skills/changelog/download", _cookie)).Content.ReadAsStreamAsync()))
            Assert.Equal(["changelog/SKILL.md", "changelog/assets/template.md", "changelog/scripts/collect.sh"], zip.Entries.Select(e => e.FullName));
        using (var zip = new ZipArchive(await (await _app.Get("/api/v1/export/skills", _cookie)).Content.ReadAsStreamAsync()))
            Assert.Contains("changelog/SKILL.md", zip.Entries.Select(e => e.FullName));

        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, "/api/v1/skills/changelog")).StatusCode);
        Assert.Empty(await Read<List<SkillSummary>>(await _app.Get("/api/v1/skills", _cookie)));
    }

    [Fact]
    public async Task Import_takes_zips_and_folders_and_only_replaces_when_asked()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            void Add(string path, string text) { using var w = new StreamWriter(zip.CreateEntry(path).Open()); w.Write(text); }
            Add("my-skills/alpha/SKILL.md", "---\nname: alpha\ndescription: First. Use for alpha things.\n---\nAlpha");
            Add("my-skills/beta/SKILL.md", "---\nname: beta\ndescription: Second.\n---\nBeta");
            Add("my-skills/beta/references/notes.md", "# Notes");
        }

        async Task<List<SkillImportResult>> Import(HttpContent file, string fileName, bool replace = false, string? relativePath = null)
        {
            var form = new MultipartFormDataContent { { file, "files", fileName } };
            if (relativePath is not null) form.Add(new StringContent(relativePath), "paths");
            var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/skills/import?replace={replace}") { Content = form };
            request.Headers.Add(HostedAuth.CsrfHeader, "sixthsense");
            request.Headers.Add("Cookie", _cookie);
            var response = await _app.Client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            return await Read<List<SkillImportResult>>(response);
        }

        var first = await Import(new ByteArrayContent(ms.ToArray()), "skills.zip");
        Assert.Equal(["alpha", "beta"], first.Select(r => r.Name));
        Assert.All(first, r => Assert.Null(r.Error));

        // A file from a dropped folder: its relative path says which skill it belongs to.
        var md = "---\nname: alpha\ndescription: Changed.\n---\nNew";
        var again = Assert.Single(await Import(new StringContent(md), "SKILL.md", relativePath: "alpha/SKILL.md"));
        Assert.Contains("already exists", again.Error);
        var replaced = Assert.Single(await Import(new StringContent(md), "SKILL.md", replace: true, relativePath: "alpha/SKILL.md"));
        Assert.True(replaced.Replaced);
        Assert.Equal("Changed.", (await Read<SkillDetail>(await _app.Get("/api/v1/skills/alpha", _cookie))).Skill.Description);

        var none = new MultipartFormDataContent { { new StringContent("hello"), "files", "readme.txt" } };
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/skills/import") { Content = none };
        request.Headers.Add(HostedAuth.CsrfHeader, "sixthsense");
        request.Headers.Add("Cookie", _cookie);
        Assert.Equal(HttpStatusCode.BadRequest, (await _app.Client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Agents_manage_skills_over_mcp_and_download_them_with_install_instructions()
    {
        Assert.Contains("no skills in SixthSense yet", await CallTool("list_skills", new { }));

        var saved = await CallTool("save_skill", new
        {
            name = "pdf-tools",
            description = "Extracts text from PDFs. Use when the user mentions PDFs.",
            instructions = "# PDF tools\n\nRun scripts/extract.py <file>.",
            files = new object[]
            {
                new { path = "scripts/extract.py", content = "print('text')" },
                new { path = "assets/icon.png", contentBase64 = Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47, 0, 0, 1]) },
            },
        });
        Assert.Contains("Created skill 'pdf-tools' (3 files", saved);

        Assert.Contains("Could not save the skill: Skill name 'PDF' is not valid", await CallTool("save_skill", new { name = "PDF", description = "x", instructions = "y" }));

        var updated = await CallTool("save_skill", new { name = "pdf-tools", description = "Extracts text and tables from PDFs.", deleteFiles = new[] { "assets/icon.png" } });
        Assert.Contains("Updated skill 'pdf-tools' (2 files", updated);

        var list = await CallTool("list_skills", new { });
        Assert.Contains("**pdf-tools** — Extracts text and tables from PDFs. (2 files", list);

        var skill = await CallTool("get_skill", new { name = "pdf-tools" });
        Assert.Contains("<skill name=\\\"pdf-tools\\\"", skill);
        Assert.Contains("Run scripts/extract.py <file>.", skill);
        Assert.Contains("scripts/extract.py</file>", skill);
        Assert.Contains("print('text')", await CallTool("get_skill", new { name = "pdf-tools", file = "scripts/extract.py" }));

        var download = await CallTool("download_skills", new { });
        Assert.Contains("1 skill from SixthSense", download);
        Assert.Contains(".agents/skills/", download);
        Assert.Contains("ask them before writing", download);
        Assert.Contains("<file path=\\\"pdf-tools/SKILL.md\\\">\\n---\\nname: pdf-tools", download);
        Assert.Contains("<file path=\\\"pdf-tools/scripts/extract.py\\\">\\nprint('text')", download);

        Assert.Contains("only available when SixthSense runs locally", await CallTool("download_skills", new { saveTo = "/tmp/skills" }));
        Assert.Contains("No skill named 'nope'", await CallTool("download_skills", new { skills = new[] { "nope" } }));

        Assert.Contains("Renamed 'pdf-tools' to skill 'pdf'", await CallTool("save_skill", new { name = "pdf-tools", newName = "pdf" }));
        Assert.Contains("Deleted skill 'pdf'.", await CallTool("delete_skill", new { name = "pdf" }));
        Assert.Empty(await Read<List<SkillSummary>>(await _app.Get("/api/v1/skills", _cookie)));

        // The activity log shows what the agent did, without the file contents.
        var activity = await (await _app.Get("/api/v1/activity?kind=mcp", _cookie)).Content.ReadAsStringAsync();
        Assert.Contains("save_skill", activity);
        Assert.Contains("<base64, ", activity);
        Assert.DoesNotContain(Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47, 0, 0, 1]), activity);
    }

    [Fact]
    public async Task Rest_calls_with_an_api_key_log_file_contents_as_their_size()
    {
        var bytes = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 };
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/skills")
        {
            // A buffered body, so it has a Content-Length like real clients send (the log only reads bodies of known size).
            Content = new StringContent(JsonSerializer.Serialize(new { name = "logged", description = "Logged.", files = new[] { new { path = "assets/x.bin", contentBase64 = Convert.ToBase64String(bytes) } } }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new("Bearer", _key);
        Assert.Equal(HttpStatusCode.Created, (await _app.Client.SendAsync(request)).StatusCode);

        var activity = await (await _app.Get("/api/v1/activity?kind=api", _cookie)).Content.ReadAsStringAsync();
        Assert.Contains("<base64, 9 bytes>", activity);
        Assert.Contains("assets/x.bin", activity);
        Assert.DoesNotContain(Convert.ToBase64String(bytes), activity);
    }

    [Fact]
    public async Task Skills_belong_to_one_user()
    {
        await Send(HttpMethod.Post, "/api/v1/skills", new { name = "mine", description = "Only mine." });
        var other = await _app.SignInAsync("grace@example.com");
        Assert.Empty(await Read<List<SkillSummary>>(await _app.Get("/api/v1/skills", other)));
        Assert.Equal(HttpStatusCode.NotFound, (await _app.Get("/api/v1/skills/mine", other)).StatusCode);
    }

    [Fact]
    public async Task Locally_skills_are_uploaded_from_and_installed_into_folders()
    {
        var dir = Path.Combine(_app.Directory, "local");
        var options = Options.Create(new StorageOptions { LocalFile = Path.Combine(dir, "k.db") });
        await using var registry = new KnowledgeFileRegistry(options);
        var tools = new SkillTools(new CurrentKnowledge(new LocalUserContext(), registry), options);

        var source = Path.Combine(dir, "source", "lint-fix");
        Directory.CreateDirectory(Path.Combine(source, "scripts"));
        await File.WriteAllTextAsync(Path.Combine(source, "SKILL.md"), "---\nname: lint-fix\ndescription: Fixes lint errors.\n---\nRun scripts/fix.sh");
        await File.WriteAllTextAsync(Path.Combine(source, "scripts", "fix.sh"), "eslint --fix .");
        Assert.Contains("Added skill 'lint-fix'", await tools.SaveSkill(path: Path.Combine(dir, "source")));

        var target = Path.Combine(dir, "home", ".agents", "skills");
        var first = Text(await tools.DownloadSkills(saveTo: target));
        Assert.Contains("lint-fix: 2 files written", first);
        Assert.Equal("eslint --fix .", await File.ReadAllTextAsync(Path.Combine(target, "lint-fix", "scripts", "fix.sh")));
        if (!OperatingSystem.IsWindows())
            Assert.True(File.GetUnixFileMode(Path.Combine(target, "lint-fix", "scripts", "fix.sh")).HasFlag(UnixFileMode.UserExecute));

        // A local edit isn't overwritten without asking.
        await File.WriteAllTextAsync(Path.Combine(target, "lint-fix", "scripts", "fix.sh"), "edited");
        Assert.Contains("skipped", Text(await tools.DownloadSkills(saveTo: target)));
        Assert.Equal("edited", await File.ReadAllTextAsync(Path.Combine(target, "lint-fix", "scripts", "fix.sh")));
        Assert.Contains("2 files written", Text(await tools.DownloadSkills(saveTo: target, overwrite: true)));
        Assert.Equal("eslint --fix .", await File.ReadAllTextAsync(Path.Combine(target, "lint-fix", "scripts", "fix.sh")));

        static string Text(CallToolResult r) => string.Join("\n", r.Content.OfType<TextContentBlock>().Select(b => b.Text));
    }
}
