using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SixthSense.Hosting;

namespace SixthSense.Api.Tests;

/// <summary>Captures sent emails instead of delivering them.</summary>
public sealed class CapturingEmailSender : IEmailSender
{
    public List<EmailMessage> Sent { get; } = [];

    public Task SendAsync(EmailMessage message, CancellationToken ct)
    {
        lock (Sent) Sent.Add(message);
        return Task.CompletedTask;
    }

    public string LastToken() =>
        Regex.Match(Sent[^1].Text, @"\?login=([A-Za-z0-9_%-]+)").Groups[1].Value is { Length: > 0 } t
            ? Uri.UnescapeDataString(t)
            : throw new InvalidOperationException("No magic link in the last email.");
}

/// <summary>The real hosted app (<c>sixthsense host</c>) on a TestServer with storage in a temp directory.</summary>
public sealed class HostedApp : IAsyncDisposable
{
    public const string PublicUrl = "https://sixthsense.test";

    private readonly WebApplication _app;
    public string Directory { get; }
    public CapturingEmailSender Mail { get; }
    public HttpClient Client { get; }
    public UserDirectory Users => _app.Services.GetRequiredService<UserDirectory>();

    private HostedApp(WebApplication app, string directory, CapturingEmailSender mail)
    {
        _app = app;
        Directory = directory;
        Mail = mail;
        Client = app.GetTestClient();
    }

    /// <param name="configure">Extra settings and services (after the defaults, so they win).</param>
    public static async Task<HostedApp> StartAsync(Action<WebApplicationBuilder>? configure = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "sixthsense-api-tests", Guid.NewGuid().ToString("n"));
        var mail = new CapturingEmailSender();
        var web = AppFactory.CreateWeb(null, null, false, [], b =>
        {
            b.WebHost.UseTestServer();
            b.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:Root"] = Path.Combine(dir, "users"),
                ["Hosted:UsersFile"] = Path.Combine(dir, "users.db"),
                ["Hosted:KeysDir"] = Path.Combine(dir, "keys"),
                ["Hosted:DownloadsDir"] = Path.Combine(dir, "downloads"),
                ["Hosted:PublicUrl"] = PublicUrl,
                ["Email:Resend:ApiKey"] = "",
                ["Ai:Chat:ApiKey"] = "",
                ["Ai:Embeddings:ApiKey"] = "",
            });
            b.Services.AddSingleton<IEmailSender>(mail);
            configure?.Invoke(b);
        });
        await web.StartAsync();
        return new HostedApp(web, dir, mail);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { System.IO.Directory.Delete(Directory, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>Requests a link, follows it and returns the session cookie (<c>name=value</c>).</summary>
    public async Task<string> SignInAsync(string email)
    {
        var link = await Post("/api/auth/link", new { email });
        link.EnsureSuccessStatusCode();
        var verify = await Post("/api/auth/verify", new { token = Mail.LastToken() });
        verify.EnsureSuccessStatusCode();
        return verify.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]).Single(c => c.StartsWith("ss_session="));
    }

    public Task<HttpResponseMessage> Post(string path, object body, string? cookie = null, bool csrf = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        if (csrf) request.Headers.Add(HostedAuth.CsrfHeader, "sixthsense");
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        return Client.SendAsync(request);
    }

    public Task<HttpResponseMessage> Get(string path, string? cookie = null, string? bearer = null) => Send(HttpMethod.Get, path, cookie, bearer);

    public Task<HttpResponseMessage> Send(HttpMethod method, string path, string? cookie = null, string? bearer = null, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (method != HttpMethod.Get) request.Headers.Add(HostedAuth.CsrfHeader, "sixthsense");
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        if (bearer is not null) request.Headers.Authorization = new("Bearer", bearer);
        return Client.SendAsync(request);
    }
}
