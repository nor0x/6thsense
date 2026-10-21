namespace SixthSense.Sync;

/// <summary>A synced item found on disk: its server id (stored in the placeholder), where it is, and whether it has local edits.</summary>
public sealed record LocalEntry(string Id, string RelativePath, bool IsFolder, bool InSync = true);

public enum SyncOpKind { DeleteFile, CreateFolder, MoveFolder, Rebind, CreateFile, MoveFile, UpdateFile, DeleteFolder }

/// <param name="From">Current relative path (moves, updates, deletes).</param>
/// <param name="To">Target relative path (creates, moves).</param>
public sealed record SyncOp(SyncOpKind Kind, string Id, string? From, string? To, SyncItem? Item);

/// <summary>
/// Computes what to do on disk so the local folder matches the server tree. Pure: the platform engine
/// scans placeholders into <see cref="LocalEntry"/>s, runs the ops in order and re-plans on the next change.
/// Order: stale files go first, then folders parents-first, then files, then stale folders deepest-first.
/// An item whose id changed on the server (user folders are identified by their path; files in Skills when a draft becomes a
/// skill) but that is already at the right place on disk is <see cref="SyncOpKind.Rebind"/>-ed to the new id instead of being recreated.
/// </summary>
public static class ReconcilePlanner
{
    private static readonly char Sep = Path.DirectorySeparatorChar;

    /// <param name="appliedHashes">Content hash of each file as last written to disk; a different server hash means new content.</param>
    /// <param name="keep">Ids that must not be deleted even though the server tree doesn't list them (e.g. just uploaded).</param>
    public static List<SyncOp> Plan(TreeIndex server, IEnumerable<LocalEntry> local, IReadOnlyDictionary<string, string?> appliedHashes, ISet<string>? keep = null)
    {
        var ops = new List<SyncOp>();
        var current = new Dictionary<string, LocalEntry>();
        foreach (var e in local) current.TryAdd(e.Id, e); // duplicates (copied placeholders) are left alone

        // A draft in Skills that became a skill keeps its paths but gets new ids: its files are rebound below, not deleted.
        var skillPaths = server.Items.Where(i => !i.IsFolder && SyncIds.IsInSkill(i.Id))
            .Select(i => server.RelativePath(i.Id)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 1. files the server no longer has
        foreach (var e in current.Values.Where(e => !e.IsFolder && !server.Contains(e.Id) && keep?.Contains(e.Id) != true).ToList())
        {
            if (!e.InSync) continue; // local edits of a deleted file: keep them rather than lose work
            if (SyncIds.IsInSkill(e.Id) && skillPaths.Contains(e.RelativePath)) continue;
            ops.Add(new SyncOp(SyncOpKind.DeleteFile, e.Id, e.RelativePath, null, null));
            current.Remove(e.Id);
        }

        // Local items the server no longer knows by their id: candidates for a rebind (usually few).
        var orphans = current.Values.Where(e => !server.Contains(e.Id) && keep?.Contains(e.Id) != true).Select(e => e.Id).ToHashSet();

        // 2./3. folders, then files, in creation order
        foreach (var item in server.CreationOrder())
        {
            var target = server.RelativePath(item.Id)!;
            if (!current.ContainsKey(item.Id) && orphans.Select(o => current[o])
                    .FirstOrDefault(o => o.IsFolder == item.IsFolder && string.Equals(o.RelativePath, target, StringComparison.OrdinalIgnoreCase)) is { } orphan)
            {
                orphans.Remove(orphan.Id);
                ops.Add(new SyncOp(SyncOpKind.Rebind, item.Id, orphan.RelativePath, target, item));
                current.Remove(orphan.Id);
                current[item.Id] = orphan with { Id = item.Id };
                if (!item.IsFolder && orphan.InSync && appliedHashes.GetValueOrDefault(orphan.Id) != item.ContentHash)
                    ops.Add(new SyncOp(SyncOpKind.UpdateFile, item.Id, target, target, item));
                continue;
            }
            if (!current.TryGetValue(item.Id, out var entry))
            {
                ops.Add(new SyncOp(item.IsFolder ? SyncOpKind.CreateFolder : SyncOpKind.CreateFile, item.Id, null, target, item));
                current[item.Id] = new LocalEntry(item.Id, target, item.IsFolder);
                continue;
            }

            if (!string.Equals(entry.RelativePath, target, StringComparison.Ordinal))
            {
                ops.Add(new SyncOp(item.IsFolder ? SyncOpKind.MoveFolder : SyncOpKind.MoveFile, item.Id, entry.RelativePath, target, item));
                if (item.IsFolder) Rebase(current, entry.RelativePath, target);
                current[item.Id] = entry with { RelativePath = target };
            }

            if (!item.IsFolder && entry.InSync && appliedHashes.GetValueOrDefault(item.Id) != item.ContentHash)
                ops.Add(new SyncOp(SyncOpKind.UpdateFile, item.Id, target, target, item));
        }

        // 4. folders the server no longer has, deepest first
        foreach (var e in current.Values.Where(e => e.IsFolder && !server.Contains(e.Id) && keep?.Contains(e.Id) != true)
                     .OrderByDescending(e => e.RelativePath.Count(c => c == Sep)))
            ops.Add(new SyncOp(SyncOpKind.DeleteFolder, e.Id, e.RelativePath, null, null));

        return ops;
    }

    /// <summary>After a folder moves, everything below it moves along.</summary>
    private static void Rebase(Dictionary<string, LocalEntry> current, string from, string to)
    {
        var prefix = from + Sep;
        foreach (var (id, e) in current.ToList())
            if (e.RelativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                current[id] = e with { RelativePath = to + Sep + e.RelativePath[prefix.Length..] };
    }
}
