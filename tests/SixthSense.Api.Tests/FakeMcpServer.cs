using System.ComponentModel;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace SixthSense.Api.Tests;

/// <summary>
/// Someone else's MCP server (built with the MCP SDK) on a TestServer, as a user would add to their gateway: a few tools,
/// optionally behind a bearer token, optionally with its own OAuth authorization server (discovery, dynamic client
/// registration, authorization code + PKCE).
/// </summary>
public sealed class FakeMcpServer : IAsyncDisposable
{
    public const string Origin = "https://tools.test";
    public const string Url = Origin + "/mcp";
    public const string Code = "auth-code";
    public const string IssuedToken = "tool-token";

    private readonly WebApplication _app;
    private readonly object _gate = new();

    /// <summary>When set, /mcp answers 401 to requests without <c>Authorization: Bearer &lt;this&gt;</c>.</summary>
    public string? RequiredBearer { get; set; }
    /// <summary>Advertise the OAuth authorization server in the 401 (MCP authorization).</summary>
    public bool OAuth { get; set; }
    /// <summary>Authorization headers of requests to /mcp.</summary>
    public List<string?> Authorizations { get; } = [];
    /// <summary>Redirect URIs clients registered with.</summary>
    public List<string> RegisteredRedirects { get; } = [];

    private FakeMcpServer(WebApplication app) => _app = app;

    public HttpMessageHandler CreateHandler() => _app.GetTestServer().CreateHandler();

    public static async Task<FakeMcpServer> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddMcpServer().WithHttpTransport(o => o.Stateless = true).WithTools<Tools>();
        var app = builder.Build();
        var fake = new FakeMcpServer(app);

        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/mcp"))
            {
                var auth = context.Request.Headers.Authorization.ToString();
                lock (fake._gate) fake.Authorizations.Add(auth.Length == 0 ? null : auth);
                if (fake.RequiredBearer is { } required && auth != "Bearer " + required)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    if (fake.OAuth) context.Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{Origin}/.well-known/oauth-protected-resource/mcp\"";
                    return;
                }
            }
            await next();
        });

        app.MapGet("/.well-known/oauth-protected-resource/mcp", () => Results.Json(new
        {
            resource = Url,
            authorization_servers = new[] { Origin },
            scopes_supported = new[] { "tools" },
        }));
        app.MapGet("/.well-known/oauth-authorization-server", () => Results.Json(new
        {
            issuer = Origin,
            authorization_endpoint = Origin + "/authorize",
            token_endpoint = Origin + "/token",
            registration_endpoint = Origin + "/register",
            response_types_supported = new[] { "code" },
            grant_types_supported = new[] { "authorization_code", "refresh_token" },
            code_challenge_methods_supported = new[] { "S256" },
            token_endpoint_auth_methods_supported = new[] { "none" },
        }));
        app.MapPost("/register", async (HttpRequest request) =>
        {
            var body = await JsonNode.ParseAsync(request.Body);
            var redirects = body?["redirect_uris"]?.AsArray().Select(r => r!.GetValue<string>()).ToList() ?? [];
            lock (fake._gate) fake.RegisteredRedirects.AddRange(redirects);
            return Results.Json(new
            {
                client_id = "registered-client",
                redirect_uris = redirects,
                grant_types = new[] { "authorization_code", "refresh_token" },
                response_types = new[] { "code" },
                token_endpoint_auth_method = "none",
            }, statusCode: StatusCodes.Status201Created);
        });
        app.MapPost("/token", async (HttpRequest request) =>
        {
            var form = await request.ReadFormAsync();
            var ok = form["grant_type"] == "authorization_code" ? form["code"] == Code && form["code_verifier"].ToString().Length > 0 : form["grant_type"] == "refresh_token";
            if (!ok) return Results.Json(new { error = "invalid_grant" }, statusCode: StatusCodes.Status400BadRequest);
            return Results.Json(new { access_token = IssuedToken, token_type = "Bearer", expires_in = 3600, refresh_token = "refresh-1" });
        });
        app.MapMcp("/mcp");
        await app.StartAsync();
        return fake;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    [McpServerToolType]
    public sealed class Tools
    {
        [McpServerTool(Name = "echo", ReadOnly = true), Description("Repeats the text.")]
        public static string Echo([Description("Text to repeat")] string text) => "echo: " + text;

        [McpServerTool(Name = "create_issue", Destructive = true), Description("Creates an issue.")]
        public static string CreateIssue(string title) => $"created issue '{title}'";

        [McpServerTool(Name = "a.tool.with.a.rather.long.name.that.does.not.fit.into.sixty.four.characters")]
        public static string Long() => "long";
    }
}
