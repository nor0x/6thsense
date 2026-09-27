using System.Diagnostics;
using SixthSense.Sync;

namespace SixthSense.Desktop;

/// <summary>Notification-area icon: status, open folder / web app, pause, settings, quit.</summary>
internal sealed class TrayApp : ApplicationContext
{
    private readonly DesktopSettings _settings;
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _status = new("Starting…") { Enabled = false };
    private readonly ToolStripMenuItem _pause = new("Pause syncing");
    private readonly SynchronizationContext _ui;
    private DesktopHost? _host;

    public TrayApp(DesktopSettings settings)
    {
        _settings = settings;
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

        var menu = new ContextMenuStrip();
        menu.Items.Add(_status);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open SixthSense folder", null, (_, _) => Open(_settings.SyncRoot));
        menu.Items.Add("Open web app", null, (_, _) => { if (_host?.WebUrl is { } url) Open(url.ToString()); });
        menu.Items.Add(_pause);
        menu.Items.Add("Settings…", null, (_, _) => ShowSettings());
        menu.Items.Add("View log", null, (_, _) => Open(DesktopHost.LogFile));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit", null, async (_, _) => await QuitAsync());
        _pause.Click += (_, _) => TogglePause();

        using var stream = typeof(TrayApp).Assembly.GetManifestResourceStream("sixthsense.ico");
        _icon = new NotifyIcon
        {
            Icon = stream is null ? SystemIcons.Application : new Icon(stream, SystemInformation.SmallIconSize),
            Text = "SixthSense",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => Open(_settings.SyncRoot);

        _ = StartAsync();
    }

    private async Task StartAsync()
    {
        if (_settings.Mode == BackendMode.Remote && CredentialStore.Read(_settings.CredentialTarget) is null && !_settings.ServerUrl.Contains("127.0.0.1"))
        {
            SetStatus("Not signed in");
            ShowSettings();
            return;
        }
        _host = new DesktopHost(_settings);
        _host.StatusChanged += SetStatus;
        try
        {
            await _host.StartAsync(CancellationToken.None);
            UpdatePauseText();
        }
        catch (Exception e)
        {
            DesktopHost.Log($"Start failed: {e}");
            SetStatus("Not running — see Settings");
            _icon.ShowBalloonTip(5000, "SixthSense", e.Message, ToolTipIcon.Error);
        }
    }

    private async Task RestartAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
        _host = null;
        await StartAsync();
    }

    private void SetStatus(string status) => _ui.Post(_ =>
    {
        _status.Text = status;
        _icon.Text = $"SixthSense — {status}"[..Math.Min(63, 13 + status.Length)];
    }, null);

    private void TogglePause()
    {
        _settings.Paused = !_settings.Paused;
        _settings.Save();
        if (_host?.Engine is { } engine)
        {
            engine.Paused = _settings.Paused;
            engine.Poke();
        }
        UpdatePauseText();
    }

    private void UpdatePauseText() => _pause.Text = _settings.Paused ? "Resume syncing" : "Pause syncing";

    private void ShowSettings()
    {
        using var form = new SettingsForm(_settings);
        if (form.ShowDialog() == DialogResult.OK) _ = RestartAsync();
    }

    private static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception e) { DesktopHost.Log($"Open {target}: {e.Message}"); }
    }

    private async Task QuitAsync()
    {
        _icon.Visible = false;
        if (_host is not null) await _host.DisposeAsync();
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _icon.Dispose();
        base.Dispose(disposing);
    }
}
