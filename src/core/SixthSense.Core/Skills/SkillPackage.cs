using System.IO.Compression;
using System.Text;

namespace SixthSense.Core.Skills;

/// <summary>One skill found in an upload: its folder in the upload (for messages) and its files relative to that folder.</summary>
public sealed record SkillUpload(string Folder, IReadOnlyList<SkillFileContent> Files);

/// <summary>Skills to and from folders and zip files, laid out as agents expect them: <c>&lt;name&gt;/SKILL.md</c>, <c>&lt;name&gt;/scripts/…</c>.</summary>
public static class SkillPackage
{
    private const long MaxZipBytes = 100_000_000;

    /// <summary>
    /// Finds the skills in a set of files with relative paths (a dropped folder, a zip's entries): every folder holding a
    /// SKILL.md is a skill, and gets the files below it (except those of skills nested inside it). Files outside any
    /// skill, and OS / VCS clutter, are ignored.
    /// </summary>
    public static IReadOnlyList<SkillUpload> Split(IEnumerable<SkillFileContent> files)
    {
        var all = new List<(string Path, byte[] Data)>();
        foreach (var f in files)
        {
            var p = f.Path.Replace('\\', '/').TrimStart('/');
            if (p.Length == 0 || p.EndsWith('/') || IsClutter(p)) continue;
            all.Add((p, f.Data));
        }

        var roots = all
            .Where(f => string.Equals(FileName(f.Path), SkillMarkdown.FileName, StringComparison.OrdinalIgnoreCase))
            .Select(f => Folder(f.Path))
            .Distinct()
            .OrderByDescending(r => r.Length) // deepest first, so nested skills claim their own files
            .ToList();

        var claimed = new HashSet<string>();
        var skills = new List<SkillUpload>();
        foreach (var root in roots)
        {
            var prefix = root.Length == 0 ? "" : root + "/";
            var own = all.Where(f => f.Path.StartsWith(prefix, StringComparison.Ordinal) && claimed.Add(f.Path))
                .Select(f => new SkillFileContent(f.Path[prefix.Length..], f.Data))
                .ToList();
            skills.Add(new SkillUpload(root, own));
        }
        return skills.OrderBy(s => s.Folder, StringComparer.Ordinal).ToList();
    }

    /// <summary>The entries of a zip file (one skill, a folder of skills, or several).</summary>
    public static IReadOnlyList<SkillFileContent> ReadZip(Stream zip)
    {
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read);
        var files = new List<SkillFileContent>();
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue;
            total += entry.Length;
            if (entry.Length > SkillStore.MaxFileBytes || total > MaxZipBytes)
                throw SkillException.Invalid($"The zip file is too large ('{entry.FullName}' and the files before it unpack to more than the limits allow).");
            using var s = entry.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            files.Add(new SkillFileContent(entry.FullName, ms.ToArray()));
        }
        return files;
    }

    /// <summary>A zip with one folder per skill, ready to unpack into a skills directory such as <c>~/.agents/skills</c>.</summary>
    public static byte[] WriteZip(IEnumerable<(string Name, IReadOnlyList<SkillFileContent> Files)> skills)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, files) in skills)
                foreach (var f in files)
                {
                    var entry = zip.CreateEntry($"{name}/{f.Path}", CompressionLevel.Optimal);
                    // Scripts stay executable when unzipped on macOS / Linux.
                    if (f.Path.StartsWith("scripts/", StringComparison.Ordinal)) entry.ExternalAttributes = Convert.ToInt32("100755", 8) << 16;
                    using var w = entry.Open();
                    w.Write(f.Data);
                }
        return ms.ToArray();
    }

    /// <summary>Text of a file for display / transfer; null when it is binary.</summary>
    public static string? Text(byte[] data) => SkillStore.IsText(data) ? Encoding.UTF8.GetString(data).TrimStart('﻿') : null;

    private static string FileName(string path) => path[(path.LastIndexOf('/') + 1)..];
    private static string Folder(string path) => path.LastIndexOf('/') is var i and >= 0 ? path[..i] : "";

    private static bool IsClutter(string path) =>
        path.Split('/').Any(s => s is "__MACOSX" or ".git" or ".DS_Store" or "Thumbs.db" or "desktop.ini" or "node_modules" or "__pycache__");
}
