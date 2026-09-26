using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace SixthSense.Hosting;

/// <summary>
/// Hosted-mode authentication: browser sessions (cookie, established via magic link) and API keys (agents, MCP clients).
/// A policy scheme picks the API-key handler when the request carries a key, the cookie otherwise.
/// </summary>
public static class HostedAuth
{
    public const string CookieScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    public const string SmartScheme = "Smart";
    /// <summary>Authorization policy that only accepts a browser session (e.g. so an API key can't mint more keys).</summary>
    public const string SessionOnly = "SessionOnly";
    public const string LinkRateLimit = "auth-link";
    /// <summary>Header the SPA sends on every request. Cross-site forms can't set it, which blocks CSRF on cookie-authenticated calls.</summary>
    public const string CsrfHeader = "X-Requested-With";

    public static IEnumerable<Claim> Claims(HostedUser user)
    {
        yield return new Claim(ClaimTypes.NameIdentifier, user.Id);
        yield return new Claim(ClaimTypes.Name, user.Name);
        if (user.Email is not null) yield return new Claim(ClaimTypes.Email, user.Email);
    }

    public static void AddHostedAuth(this WebApplicationBuilder builder)
    {
        var services = builder.Services;
        var hostedSection = builder.Configuration.GetSection("Hosted");
        var hosted = hostedSection.Get<HostedOptions>() ?? new HostedOptions();
        if (!builder.Environment.IsDevelopment() && string.IsNullOrWhiteSpace(hosted.PublicUrl))
            throw new InvalidOperationException("Hosted mode needs Hosted:PublicUrl (e.g. SIXTHSENSE_Hosted__PublicUrl=https://6thsen.se) to build sign-in links.");

        services.Configure<HostedOptions>(hostedSection);
        services.Configure<EmailOptions>(builder.Configuration.GetSection("Email"));
        services.AddSingleton<UserDirectory>();
        services.AddScoped<IUserContext, HttpUserContext>();

        var email = builder.Configuration.GetSection("Email").Get<EmailOptions>() ?? new EmailOptions();
        if (!string.IsNullOrWhiteSpace(email.Resend.ApiKey))
        {
            services.AddHttpClient<ResendEmailSender>();
            services.TryAddTransient<IEmailSender>(sp => sp.GetRequiredService<ResendEmailSender>());
        }
        else services.TryAddSingleton<IEmailSender, LogEmailSender>();

        // Session cookies are encrypted with these keys; persisting them keeps users signed in across restarts.
        services.AddDataProtection()
            .SetApplicationName("sixthsense")
            .PersistKeysToFileSystem(new DirectoryInfo(Path.GetFullPath(hosted.KeysDir)));

        services.AddAuthentication(SmartScheme)
            .AddPolicyScheme(SmartScheme, null, o =>
                o.ForwardDefaultSelector = ctx => ApiKeyAuthHandler.HasApiKey(ctx.Request) ? ApiKeyAuthHandler.SchemeName : CookieScheme)
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthHandler>(ApiKeyAuthHandler.SchemeName, null)
            .AddCookie(CookieScheme, o =>
            {
                o.Cookie.Name = "ss_session";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
                o.ExpireTimeSpan = TimeSpan.FromDays(30);
                o.SlidingExpiration = true;
                // This is an API: answer with status codes instead of redirecting to a login page.
                o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
                o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
            });
        services.AddAuthorizationBuilder()
            .AddPolicy(SessionOnly, p => p.AddAuthenticationSchemes(CookieScheme).RequireAuthenticatedUser());

        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddPolicy(LinkRateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
                ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(1) }));
        });

        services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            if (hosted.TrustProxy)
            {
                o.KnownIPNetworks.Clear();
                o.KnownProxies.Clear();
            }
        });
    }

    public static void UseHostedAuth(this WebApplication app)
    {
        app.UseForwardedHeaders();
        if (!app.Environment.IsDevelopment()) app.UseHsts();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();

        // CSRF: state-changing browser calls must carry the SPA's header. API-key calls are not cookie-based, so they are exempt.
        app.Use(async (ctx, next) =>
        {
            var req = ctx.Request;
            var unsafeMethod = !(HttpMethods.IsGet(req.Method) || HttpMethods.IsHead(req.Method) || HttpMethods.IsOptions(req.Method));
            if (unsafeMethod
                && (req.Path.StartsWithSegments("/api") || req.Path.StartsWithSegments("/mcp"))
                && !ApiKeyAuthHandler.HasApiKey(req)
                && !req.Headers.ContainsKey(CsrfHeader))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            await next();
        });
    }
}
