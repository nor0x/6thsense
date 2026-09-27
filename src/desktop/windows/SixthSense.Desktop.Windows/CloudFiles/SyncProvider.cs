using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Vanara.PInvoke;
using Windows.Security.Cryptography;
using Windows.Storage;
using Windows.Storage.Provider;
using static Vanara.PInvoke.CldApi;

namespace SixthSense.Desktop.CloudFiles;

/// <summary>What the Cloud Files filter asks of the sync engine. Called on filter threads; may block (up to ~60s).</summary>
internal interface ISyncCallbacks
{
    /// <summary>Full content of the item (the placeholder is hydrated from it).</summary>
    byte[] Fetch(string id, long expectedSize);

    /// <summary>A user move/rename. Return false to refuse it (Explorer shows an error).</summary>
    bool Rename(string id, string sourcePath, string targetPath, bool isDirectory, bool targetInScope);

    /// <summary>A user delete. Return false to refuse it.</summary>
    bool Delete(string id, string path, bool isDirectory);
}

/// <summary>
/// Registers the SixthSense folder as a Cloud Files sync root (Explorer navigation pane entry, status icons,
/// "Always keep on this device" / "Free up space") and connects the filter callbacks to the sync engine.
/// </summary>
internal sealed class SyncProvider : IDisposable
{
    private const int ChunkSize = 4 * 1024 * 1024; // multiple of 4 KB, as TRANSFER_DATA requires except at EOF

    private readonly string _root;
    private readonly ISyncCallbacks _callbacks;
    private readonly Action<string> _log;
    private readonly CF_CALLBACK_REGISTRATION[] _table;
    private CF_CONNECTION_KEY _connection;
    private bool _connected;

    public SyncProvider(string root, ISyncCallbacks callbacks, Action<string> log)
    {
        _root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        _callbacks = callbacks;
        _log = log;
        // Delegates live in this field for the lifetime of the connection so the GC can't collect them.
        _table =
        [
            new CF_CALLBACK_REGISTRATION { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_DATA, Callback = OnFetchData },
            new CF_CALLBACK_REGISTRATION { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_CANCEL_FETCH_DATA, Callback = (in CF_CALLBACK_INFO _, in CF_CALLBACK_PARAMETERS _) => { } },
            new CF_CALLBACK_REGISTRATION { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_RENAME, Callback = OnRename },
            new CF_CALLBACK_REGISTRATION { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_DELETE, Callback = OnDelete },
            new CF_CALLBACK_REGISTRATION { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NONE },
        ];
    }

    // ------------------------------------------------------------------ registration

    public static string SyncRootId =>
        $"SixthSense!{WindowsIdentity.GetCurrent().User?.Value ?? "user"}!default";

    /// <summary>Registers the folder as sync root (idempotent). Needs Windows 10 1809+.</summary>
    public static async Task RegisterAsync(string root, string displayName, string iconResource, Action<string> log)
    {
        Directory.CreateDirectory(root);
        try
        {
            var info = new StorageProviderSyncRootInfo
            {
                Id = SyncRootId,
                Path = await StorageFolder.GetFolderFromPathAsync(Path.GetFullPath(root)),
                DisplayNameResource = displayName,
                IconResource = iconResource,
                HydrationPolicy = StorageProviderHydrationPolicy.Full,
                HydrationPolicyModifier = StorageProviderHydrationPolicyModifier.AutoDehydrationAllowed,
                PopulationPolicy = StorageProviderPopulationPolicy.AlwaysFull,
                InSyncPolicy = StorageProviderInSyncPolicy.FileLastWriteTime | StorageProviderInSyncPolicy.DirectoryLastWriteTime,
                HardlinkPolicy = StorageProviderHardlinkPolicy.None,
                ShowSiblingsAsGroup = false,
                Version = "1.0",
                AllowPinning = true,
                Context = CryptographicBuffer.ConvertStringToBinary(SyncRootId, BinaryStringEncoding.Utf8),
            };
            StorageProviderSyncRootManager.Register(info);
            return;
        }
        catch (Exception e) when (e is COMException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Some unpackaged setups refuse the shell registration; the filter-level one still gives a working folder.
            log($"Shell registration unavailable ({e.Message}); registering the folder without a navigation pane entry.");
        }

        var identity = Encoding.UTF8.GetBytes(SyncRootId);
        var handle = GCHandle.Alloc(identity, GCHandleType.Pinned);
        try
        {
            var registration = new CF_SYNC_REGISTRATION
            {
                StructSize = (uint)Marshal.SizeOf<CF_SYNC_REGISTRATION>(),
                ProviderName = displayName,
                ProviderVersion = "1.0",
                SyncRootIdentity = handle.AddrOfPinnedObject(),
                SyncRootIdentityLength = (uint)identity.Length,
                ProviderId = new Guid("5e7a1c3b-6d2f-4b8e-9a61-6c5e5e5e0006"),
            };
            var policies = new CF_SYNC_POLICIES
            {
                StructSize = (uint)Marshal.SizeOf<CF_SYNC_POLICIES>(),
                Hydration = new CF_HYDRATION_POLICY { Primary = CF_HYDRATION_POLICY_PRIMARY.CF_HYDRATION_POLICY_FULL },
                Population = new CF_POPULATION_POLICY { Primary = CF_POPULATION_POLICY_PRIMARY.CF_POPULATION_POLICY_ALWAYS_FULL },
                InSync = CF_INSYNC_POLICY.CF_INSYNC_POLICY_TRACK_ALL,
                HardLink = CF_HARDLINK_POLICY.CF_HARDLINK_POLICY_NONE,
            };
            CfRegisterSyncRoot(Path.GetFullPath(root), in registration, in policies, CF_REGISTER_FLAGS.CF_REGISTER_FLAG_UPDATE).ThrowIfFailed();
        }
        finally { handle.Free(); }
    }

    public static void Unregister(string root, Action<string> log)
    {
        try { StorageProviderSyncRootManager.Unregister(SyncRootId); }
        catch (Exception e) { log($"Shell unregistration: {e.Message}"); }
        try { CfUnregisterSyncRoot(Path.GetFullPath(root)).ThrowIfFailed(); }
        catch (Exception e) { log($"Filter unregistration: {e.Message}"); }
    }

    // ------------------------------------------------------------------ connection

    public void Connect()
    {
        CfConnectSyncRoot(_root, _table, IntPtr.Zero,
            CF_CONNECT_FLAGS.CF_CONNECT_FLAG_REQUIRE_PROCESS_INFO | CF_CONNECT_FLAGS.CF_CONNECT_FLAG_REQUIRE_FULL_FILE_PATH,
            out _connection).ThrowIfFailed();
        _connected = true;
    }

    public void Dispose()
    {
        if (!_connected) return;
        _connected = false;
        CfDisconnectSyncRoot(_connection);
    }

    // ------------------------------------------------------------------ callbacks

    private static bool IsOwnProcess(in CF_CALLBACK_INFO info) =>
        info.ProcessInfo.Value is { } p && p.ProcessId == (uint)Environment.ProcessId;

    private static string? Identity(in CF_CALLBACK_INFO info)
    {
        if (info.FileIdentity == IntPtr.Zero || info.FileIdentityLength == 0) return null;
        var bytes = new byte[info.FileIdentityLength];
        Marshal.Copy(info.FileIdentity, bytes, 0, bytes.Length);
        return Encoding.UTF8.GetString(bytes);
    }

    private static string FullPath(in CF_CALLBACK_INFO info, string pathOnVolume) =>
        pathOnVolume.Length > 1 && pathOnVolume[1] == ':' ? pathOnVolume : info.VolumeDosName + pathOnVolume;

    private void OnFetchData(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        var fetch = parameters.FetchData;
        var path = FullPath(info, info.NormalizedPath);
        try
        {
            var id = Identity(info) ?? throw new InvalidOperationException("Placeholder without identity.");
            var data = _callbacks.Fetch(id, info.FileSize);
            if (data.LongLength != info.FileSize)
                throw new InvalidOperationException($"Size changed on the server ({info.FileSize} → {data.LongLength}); refreshing.");

            var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                for (long offset = 0; offset < data.LongLength; offset += ChunkSize)
                {
                    var length = Math.Min(ChunkSize, data.LongLength - offset);
                    Transfer(info, NTStatus.STATUS_SUCCESS, handle.AddrOfPinnedObject() + (nint)offset, offset, length);
                }
            }
            finally { handle.Free(); }
        }
        catch (Exception e)
        {
            _log($"Could not download {path}: {e.Message}");
            Transfer(info, NTStatus.STATUS_UNSUCCESSFUL, IntPtr.Zero, fetch.RequiredFileOffset, fetch.RequiredLength);
        }
    }

    private static void Transfer(in CF_CALLBACK_INFO info, NTStatus status, IntPtr buffer, long offset, long length)
    {
        var op = new CF_OPERATION_INFO
        {
            StructSize = (uint)Marshal.SizeOf<CF_OPERATION_INFO>(),
            Type = CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA,
            ConnectionKey = info.ConnectionKey,
            TransferKey = info.TransferKey,
            RequestKey = info.RequestKey,
        };
        var p = CF_OPERATION_PARAMETERS.Create(new CF_OPERATION_PARAMETERS.TRANSFERDATA
        {
            CompletionStatus = status,
            Buffer = buffer,
            Offset = offset,
            Length = length,
        });
        CfExecute(op, ref p).ThrowIfFailed();
    }

    private void OnRename(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        var rename = parameters.Rename;
        var ok = true;
        if (!IsOwnProcess(info))
        {
            var source = FullPath(info, info.NormalizedPath);
            var target = FullPath(info, rename.TargetPath);
            try
            {
                ok = Identity(info) is not { } id || _callbacks.Rename(id, source, target,
                    rename.Flags.HasFlag(CF_CALLBACK_RENAME_FLAGS.CF_CALLBACK_RENAME_FLAG_IS_DIRECTORY),
                    rename.Flags.HasFlag(CF_CALLBACK_RENAME_FLAGS.CF_CALLBACK_RENAME_FLAG_TARGET_IN_SCOPE));
            }
            catch (Exception e)
            {
                _log($"Move of {source} failed: {e.Message}");
                ok = false;
            }
        }
        var op = Op(info, CF_OPERATION_TYPE.CF_OPERATION_TYPE_ACK_RENAME);
        var p = CF_OPERATION_PARAMETERS.Create(new CF_OPERATION_PARAMETERS.ACKRENAME { CompletionStatus = ok ? NTStatus.STATUS_SUCCESS : NTStatus.STATUS_ACCESS_DENIED });
        CfExecute(op, ref p);
    }

    private void OnDelete(in CF_CALLBACK_INFO info, in CF_CALLBACK_PARAMETERS parameters)
    {
        var ok = true;
        if (!IsOwnProcess(info))
        {
            var path = FullPath(info, info.NormalizedPath);
            try
            {
                ok = Identity(info) is not { } id || _callbacks.Delete(id, path,
                    parameters.Delete.Flags.HasFlag(CF_CALLBACK_DELETE_FLAGS.CF_CALLBACK_DELETE_FLAG_IS_DIRECTORY));
            }
            catch (Exception e)
            {
                _log($"Delete of {path} failed: {e.Message}");
                ok = false;
            }
        }
        var op = Op(info, CF_OPERATION_TYPE.CF_OPERATION_TYPE_ACK_DELETE);
        var p = CF_OPERATION_PARAMETERS.Create(new CF_OPERATION_PARAMETERS.ACKDELETE { CompletionStatus = ok ? NTStatus.STATUS_SUCCESS : NTStatus.STATUS_ACCESS_DENIED });
        CfExecute(op, ref p);
    }

    private static CF_OPERATION_INFO Op(in CF_CALLBACK_INFO info, CF_OPERATION_TYPE type) => new()
    {
        StructSize = (uint)Marshal.SizeOf<CF_OPERATION_INFO>(),
        Type = type,
        ConnectionKey = info.ConnectionKey,
        TransferKey = info.TransferKey,
        RequestKey = info.RequestKey,
    };
}
