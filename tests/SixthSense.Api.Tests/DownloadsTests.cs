using System.Net;

namespace SixthSense.Api.Tests;

public sealed class DownloadsTests
{
    [Fact]
    public async Task Uploaded_builds_are_served_to_anyone()
    {
        await using var app = await HostedApp.StartAsync();
        var dir = Path.Combine(app.Directory, "downloads");
        // The folder exists from startup, so a release uploaded later is served without a restart.
        Assert.True(Directory.Exists(dir));
        await File.WriteAllTextAsync(Path.Combine(dir, "latest.json"), """{ "version": "1.0.0", "files": [] }""");
        await File.WriteAllBytesAsync(Path.Combine(dir, "sixthsense-desktop-v1.0.0-win-x64.zip"), [0x50, 0x4b, 3, 4]);

        var manifest = await app.Get("/downloads/latest.json");
        Assert.Equal(HttpStatusCode.OK, manifest.StatusCode);
        Assert.Equal("application/json", manifest.Content.Headers.ContentType?.MediaType);
        Assert.True(manifest.Headers.CacheControl?.NoCache);

        var archive = await app.Get("/downloads/sixthsense-desktop-v1.0.0-win-x64.zip");
        Assert.Equal(HttpStatusCode.OK, archive.StatusCode);
        Assert.Equal([0x50, 0x4b, 3, 4], await archive.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Nothing_outside_the_downloads_folder_is_served()
    {
        await using var app = await HostedApp.StartAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get("/downloads/missing.zip")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.Get("/downloads/..%2Fusers.db")).StatusCode);
    }
}
