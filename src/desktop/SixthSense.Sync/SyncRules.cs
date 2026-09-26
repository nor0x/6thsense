namespace SixthSense.Sync;

/// <summary>Which local files a desktop client leaves alone, and how it describes a dropped file to the server.</summary>
public static class SyncRules
{
    /// <summary>Suffix for items moved aside temporarily while resolving name clashes.</summary>
    public const string TempSuffix = ".~sixthsense";

    private static readonly HashSet<string> IgnoredNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "desktop.ini", "thumbs.db", ".ds_store", ".localized", "icon\r",
    };

    /// <summary>OS metadata, editor temp / lock files and partial downloads are never uploaded.</summary>
    public static bool IsIgnored(string name) =>
        IgnoredNames.Contains(name)
        || name.StartsWith("~$", StringComparison.Ordinal)
        || name.StartsWith(".~", StringComparison.Ordinal)
        || name.StartsWith("._", StringComparison.Ordinal)
        || name.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".crdownload", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".download", StringComparison.OrdinalIgnoreCase);

    /// <summary>The hint sent with an upload: where the user dropped it, with '/' separators (e.g. "Trip 2024/receipts/a.pdf").</summary>
    public static string Hint(string relativePath) => relativePath.Replace('\\', '/');
}
