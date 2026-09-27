using SixthSense.Sync;

namespace SixthSense.Desktop;

/// <summary>Starts the backend (local server or remote URL + key) and the sync engine for the current settings.</summary>
internal sealed class DesktopHost : IAsyncDisposable
{
    private readonly DesktopSettings _settings;
    private LocalServer? _server;

    public SyncEngine? Engine { get; private set; }
    public Uri? WebUrl { get; private set; }
    public event Action<string>? StatusChanged;

    public DesktopHost(DesktopSettings settings) => _settings = settings;

    public static readonly string LogFile = Path.Combine(DesktopSettings.DefaultDataDir, "desktop.log");
    private static readonly Lock LogLock = new();

    public static void Log(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}";
        Console.WriteLine(line);
        lock (LogLock)
        {
            try
            {
                Directory.CreateDirectory(DesktopSettings.DefaultDataDir);
                if (File.Exists(LogFile) && new FileInfo(LogFile).Length > 5_000_000) File.Move(LogFile, LogFile + ".old", overwrite: true);
                File.AppendAllText(LogFile, line + Environment.NewLine);
            }
            catch (IOException) { }
        }
    }

    public async Task StartAsync(CancellationToken ct)
    {
        SyncApiClient api;
        if (_settings.Mode == BackendMode.Local)
        {
            var exe = LocalServer.FindExecutable(_settings.ServerExecutable)
                      ?? throw new InvalidOperationException("The sixthsense server executable was not found. Set it under Settings.");
            _server = new LocalServer(exe, _settings.KnowledgeFile, line => Log("[server] " + line));
            StatusChanged?.Invoke("Starting local server…");
            await _server.StartAsync(ct);
            WebUrl = _server.BaseUrl;
            api = new SyncApiClient(_server.BaseUrl, null);
        }
        else
        {
            WebUrl = new Uri(_settings.ServerUrl);
            api = new SyncApiClient(WebUrl, CredentialStore.Read(_settings.CredentialTarget));
        }

        Engine = new SyncEngine(_settings.SyncRoot, api, Log) { Paused = _settings.Paused };
        Engine.StatusChanged += s => StatusChanged?.Invoke(s);
        await Engine.StartAsync();
        Log($"Syncing {_settings.SyncRoot} with {WebUrl}");
    }

    public async ValueTask DisposeAsync()
    {
        if (Engine is not null) await Engine.DisposeAsync();
        if (_server is not null) await _server.DisposeAsync();
    }
}
