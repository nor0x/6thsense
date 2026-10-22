using System.Diagnostics;
using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using SixthSense.Core;
using SixthSense.Core.Ingest;
using SixthSense.Core.Storage;
using SixthSense.Endpoints;
using SixthSense.Gateway;
using SixthSense.Mcp;

namespace SixthSense.Hosting;

public static class AppFactory
{
    public static string UserConfigFile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".sixthsense", "config.json");

    /// <summary>appsettings → ~/.sixthsense/config.json → sixthsense.json next to the knowledge file → SIXTHSENSE_* env vars.</summary>
    public static void AddSixthSenseConfiguration(this IConfigurationBuilder config, string? knowledgeFile)
    {
        config.AddJsonFile(UserConfigFile, optional: true, reloadOnChange: false);
        if (knowledgeFile is not null)
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(knowledgeFile))!;
            config.AddJsonFile(Path.Combine(dir, "sixthsense.json"), optional: true, reloadOnChange: false);
        }
        config.AddEnvironmentVariables("SIXTHSENSE_");
    }

    /// <param name="configure">Runs after configuration is loaded and before services are registered (used by tests).</param>
    public static WebApplication CreateWeb(string? localFile, int? port, bool open, string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Configuration.AddSixthSenseConfiguration(localFile);
        if (localFile is not null) builder.Configuration["Storage:LocalFile"] = Path.GetFullPath(localFile);
        var local = localFile is not null;

        if (local) builder.WebHost.UseUrls($"http://127.0.0.1:{port ?? 7070}");
        else if (port is not null) builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
        configure?.Invoke(builder);

        builder.Services.AddSixthSenseCore(builder.Configuration);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<CurrentKnowledge>();
        builder.Services.AddOpenApi();
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
        builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins("http://localhost:5173").AllowAnyHeader().AllowAnyMethod()));

        builder.AddConnectorHosting(local);
        builder.Services.AddGateway();
        builder.Services.AddMcpServer().WithHttpTransport(o => o.Stateless = true).WithTools<KnowledgeTools>().WithTools<SkillTools>().WithTools<ConnectorTools>()
            .WithGateway().WithActivityLog();

        if (local)
        {
            builder.Services.AddSingleton<IUserContext, LocalUserContext>();
        }
        else
        {
            builder.AddHostedAuth();
        }

        var app = builder.Build();
        if (app.Environment.IsDevelopment())
        {
            app.MapOpenApi();
            app.UseCors();
        }

        if (!local)
        {
            app.UseHostedAuth();
            app.UseApiActivity();
        }

        // X-Revision is the commit this build came from (Revision, written by the deploy workflow), so the deploy job can tell the new build from the old one.
        var revision = app.Configuration["Revision"];
        app.MapGet("/healthz", (HttpResponse response) =>
        {
            if (!string.IsNullOrEmpty(revision)) response.Headers["X-Revision"] = revision;
            return TypedResults.Ok("ok");
        }).AllowAnonymous();
        var api = app.MapKnowledgeApi();
        var activity = api.MapActivityApi();
        var connectorAccount = api.MapConnectorApi();
        var gateway = api.MapGatewayApi();
        var mcpEndpoint = app.MapMcp("/mcp");
        if (!local)
        {
            app.MapAuthApi();
            api.MapApiKeys();
            // An agent's key can't read or wipe its own trail.
            activity.RequireAuthorization(HostedAuth.SessionOnly);
            // Connecting and disconnecting services is for the user in the browser; agents (API keys) only read and save.
            connectorAccount.RequireAuthorization(HostedAuth.SessionOnly);
            // The user's MCP servers hold their credentials for other services: managed from the browser only. Agents use them through /mcp.
            gateway.RequireAuthorization(HostedAuth.SessionOnly);
            api.RequireAuthorization();
            mcpEndpoint.RequireAuthorization();
        }

        if (!local) MapDownloads(app);
        MapSpa(app, website: !local);

        if (local)
        {
            app.Lifetime.ApplicationStarted.Register(() =>
            {
                var url = $"http://127.0.0.1:{port ?? 7070}";
                app.Logger.LogInformation("SixthSense is serving {File} at {Url} (MCP: {Url}/mcp)", localFile, url, url);
                // Catch up on notes whose ingest is missing or outdated (e.g. after changing the embedding model).
                app.Services.GetRequiredService<IngestQueue>().EnqueueReindex(KnowledgeFileRegistry.LocalUser);
                if (open) OpenBrowser(url);
            });
        }
        return app;
    }

    /// <summary>
    /// /downloads serves the desktop and command-line builds that the release workflow uploads: archives with the version
    /// in their name, and latest.json, which lists them for the download page. The folder is created if it's missing, so
    /// the first upload is served without a restart.
    /// </summary>
    private static void MapDownloads(WebApplication app)
    {
        var dir = Path.GetFullPath(app.Services.GetRequiredService<IOptions<HostedOptions>>().Value.DownloadsDir);
        try { Directory.CreateDirectory(dir); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            app.Logger.LogWarning("The downloads folder {Dir} can't be created ({Error}), so /downloads is not served.", dir, e.Message);
            return;
        }
        var types = new FileExtensionContentTypeProvider();
        types.Mappings[".dmg"] = "application/x-apple-diskimage";
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(dir),
            RequestPath = "/downloads",
            ContentTypeProvider = types,
            // latest.json changes with every release; an archive keeps its content under its versioned name.
            OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl =
                ctx.File.Name == "latest.json" ? "no-cache" : "public, max-age=86400",
        });
    }

    /// <summary>
    /// The Svelte app is embedded into the assembly at build time (see SixthSense.csproj), together with the public
    /// website (home.html, download.html). With <paramref name="website"/> (hosted), signed-out visitors to / get the
    /// website, and everyone gets the download page at /download.
    /// </summary>
    private static void MapSpa(WebApplication app, bool website)
    {
        IFileProvider provider;
        try { provider = new ManifestEmbeddedFileProvider(Assembly.GetExecutingAssembly(), "spa"); }
        catch (InvalidOperationException)
        {
            app.MapGet("/", () => Results.Text("SixthSense API is running. The web app was not embedded in this build — run it via `npm run dev` in src/app/sixthsense.", "text/plain"));
            return;
        }
        if (!provider.GetFileInfo("index.html").Exists)
        {
            app.MapGet("/", () => Results.Text("SixthSense API is running. Build the web app (npm run build) to embed the UI.", "text/plain"));
            return;
        }

        if (website && provider.GetFileInfo("home.html").Exists)
        {
            app.Use(async (context, next) =>
            {
                if (context.Request.Path != "/")
                {
                    await next();
                    return;
                }
                // / is the website or the app depending on the session cookie: never reuse one for the other.
                context.Response.Headers.CacheControl = "no-cache";
                context.Response.Headers.Vary = "Cookie";
                if (!ServesWebsite(context.Request, context.User))
                {
                    await next();
                    return;
                }
                context.Response.ContentType = "text/html; charset=utf-8";
                await using var stream = provider.GetFileInfo("home.html").CreateReadStream();
                await stream.CopyToAsync(context.Response.Body);
            });
        }

        if (website && provider.GetFileInfo("download.html").Exists)
        {
            app.MapMethods("/download", [HttpMethods.Get, HttpMethods.Head], () =>
                Results.Stream(provider.GetFileInfo("download.html").CreateReadStream(), "text/html; charset=utf-8"));
        }

        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = provider });
        app.UseStaticFiles(new StaticFileOptions { FileProvider = provider });
        app.MapFallback(async context =>
        {
            if (context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/mcp")
                || context.Request.Path.StartsWithSegments("/downloads"))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            context.Response.ContentType = "text/html; charset=utf-8";
            await using var stream = provider.GetFileInfo("index.html").CreateReadStream();
            await stream.CopyToAsync(context.Response.Body);
        });
    }

    /// <summary>
    /// Whether a request for / gets the website rather than the app: only signed-out page views. Sign-in links (?login=)
    /// and the desktop app's sign-in (?desktop_port=) open the app, which shows the sign-in form; so does /login.
    /// </summary>
    internal static bool ServesWebsite(HttpRequest request, ClaimsPrincipal user) =>
        (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
        && request.Path == "/"
        && user.Identity?.IsAuthenticated != true
        && !request.Query.ContainsKey("login")
        && !request.Query.ContainsKey("desktop_port");

    private static void OpenBrowser(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { /* headless environment */ }
    }
}
