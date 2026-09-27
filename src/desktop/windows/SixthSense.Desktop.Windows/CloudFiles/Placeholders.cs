using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SixthSense.Desktop.CloudFiles;

/// <summary>Placeholder state of an item inside the sync root.</summary>
internal sealed record PlaceholderInfo(string Id, bool InSync, bool Pinned);

/// <summary>
/// Thin wrappers over the Cloud Files placeholder APIs (cldapi.dll). Declared by hand because the placeholder
/// structs carry variable-length identities; the callback side uses Vanara's bindings (see <see cref="SyncProvider"/>).
/// The file identity of every placeholder is the server item id (UTF-8), e.g. "note:…" or "topic:…".
/// </summary>
internal static partial class Placeholders
{
    private const uint FILE_READ_ATTRIBUTES = 0x80;
    private const uint WRITE_DAC = 0x40000;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x10;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x80;

    private const int CF_PLACEHOLDER_INFO_BASIC = 0;
    private const uint CF_PLACEHOLDER_CREATE_FLAG_DISABLE_ON_DEMAND_POPULATION = 0x1;
    private const uint CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC = 0x2;
    private const uint CF_CONVERT_FLAG_MARK_IN_SYNC = 0x1;
    private const uint CF_UPDATE_FLAG_MARK_IN_SYNC = 0x2;
    private const uint CF_UPDATE_FLAG_DEHYDRATE = 0x4;
    private const int CF_IN_SYNC_STATE_IN_SYNC = 1;
    private const int CF_PIN_STATE_PINNED = 1;
    private const int HRESULT_NOT_A_CLOUD_FILE = unchecked((int)0x80070178);

    [StructLayout(LayoutKind.Sequential)]
    private struct FsMetadata
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
        public long FileSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PlaceholderCreateInfo
    {
        public nint RelativeFileName;
        public FsMetadata FsMetadata;
        public nint FileIdentity;
        public uint FileIdentityLength;
        public uint Flags;
        public int Result;
        public long CreateUsn;
    }

    [LibraryImport("cldapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CfCreatePlaceholders(string baseDirectoryPath, [In, Out] PlaceholderCreateInfo[] placeholderArray, uint placeholderCount, uint createFlags, out uint entriesProcessed);

    [LibraryImport("cldapi.dll")]
    private static partial int CfGetPlaceholderInfo(SafeFileHandle fileHandle, int infoClass, nint infoBuffer, uint infoBufferLength, out uint returnedLength);

    [LibraryImport("cldapi.dll")]
    private static partial int CfConvertToPlaceholder(SafeFileHandle fileHandle, nint fileIdentity, uint fileIdentityLength, uint convertFlags, out long convertUsn, nint overlapped);

    [LibraryImport("cldapi.dll")]
    private static partial int CfUpdatePlaceholder(SafeFileHandle fileHandle, in FsMetadata fsMetadata, nint fileIdentity, uint fileIdentityLength, nint dehydrateRangeArray, uint dehydrateRangeCount, uint updateFlags, out long updateUsn, nint overlapped);

    [LibraryImport("cldapi.dll", EntryPoint = "CfUpdatePlaceholder")]
    private static partial int CfUpdatePlaceholderIdentity(SafeFileHandle fileHandle, nint fsMetadata, nint fileIdentity, uint fileIdentityLength, nint dehydrateRangeArray, uint dehydrateRangeCount, uint updateFlags, nint updateUsn, nint overlapped);

    [LibraryImport("cldapi.dll")]
    private static partial int CfSetInSyncState(SafeFileHandle fileHandle, int inSyncState, uint inSyncFlags, nint inSyncUsn);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string fileName, uint desiredAccess, FileShare shareMode, nint securityAttributes, FileMode creationDisposition, uint flagsAndAttributes, nint templateFile);

    private static SafeFileHandle Open(string path, uint access)
    {
        var handle = CreateFile(path, access, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open, FILE_FLAG_BACKUP_SEMANTICS, 0);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Cannot open {path}");
        return handle;
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new COMException($"{what} failed (0x{hr:X8})", hr);
    }

    /// <summary>The placeholder's identity and state, or null for regular files (not yet synced).</summary>
    public static PlaceholderInfo? Get(string path)
    {
        using var handle = Open(path, FILE_READ_ATTRIBUTES);
        const int size = 1024;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            var hr = CfGetPlaceholderInfo(handle, CF_PLACEHOLDER_INFO_BASIC, buffer, size, out _);
            if (hr == HRESULT_NOT_A_CLOUD_FILE || hr < 0) return null;
            // CF_PLACEHOLDER_BASIC_INFO: PinState(4) InSyncState(4) FileId(8) SyncRootFileId(8) FileIdentityLength(4) FileIdentity[]
            var pin = Marshal.ReadInt32(buffer, 0);
            var inSync = Marshal.ReadInt32(buffer, 4);
            var length = Marshal.ReadInt32(buffer, 24);
            if (length <= 0 || length > size - 28) return null;
            var identity = new byte[length];
            Marshal.Copy(buffer + 28, identity, 0, length);
            return new PlaceholderInfo(Encoding.UTF8.GetString(identity), inSync == CF_IN_SYNC_STATE_IN_SYNC, pin == CF_PIN_STATE_PINNED);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    /// <summary>Creates a dehydrated file or an (always fully populated) folder placeholder, marked in sync.</summary>
    public static void Create(string parentDirectory, string name, string id, bool isFolder, long size, DateTime modifiedUtc)
    {
        var identity = Encoding.UTF8.GetBytes(id);
        var namePtr = Marshal.StringToHGlobalUni(name);
        var idPtr = Marshal.AllocHGlobal(identity.Length);
        try
        {
            Marshal.Copy(identity, 0, idPtr, identity.Length);
            var time = modifiedUtc.ToFileTimeUtc();
            var info = new[]
            {
                new PlaceholderCreateInfo
                {
                    RelativeFileName = namePtr,
                    FsMetadata = new FsMetadata
                    {
                        CreationTime = time, LastAccessTime = time, LastWriteTime = time, ChangeTime = time,
                        FileAttributes = isFolder ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL,
                        FileSize = isFolder ? 0 : size,
                    },
                    FileIdentity = idPtr,
                    FileIdentityLength = (uint)identity.Length,
                    Flags = CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC | (isFolder ? CF_PLACEHOLDER_CREATE_FLAG_DISABLE_ON_DEMAND_POPULATION : 0),
                },
            };
            Check(CfCreatePlaceholders(parentDirectory, info, 1, 0, out _), $"Creating placeholder {name}");
            Check(info[0].Result, $"Creating placeholder {name}");
        }
        finally
        {
            Marshal.FreeHGlobal(namePtr);
            Marshal.FreeHGlobal(idPtr);
        }
    }

    /// <summary>Turns a file or folder the user put into the sync root into a placeholder for the given server item.</summary>
    public static void Convert(string path, string id)
    {
        using var handle = Open(path, WRITE_DAC | FILE_READ_ATTRIBUTES);
        var identity = Encoding.UTF8.GetBytes(id);
        var idPtr = Marshal.AllocHGlobal(identity.Length);
        try
        {
            Marshal.Copy(identity, 0, idPtr, identity.Length);
            // Folders are converted without on-demand population: the engine always creates their children itself.
            Check(CfConvertToPlaceholder(handle, idPtr, (uint)identity.Length, CF_CONVERT_FLAG_MARK_IN_SYNC, out _, 0), $"Converting {path}");
        }
        finally { Marshal.FreeHGlobal(idPtr); }
    }

    /// <summary>New content on the server: update size/time and drop the local copy (it is fetched again on open).</summary>
    public static void Update(string path, long size, DateTime modifiedUtc)
    {
        using var handle = Open(path, WRITE_DAC | FILE_READ_ATTRIBUTES);
        var time = modifiedUtc.ToFileTimeUtc();
        var meta = new FsMetadata
        {
            CreationTime = File.GetCreationTimeUtc(path).ToFileTimeUtc(), LastAccessTime = time, LastWriteTime = time, ChangeTime = time,
            FileAttributes = FILE_ATTRIBUTE_NORMAL, FileSize = size,
        };
        Check(CfUpdatePlaceholder(handle, meta, 0, 0, 0, 0, CF_UPDATE_FLAG_DEHYDRATE | CF_UPDATE_FLAG_MARK_IN_SYNC, out _, 0), $"Updating {path}");
    }

    /// <summary>The server now knows the item under a different id (a renamed user folder): keep the placeholder, change its identity.</summary>
    public static void SetIdentity(string path, string id)
    {
        using var handle = Open(path, WRITE_DAC | FILE_READ_ATTRIBUTES);
        var identity = Encoding.UTF8.GetBytes(id);
        var idPtr = Marshal.AllocHGlobal(identity.Length);
        try
        {
            Marshal.Copy(identity, 0, idPtr, identity.Length);
            Check(CfUpdatePlaceholderIdentity(handle, 0, idPtr, (uint)identity.Length, 0, 0, CF_UPDATE_FLAG_MARK_IN_SYNC, 0, 0), $"Updating identity of {path}");
        }
        finally { Marshal.FreeHGlobal(idPtr); }
    }

    public static void MarkInSync(string path)
    {
        using var handle = Open(path, WRITE_DAC | FILE_READ_ATTRIBUTES);
        Check(CfSetInSyncState(handle, CF_IN_SYNC_STATE_IN_SYNC, 0, 0), $"Marking {path} in sync");
    }
}
