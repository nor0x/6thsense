using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace SixthSense.Hosting;

/// <summary>Accepts <c>Authorization: Bearer ss_…</c> (or <c>X-Api-Key</c>) and maps it to a hosted user.</summary>
public sealed class ApiKeyAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    UserDirectory users) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "ApiKey";
    public const string KeyIdClaim = "ss:key_id";
    public const string KeyLabelClaim = "ss:key_label";

    /// <summary>True when the request carries API-key credentials (so it should be authenticated by this scheme).</summary>
    public static bool HasApiKey(HttpRequest request) =>
        request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
        || request.Headers.ContainsKey("X-Api-Key");

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? key = null;
        var auth = Request.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) key = auth["Bearer ".Length..].Trim();
        else if (Request.Headers.TryGetValue("X-Api-Key", out var header)) key = header.ToString();
        if (string.IsNullOrEmpty(key)) return Task.FromResult(AuthenticateResult.NoResult());

        if (users.FindKey(key) is not var (user, keyId, keyLabel)) return Task.FromResult(AuthenticateResult.Fail("Invalid API key."));

        var identity = new ClaimsIdentity(HostedAuth.Claims(user).Append(new Claim(KeyIdClaim, keyId)).Append(new Claim(KeyLabelClaim, keyLabel)), SchemeName);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}
