using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace SixthSense.Sync;

/// <summary>Runs <c>sixthsense serve &lt;file&gt; --no-open</c> on a free loopback port for local mode and restarts it if it exits.</summary>
public sealed class LocalServer : IAsyncDisposable
{
    private readonly string _executable;
    private readonly string _knowledgeFile;
    private readonly Action<string>? _log;
    private Process? _process;
    private bool _disposed;

    public Uri BaseUrl { get; private set; } = null!;

    public LocalServer(string executable, string knowledgeFile, Action<string>? log = null)
    {
        _executable = executable;
        _knowledgeFile = knowledgeFile;
        _log = log;
    }

    /// <summary>The configured executable, else <c>sixthsense(.exe)</c> next to the app or on the PATH.</summary>
    public static string? FindExecutable(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return File.Exists(configured) ? configured : null;
        var name = OperatingSystem.IsWindows() ? "sixthsense.exe" : "sixthsense";
        var candidates = new[] { AppContext.BaseDirectory, Path.Combine(AppContext.BaseDirectory, "server") }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        return candidates.Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);
    }

    public async Task StartAsync(CancellationToken ct)
    {
        var port = FreePort();
        BaseUrl = new Uri($"http://127.0.0.1:{port}/");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_knowledgeFile))!);
        var info = new ProcessStartInfo(_executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in new[] { "serve", _knowledgeFile, "--no-open", "--port", port.ToString() }) info.ArgumentList.Add(a);
        _process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {_executable}.");
        _process.OutputDataReceived += (_, e) => { if (e.Data is not null) _log?.Invoke(e.Data); };
        _process.ErrorDataReceived += (_, e) => { if (e.Data is not null) _log?.Invoke(e.Data); };
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        _process.EnableRaisingEvents = true;
        _process.Exited += async (_, _) =>
        {
            if (_disposed) return;
            _log?.Invoke("Local server exited; restarting.");
            await Task.Delay(2000);
            if (!_disposed) await StartAsync(CancellationToken.None);
        };

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        for (var i = 0; i < 150; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if ((await http.GetAsync(new Uri(BaseUrl, "/healthz"), ct)).IsSuccessStatusCode) return;
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { }
            if (_process.HasExited) throw new InvalidOperationException($"{_executable} exited with code {_process.ExitCode}.");
            await Task.Delay(200, ct);
        }
        throw new TimeoutException("The local SixthSense server did not start.");
    }

    private static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        try { if (_process is { HasExited: false }) _process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        _process?.Dispose();
        return ValueTask.CompletedTask;
    }
}
