namespace SixthSense.Sync;

// Mirrors of the server's sync DTOs (src/core/SixthSense.Core/Views/FileTree.cs, src/api/Endpoints/SyncEndpoints.cs).
// Kept separate so desktop clients don't depend on the server core.

public sealed record SyncItem(
    string Id,
    string? ParentId,
    string Name,
    string Kind,
    long Size,
    string? ContentHash,
    DateTime ModifiedUtc,
    Guid? NoteId,
    Guid? TopicId,
    string? Path,
    string State,
    string? Error)
{
    public bool IsFolder => Kind == SyncIds.Folder;
}

public sealed record SyncTree(string Version, string Cursor, IReadOnlyList<SyncItem> Items);

public sealed record SyncWaitResponse(bool Changed, string Version);

public sealed record SyncError(string Code, string Message);

public static class SyncIds
{
    public const string Root = "root";
    public const string Inbox = "special:inbox";
    public const string Unsorted = "special:unsorted";
    /// <summary>The user's Agent Skills, one folder per skill (see FileTree on the server).</summary>
    public const string Skills = "special:skills";
    public const string Folder = "folder";
    public const string File = "file";

    /// <summary>A skill or draft folder in Skills, or anything inside one (not Skills itself).</summary>
    public static bool IsInSkill(string id) =>
        id.StartsWith("skill:", StringComparison.Ordinal) || id.StartsWith("skillfile:", StringComparison.Ordinal)
        || id.StartsWith("skilldraft:", StringComparison.Ordinal) || id.StartsWith("skilldraftfile:", StringComparison.Ordinal);
}
