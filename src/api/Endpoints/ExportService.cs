using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;
using SixthSense.Core.Storage;
using SixthSense.Core.Views;

namespace SixthSense.Endpoints;

public static class ExportService
{
    /// <summary>Consistent copy of the live knowledge file via the SQLite backup API.</summary>
    public static string BackupToTemp(KnowledgeStore store)
    {
        var target = Path.Combine(Path.GetTempPath(), $"sixthsense-{Guid.NewGuid():n}.db");
        using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = store.FilePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        using (var destination = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = target, Pooling = false }.ToString()))
        {
            source.Open();
            destination.Open();
            source.BackupDatabase(destination);
        }
        return target;
    }

    /// <summary>All notes as markdown files (with YAML front matter) laid out like the folder view.</summary>
    public static async Task<byte[]> MarkdownZipAsync(KnowledgeStore store, CancellationToken ct)
    {
        var s = await store.GetSnapshotAsync(ct);
        var tree = ViewService.Tree(s);
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Walk(TreeNode node, string dir)
            {
                foreach (var child in node.Children)
                {
                    if (child.Kind == "folder") { Walk(child, Combine(dir, Sanitize(child.Name))); continue; }
                    if (child.NoteId is not { } id || !s.Notes.TryGetValue(id, out var note)) continue;
                    var name = Combine(dir, Sanitize(note.Data.Title));
                    var path = name + ".md";
                    for (var i = 2; !used.Add(path); i++) path = $"{name} ({i}).md";

                    var sb = new StringBuilder()
                        .AppendLine("---")
                        .AppendLine($"id: {note.Id}")
                        .AppendLine($"title: \"{note.Data.Title.Replace("\"", "\\\"")}\"")
                        .AppendLine($"created: {note.Data.CreatedUtc:O}")
                        .AppendLine($"updated: {note.Data.UpdatedUtc:O}");
                    if (note.Data.Tags.Count > 0) sb.AppendLine($"tags: [{string.Join(", ", note.Data.Tags)}]");
                    if (note.Data.Origin is { } origin)
                    {
                        sb.AppendLine($"source: \"{origin.SourceName.Replace("\"", "\\\"")}\"");
                        if (origin.Url is not null) sb.AppendLine($"source_url: \"{origin.Url.Replace("\"", "%22")}\"");
                        sb.AppendLine($"source_ref: \"{origin.Ref.Replace("\"", "%22")}\"");
                    }
                    sb.AppendLine("---").AppendLine().Append(note.Data.Markdown);

                    var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
                    using var w = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                    w.Write(sb.ToString());
                }
            }
            Walk(tree, "");
        }
        return ms.ToArray();
    }

    private static string Combine(string dir, string name) => dir.Length == 0 ? name : $"{dir}/{name}";

    private static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => invalid.Contains(c) ? '-' : c).ToArray()).Trim().TrimEnd('.');
        return clean.Length == 0 ? "untitled" : clean.Length > 100 ? clean[..100] : clean;
    }
}
