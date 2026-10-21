using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using SixthSense.Core.Skills;
using SixthSense.Core.Views;
using SixthSense.Endpoints;

namespace SixthSense.Api.Tests;

/// <summary>The desktop folder's Skills: skills as folders that are synced both ways.</summary>
public sealed class SkillSyncTests : IAsyncLifetime
{
    private const string Md = "---\nname: {0}\ndescription: Does {0} things.\n---\n\n# {0}\n";

    private HostedApp _app = null!;
    private string _key = null!;

    public async Task InitializeAsync()
    {
        _app = await HostedApp.StartAsync();
        (_, _key) = _app.Users.Create("Ada", "ada@example.com");
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    private Task<HttpResponseMessage> Send(HttpMethod method, string path, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, path.StartsWith("/api") ? path : "/api/v1/sync" + path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
        return _app.Client.SendAsync(request);
    }

    private async Task<SyncTree> TreeAsync() => (await (await Send(HttpMethod.Get, "/tree")).Content.ReadFromJsonAsync<SyncTree>())!;

    private static MultipartFormDataContent File(string name, string text, string? hint = null)
    {
        var form = new MultipartFormDataContent { { new ByteArrayContent(Encoding.UTF8.GetBytes(text)), "file", name } };
        if (hint is not null) form.Add(new StringContent(hint), "hint");
        form.Add(new StringContent(Guid.NewGuid().ToString()), "clientId");
        return form;
    }

    private async Task<HttpResponseMessage> Upload(string hint, string text) => await Send(HttpMethod.Post, "/items", File(hint.Split('/')[^1], text, hint));

    private async Task CreateSkill(string name, params (string Path, string Text)[] files)
    {
        var response = await Send(HttpMethod.Post, "/api/v1/skills", JsonContent.Create(new
        {
            skillMd = string.Format(Md, name),
            files = files.Select(f => new { path = f.Path, content = f.Text }).ToArray(),
        }));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private static string PathOf(SyncTree tree, string id)
    {
        var items = tree.Items.ToDictionary(i => i.Id);
        var parts = new List<string>();
        for (var i = items[id]; i.Id != FileTree.RootId; i = items[i.ParentId!]) parts.Insert(0, i.Name);
        return string.Join('/', parts);
    }

    [Fact]
    public async Task Skills_show_up_as_folders_and_files_and_changes_wake_waiting_clients()
    {
        var empty = await TreeAsync();
        Assert.Equal(FileTree.RootId, empty.Items.Single(i => i.Id == FileTree.SkillsId).ParentId); // always there to drop into

        var wait = Send(HttpMethod.Get, $"/wait?version={empty.Version}");
        await CreateSkill("pdf", ("scripts/extract.py", "print(1)"));
        var woke = (await (await wait).Content.ReadFromJsonAsync<SyncWaitResponse>())!;
        Assert.True(woke.Changed);

        var tree = await TreeAsync();
        Assert.Equal("Skills/pdf", PathOf(tree, "skill:pdf"));
        Assert.Equal("Skills/pdf/scripts", PathOf(tree, "skill:pdf/scripts"));
        var script = tree.Items.Single(i => i.Id == "skillfile:pdf/scripts/extract.py");
        Assert.Equal("Skills/pdf/scripts/extract.py", PathOf(tree, script.Id));
        Assert.Equal(SixthSense.Core.Storage.KnowledgeStore.Sha256(Encoding.UTF8.GetBytes("print(1)")), script.ContentHash);
        Assert.Equal("print(1)", await (await Send(HttpMethod.Get, $"/items/{Uri.EscapeDataString(script.Id)}/content")).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_dropped_folder_is_a_draft_until_its_skill_md_arrives_then_a_skill()
    {
        // Files of a dropped folder arrive one by one, in any order.
        var script = await Upload("Skills/release-notes/scripts/collect.sh", "git log");
        Assert.Equal(HttpStatusCode.Created, script.StatusCode);
        Assert.Equal("skilldraftfile:release-notes/scripts/collect.sh", (await script.Content.ReadFromJsonAsync<SyncItem>())!.Id);
        var draft = (await TreeAsync()).Items.Single(i => i.Id == "skilldraft:release-notes");
        Assert.Equal("processing", draft.State);
        Assert.Contains("Waiting for a SKILL.md", draft.Error);

        // An invalid SKILL.md keeps it a draft, with the reason.
        Assert.Equal(HttpStatusCode.Created, (await Upload("Skills/release-notes/SKILL.md", "---\nname: Release Notes\ndescription: x\n---\n")).StatusCode);
        draft = (await TreeAsync()).Items.Single(i => i.Id == "skilldraft:release-notes");
        Assert.Equal("error", draft.State);
        Assert.Contains("not valid", draft.Error);

        // Fixed in place (an edit of the draft's file): now it's a skill, at the same path, with every file.
        var md = await Send(HttpMethod.Put, "/items/" + Uri.EscapeDataString("skilldraftfile:release-notes/SKILL.md") + "/content", File("SKILL.md", string.Format(Md, "release-notes")));
        Assert.Equal(HttpStatusCode.OK, md.StatusCode);
        Assert.Equal("skillfile:release-notes/SKILL.md", (await md.Content.ReadFromJsonAsync<SyncItem>())!.Id);
        var tree = await TreeAsync();
        Assert.DoesNotContain(tree.Items, i => i.Id.StartsWith("skilldraft", StringComparison.Ordinal));
        Assert.Equal("Skills/release-notes/scripts/collect.sh", PathOf(tree, "skillfile:release-notes/scripts/collect.sh"));
        var skill = (await (await Send(HttpMethod.Get, "/api/v1/skills/release-notes")).Content.ReadFromJsonAsync<SkillDetail>())!;
        Assert.Equal(["SKILL.md", "scripts/collect.sh"], skill.Files.Select(f => f.Path));
    }

    [Fact]
    public async Task Files_are_added_edited_moved_and_renamed_within_a_skill()
    {
        await CreateSkill("notes");
        Assert.Equal(HttpStatusCode.Created, (await Upload("Skills/notes/references/a.md", "# A")).StatusCode);

        var edited = await Send(HttpMethod.Put, "/items/" + Uri.EscapeDataString("skillfile:notes/references/a.md") + "/content", File("a.md", "# A, edited"));
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        Assert.Equal("# A, edited", Encoding.UTF8.GetString((await (await Send(HttpMethod.Get, "/api/v1/skills/notes/files/references/a.md")).Content.ReadAsByteArrayAsync())));

        var invalid = await Send(HttpMethod.Put, "/items/" + Uri.EscapeDataString("skillfile:notes/SKILL.md") + "/content", File("SKILL.md", "no frontmatter"));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var moved = await Send(HttpMethod.Patch, "/items/" + Uri.EscapeDataString("skillfile:notes/references/a.md"), JsonContent.Create(new { parentId = "skill:notes", name = "b.md" }));
        Assert.Equal("skillfile:notes/b.md", (await moved.Content.ReadFromJsonAsync<SyncItem>())!.Id);
        var renamedDir = await Send(HttpMethod.Patch, "/items/" + Uri.EscapeDataString("skill:notes/references"), JsonContent.Create(new { name = "docs" }));
        Assert.Equal(HttpStatusCode.NotFound, renamedDir.StatusCode); // the folder went away with its last file

        // Out of the skill, or notes into Skills: refused, so Explorer / Finder put them back.
        await CreateSkill("other");
        var across = await Send(HttpMethod.Patch, "/items/" + Uri.EscapeDataString("skillfile:notes/b.md"), JsonContent.Create(new { parentId = "skill:other" }));
        Assert.Equal(HttpStatusCode.Conflict, across.StatusCode);
        var note = (await (await Upload("Inbox/plain.md", "# Plain")).Content.ReadFromJsonAsync<SyncItem>())!;
        var into = await Send(HttpMethod.Patch, "/items/" + Uri.EscapeDataString(note.Id), JsonContent.Create(new { parentId = "skill:other" }));
        Assert.Equal(HttpStatusCode.Conflict, into.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Upload("Skills/loose.md", "x")).StatusCode);
    }

    [Fact]
    public async Task Renaming_a_skill_folder_renames_the_skill()
    {
        await CreateSkill("old-name");
        var invalid = await Send(HttpMethod.Patch, "/items/skill:old-name", JsonContent.Create(new { name = "Old Name" }));
        Assert.Equal(HttpStatusCode.Conflict, invalid.StatusCode);

        var renamed = await Send(HttpMethod.Patch, "/items/skill:old-name", JsonContent.Create(new { name = "new-name" }));
        Assert.Equal("skill:new-name", (await renamed.Content.ReadFromJsonAsync<SyncItem>())!.Id);
        var skill = (await (await Send(HttpMethod.Get, "/api/v1/skills/new-name")).Content.ReadFromJsonAsync<SkillDetail>())!;
        Assert.StartsWith("---\nname: new-name\n", skill.SkillMd);
    }

    [Fact]
    public async Task Folders_and_deletes_follow_what_a_skill_can_hold()
    {
        var folder = await Send(HttpMethod.Post, "/folders", JsonContent.Create(new { parentId = FileTree.SkillsId, name = "New folder" }));
        Assert.Equal("skilldraft:New folder", (await folder.Content.ReadFromJsonAsync<SyncItem>())!.Id);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Patch, "/items/" + Uri.EscapeDataString("skilldraft:New folder"), JsonContent.Create(new { name = "draft" }))).StatusCode);
        Assert.Contains((await TreeAsync()).Items, i => i.Id == "skilldraft:draft");

        await CreateSkill("tools", ("scripts/a.sh", "a"), ("scripts/b.sh", "b"));
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, "/folders", JsonContent.Create(new { parentId = "skill:tools", name = "empty" }))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Delete, "/items/" + Uri.EscapeDataString("skillfile:tools/SKILL.md"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Delete, "/items/" + FileTree.SkillsId)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, "/items/" + Uri.EscapeDataString("skill:tools/scripts") + "?recursive=true")).StatusCode);
        Assert.DoesNotContain((await TreeAsync()).Items, i => i.Id.StartsWith("skillfile:tools/scripts/", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, "/items/skill:tools?recursive=true")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, "/items/skilldraft:draft?recursive=true")).StatusCode);

        var left = (await TreeAsync()).Items.Where(i => SkillSync.InSkills(i.Id)).Select(i => i.Id);
        Assert.Equal([FileTree.SkillsId], left);
    }
}
