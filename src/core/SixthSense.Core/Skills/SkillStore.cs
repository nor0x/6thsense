using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace SixthSense.Core.Skills;

/// <summary>A file of a skill; <see cref="Path"/> is relative to the skill's folder, with '/' separators.</summary>
public sealed record SkillFile(string Path, long Size, bool IsText, string Sha256, DateTime ModifiedUtc);

/// <param name="Version">Changes whenever any file of the skill changes (a short hash of all files).</param>
public sealed record SkillSummary(
    string Name,
    string Description,
    string? License,
    string? Compatibility,
    string? AllowedTools,
    IReadOnlyDictionary<string, string> Metadata,
    int FileCount,
    long Size,
    DateTime CreatedUtc,
    DateTime UpdatedUtc,
    string Version);

public sealed record SkillDetail(SkillSummary Skill, string SkillMd, IReadOnlyList<SkillFile> Files);

public sealed record SkillFileContent(string Path, byte[] Data);

/// <param name="Folder">Where the skill was in the upload ("" for its root).</param>
public sealed record SkillImportResult(string Folder, string? Name, string? Error, bool Replaced = false);

/// <summary>
/// A change to a skill. The skill's name always comes from the frontmatter of SKILL.md (given as <see cref="SkillMd"/>
/// or as a file named SKILL.md); a different name there renames the skill.
/// </summary>
/// <param name="Files">Files to add or overwrite.</param>
/// <param name="DeleteFiles">Paths to remove.</param>
/// <param name="ReplaceFiles">Remove every file not in <see cref="Files"/> (SKILL.md is kept unless a new one is given).</param>
/// <summary>A skill with its files (no contents), as the desktop folder shows it.</summary>
public sealed record SkillListing(SkillSummary Skill, IReadOnlyList<SkillFile> Files);

/// <summary>
/// A folder in the desktop folder's Skills that isn't a skill yet: files arrive one by one (in any order), and it becomes a
/// skill as soon as it holds a valid SKILL.md. <see cref="Error"/> says what is missing.
/// </summary>
public sealed record SkillDraft(string Folder, IReadOnlyList<SkillFile> Files, DateTime ModifiedUtc, string Error);

public sealed record SkillChange(
    string? SkillMd = null,
    IReadOnlyList<SkillFileContent>? Files = null,
    IReadOnlyList<string>? DeleteFiles = null,
    bool ReplaceFiles = false);

/// <summary>
/// The user's Agent Skills (https://agentskills.io): folders with a SKILL.md and optional scripts, references and
/// assets. Kept in their own tables inside the knowledge file (like blobs and activity), so they travel with it.
/// </summary>
public sealed class SkillStore
{
    private const string Skills = "sixthsense_skills";
    private const string Files = "sixthsense_skill_files";
    private const string Drafts = "sixthsense_skill_drafts";

    public const long MaxFileBytes = 10_000_000;
    public const long MaxSkillBytes = 25_000_000;
    public const int MaxFiles = 500;
    private const int MaxPathLength = 260;

    private sealed record SkillRow(string Name, DateTime Created, DateTime Updated);

    private readonly string _connectionString;

    public SkillStore(string file)
    {
        _connectionString = new SqliteConnectionStringBuilder { DataSource = file, Pooling = false, DefaultTimeout = 30 }.ToString();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {Skills} (name TEXT PRIMARY KEY, created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS {Files} (
              skill TEXT NOT NULL, path TEXT NOT NULL, size INTEGER NOT NULL, is_text INTEGER NOT NULL, sha256 TEXT NOT NULL,
              modified_utc TEXT NOT NULL, data BLOB NOT NULL, PRIMARY KEY (skill, path));
            CREATE TABLE IF NOT EXISTS {Drafts} (folder TEXT NOT NULL, path TEXT NOT NULL, modified_utc TEXT NOT NULL, data BLOB NOT NULL, PRIMARY KEY (folder, path));
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Raised after every change to skills or drafts (the desktop folder's tree depends on them).</summary>
    public event Action? Changed;

    // ------------------------------------------------------------------ read

    public IReadOnlyList<SkillSummary> List()
    {
        using var c = Open();
        var files = ReadFileInfos(c, null);
        var result = new List<SkillSummary>();
        foreach (var (name, created, updated) in ReadSkills(c, null))
        {
            var list = files.GetValueOrDefault(name) ?? [];
            if (ReadData(c, name, SkillMarkdown.FileName) is not { } md) continue;
            result.Add(Summary(name, Encoding.UTF8.GetString(md), list, created, updated));
        }
        return result.OrderBy(s => s.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>Every skill with its file list, by name.</summary>
    public IReadOnlyList<SkillListing> ListWithFiles()
    {
        using var c = Open();
        var files = ReadFileInfos(c, null);
        var result = new List<SkillListing>();
        foreach (var (name, created, updated) in ReadSkills(c, null))
        {
            var list = files.GetValueOrDefault(name) ?? [];
            if (ReadData(c, name, SkillMarkdown.FileName) is not { } md) continue;
            result.Add(new SkillListing(Summary(name, Encoding.UTF8.GetString(md), list, created, updated), list));
        }
        return result.OrderBy(s => s.Skill.Name, StringComparer.Ordinal).ToList();
    }

    public SkillDetail? Get(string name)
    {
        using var c = Open();
        return Get(c, name);
    }

    public bool Exists(string name)
    {
        using var c = Open();
        return ReadSkills(c, name).Count > 0;
    }

    public (SkillFile Info, byte[] Data)? GetFile(string name, string path)
    {
        if (!TryNormalizePath(path, out var p)) return null;
        using var c = Open();
        if (ReadFileInfos(c, name).GetValueOrDefault(name)?.FirstOrDefault(f => f.Path == p) is not { } info) return null;
        return ReadData(c, name, p) is { } data ? (info, data) : null;
    }

    /// <summary>Every file of the skill, SKILL.md first.</summary>
    public IReadOnlyList<SkillFileContent>? GetAllFiles(string name)
    {
        using var c = Open();
        if (ReadSkills(c, name).Count == 0) return null;
        return ReadAllData(c, name);
    }

    // ------------------------------------------------------------------ write

    /// <summary>Adds a new skill; fails if one with the same name exists.</summary>
    public SkillDetail Create(SkillChange change) => Write(null, change, overwrite: false);

    /// <summary>Changes an existing skill (and renames it when SKILL.md has a new name).</summary>
    public SkillDetail Update(string name, SkillChange change) => Write(name, change, overwrite: false);

    /// <summary>Adds a skill, or replaces all files of the existing one with the same name (imports).</summary>
    public SkillDetail Put(SkillChange change) => Write(null, change with { ReplaceFiles = true }, overwrite: true);

    /// <summary>Saves uploaded skills (see <see cref="SkillPackage.Split"/>); existing ones are only replaced with <paramref name="replace"/>.</summary>
    public IReadOnlyList<SkillImportResult> Import(IReadOnlyList<SkillUpload> uploads, bool replace)
    {
        var results = new List<SkillImportResult>();
        foreach (var u in uploads)
        {
            string? name = null;
            try
            {
                var md = u.Files.First(f => string.Equals(f.Path, SkillMarkdown.FileName, StringComparison.OrdinalIgnoreCase));
                name = SkillMarkdown.Parse(Encoding.UTF8.GetString(md.Data)).Name;
                var exists = Exists(name);
                if (exists && !replace) throw new SkillException(SkillError.Conflict, $"A skill named '{name}' already exists; import it again with replace to overwrite it.");
                Put(new SkillChange(Files: u.Files));
                results.Add(new SkillImportResult(u.Folder, name, null, exists));
            }
            catch (SkillException e) { results.Add(new SkillImportResult(u.Folder, name, e.Message)); }
        }
        return results;
    }

    public bool Delete(string name)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var deleted = Exec(c, tx, $"DELETE FROM {Skills} WHERE name = $n", ("$n", name)) > 0;
        Exec(c, tx, $"DELETE FROM {Files} WHERE skill = $n", ("$n", name));
        tx.Commit();
        if (deleted) Changed?.Invoke();
        return deleted;
    }

    private SkillDetail Write(string? current, SkillChange change, bool overwrite)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();

        DateTime? created = null;
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var previous = new Dictionary<string, SkillFile>(StringComparer.Ordinal);
        if (current is not null)
        {
            if (ReadSkills(c, current, tx).FirstOrDefault() is not { } existing) throw SkillException.NotFound(current);
            created = existing.Created;
            foreach (var f in ReadAllData(c, current, tx)) files[f.Path] = f.Data;
            foreach (var f in ReadFileInfos(c, current, tx).GetValueOrDefault(current) ?? []) previous[f.Path] = f;
        }

        if (change.ReplaceFiles)
            foreach (var path in files.Keys.Where(p => p != SkillMarkdown.FileName).ToList()) files.Remove(path);
        foreach (var path in change.DeleteFiles ?? [])
        {
            var p = NormalizePath(path);
            if (p == SkillMarkdown.FileName) throw SkillException.Invalid("SKILL.md can't be deleted; delete the skill instead.");
            if (!files.Remove(p)) throw SkillException.Invalid($"The skill has no file '{p}'.");
        }
        foreach (var f in change.Files ?? [])
        {
            var p = NormalizePath(f.Path);
            if (files.Keys.FirstOrDefault(k => k != p && string.Equals(k, p, StringComparison.OrdinalIgnoreCase)) is { } clash)
                throw SkillException.Invalid($"'{p}' differs from the existing file '{clash}' only in case, which some file systems can't hold.");
            files[p] = f.Data;
        }
        if (change.SkillMd is not null) files[SkillMarkdown.FileName] = Encoding.UTF8.GetBytes(change.SkillMd);

        if (!files.TryGetValue(SkillMarkdown.FileName, out var md))
            throw SkillException.Invalid("A skill needs a SKILL.md with 'name' and 'description' in its frontmatter.");
        if (!IsText(md)) throw SkillException.Invalid("SKILL.md must be UTF-8 text.");
        var manifest = SkillMarkdown.Parse(Encoding.UTF8.GetString(md));
        if (files.Count > MaxFiles) throw SkillException.Invalid($"A skill can have at most {MaxFiles} files.");
        if (files.FirstOrDefault(f => f.Value.LongLength > MaxFileBytes) is { Key: not null } big)
            throw SkillException.Invalid($"'{big.Key}' is larger than {MaxFileBytes / 1_000_000} MB.");
        if (files.Values.Sum(d => d.LongLength) > MaxSkillBytes)
            throw SkillException.Invalid($"The skill's files add up to more than {MaxSkillBytes / 1_000_000} MB.");

        var name = manifest.Name;
        if (name != current && ReadSkills(c, name, tx).FirstOrDefault() is { } other)
        {
            if (!overwrite) throw SkillException.Conflict(name);
            created ??= other.Created;
            foreach (var f in ReadFileInfos(c, name, tx).GetValueOrDefault(name) ?? []) previous.TryAdd(f.Path, f);
        }

        var now = DateTime.UtcNow;
        foreach (var n in new[] { current, name }.OfType<string>().Distinct())
        {
            Exec(c, tx, $"DELETE FROM {Skills} WHERE name = $n", ("$n", n));
            Exec(c, tx, $"DELETE FROM {Files} WHERE skill = $n", ("$n", n));
        }
        Exec(c, tx, $"INSERT INTO {Skills} (name, created_utc, updated_utc) VALUES ($n, $c, $u)",
            ("$n", name), ("$c", Iso(created ?? now)), ("$u", Iso(now)));
        foreach (var (path, data) in files)
        {
            var sha = Sha(data);
            // Unchanged files keep their date, so it says when each one last changed.
            var modified = previous.TryGetValue(path, out var p) && p.Sha256 == sha ? p.ModifiedUtc : now;
            Exec(c, tx, $"INSERT INTO {Files} (skill, path, size, is_text, sha256, modified_utc, data) VALUES ($s, $p, $size, $t, $sha, $m, $d)",
                ("$s", name), ("$p", path), ("$size", data.LongLength), ("$t", IsText(data) ? 1 : 0), ("$sha", sha), ("$m", Iso(modified)), ("$d", data));
        }
        tx.Commit();
        Changed?.Invoke();
        return Get(c, name)!;
    }

    // ------------------------------------------------------------------ drafts (desktop folder)

    public IReadOnlyList<SkillDraft> ListDrafts()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT folder, path, modified_utc, length(data), data FROM {Drafts}";
        using var r = cmd.ExecuteReader();
        var rows = new List<(string Folder, string Path, DateTime Modified, byte[] Data)>();
        while (r.Read()) rows.Add((r.GetString(0), r.GetString(1), ParseIso(r.GetString(2)), (byte[])r["data"]));
        return rows.GroupBy(x => x.Folder, StringComparer.Ordinal)
            .Select(g =>
            {
                var files = g.Where(x => x.Path.Length > 0)
                    .Select(x => new SkillFile(x.Path, x.Data.LongLength, IsText(x.Data), Sha(x.Data), x.Modified))
                    .OrderBy(f => Order(f.Path)).ToList();
                var md = g.FirstOrDefault(x => x.Path == SkillMarkdown.FileName).Data;
                return new SkillDraft(g.Key, files, g.Max(x => x.Modified), DraftError(md));
            })
            .OrderBy(d => d.Folder, StringComparer.Ordinal).ToList();
    }

    public bool DraftExists(string folder)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT count(*) FROM {Drafts} WHERE folder = $f";
        cmd.Parameters.AddWithValue("$f", folder);
        return (long)cmd.ExecuteScalar()! > 0;
    }

    public byte[]? GetDraftFile(string folder, string path)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT data FROM {Drafts} WHERE folder = $f AND path = $p AND path <> ''";
        cmd.Parameters.AddWithValue("$f", folder);
        cmd.Parameters.AddWithValue("$p", path);
        return cmd.ExecuteScalar() as byte[];
    }

    /// <summary>An empty draft folder (made in the desktop folder before anything was put in it).</summary>
    public void CreateDraft(string folder)
    {
        CheckDraftFolder(folder);
        using var c = Open();
        using var tx = c.BeginTransaction();
        Exec(c, tx, $"INSERT OR IGNORE INTO {Drafts} (folder, path, modified_utc, data) VALUES ($f, '', $m, x'')", ("$f", folder), ("$m", Iso(DateTime.UtcNow)));
        tx.Commit();
        Changed?.Invoke();
    }

    /// <summary>Adds or replaces a file of a draft; returns the skill if the draft became one.</summary>
    public SkillDetail? PutDraftFile(string folder, string path, byte[] data)
    {
        CheckDraftFolder(folder);
        var p = NormalizePath(path);
        if (data.LongLength > MaxFileBytes) throw SkillException.Invalid($"'{p}' is larger than {MaxFileBytes / 1_000_000} MB.");
        using (var c = Open())
        using (var tx = c.BeginTransaction())
        {
            Exec(c, tx, $"INSERT OR REPLACE INTO {Drafts} (folder, path, modified_utc, data) VALUES ($f, $p, $m, $d)",
                ("$f", folder), ("$p", p), ("$m", Iso(DateTime.UtcNow)), ("$d", data));
            // The folder itself, so it stays when its files are removed again.
            Exec(c, tx, $"INSERT OR IGNORE INTO {Drafts} (folder, path, modified_utc, data) VALUES ($f, '', $m, x'')", ("$f", folder), ("$m", Iso(DateTime.UtcNow)));
            using var size = c.CreateCommand();
            size.Transaction = tx;
            size.CommandText = $"SELECT coalesce(sum(length(data)), 0) FROM {Drafts} WHERE folder = $f";
            size.Parameters.AddWithValue("$f", folder);
            if ((long)size.ExecuteScalar()! > MaxSkillBytes) throw SkillException.Invalid($"The files in '{folder}' add up to more than {MaxSkillBytes / 1_000_000} MB.");
            tx.Commit();
        }
        Changed?.Invoke();
        return TryPromote(folder);
    }

    public bool DeleteDraftFile(string folder, string path)
    {
        if (!TryNormalizePath(path, out var p)) return false;
        return ExecDrafts($"DELETE FROM {Drafts} WHERE folder = $f AND path = $p", ("$f", folder), ("$p", p)) > 0;
    }

    /// <summary>Removes a draft's files below <paramref name="dir"/> (or the whole draft).</summary>
    public bool DeleteDraft(string folder, string? dir = null) => dir is null
        ? ExecDrafts($"DELETE FROM {Drafts} WHERE folder = $f", ("$f", folder)) > 0
        : ExecDrafts($"DELETE FROM {Drafts} WHERE folder = $f AND substr(path, 1, length($d) + 1) = $d || '/'", ("$f", folder), ("$d", dir)) > 0;

    public void RenameDraft(string folder, string newFolder)
    {
        CheckDraftFolder(newFolder);
        if (folder == newFolder) return;
        if (DraftExists(newFolder) || Exists(newFolder)) throw SkillException.Conflict(newFolder);
        ExecDrafts($"UPDATE {Drafts} SET folder = $n WHERE folder = $f", ("$f", folder), ("$n", newFolder));
    }

    /// <summary>Moves a draft's file or folder (<paramref name="from"/> → <paramref name="to"/>, both relative to the draft).</summary>
    public void MoveDraftPath(string folder, string from, string to)
    {
        var (f, t) = (NormalizePath(from), NormalizePath(to));
        ExecDrafts($"UPDATE {Drafts} SET path = $t || substr(path, length($f) + 1) WHERE folder = $d AND (path = $f OR substr(path, 1, length($f) + 1) = $f || '/')",
            ("$d", folder), ("$f", f), ("$t", t));
        TryPromote(folder);
    }

    /// <summary>Turns the draft into a skill if it has a valid SKILL.md whose name is free.</summary>
    public SkillDetail? TryPromote(string folder)
    {
        List<SkillFileContent> files;
        using (var c = Open())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT path, data FROM {Drafts} WHERE folder = $f AND path <> ''";
            cmd.Parameters.AddWithValue("$f", folder);
            using var r = cmd.ExecuteReader();
            files = [];
            while (r.Read()) files.Add(new SkillFileContent(r.GetString(0), (byte[])r["data"]));
        }
        var md = files.FirstOrDefault(f => f.Path == SkillMarkdown.FileName)?.Data;
        if (md is null || DraftError(md).Length > 0) return null;
        try
        {
            var skill = Create(new SkillChange(Files: files));
            DeleteDraft(folder);
            return skill;
        }
        catch (SkillException) { return null; }
    }

    /// <summary>Why a draft with this SKILL.md isn't a skill yet ("" if it can become one).</summary>
    private string DraftError(byte[]? skillMd)
    {
        if (skillMd is null) return "Waiting for a SKILL.md with 'name' and 'description' in its frontmatter.";
        try
        {
            var name = SkillMarkdown.Parse(Encoding.UTF8.GetString(skillMd)).Name;
            return Exists(name) ? $"A skill named '{name}' already exists; change the name in SKILL.md." : "";
        }
        catch (SkillException e) { return e.Message; }
    }

    private static void CheckDraftFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || folder.Contains('/') || folder.Contains('\\') || folder is "." or "..")
            throw SkillException.Invalid($"'{folder}' is not a valid folder name.");
    }

    private int ExecDrafts(string sql, params (string Name, object? Value)[] args)
    {
        int n;
        using (var c = Open())
        using (var tx = c.BeginTransaction())
        {
            n = Exec(c, tx, sql, args);
            tx.Commit();
        }
        if (n > 0) Changed?.Invoke();
        return n;
    }

    // ------------------------------------------------------------------ paths

    /// <summary>
    /// A safe relative path inside the skill folder: '/' separators, no '.', '..' or empty segments, nothing absolute.
    /// Throws <see cref="SkillException"/> otherwise. "skill.md" in any case at the root becomes SKILL.md.
    /// </summary>
    public static string NormalizePath(string path) =>
        TryNormalizePath(path, out var p) ? p : throw SkillException.Invalid($"'{path}' is not a valid file path inside a skill (use relative paths like 'scripts/run.py').");

    public static bool TryNormalizePath(string? path, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(path)) return false;
        var p = path.Trim().Replace('\\', '/');
        while (p.StartsWith("./", StringComparison.Ordinal)) p = p[2..];
        if (p.Length == 0 || p.Length > MaxPathLength || p.StartsWith('/') || p.EndsWith('/') || p.Contains(':')) return false;
        var segments = p.Split('/');
        if (segments.Any(s => s.Length == 0 || s is "." or ".." || s != s.Trim() || s.Any(ch => char.IsControl(ch) || ch is '<' or '>' or '"' or '|' or '?' or '*')))
            return false;
        normalized = string.Equals(p, SkillMarkdown.FileName, StringComparison.OrdinalIgnoreCase) ? SkillMarkdown.FileName : p;
        return true;
    }

    /// <summary>Valid UTF-8 without NUL characters.</summary>
    public static bool IsText(byte[] data)
    {
        if (Array.IndexOf(data, (byte)0) >= 0) return false;
        try { _ = Strict.GetString(data); return true; }
        catch (DecoderFallbackException) { return false; }
    }

    private static readonly UTF8Encoding Strict = new(false, true);

    // ------------------------------------------------------------------ helpers

    private SkillDetail? Get(SqliteConnection c, string name)
    {
        if (ReadSkills(c, name).FirstOrDefault() is not { } s) return null;
        if (ReadData(c, name, SkillMarkdown.FileName) is not { } md) return null;
        var files = ReadFileInfos(c, name).GetValueOrDefault(name) ?? [];
        var text = Encoding.UTF8.GetString(md);
        return new SkillDetail(Summary(name, text, files, s.Created, s.Updated), text, files);
    }

    private static SkillSummary Summary(string name, string skillMd, IReadOnlyList<SkillFile> files, DateTime created, DateTime updated)
    {
        SkillManifest m;
        try { m = SkillMarkdown.Parse(skillMd); }
        catch (SkillException) { m = new SkillManifest(name, "", null, null, null, new Dictionary<string, string>()); }
        var version = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', files.Select(f => $"{f.Path}:{f.Sha256}")))))[..12];
        return new SkillSummary(name, m.Description, m.License, m.Compatibility, m.AllowedTools, m.Metadata, files.Count, files.Sum(f => f.Size), created, updated, version);
    }

    private static List<SkillRow> ReadSkills(SqliteConnection c, string? name, SqliteTransaction? tx = null)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT name, created_utc, updated_utc FROM {Skills}" + (name is null ? "" : " WHERE name = $n");
        if (name is not null) cmd.Parameters.AddWithValue("$n", name);
        using var r = cmd.ExecuteReader();
        var list = new List<SkillRow>();
        while (r.Read()) list.Add(new SkillRow(r.GetString(0), ParseIso(r.GetString(1)), ParseIso(r.GetString(2))));
        return list;
    }

    /// <summary>File infos (no data) per skill, SKILL.md first, then by path.</summary>
    private static Dictionary<string, List<SkillFile>> ReadFileInfos(SqliteConnection c, string? name, SqliteTransaction? tx = null)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT skill, path, size, is_text, sha256, modified_utc FROM {Files}" + (name is null ? "" : " WHERE skill = $n");
        if (name is not null) cmd.Parameters.AddWithValue("$n", name);
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<string, List<SkillFile>>(StringComparer.Ordinal);
        while (r.Read())
        {
            if (!map.TryGetValue(r.GetString(0), out var list)) map[r.GetString(0)] = list = [];
            list.Add(new SkillFile(r.GetString(1), r.GetInt64(2), r.GetInt64(3) != 0, r.GetString(4), ParseIso(r.GetString(5))));
        }
        foreach (var list in map.Values) list.Sort((a, b) => Order(a.Path).CompareTo(Order(b.Path)));
        return map;
    }

    private static List<SkillFileContent> ReadAllData(SqliteConnection c, string name, SqliteTransaction? tx = null)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT path, data FROM {Files} WHERE skill = $n";
        cmd.Parameters.AddWithValue("$n", name);
        using var r = cmd.ExecuteReader();
        var list = new List<SkillFileContent>();
        while (r.Read()) list.Add(new SkillFileContent(r.GetString(0), (byte[])r["data"]));
        return list.OrderBy(f => Order(f.Path)).ToList();
    }

    private static byte[]? ReadData(SqliteConnection c, string name, string path)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT data FROM {Files} WHERE skill = $n AND path = $p";
        cmd.Parameters.AddWithValue("$n", name);
        cmd.Parameters.AddWithValue("$p", path);
        return cmd.ExecuteScalar() as byte[];
    }

    /// <summary>Sort key: SKILL.md first, then root files, then folders, alphabetically.</summary>
    private static string Order(string path) =>
        path == SkillMarkdown.FileName ? "0" : (path.Contains('/') ? "2" : "1") + path.ToLowerInvariant();

    private static int Exec(SqliteConnection c, SqliteTransaction tx, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd.ExecuteNonQuery();
    }

    private static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
    private static string Iso(DateTime t) => t.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTime ParseIso(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        return c;
    }
}
