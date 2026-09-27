using SixthSense.Sync;

namespace SixthSense.Desktop;

/// <summary>Where to sync from (local knowledge file or a server) and where the folder lives.</summary>
internal sealed class SettingsForm : Form
{
    private readonly DesktopSettings _settings;
    private readonly RadioButton _local = new() { Text = "This computer (a knowledge file)", AutoSize = true };
    private readonly RadioButton _remote = new() { Text = "A SixthSense server (6thsen.se or self-hosted)", AutoSize = true };
    private readonly TextBox _file = new() { Width = 360 };
    private readonly TextBox _url = new() { Width = 360 };
    private readonly TextBox _root = new() { Width = 360 };
    private readonly Label _account = new() { AutoSize = true };
    private readonly Button _signIn = new() { Text = "Sign in…", AutoSize = true };

    public SettingsForm(DesktopSettings settings)
    {
        _settings = settings;
        Text = "SixthSense settings";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);

        var layout = new TableLayoutPanel { ColumnCount = 3, AutoSize = true, Dock = DockStyle.Fill };
        void Row(string label, Control control, Control? extra = null)
        {
            layout.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(0, 6, 8, 0) });
            layout.Controls.Add(control);
            layout.Controls.Add(extra ?? new Label());
        }
        Button Browse(Action onClick)
        {
            var b = new Button { Text = "…", Width = 32 };
            b.Click += (_, _) => onClick();
            return b;
        }

        layout.Controls.Add(new Label { Text = "Sync with", AutoSize = true, Font = new Font(Font, FontStyle.Bold), Padding = new Padding(0, 0, 0, 6) });
        layout.SetColumnSpan(layout.Controls[^1], 3);
        layout.Controls.Add(_local); layout.SetColumnSpan(_local, 3);
        Row("Knowledge file", _file, Browse(() =>
        {
            using var d = new SaveFileDialog { Filter = "Knowledge file (*.db)|*.db", OverwritePrompt = false, FileName = _file.Text };
            if (d.ShowDialog(this) == DialogResult.OK) _file.Text = d.FileName;
        }));
        layout.Controls.Add(_remote); layout.SetColumnSpan(_remote, 3);
        Row("Server", _url, _signIn);
        Row("", _account);
        layout.Controls.Add(new Label { Text = "Folder", AutoSize = true, Font = new Font(Font, FontStyle.Bold), Padding = new Padding(0, 12, 0, 6) });
        layout.SetColumnSpan(layout.Controls[^1], 3);
        Row("Location", _root, Browse(() =>
        {
            using var d = new FolderBrowserDialog { SelectedPath = _root.Text, ShowNewFolderButton = true };
            if (d.ShowDialog(this) == DialogResult.OK) _root.Text = Path.Combine(d.SelectedPath, "SixthSense");
        }));

        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(0, 12, 0, 0) };
        var ok = new Button { Text = "Save", DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        buttons.Controls.Add(ok);
        buttons.Controls.Add(cancel);
        layout.Controls.Add(buttons);
        layout.SetColumnSpan(buttons, 3);
        Controls.Add(layout);
        AcceptButton = ok;
        CancelButton = cancel;

        _local.Checked = settings.Mode == BackendMode.Local;
        _remote.Checked = settings.Mode == BackendMode.Remote;
        _file.Text = settings.KnowledgeFile;
        _url.Text = settings.ServerUrl;
        _root.Text = settings.SyncRoot;
        _local.CheckedChanged += (_, _) => UpdateEnabled();
        _url.TextChanged += (_, _) => UpdateAccount();
        _signIn.Click += async (_, _) => await SignInAsync();
        ok.Click += (_, _) => Save();
        UpdateEnabled();
        UpdateAccount();
    }

    private void UpdateEnabled()
    {
        _file.Enabled = _local.Checked;
        _url.Enabled = _signIn.Enabled = !_local.Checked;
    }

    private string? Target => Uri.TryCreate(_url.Text.Trim(), UriKind.Absolute, out var u) ? $"SixthSense:{u.GetLeftPart(UriPartial.Authority)}" : null;

    private void UpdateAccount() =>
        _account.Text = Target is { } t && CredentialStore.Read(t) is not null ? "Signed in." : "Not signed in.";

    private async Task SignInAsync()
    {
        if (!Uri.TryCreate(_url.Text.Trim(), UriKind.Absolute, out var server)) { _account.Text = "Enter the server address first."; return; }
        _signIn.Enabled = false;
        _account.Text = "Waiting for the browser… confirm there to connect this computer.";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            var key = await Task.Run(() => LoopbackSignIn.SignInAsync(server, Environment.MachineName, ct: timeout.Token));
            CredentialStore.Write(Target!, key);
            UpdateAccount();
            Activate();
        }
        catch (OperationCanceledException) { _account.Text = "Sign-in timed out."; }
        catch (Exception e) { _account.Text = "Sign-in failed: " + e.Message; }
        finally { _signIn.Enabled = true; }
    }

    private void Save()
    {
        var oldRoot = _settings.SyncRoot;
        _settings.Mode = _local.Checked ? BackendMode.Local : BackendMode.Remote;
        _settings.KnowledgeFile = _file.Text.Trim();
        _settings.ServerUrl = _url.Text.Trim();
        _settings.SyncRoot = Path.GetFullPath(_root.Text.Trim());
        if (!string.Equals(oldRoot, _settings.SyncRoot, StringComparison.OrdinalIgnoreCase))
            CloudFiles.SyncProvider.Unregister(oldRoot, DesktopHost.Log);
        _settings.Save();
    }
}
