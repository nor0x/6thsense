using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using SixthSense.Hosting;

namespace SixthSense.Api.Tests;

public sealed class WebsiteRoutingTests
{
    private static readonly ClaimsPrincipal SignedOut = new(new ClaimsIdentity());
    private static readonly ClaimsPrincipal SignedIn = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "u1")], HostedAuth.CookieScheme));

    private static HttpRequest Request(string path, string query = "", string method = "GET")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.QueryString = new QueryString(query);
        return context.Request;
    }

    [Fact]
    public void Signed_out_visitors_to_the_root_get_the_website()
    {
        Assert.True(AppFactory.ServesWebsite(Request("/"), SignedOut));
        Assert.True(AppFactory.ServesWebsite(Request("/", method: "HEAD"), SignedOut));
        Assert.True(AppFactory.ServesWebsite(Request("/", "?utm_source=newsletter"), SignedOut));
    }

    [Fact]
    public void Signed_in_users_get_the_app()
    {
        Assert.False(AppFactory.ServesWebsite(Request("/"), SignedIn));
    }

    [Fact]
    public void Sign_in_flows_and_other_paths_get_the_app()
    {
        Assert.False(AppFactory.ServesWebsite(Request("/", "?login=abc"), SignedOut));
        Assert.False(AppFactory.ServesWebsite(Request("/", "?desktop_port=5000&desktop_state=x"), SignedOut));
        Assert.False(AppFactory.ServesWebsite(Request("/login"), SignedOut));
        Assert.False(AppFactory.ServesWebsite(Request("/api/v1/me"), SignedOut));
        Assert.False(AppFactory.ServesWebsite(Request("/", method: "POST"), SignedOut));
    }
}
