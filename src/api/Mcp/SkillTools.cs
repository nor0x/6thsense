using System.ComponentModel;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SixthSense.Core.Skills;
using SixthSense.Core.Storage;
using SixthSense.Endpoints;
using SixthSense.Hosting;

namespace SixthSense.Mcp;

/// <summary>
/// MCP surface for the user's Agent Skills (https://agentskills.io): agents list, read, create, change and delete them,
/// and install them into the user's skills folder with download_skills.
/// </summary>
[McpServerToolType]
public sealed class SkillTools(CurrentKnowledge knowledge, IOptions<StorageOptions> storage)
{
    /// <summary>Roughly how much file content one download_skills result carries; more skills need another call.</summary>
    private const int MaxDownloadChars = 2_000_000;

    private const string WhereToInstall =
        "Put each skill in its own folder named like the skill, inside the folder where this user keeps Agent Skills: " +
        "usually `.agents/skills/` in the project (only this project) or `~/.agents/skills/` (all projects), which most agents read; " +
        "or your client's own skills folder if the user keeps them there (e.g. `.claude/skills/` or `~/.claude/skills/` for Claude Code). " +
        "If you don't know which folder this user uses, ask them before writing anything. " +
        "If a folder with the same name already exists and differs, ask before replacing it.";

    [McpServerTool(Name = "list_skills", ReadOnly = true), Description(
        "List the Agent Skills (agentskills.io: folders with a SKILL.md and optional scripts, references and assets) the user keeps in SixthSense, " +
        "with name, description, file count and version. Use get_skill to read one, download_skills to install them for this agent, save_skill to create or change one.")]
    public async Task<string> ListSkills(CancellationToken ct = default)
    {
        var skills = (await knowledge.StoreAsync()).Skills.List();
        if (skills.Count == 0) return "The user has no skills in SixthSense yet. Create one with save_skill.";
        var sb = new StringBuilder($"# Skills ({skills.Count})\n");
        foreach (var s in skills)
            sb.AppendLine($"- **{s.Name}** — {s.Description} ({Count(s.FileCount, "file")}, {FormatSize(s.Size)}, updated {s.UpdatedUtc:u}, version {s.Version})");
        sb.AppendLine().Append("Install them with download_skills; read one without installing with get_skill.");
        return sb.ToString().ReplaceLineEndings("\n");
    }

    [McpServerTool(Name = "get_skill", ReadOnly = true), Description(
        "Read one of the user's skills: its SKILL.md (frontmatter and instructions) and the list of bundled files. " +
        "Pass 'file' to read one bundled file (e.g. 'scripts/extract.py'). " +
        "Use it to follow a skill right away without installing it, or to look at a skill before changing it with save_skill.")]
    public async Task<CallToolResult> GetSkill(
        [Description("Skill name, e.g. 'pdf-processing'")] string name,
        [Description("Optional: path of a bundled file, relative to the skill folder")] string? file = null,
        CancellationToken ct = default)
    {
        var store = (await knowledge.StoreAsync()).Skills;
        if (store.Get(name.Trim()) is not { } d) return Error($"No skill named '{name}'. Use list_skills to see the user's skills.");

        if (!string.IsNullOrWhiteSpace(file))
        {
            if (store.GetFile(d.Skill.Name, file) is not { } f)
                return Error($"Skill '{d.Skill.Name}' has no file '{file}'. Its files: {string.Join(", ", d.Files.Select(x => x.Path))}.");
            var info = $"{d.Skill.Name}/{f.Info.Path} ({FormatSize(f.Info.Size)})";
            if (SkillPackage.Text(f.Data) is { } text) return Text($"<file path=\"{d.Skill.Name}/{f.Info.Path}\">\n{WithNewline(text)}</file>");
            var type = Core.Ingest.DocumentImporter.ContentType(f.Info.Path);
            if (type is "image/png" or "image/jpeg" or "image/gif" or "image/webp" && f.Data.Length <= 5_000_000)
                return new CallToolResult { Content = [new TextContentBlock { Text = info }, ImageContentBlock.FromBytes(f.Data, type)] };
            return Text($"{info} is binary ({type}); base64 below.\n<file path=\"{d.Skill.Name}/{f.Info.Path}\" encoding=\"base64\">\n{Convert.ToBase64String(f.Data)}\n</file>");
        }

        var sb = new StringBuilder()
            .AppendLine($"<skill name=\"{d.Skill.Name}\" version=\"{d.Skill.Version}\">")
            .AppendLine(d.SkillMd.TrimEnd());
        if (d.Files.Count > 1)
        {
            sb.AppendLine().AppendLine("<skill_resources>");
            foreach (var f in d.Files.Where(f => f.Path != SkillMarkdown.FileName))
                sb.AppendLine($"  <file size=\"{FormatSize(f.Size)}\">{f.Path}</file>");
            sb.AppendLine("</skill_resources>");
        }
        sb.AppendLine("</skill>").AppendLine()
          .Append("Relative paths in this skill refer to its files: read them with get_skill and 'file'. To install the skill locally, use download_skills.");
        return Text(sb.ToString().ReplaceLineEndings("\n"));
    }

    [McpServerTool(Name = "download_skills", Destructive = false, Idempotent = true), Description(
        "Download the user's skills from SixthSense to install them for this agent. Returns every file of the chosen skills (all by default); " +
        "write each one to <skills folder>/<skill name>/<path>. " + WhereToInstall + " " +
        "When SixthSense runs locally, pass 'saveTo' (the skills folder) and the files are written for you.")]
    public async Task<CallToolResult> DownloadSkills(
        [Description("Optional: names of the skills to download; omit for all of them")] string[]? skills = null,
        [Description("Optional, local mode only: absolute path of the skills folder to write to, e.g. '/home/me/.agents/skills'; each skill becomes a subfolder")] string? saveTo = null,
        [Description("With saveTo: replace skill folders that already exist and differ (ask the user first)")] bool overwrite = false,
        CancellationToken ct = default)
    {
        var store = (await knowledge.StoreAsync()).Skills;
        var all = store.List();
        if (all.Count == 0) return Text("The user has no skills in SixthSense yet.");
        var wanted = skills is { Length: > 0 } ? skills.Select(s => s.Trim()).Distinct().ToList() : all.Select(s => s.Name).ToList();
        if (wanted.Where(w => all.All(s => s.Name != w)).ToList() is { Count: > 0 } missing)
            return Error($"No skill named {string.Join(", ", missing.Select(m => $"'{m}'"))}. The user's skills: {string.Join(", ", all.Select(s => s.Name))}.");
        var chosen = all.Where(s => wanted.Contains(s.Name)).ToList();

        if (!string.IsNullOrWhiteSpace(saveTo)) return SaveToDisk(store, chosen, saveTo, overwrite);

        var blocks = new List<ContentBlock>();
        var listing = new StringBuilder();
        var included = new List<string>();
        var chars = 0;
        foreach (var s in chosen)
        {
            var files = store.GetAllFiles(s.Name) ?? [];
            var rendered = files.Select(f => Render(s.Name, f)).ToList();
            var size = rendered.Sum(r => r.Length);
            if (included.Count > 0 && chars + size > MaxDownloadChars) break;
            chars += size;
            included.Add(s.Name);
            listing.AppendLine($"- {s.Name} (version {s.Version}): {string.Join(", ", files.Select(f => f.Path))}");
            blocks.AddRange(rendered.Select(r => new TextContentBlock { Text = r }));
        }

        var rest = chosen.Select(s => s.Name).Except(included).ToList();
        var intro = new StringBuilder($"# {Count(included.Count, "skill")} from SixthSense\n\n")
            .AppendLine($"Write each <file> below to <skills folder>/<path>. {WhereToInstall}")
            .AppendLine("Files marked encoding=\"base64\" are binary: decode them (e.g. with `base64 -d`) rather than writing the text. Make files under scripts/ executable.")
            .AppendLine()
            .Append(listing);
        if (rest.Count > 0)
            intro.AppendLine().AppendLine($"Not included, to keep this result small: {string.Join(", ", rest)}. Call download_skills again with skills=[{string.Join(", ", rest.Select(r => $"\"{r}\""))}].");
        blocks.Insert(0, new TextContentBlock { Text = intro.ToString().ReplaceLineEndings("\n") });
        return new CallToolResult { Content = blocks };
    }

    [McpServerTool(Name = "save_skill", Destructive = false), Description(
        "Create a skill or change one of the user's skills (agentskills.io format). A new skill needs 'name' (lowercase letters, numbers and hyphens, " +
        "e.g. 'pdf-processing'), 'description' (what it does and when to use it, max 1024 characters) and 'instructions' (the markdown body of SKILL.md); " +
        "or give the complete 'skillMd' including its frontmatter. When changing a skill, give only what changes: description, instructions, " +
        "skillMd, files to add or overwrite, deleteFiles, or newName to rename it. " +
        "To upload a skill folder from this machine (local mode only), give 'path'. Only save or change skills when the user asked for it.")]
    public async Task<string> SaveSkill(
        [Description("Name of the skill to create or change")] string? name = null,
        [Description("What the skill does and when to use it (frontmatter 'description')")] string? description = null,
        [Description("The markdown instructions of SKILL.md (everything after the frontmatter)")] string? instructions = null,
        [Description("Optional: the complete SKILL.md, frontmatter included; replaces the current one")] string? skillMd = null,
        [Description("Optional: files to add or overwrite, with paths relative to the skill folder, e.g. 'scripts/extract.py'. Text as 'content', binary files as 'contentBase64'")] SkillFileInput[]? files = null,
        [Description("Optional: paths of files to remove")] string[]? deleteFiles = null,
        [Description("Optional: rename an existing skill")] string? newName = null,
        [Description("Local mode only: absolute path of a skill folder (with SKILL.md) or a folder of skill folders to upload; replaces skills with the same name")] string? path = null,
        CancellationToken ct = default)
    {
        var store = (await knowledge.StoreAsync()).Skills;
        if (!string.IsNullOrWhiteSpace(path)) return UploadFolder(store, path);
        if (string.IsNullOrWhiteSpace(name) && skillMd is null) return "Give the skill's 'name' (or a complete 'skillMd').";

        var existing = name is not null && store.Exists(name.Trim()) ? name.Trim() : null;
        if (existing is null && newName is not null) return $"No skill named '{name}' to rename. Use list_skills to see the user's skills.";
        try
        {
            var request = new SkillWriteRequest(existing is null ? name?.Trim() : newName?.Trim(), description, instructions, skillMd, files, deleteFiles);
            var d = SkillEndpoints.Save(store, existing, request);
            var verb = existing is null ? "Created" : d.Skill.Name != existing ? $"Renamed '{existing}' to" : "Updated";
            return $"{verb} skill '{d.Skill.Name}' ({Count(d.Files.Count, "file")}: {string.Join(", ", d.Files.Select(f => f.Path))}; version {d.Skill.Version}). " +
                   "The user can see it under Skills in SixthSense; download_skills installs it.";
        }
        catch (SkillException e) { return $"Could not save the skill: {e.Message}"; }
    }

    [McpServerTool(Name = "delete_skill", Destructive = true), Description(
        "Permanently delete one of the user's skills, with all its files, from SixthSense (copies already installed elsewhere stay). " +
        "Cannot be undone: only delete when the user asked for it.")]
    public async Task<string> DeleteSkill([Description("Skill name")] string name, CancellationToken ct = default) =>
        (await knowledge.StoreAsync()).Skills.Delete(name.Trim())
            ? $"Deleted skill '{name.Trim()}'."
            : $"No skill named '{name}'. Use list_skills to see the user's skills.";

    // ------------------------------------------------------------------ local mode

    private CallToolResult SaveToDisk(SkillStore store, IReadOnlyList<SkillSummary> skills, string saveTo, bool overwrite)
    {
        if (!storage.Value.IsLocal) return Error("saveTo is only available when SixthSense runs locally; call download_skills without it and write the files yourself.");
        var root = Path.GetFullPath(saveTo);
        if (File.Exists(root)) return Error($"{root} is a file; give the skills folder instead.");

        var report = new StringBuilder();
        var skipped = new List<string>();
        foreach (var s in skills)
        {
            var dir = Path.Combine(root, s.Name);
            var files = store.GetAllFiles(s.Name) ?? [];
            var targets = files.Select(f => (File: f, Target: Path.GetFullPath(Path.Combine(dir, f.Path)))).ToList();
            if (targets.Any(t => !t.Target.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
                return Error($"Skill '{s.Name}' has a file path that leaves its folder.");
            var differing = targets.Where(t => File.Exists(t.Target) && !File.ReadAllBytes(t.Target).AsSpan().SequenceEqual(t.File.Data)).Select(t => t.File.Path).ToList();
            if (differing.Count > 0 && !overwrite)
            {
                skipped.Add(s.Name);
                report.AppendLine($"- {s.Name}: skipped, {dir} exists and differs ({string.Join(", ", differing)}).");
                continue;
            }
            foreach (var (f, target) in targets)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllBytes(target, f.Data);
                if (!OperatingSystem.IsWindows() && f.Path.StartsWith("scripts/", StringComparison.Ordinal))
                    File.SetUnixFileMode(target, File.GetUnixFileMode(target) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }
            var extra = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(dir, p).Replace('\\', '/')).Except(files.Select(f => f.Path)).ToList();
            report.AppendLine($"- {s.Name}: {Count(files.Count, "file")} written to {dir}" + (extra.Count > 0 ? $" (kept files not in SixthSense: {string.Join(", ", extra)})" : ""));
        }
        if (skipped.Count > 0)
            report.AppendLine().Append($"Ask the user whether to replace {string.Join(", ", skipped)}; if so, call download_skills again with overwrite=true.");
        return Text($"Skills folder {root}:\n{report}".TrimEnd().ReplaceLineEndings("\n"));
    }

    private string UploadFolder(SkillStore store, string path)
    {
        if (!storage.Value.IsLocal) return "Uploading by path is only available when SixthSense runs locally; send the files with 'name', 'skillMd' and 'files' instead.";
        var root = Path.GetFullPath(path);
        if (!Directory.Exists(root)) return $"Folder not found: {root}";
        var files = new List<SkillFileContent>();
        foreach (var file in Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 8, IgnoreInaccessible = true }))
        {
            if (new FileInfo(file).Length > SkillStore.MaxFileBytes) return $"{file} is larger than {SkillStore.MaxFileBytes / 1_000_000} MB.";
            files.Add(new SkillFileContent(Path.GetRelativePath(root, file).Replace('\\', '/'), File.ReadAllBytes(file)));
            if (files.Count > 5000) return $"{root} has too many files; point 'path' at a skill folder.";
        }
        var uploads = SkillPackage.Split(files);
        if (uploads.Count == 0) return $"No SKILL.md found in {root}.";
        var results = store.Import(uploads, replace: true);
        return string.Join("\n", results.Select(r => r.Error is null
            ? $"- {(r.Replaced ? "Replaced" : "Added")} skill '{r.Name}' from {Path.Combine(root, r.Folder)}"
            : $"- {Path.Combine(root, r.Folder)}: {r.Error}"));
    }

    // ------------------------------------------------------------------ helpers

    private static string Render(string skill, SkillFileContent f) =>
        SkillPackage.Text(f.Data) is { } text
            ? $"<file path=\"{skill}/{f.Path}\">\n{WithNewline(text)}</file>"
            : $"<file path=\"{skill}/{f.Path}\" encoding=\"base64\">\n{Convert.ToBase64String(f.Data)}\n</file>";

    /// <summary>File text ends with exactly the newlines it has, plus one if it has none, so "&lt;/file&gt;" starts its own line.</summary>
    private static string WithNewline(string text) => text.EndsWith('\n') ? text : text + "\n";

    private static string Count(int n, string noun) => $"{n} {noun}{(n == 1 ? "" : "s")}";

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0 / 1024.0:0.#} MB"),
    };

    private static CallToolResult Text(string text) => new() { Content = [new TextContentBlock { Text = text }] };
    private static CallToolResult Error(string text) => new() { Content = [new TextContentBlock { Text = text }], IsError = true };
}
