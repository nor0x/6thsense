using System.Net;
using System.Net.Mail;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;
using SixthSense.Hosting;

namespace SixthSense.Endpoints;

public sealed record LinkRequest(string? Email);
public sealed record VerifyRequest(string? Token);
public sealed record CreateKeyRequest(string? Label);
public sealed record CreatedKey(string ApiKey, ApiKeyInfo Info);
public sealed record DesktopLinkRequest(int Port, string? State, string? Machine);
public sealed record DesktopLinkResponse(string Redirect);

/// <summary>Hosted mode: passwordless sign-in via emailed magic links, plus self-service API keys.</summary>
public static class AuthEndpoints
{
    private static readonly TimeSpan LinkLifetime = TimeSpan.FromMinutes(15);
    private const int LinksPerEmailPerHour = 5;

    public static void MapAuthApi(this IEndpointRouteBuilder app)
    {
        var auth = app.MapGroup("/api/auth").AllowAnonymous();

        // Always 202 for well-formed addresses, so the endpoint doesn't reveal who has an account.
        auth.MapPost("/link", async Task<Results<Accepted, BadRequest<string>, StatusCodeHttpResult>> (
            LinkRequest request, UserDirectory users, IEmailSender sender, IOptions<HostedOptions> hosted,
            IWebHostEnvironment env, HttpContext http, ILoggerFactory loggers, CancellationToken ct) =>
        {
            var email = request.Email?.Trim() ?? "";
            if (!IsValidEmail(email)) return TypedResults.BadRequest("Enter a valid email address.");
            if (users.CountRecentTokens(email, TimeSpan.FromHours(1)) >= LinksPerEmailPerHour) return TypedResults.Accepted((string?)null);

            var token = users.CreateLoginToken(email, LinkLifetime);
            var link = $"{BaseUrl(hosted.Value, env, http.Request)}/?login={Uri.EscapeDataString(token)}";
            try
            {
                await sender.SendAsync(MagicLinkEmail(UserDirectory.NormalizeEmail(email), link), ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                loggers.CreateLogger(typeof(AuthEndpoints)).LogError(e, "Failed to send sign-in email");
                return TypedResults.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
            return TypedResults.Accepted((string?)null);
        }).RequireRateLimiting(HostedAuth.LinkRateLimit);

        // POST behind a button rather than GET on the emailed URL: mail scanners prefetch links and would burn the token.
        auth.MapPost("/verify", async Task<Results<NoContent, BadRequest<string>>> (VerifyRequest request, UserDirectory users, HttpContext http) =>
        {
            var email = string.IsNullOrEmpty(request.Token) ? null : users.ConsumeLoginToken(request.Token);
            if (email is null) return TypedResults.BadRequest("This sign-in link is invalid, expired or already used.");
            var user = users.FindOrCreateByEmail(email);
            var principal = new ClaimsPrincipal(new ClaimsIdentity(HostedAuth.Claims(user), HostedAuth.CookieScheme));
            await http.SignInAsync(HostedAuth.CookieScheme, principal, new AuthenticationProperties { IsPersistent = true });
            return TypedResults.NoContent();
        });

        auth.MapPost("/logout", async (HttpContext http) =>
        {
            await http.SignOutAsync(HostedAuth.CookieScheme);
            return TypedResults.NoContent();
        });
    }

    /// <summary>API keys for agents and MCP clients. Browser session only: a key can't mint or revoke keys.</summary>
    public static void MapApiKeys(this RouteGroupBuilder api)
    {
        var keys = api.MapGroup("/keys").RequireAuthorization(HostedAuth.SessionOnly);

        keys.MapGet("", (UserDirectory users, ClaimsPrincipal user) => users.ListApiKeys(UserId(user)));

        keys.MapPost("", (CreateKeyRequest request, UserDirectory users, ClaimsPrincipal user) =>
        {
            var label = request.Label?.Trim() is { Length: > 0 } l ? l[..Math.Min(l.Length, 60)] : "API key";
            var (key, info) = users.CreateApiKey(UserId(user), label);
            return TypedResults.Ok(new CreatedKey(key, info));
        });

        // Desktop app sign-in: the app listens on a loopback port and opens the browser; after the user confirms
        // in the (signed-in) web app, a key is minted and handed to the app through a redirect to 127.0.0.1 only.
        keys.MapPost("/desktop", Results<Ok<DesktopLinkResponse>, BadRequest<string>> (DesktopLinkRequest request, UserDirectory users, ClaimsPrincipal user) =>
        {
            if (request.Port is < 1024 or > 65535) return TypedResults.BadRequest("Invalid port.");
            if (request.State is not { Length: >= 16 and <= 128 } state) return TypedResults.BadRequest("Invalid state.");
            var machine = request.Machine?.Trim() is { Length: > 0 } m ? m[..Math.Min(m.Length, 40)] : "computer";
            var (key, _) = users.CreateApiKey(UserId(user), $"Desktop – {machine}");
            var redirect = $"http://127.0.0.1:{request.Port}/callback?state={Uri.EscapeDataString(state)}&key={Uri.EscapeDataString(key)}";
            return TypedResults.Ok(new DesktopLinkResponse(redirect));
        });

        keys.MapDelete("/{id}", Results<NoContent, NotFound> (string id, UserDirectory users, ClaimsPrincipal user) =>
            users.RevokeApiKey(UserId(user), id) ? TypedResults.NoContent() : TypedResults.NotFound());
    }

    private static string UserId(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.NameIdentifier)!;

    private static bool IsValidEmail(string email) =>
        email.Length <= 254
        && MailAddress.TryCreate(email, out var parsed)
        && parsed.Address == email
        && parsed.Host.Contains('.');

    /// <summary>Links always use the configured public URL; only in development do we fall back to the caller's origin (e.g. the Vite dev server).</summary>
    internal static string BaseUrl(HostedOptions hosted, IWebHostEnvironment env, HttpRequest request)
    {
        if (!string.IsNullOrWhiteSpace(hosted.PublicUrl)) return hosted.PublicUrl.TrimEnd('/');
        if (env.IsDevelopment() && request.Headers.Origin.ToString() is { Length: > 0 } origin) return origin;
        return $"{request.Scheme}://{request.Host}";
    }

    private static EmailMessage MagicLinkEmail(string to, string link)
    {
        var href = WebUtility.HtmlEncode(link);
        var text = $"Sign in to 6thsense:\n\n{link}\n\nThe link works once and expires in {LinkLifetime.TotalMinutes:0} minutes. If you didn't ask for it, ignore this email.";
        var html = $"""
            <div style="font-family:system-ui,sans-serif;max-width:480px;margin:0 auto;padding:24px;color:#111">
              <h1 style="font-size:20px;margin:0 0 16px">Sign in to 6thsense</h1>
              <p style="margin:0 0 24px">Click the button to sign in. The link works once and expires in {LinkLifetime.TotalMinutes:0} minutes.</p>
              <p style="margin:0 0 24px"><a href="{href}" style="display:inline-block;background:#111;color:#fff;padding:12px 20px;border-radius:8px;text-decoration:none">Sign in</a></p>
              <p style="margin:0;font-size:13px;color:#666">If you didn't ask for this, you can ignore this email.</p>
            </div>
            """;
        return new EmailMessage(to, "Your 6thsense sign-in link", html, text);
    }
}
