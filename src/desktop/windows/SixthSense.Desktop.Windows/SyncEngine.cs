using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using SixthSense.Desktop.CloudFiles;
using SixthSense.Sync;

namespace SixthSense.Desktop;

/// <summary>
/// Keeps the Explorer folder and the knowledge base in step:
/// server changes (long-poll) are applied to placeholders via <see cref="ReconcilePlanner"/>;
/// files dropped anywhere in the folder are uploaded, become placeholders and then move to where the server filed them;
/// user moves, renames, deletes and edits are sent to the server.
/// </summary>
internal sealed class SyncEngine : ISyncCallbacks, IAsyncDisposable
{
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan KeepFresh = TimeSpan.FromMinutes(2);

    private readonly string _root;
    private readonly SyncApiClient _api;
    private readonly Action<string> _write;
    private readonly ConcurrentDictionary<string, DateTime> _logged = new();
    private readonly SyncProvider _provider;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<string, DateTime> _fresh = new();          // just uploaded; not yet in a fetched tree
    private readonly ConcurrentDictionary<string, string> _uploadIds = new(StringComparer.OrdinalIgnoreCase); // path → client upload id
    private readonly HashSet<string> _shells = new(StringComparer.OrdinalIgnoreCase); // dropped folders, removed once emptied
    private readonly ConcurrentDictionary<string, (string Hash, byte[] Data)> _downloads = new();
    private readonly string _stateFile;
    private ConcurrentDictionary<string, string?> _applied;  // server content hash of each file as placed on disk
    private ConcurrentDictionary<string, string?> _local;    // hash of the local bytes, where they differ from the server's (uploads)
    private FileSystemWatcher? _watcher;
    private Task? _remoteLoop, _localLoop;
    private string? _version;
    private int _callbackEpoch;
    private TreeIndex? _tree;

    public event Action<string>? StatusChanged;
    public string Status { get; private set; } = "Starting…";
    public bool Paused { get; set; }

    public SyncEngine(string root, SyncApiClient api, Action<string> log)
    {
        _root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        _api = api;
        _write = log;
        _provider = new SyncProvider(_root, this, log);
        _stateFile = Path.Combine(DesktopSettings.DefaultDataDir, "sync-state.json");
        (_applied, _local) = LoadState();
    }

    public async Task StartAsync()
    {
        await SyncProvider.RegisterAsync(_root, "SixthSense", $"{Environment.ProcessPath},0", _write);
        _provider.Connect();

        _watcher = new FileSystemWatcher(_root)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            InternalBufferSize = 64 * 1024,
        };
        _watcher.Created += (_, _) => Poke();
        _watcher.Changed += (_, _) => Poke();
        _watcher.Renamed += (_, _) => Poke();
        _watcher.Error += (_, _) => Poke();
        _watcher.EnableRaisingEvents = true;

        _remoteLoop = Task.Run(RemoteLoopAsync);
        _localLoop = Task.Run(LocalLoopAsync);
        Poke();
    }

    public void Poke() => _signal.Release();

    /// <summary>Logs, but repeats of the same message (e.g. a failure retried every pass) at most once a minute.</summary>
    private void Log(string message)
    {
        var now = DateTime.UtcNow;
        if (_logged.TryGetValue(message, out var last) && now - last < TimeSpan.FromMinutes(1)) return;
        _logged[message] = now;
        if (_logged.Count > 500) _logged.Clear();
        _write(message);
    }

    private void SetStatus(string status)
    {
        if (status == Status) return;
        Status = status;
        StatusChanged?.Invoke(status);
    }

    // ------------------------------------------------------------------ loops

    /// <summary>Long-polls the server; any change triggers a sync pass.</summary>
    private async Task RemoteLoopAsync()
    {
        var failures = 0;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var r = await _api.WaitAsync(_version, _stop.Token);
                failures = 0;
                if (r.Changed) Poke();
                else await Task.Delay(100, _stop.Token);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                SetStatus("Offline — retrying");
                if (failures++ == 0) Log($"Server unreachable: {e.Message}");
                try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 << Math.Min(failures, 4))), _stop.Token); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>Runs sync passes when poked (server change, local change) and every few seconds while work is pending.</summary>
    private async Task LocalLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try { await _signal.WaitAsync(TimeSpan.FromSeconds(30), _stop.Token); }
            catch (OperationCanceledException) { return; }
            await Task.Delay(300); // coalesce bursts of events
            while (_signal.CurrentCount > 0) _signal.Wait(0);
            if (Paused) { SetStatus("Paused"); continue; }

            try
            {
                var pending = await SyncOnceAsync(_stop.Token);
                if (pending) _ = Task.Delay(SettleTime, _stop.Token).ContinueWith(_ => Poke(), TaskScheduler.Default);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                Log($"Sync pass failed: {e.Message}");
                SetStatus("Sync problem — retrying");
                _ = Task.Delay(TimeSpan.FromSeconds(10), _stop.Token).ContinueWith(_ => Poke(), TaskScheduler.Default);
            }
        }
    }

    /// <summary>One pass: apply the server tree, then upload what is new or edited locally. Returns true if work is left.</summary>
    internal async Task<bool> SyncOnceAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            SetStatus("Syncing…");
            var pending = false;

            // Apply the server state; restart if the user changed something while we planned.
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var epoch = Volatile.Read(ref _callbackEpoch);
                var tree = new TreeIndex(await _api.GetTreeAsync(ct));
                var scan = Scan();
                foreach (var (id, at) in _fresh) if (DateTime.UtcNow - at > KeepFresh || tree.Contains(id)) _fresh.TryRemove(id, out _);
                var ops = ReconcilePlanner.Plan(tree, scan.Entries, _applied, _fresh.Keys.ToHashSet());
                if (epoch != Volatile.Read(ref _callbackEpoch)) continue;
                pending |= Apply(ops, scan);
                _tree = tree;
                _version = tree.Tree.Version;
                break;
            }

            pending |= await PushLocalChangesAsync(ct);
            SaveState();
            var processing = _tree?.Items.Count(i => i.State == "processing") ?? 0;
            SetStatus(processing > 0 ? $"Filing {processing} item{(processing == 1 ? "" : "s")}…" : pending ? "Syncing…" : "Up to date");
            return pending || processing > 0;
        }
        finally { _gate.Release(); }
    }

    // ------------------------------------------------------------------ local scan

    private sealed record LocalScan(List<LocalEntry> Entries, List<string> NewFiles, List<string> NewFolders, List<string> Edited);

    private LocalScan Scan()
    {
        var scan = new LocalScan([], [], [], []);
        void Walk(string dir)
        {
            IEnumerable<string> children;
            try { children = Directory.EnumerateFileSystemEntries(dir).ToList(); }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }
            foreach (var path in children)
            {
                var isDir = Directory.Exists(path);
                PlaceholderInfo? info;
                try { info = Placeholders.Get(path); }
                catch (Exception) { continue; } // vanished or locked; next pass
                if (info is null)
                {
                    if (SyncRules.IsIgnored(Path.GetFileName(path))) continue;
                    (isDir ? scan.NewFolders : scan.NewFiles).Add(path);
                }
                else
                {
                    scan.Entries.Add(new LocalEntry(info.Id, Relative(path), isDir, info.InSync || isDir));
                    if (!isDir && !info.InSync) scan.Edited.Add(path);
                }
                if (isDir) Walk(path);
            }
        }
        Walk(_root);
        return scan;
    }

    private string Relative(string fullPath) => Path.GetRelativePath(_root, fullPath);
    private string Full(string relativePath) => Path.Combine(_root, relativePath);

    // ------------------------------------------------------------------ server → disk

    private bool Apply(List<SyncOp> ops, LocalScan scan)
    {
        var pending = false;
        var unsynced = scan.NewFiles.Concat(scan.NewFolders).ToList();
        foreach (var op in ops)
        {
            try
            {
                switch (op.Kind)
                {
                    case SyncOpKind.CreateFolder:
                    case SyncOpKind.CreateFile:
                        var target = Full(op.To!);
                        // A folder dropped into Skills that the server now has (as a draft or a skill) is adopted where it is:
                        // its files were uploaded from it and already sit at the right paths.
                        if (op.Kind == SyncOpKind.CreateFolder && SyncIds.IsInSkill(op.Id) && Directory.Exists(target) && Placeholders.Get(target) is null)
                        {
                            Placeholders.Convert(target, op.Id);
                            break;
                        }
                        if (Path.Exists(target)) { MoveAside(target); pending = true; }
                        if (Path.Exists(target)) break;
                        Placeholders.Create(Path.GetDirectoryName(target)!, Path.GetFileName(target), op.Id, op.Kind == SyncOpKind.CreateFolder,
                            op.Item!.Size, op.Item.ModifiedUtc);
                        if (op.Kind == SyncOpKind.CreateFile) { _applied[op.Id] = op.Item.ContentHash; _local.TryRemove(op.Id, out _); }
                        break;

                    case SyncOpKind.MoveFolder:
                    case SyncOpKind.MoveFile:
                        var from = Full(op.From!);
                        var to = Full(op.To!);
                        if (!Path.Exists(from)) { pending = true; break; }
                        if (Path.Exists(to) && !string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) { MoveAside(to); pending = true; }
                        if (op.Kind == SyncOpKind.MoveFolder) Directory.Move(from, to);
                        else File.Move(from, to);
                        break;

                    case SyncOpKind.Rebind:
                        Placeholders.SetIdentity(Full(op.From!), op.Id);
                        break;

                    case SyncOpKind.UpdateFile:
                        Placeholders.Update(Full(op.From!), op.Item!.Size, op.Item.ModifiedUtc);
                        _applied[op.Id] = op.Item.ContentHash;
                        _local.TryRemove(op.Id, out _);
                        _downloads.TryRemove(op.Id, out _);
                        break;

                    case SyncOpKind.DeleteFile:
                        File.Delete(Full(op.From!));
                        _applied.TryRemove(op.Id, out _);
                        _local.TryRemove(op.Id, out _);
                        break;

                    case SyncOpKind.DeleteFolder:
                        var dir = Full(op.From!);
                        // Never delete something the user just put there and we haven't uploaded yet.
                        if (unsynced.Any(u => u.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) { pending = true; break; }
                        Directory.Delete(dir, recursive: true);
                        break;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
            {
                Log($"{op.Kind} {op.From ?? op.To}: {e.Message}");
                pending = true;
            }
        }
        return pending;
    }

    /// <summary>Something else sits where the server wants an item: a placeholder waiting to move is parked; user files are left alone.</summary>
    private void MoveAside(string path)
    {
        PlaceholderInfo? info;
        try { info = Placeholders.Get(path); } catch { return; }
        if (info is null) return;
        var parked = path + "." + Guid.NewGuid().ToString("n")[..6] + SyncRules.TempSuffix;
        if (Directory.Exists(path)) Directory.Move(path, parked); else File.Move(path, parked);
    }

    // ------------------------------------------------------------------ disk → server

    private async Task<bool> PushLocalChangesAsync(CancellationToken ct)
    {
        var scan = Scan();
        var pending = false;

        // Placeholders that lost their in-sync state: Windows clears it on every rename/move too,
        // so only content that really differs is uploaded; the rest is just marked in sync again.
        foreach (var path in scan.Edited)
        {
            if (Placeholders.Get(path) is not { } info) continue;
            try
            {
                if (!IsHydrated(path)) { Placeholders.MarkInSync(path); continue; }
                if (!IsSettled(path)) { pending = true; continue; }
                var hash = HashFile(path);
                if (hash == (_local.GetValueOrDefault(info.Id) ?? _applied.GetValueOrDefault(info.Id)))
                {
                    Placeholders.MarkInSync(path);
                    continue;
                }
                var item = await _api.ReplaceContentAsync(info.Id, path, ct);
                Placeholders.MarkInSync(path);
                _applied[info.Id] = item.ContentHash;
                _local[info.Id] = hash;
                Log($"Updated {Relative(path)}");
            }
            catch (Exception e) when (e is SyncApiException or IOException or HttpRequestException or System.Runtime.InteropServices.COMException)
            {
                Log($"Could not upload changes to {Relative(path)}: {e.Message}");
                pending = true;
            }
        }

        // New files anywhere (including the root and inside dropped folders): upload; the server files them.
        foreach (var path in scan.NewFiles)
        {
            if (!IsSettled(path)) { pending = true; continue; }
            var relative = Relative(path);
            try
            {
                var clientId = _uploadIds.GetOrAdd(path, _ => Guid.NewGuid().ToString("n"));
                var hash = HashFile(path);
                var item = await _api.UploadAsync(path, SyncRules.Hint(relative), clientId, ct);
                Placeholders.Convert(path, item.Id);
                _local[item.Id] = hash;
                _uploadIds.TryRemove(path, out _);
                _fresh[item.Id] = DateTime.UtcNow;
                _applied[item.Id] = item.ContentHash;
                if (Path.GetDirectoryName(path) is { } parent && !string.Equals(parent, _root, StringComparison.OrdinalIgnoreCase)) _shells.Add(parent);
                Log($"Added {relative}");
                pending = true; // it moves into its folder on the next pass
            }
            catch (SyncApiException e) when (e.Status == HttpStatusCode.BadRequest)
            {
                Log($"Skipped {relative}: {e.Message}");
            }
            catch (Exception e) when (e is SyncApiException or IOException or HttpRequestException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
            {
                Log($"Could not add {relative}: {e.Message}");
                pending = true;
            }
        }

        // New folders: dropped folders are only containers (removed once empty); an empty folder the user made becomes a folder.
        foreach (var dir in scan.NewFolders.OrderByDescending(d => d.Length))
        {
            if (!Directory.Exists(dir)) continue;
            var empty = !Directory.EnumerateFileSystemEntries(dir).Any(e => !SyncRules.IsIgnored(Path.GetFileName(e)));
            if (!empty) { _shells.Add(dir); continue; }
            if (_shells.Remove(dir))
            {
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { pending = true; }
                continue;
            }
            if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(dir) < SettleTime) { pending = true; continue; }
            try
            {
                if (InsideSkill(dir)) continue; // a skill only holds files: the folder is synced once something is put in it
                if (EnsureFolder(dir) is null) pending = true;
            }
            catch (Exception e) when (e is SyncApiException or HttpRequestException or IOException or System.Runtime.InteropServices.COMException)
            {
                Log($"Could not create folder {Relative(dir)}: {e.Message}");
                pending = true;
            }
        }
        return pending;
    }

    /// <summary>Makes a folder the user created a server folder (and a placeholder). Returns its id, or null if its parent isn't synced yet.</summary>
    private string? EnsureFolder(string dir)
    {
        if (string.Equals(dir.TrimEnd(Path.DirectorySeparatorChar), _root, StringComparison.OrdinalIgnoreCase)) return SyncIds.Root;
        if (Placeholders.Get(dir) is { } existing) return existing.Id;
        var parentId = EnsureFolder(Path.GetDirectoryName(dir)!);
        if (parentId is null) return null;
        var item = _api.CreateFolderAsync(parentId, Path.GetFileName(dir)).GetAwaiter().GetResult();
        Placeholders.Convert(dir, item.Id);
        _fresh[item.Id] = DateTime.UtcNow;
        Log($"Created folder {Relative(dir)}");
        return item.Id;
    }

    /// <summary>Whether the nearest synced folder above <paramref name="dir"/> is a skill (or a folder in one).</summary>
    private bool InsideSkill(string dir)
    {
        for (var d = Path.GetDirectoryName(dir); d is not null && d.Length > _root.TrimEnd(Path.DirectorySeparatorChar).Length; d = Path.GetDirectoryName(d))
            if (Placeholders.Get(d) is { } info) return SyncIds.IsInSkill(info.Id);
        return false;
    }

    private static bool IsHydrated(string path)
    {
        const FileAttributes RecallOnDataAccess = (FileAttributes)0x400000;
        var attributes = File.GetAttributes(path);
        return !attributes.HasFlag(RecallOnDataAccess) && !attributes.HasFlag(FileAttributes.Offline);
    }

    private static string HashFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
    }

    /// <summary>Not written to for a moment and not held open for writing (still being copied / saved).</summary>
    private static bool IsSettled(string path)
    {
        try
        {
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < SettleTime) return false;
            using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    // ------------------------------------------------------------------ filter callbacks

    public byte[] Fetch(string id, long expectedSize)
    {
        var hash = _tree?.Get(id)?.ContentHash ?? "";
        if (_downloads.TryGetValue(id, out var cached) && cached.Hash == hash && cached.Data.LongLength == expectedSize) return cached.Data;
        var data = _api.DownloadAsync(id).GetAwaiter().GetResult();
        if (data.LongLength != expectedSize) Poke(); // stale placeholder: refresh its metadata
        _downloads[id] = (hash, data);
        if (_downloads.Count > 16) foreach (var key in _downloads.Keys.Take(_downloads.Count - 16)) _downloads.TryRemove(key, out _);
        return data;
    }

    public bool Rename(string id, string sourcePath, string targetPath, bool isDirectory, bool targetInScope)
    {
        Interlocked.Increment(ref _callbackEpoch);
        try
        {
            var inRoot = targetInScope && targetPath.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            if (!inRoot)
            {
                // Moved out of the folder (or to the Recycle Bin): it leaves the knowledge base.
                _api.DeleteAsync(id, recursive: true).GetAwaiter().GetResult();
                _applied.TryRemove(id, out _);
                _local.TryRemove(id, out _);
                Log($"Removed {Relative(sourcePath)} (moved out)");
                return true;
            }

            var sourceParent = Path.GetDirectoryName(sourcePath)!;
            var targetParent = Path.GetDirectoryName(targetPath)!;
            string? parentId = null;
            if (!string.Equals(sourceParent, targetParent, StringComparison.OrdinalIgnoreCase))
                parentId = EnsureFolder(targetParent) ?? throw new InvalidOperationException("The target folder isn't synced yet.");
            var name = Path.GetFileName(targetPath);
            var rename = string.Equals(Path.GetFileName(sourcePath), name, StringComparison.Ordinal) ? null : name;
            if (parentId is null && rename is null) return true;

            _api.PatchAsync(id, parentId, rename).GetAwaiter().GetResult();
            Log($"Moved {Relative(sourcePath)} → {Relative(targetPath)}");
            return true;
        }
        catch (SyncApiException e) when (e.Status is HttpStatusCode.Conflict or HttpStatusCode.NotFound)
        {
            Log($"Can't move {Relative(sourcePath)}: {e.Message}");
            return false;
        }
        finally { Poke(); }
    }

    public bool Delete(string id, string path, bool isDirectory)
    {
        Interlocked.Increment(ref _callbackEpoch);
        try
        {
            _api.DeleteAsync(id, recursive: isDirectory).GetAwaiter().GetResult();
            _applied.TryRemove(id, out _);
            _local.TryRemove(id, out _);
            Log($"Deleted {Relative(path)}");
            return true;
        }
        catch (SyncApiException e) when (e.Status == HttpStatusCode.Conflict)
        {
            Log($"Can't delete {Relative(path)}: {e.Message}");
            return false;
        }
        finally { Poke(); }
    }

    // ------------------------------------------------------------------ state

    private sealed record SavedState(Dictionary<string, string?> Applied, Dictionary<string, string?> Local);

    private (ConcurrentDictionary<string, string?>, ConcurrentDictionary<string, string?>) LoadState()
    {
        try
        {
            if (File.Exists(_stateFile) && JsonSerializer.Deserialize<SavedState>(File.ReadAllText(_stateFile)) is { Applied: not null, Local: not null } saved)
                return (new(saved.Applied), new(saved.Local));
        }
        catch (JsonException) { }
        return (new(), new());
    }

    private void SaveState()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_stateFile)!);
        File.WriteAllText(_stateFile, JsonSerializer.Serialize(new SavedState(new(_applied), new(_local))));
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _watcher?.Dispose();
        foreach (var t in new[] { _remoteLoop, _localLoop })
            if (t is not null) try { await t; } catch { /* stopping */ }
        _provider.Dispose();
        _api.Dispose();
    }
}
