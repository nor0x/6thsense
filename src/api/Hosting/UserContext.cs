using System.Security.Claims;
using SixthSense.Core.Storage;

namespace SixthSense.Hosting;

/// <summary>Who the current request (or MCP session) acts for.</summary>
public interface IUserContext
{
    string UserKey { get; }
}

/// <summary>Local mode and stdio MCP: a single user owning the single file.</summary>
public sealed class LocalUserContext : IUserContext
{
    public string UserKey => KnowledgeFileRegistry.LocalUser;
}

/// <summary>Hosted mode: the authenticated user from the API key.</summary>
public sealed class HttpUserContext(IHttpContextAccessor accessor) : IUserContext
{
    public string UserKey =>
        accessor.HttpContext?.User.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? throw new UnauthorizedAccessException("No authenticated user.");
}

/// <summary>Convenience access to the current user's knowledge store.</summary>
public sealed class CurrentKnowledge(IUserContext user, KnowledgeFileRegistry registry)
{
    public string UserKey => user.UserKey;
    public Task<KnowledgeStore> StoreAsync() => registry.GetAsync(user.UserKey);
}
