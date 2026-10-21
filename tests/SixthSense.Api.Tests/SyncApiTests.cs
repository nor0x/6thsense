using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using SixthSense.Core.Views;
using SixthSense.Endpoints;
using SixthSense.Hosting;

namespace SixthSense.Api.Tests;

public sealed class SyncApiTests : IAsyncLifetime
{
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
        var request = new HttpRequestMessage(method, "/api/v1/sync" + path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
        return _app.Client.SendAsync(request);
    }

    private async Task<SyncTree> TreeAsync() => (await (await Send(HttpMethod.Get, "/tree")).Content.ReadFromJsonAsync<SyncTree>())!;

    private async Task<SyncItem> UploadAsync(string name, string text, string? hint = null)
    {
        var form = new MultipartFormDataContent { { new ByteArrayContent(Encoding.UTF8.GetBytes(text)), "file", name } };
        if (hint is not null) form.Add(new StringContent(hint), "hint");
        form.Add(new StringContent(Guid.NewGuid().ToString()), "clientId");
        var response = await Send(HttpMethod.Post, "/items", form);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<SyncItem>())!;
    }

    private async Task<SyncItem> WaitUntilReadyAsync(string id)
    {
        for (var i = 0; i < 100; i++)
        {
            var item = (await TreeAsync()).Items.Single(x => x.Id == id);
            if (item.State != "processing") return item;
            await Task.Delay(100);
        }
        throw new TimeoutException("Item stayed in processing.");
    }

    [Fact]
    public async Task Sync_requires_authentication()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Get("/api/v1/sync/tree")).StatusCode);
    }

    [Fact]
    public async Task Dropped_files_are_analyzed_then_filed_and_never_live_at_the_root()
    {
        var item = await UploadAsync("report.pdf", "not really a pdf", hint: "Work/report.pdf");
        Assert.Equal(FileTree.InboxId, item.ParentId);
        Assert.Equal("processing", item.State);
        Assert.Equal("report.pdf", item.Name);

        var ready = await WaitUntilReadyAsync(item.Id);
        Assert.Equal(FileTree.UnsortedId, ready.ParentId); // no AI configured → nothing to place it with
        var tree = await TreeAsync();
        Assert.DoesNotContain(tree.Items, i => i.Kind == FileTree.File && i.ParentId == FileTree.RootId);

        var content = await Send(HttpMethod.Get, $"/items/{item.Id}/content");
        Assert.Equal("not really a pdf", await content.Content.ReadAsStringAsync());
        Assert.Equal("application/pdf", content.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Moving_renaming_and_deleting_follow_file_system_rules()
    {
        var file = await WaitUntilReadyAsync((await UploadAsync("notes.md", "# Notes\nhello")).Id);

        var created = await Send(HttpMethod.Post, "/folders", JsonContent.Create(new SyncNewFolder(FileTree.RootId, "Projects")));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var folder = (await created.Content.ReadFromJsonAsync<SyncItem>())!;

        // Dropping a file on the root files it again instead of keeping it there.
        var toRoot = await Send(HttpMethod.Patch, $"/items/{file.Id}", JsonContent.Create(new SyncPatch(FileTree.RootId, null)));
        toRoot.EnsureSuccessStatusCode();
        Assert.Equal(FileTree.UnsortedId, (await toRoot.Content.ReadFromJsonAsync<SyncItem>())!.ParentId);

        var moved = await Send(HttpMethod.Patch, $"/items/{file.Id}", JsonContent.Create(new SyncPatch(folder.Id, "Hello.md")));
        moved.EnsureSuccessStatusCode();
        var movedItem = (await moved.Content.ReadFromJsonAsync<SyncItem>())!;
        Assert.Equal(folder.Id, movedItem.ParentId);
        Assert.Equal("Hello.md", movedItem.Name);

        // Renaming a user folder carries its files along.
        var renamed = await Send(HttpMethod.Patch, $"/items/{folder.Id}", JsonContent.Create(new SyncPatch(null, "Work")));
        renamed.EnsureSuccessStatusCode();
        var work = (await renamed.Content.ReadFromJsonAsync<SyncItem>())!;
        Assert.Equal(work.Id, (await TreeAsync()).Items.Single(i => i.Id == file.Id).ParentId);

        // Editing the file keeps it in place.
        var put = await Send(HttpMethod.Put, $"/items/{file.Id}/content",
            new MultipartFormDataContent { { new ByteArrayContent("# Notes\nchanged"u8.ToArray()), "file", "Hello.md" } });
        put.EnsureSuccessStatusCode();
        Assert.Contains("changed", await (await Send(HttpMethod.Get, $"/items/{file.Id}/content")).Content.ReadAsStringAsync());
        Assert.Equal(work.Id, (await TreeAsync()).Items.Single(i => i.Id == file.Id).ParentId);

        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Delete, $"/items/{work.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, $"/items/{file.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, $"/items/{work.Id}")).StatusCode);
        Assert.DoesNotContain((await TreeAsync()).Items, i => i.Id == work.Id || i.Id == file.Id);
    }

    [Fact]
    public async Task Nested_folders_can_be_renamed_and_deleted_by_their_escaped_id()
    {
        var outer = (await (await Send(HttpMethod.Post, "/folders", JsonContent.Create(new { parentId = FileTree.RootId, name = "Trip" }))).Content.ReadFromJsonAsync<SyncItem>())!;
        var inner = (await (await Send(HttpMethod.Post, "/folders", JsonContent.Create(new { parentId = outer.Id, name = "Receipts" }))).Content.ReadFromJsonAsync<SyncItem>())!;
        Assert.Contains('/', inner.Id);

        // Clients escape ids; "/" arrives as %2F, which ASP.NET Core leaves encoded.
        var renamed = await Send(HttpMethod.Patch, "/items/" + Uri.EscapeDataString(inner.Id), JsonContent.Create(new { name = "Bills" }));
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        var bills = (await renamed.Content.ReadFromJsonAsync<SyncItem>())!;
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, "/items/" + Uri.EscapeDataString(bills.Id))).StatusCode);
        Assert.DoesNotContain((await TreeAsync()).Items, i => i.Id == bills.Id);
    }

    [Fact]
    public async Task Tree_supports_etags_and_wait_reports_changes()
    {
        var tree = await TreeAsync();
        var conditional = new HttpRequestMessage(HttpMethod.Get, "/api/v1/sync/tree");
        conditional.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
        conditional.Headers.IfNoneMatch.Add(new EntityTagHeaderValue($"\"{tree.Version}\""));
        Assert.Equal(HttpStatusCode.NotModified, (await _app.Client.SendAsync(conditional)).StatusCode);

        var stale = await (await Send(HttpMethod.Get, "/wait?version=old")).Content.ReadFromJsonAsync<SyncWaitResponse>();
        Assert.True(stale!.Changed);

        var wait = Send(HttpMethod.Get, $"/wait?version={tree.Version}");
        await Task.Delay(200);
        Assert.False(wait.IsCompleted);
        await UploadAsync("a.txt", "hello");
        var result = await (await wait.WaitAsync(TimeSpan.FromSeconds(10))).Content.ReadFromJsonAsync<SyncWaitResponse>();
        Assert.True(result!.Changed);
        Assert.NotEqual(tree.Version, result.Version);
    }

    [Fact]
    public async Task Desktop_link_mints_a_key_for_the_loopback_app_from_a_browser_session_only()
    {
        var cookie = await _app.SignInAsync("ada@example.com");
        var body = new DesktopLinkRequest(49152, "0123456789abcdef0123", "Laptop");

        var response = await _app.Post("/api/v1/keys/desktop", body, cookie);
        response.EnsureSuccessStatusCode();
        var redirect = new Uri((await response.Content.ReadFromJsonAsync<DesktopLinkResponse>())!.Redirect);
        Assert.Equal("127.0.0.1", redirect.Host);
        Assert.Equal(49152, redirect.Port);
        var key = System.Web.HttpUtility.ParseQueryString(redirect.Query)["key"]!;
        Assert.Equal(HttpStatusCode.OK, (await _app.Get("/api/v1/sync/tree", bearer: key)).StatusCode);

        // An API key can't mint keys, and the port must be sane.
        var viaKey = new HttpRequestMessage(HttpMethod.Post, "/api/v1/keys/desktop") { Content = JsonContent.Create(body) };
        viaKey.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        Assert.NotEqual(HttpStatusCode.OK, (await _app.Client.SendAsync(viaKey)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _app.Post("/api/v1/keys/desktop", body with { Port = 80 }, cookie)).StatusCode);
    }
}
