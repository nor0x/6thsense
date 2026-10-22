using Microsoft.AspNetCore.DataProtection;
using SixthSense.Core.Connectors;

namespace SixthSense.Hosting;

/// <summary>Encrypts connection tokens with ASP.NET Data Protection (the same keys as session cookies when hosted).</summary>
public sealed class DataProtectionSecretProtector(IDataProtectionProvider provider) : ISecretProtector
{
    private readonly IDataProtector _protector = provider.CreateProtector("SixthSense.Connectors.Tokens.v1");

    public string Protect(string plaintext) => _protector.Protect(plaintext);
    public string Unprotect(string protectedText) => _protector.Unprotect(protectedText);
}

public static class ConnectorHosting
{
    public static string LocalDirectory => Path.GetDirectoryName(AppFactory.UserConfigFile)!;

    /// <summary>
    /// Where connections live, and how their tokens are encrypted. Hosted: <c>connections.db</c> next to the users file,
    /// keys from <c>Hosted:KeysDir</c> (see <see cref="HostedAuth"/>). Local and stdio MCP: <c>~/.sixthsense/</c>, so every
    /// knowledge file on this computer shares the user's connections and none of them ever contains a token.
    /// </summary>
    public static void AddConnectorHosting(this IHostApplicationBuilder builder, bool local)
    {
        if (string.IsNullOrWhiteSpace(builder.Configuration["Connectors:File"]))
            builder.Configuration["Connectors:File"] = local
                ? Path.Combine(LocalDirectory, "connections.db")
                : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(builder.Configuration["Hosted:UsersFile"] ?? new HostedOptions().UsersFile))!, "connections.db");

        if (local)
        {
            var keys = builder.Services.AddDataProtection()
                .SetApplicationName("sixthsense")
                .PersistKeysToFileSystem(new DirectoryInfo(builder.Configuration["Connectors:KeysDir"] is { Length: > 0 } dir ? dir : Path.Combine(LocalDirectory, "keys")));
            if (OperatingSystem.IsWindows()) keys.ProtectKeysWithDpapi();
        }
        builder.Services.AddSingleton<ISecretProtector, DataProtectionSecretProtector>();
    }
}
