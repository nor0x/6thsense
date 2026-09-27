using SixthSense.Desktop;
using SixthSense.Desktop.CloudFiles;
using SixthSense.Sync;

// sixthsense-desktop                  tray app (default)
// sixthsense-desktop --headless       no tray; log to the console (development)
// sixthsense-desktop --unregister     remove the Explorer integration (the folder's synced files become regular files)
//   --root <folder>  --local <knowledge.db> [--server-exe <sixthsense.exe>]  --remote <url>   override settings for this run

var settings = DesktopSettings.Load();
var headless = false;
var unregister = false;
string? inspect = null;
for (var i = 0; i < args.Length; i++)
{
    string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
    switch (args[i])
    {
        case "--headless": headless = true; break;
        case "--root": settings.SyncRoot = Path.GetFullPath(Next()); break;
        case "--local": settings.Mode = BackendMode.Local; settings.KnowledgeFile = Path.GetFullPath(Next()); break;
        case "--server-exe": settings.ServerExecutable = Path.GetFullPath(Next()); break;
        case "--remote": settings.Mode = BackendMode.Remote; settings.ServerUrl = Next(); break;
        case "--inspect": inspect = Next(); break; // development: print a placeholder's identity and state
        case "--unregister": unregister = true; break;
        default:
            Console.Error.WriteLine($"Unknown option {args[i]}");
            return 2;
    }
}

if (inspect is not null)
{
    Native.AttachConsole(-1);
    Console.WriteLine(Placeholders.Get(inspect) is { } p ? $"{inspect}: {p}" : $"{inspect}: not a placeholder");
    return 0;
}
if (unregister)
{
    Native.AttachConsole(-1);
    SyncProvider.Unregister(settings.SyncRoot, Console.WriteLine);
    Console.WriteLine($"Unregistered {settings.SyncRoot}.");
    return 0;
}

using var single = new Mutex(true, $"SixthSense.Desktop.{Environment.UserName}", out var first);
if (!first)
{
    Console.Error.WriteLine("SixthSense is already running.");
    return 1;
}

if (headless)
{
    Native.AttachConsole(-1); // print to the terminal that started us
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
    await using var host = new DesktopHost(settings);
    host.StatusChanged += s => DesktopHost.Log("status: " + s);
    await host.StartAsync(stop.Token);
    try { await Task.Delay(Timeout.Infinite, stop.Token); } catch (OperationCanceledException) { }
    return 0;
}

ApplicationConfiguration.Initialize();
Application.Run(new TrayApp(settings));
return 0;

internal static partial class Native
{
    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    internal static partial bool AttachConsole(int processId);
}
