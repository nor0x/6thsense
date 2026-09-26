using System.Text.Json;

namespace SixthSense.Sync;

public enum BackendMode
{
    /// <summary>The app starts <c>sixthsense serve &lt;file&gt;</c> itself and syncs with it.</summary>
    Local,
    /// <summary>An already running server: hosted 6thsen.se (API key) or a local <c>sixthsense serve</c>.</summary>
    Remote,
}

/// <summary>Desktop app settings (<c>%APPDATA%\SixthSense\desktop.json</c> / <c>~/Library/Application Support/SixthSense</c>). Secrets live in the OS keychain.</summary>
public sealed class DesktopSettings
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public BackendMode Mode { get; set; } = BackendMode.Local;
    /// <summary>Local mode: the knowledge file to open.</summary>
    public string KnowledgeFile { get; set; } = Path.Combine(DefaultDataDir, "knowledge.db");
    /// <summary>Local mode: the <c>sixthsense</c> executable (defaults to the one next to the app).</summary>
    public string? ServerExecutable { get; set; }
    /// <summary>Remote mode: server origin, e.g. https://6thsen.se.</summary>
    public string ServerUrl { get; set; } = "https://6thsen.se";
    /// <summary>The folder shown in Explorer / Finder.</summary>
    public string SyncRoot { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "SixthSense");
    public bool Paused { get; set; }

    public static string DefaultDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SixthSense");

    public static string FilePath => Path.Combine(DefaultDataDir, "desktop.json");

    public static DesktopSettings Load()
    {
        try
        {
            if (File.Exists(FilePath)) return JsonSerializer.Deserialize<DesktopSettings>(File.ReadAllText(FilePath), Json) ?? new();
        }
        catch (JsonException) { /* corrupt: start fresh */ }
        return new DesktopSettings();
    }

    public void Save()
    {
        Directory.CreateDirectory(DefaultDataDir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
    }

    /// <summary>Key under which the API key for <see cref="ServerUrl"/> is stored in the OS credential store.</summary>
    public string CredentialTarget => $"SixthSense:{new Uri(ServerUrl).GetLeftPart(UriPartial.Authority)}";
}
