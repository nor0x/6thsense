using System.ComponentModel;
using System.Text;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using SixthSense.Core.Ingest;
using SixthSense.Core.Model;
using SixthSense.Core.Retrieval;
using SixthSense.Core.Storage;
using SixthSense.Core.Views;
using SixthSense.Hosting;

namespace SixthSense.Mcp;

/// <summary>MCP surface of SixthSense: lets any agent read from and write to the user's knowledge.</summary>
[McpServerToolType]
public sealed class KnowledgeTools(CurrentKnowledge knowledge, HybridRetriever retriever, IngestQueue queue, FileImportService importer, IOptions<StorageOptions> storage)
{
    private const long MaxPathBytes = 100_000_000;
    private const int MaxBase64Bytes = 25_000_000;

    [McpServerTool(Name = "search_knowledge", ReadOnly = true), Description(
        "Search the user's personal knowledge base. Returns relevant excerpts with note ids, related entities and linked notes as markdown. " +
        "Use mode 'local' for specific questions and 'global' for broad questions about what the user knows on a theme. " +
        "Pass 'files' to search only within specific notes or imported files (e.g. to answer questions about one document); " +
        "if they fit the token budget, their full content is returned.")]
    public async Task<string> SearchKnowledge(
        [Description("Natural language question or keywords")] string query,
        [Description("'local' (default) or 'global'")] string mode = "local",
        [Description("Number of excerpts to return (1-20)")] int topK = 8,
        [Description("Approximate token budget of the answer")] int maxTokens = 4000,
        [Description("Optional: restrict the search to these notes / files, each given as note id, title or imported file name (see list_files)")] string[]? files = null,
        CancellationToken ct = default)
    {
        var store = await knowledge.StoreAsync();
        IReadOnlyList<Guid>? scope = null;
        if (files is { Length: > 0 })
        {
            var s = await store.GetSnapshotAsync(ct);
            var resolved = files.Select(f => (Name: f, Note: Resolve(s, f))).ToList();
            if (resolved.Where(x => x.Note is null).Select(x => x.Name).ToList() is { Count: > 0 } missing)
                return $"No note or file found for: {string.Join(", ", missing.Select(x => $"'{x}'"))}. Use list_files or list_topics to find it.";
            scope = resolved.Select(x => x.Note!.Id).Distinct().ToList();
        }
        var m = mode.Equals("global", StringComparison.OrdinalIgnoreCase) ? RetrievalMode.Global : RetrievalMode.Local;
        var result = await retriever.RetrieveAsync(store, new RetrievalRequest(query, m, Math.Clamp(topK, 1, 20), maxTokens, scope), ct);
        return result.Markdown;
    }

    [McpServerTool(Name = "import_file", Destructive = false), Description(
        "Add a whole file (PDF, Word, Excel, PowerPoint, OpenDocument, RTF, EPUB, HTML, CSV, markdown, text or source code) to the user's knowledge. " +
        "It is converted to markdown, then chunked, embedded and linked in the background like any note. " +
        "Give either 'path' (a file on this machine; only when SixthSense runs locally) or 'fileName' + 'contentBase64'. " +
        "Scanned PDFs without a text layer yield nothing (no OCR).")]
    public async Task<string> ImportFile(
        [Description("Absolute path of a local file (local mode only)")] string? path = null,
        [Description("File name incl. extension, e.g. 'Q3 report.pdf' (required with contentBase64)")] string? fileName = null,
        [Description("File content, base64 encoded (max 25 MB)")] string? contentBase64 = null,
        [Description("Optional folder path like 'Projects/Alpha'; omit to let SixthSense organize it")] string? folder = null,
        [Description("Replace the note previously imported from a file with the same name instead of adding a new one")] bool replace = false,
        CancellationToken ct = default)
    {
        Stream content;
        if (!string.IsNullOrWhiteSpace(path))
        {
            if (!storage.Value.IsLocal) return "Importing by path is only available when SixthSense runs locally; send fileName + contentBase64 instead.";
            var full = Path.GetFullPath(path);
            if (!File.Exists(full)) return $"File not found: {full}";
            if (new FileInfo(full).Length > MaxPathBytes) return "File is larger than 100 MB.";
            fileName ??= Path.GetFileName(full);
            content = File.OpenRead(full);
        }
        else if (!string.IsNullOrWhiteSpace(contentBase64))
        {
            if (string.IsNullOrWhiteSpace(fileName)) return "fileName (with extension) is required together with contentBase64.";
            if (contentBase64.Length / 4 * 3 > MaxBase64Bytes) return "Content is larger than 25 MB; use 'path' (local mode) or the REST endpoint POST /api/v1/notes/import.";
            try { content = new MemoryStream(Convert.FromBase64String(contentBase64)); }
            catch (FormatException) { return "contentBase64 is not valid base64."; }
        }
        else return "Give either 'path' or 'fileName' + 'contentBase64'.";

        await using (content)
        {
            var r = await importer.ImportAsync(await knowledge.StoreAsync(), knowledge.UserKey, fileName, content, folder, replace, ct);
            if (r.Error is not null) return $"Could not import '{r.FileName}': {r.Error} Supported: {string.Join(" ", DocumentImporter.SupportedExtensions)}";
            return $"{(r.Replaced ? "Replaced" : "Imported")} '{r.FileName}' as note '{r.Title}' (note:{r.NoteId}). " +
                   $"It is being indexed in the background; search_knowledge with files=[\"{r.FileName}\"] asks about just this file.";
        }
    }

    [McpServerTool(Name = "list_files", ReadOnly = true), Description("List the files imported into the user's knowledge (by drag-and-drop, upload or import_file), newest first, with note ids and indexing status.")]
    public async Task<string> ListFiles(CancellationToken ct = default)
    {
        var s = await (await knowledge.StoreAsync()).GetSnapshotAsync(ct);
        var files = s.Notes.Values
            .Select(n => (Note: n, File: KnowledgeSnapshot.FileNameOf(n)))
            .Where(x => x.File is not null)
            .OrderByDescending(x => x.Note.Data.UpdatedUtc)
            .ToList();
        if (files.Count == 0) return "No imported files yet. Use import_file to add one.";
        var sb = new StringBuilder($"# Imported files ({files.Count})\n");
        foreach (var (n, file) in files)
        {
            var status = n.Data.IngestError is { } err ? $"indexing failed: {err}" : n.Data.IngestHash is null ? "indexing…" : "indexed";
            sb.AppendLine($"- {file} — “{n.Data.Title}” (note:{n.Id}), {n.Data.Markdown.Length:N0} chars, updated {n.Data.UpdatedUtc:u}, {status}");
        }
        return sb.ToString().ReplaceLineEndings("\n");
    }

    [McpServerTool(Name = "read_note", ReadOnly = true), Description(
        "Read a note as markdown, by id (from search results, 'note:<id>'), exact title or imported file name. " +
        "Long notes (imported documents) are returned in pages; continue with the given offset.")]
    public async Task<string> ReadNote(
        [Description("Note id, title or imported file name")] string note,
        [Description("Character offset to start reading from")] int offset = 0,
        [Description("Maximum characters to return (1000-100000)")] int maxChars = 40_000,
        CancellationToken ct = default)
    {
        var store = await knowledge.StoreAsync();
        var s = await store.GetSnapshotAsync(ct);
        if (Resolve(s, note) is not { } n) return $"No note found for '{note}'.";
        var links = s.Out(n.Id, Rel.LinksTo).Concat(s.In(n.Id, Rel.LinksTo))
            .Select(e => e.From == n.Id ? e.To : e.From).Distinct()
            .Where(s.Notes.ContainsKey).Select(id => s.Notes[id].Data.Title).ToList();
        var topic = s.TopicOf(n.Id) is { } t ? string.Join(" › ", s.TopicPath(t).Select(p => p.Data.Name)) : null;

        var sb = new StringBuilder()
            .AppendLine("---")
            .AppendLine($"id: {n.Id}")
            .AppendLine($"title: {n.Data.Title}")
            .AppendLine($"updated: {n.Data.UpdatedUtc:O}");
        if (topic is not null) sb.AppendLine($"topic: {topic}");
        if (n.Data.Tags.Count > 0) sb.AppendLine($"tags: [{string.Join(", ", n.Data.Tags)}]");
        if (links.Count > 0) sb.AppendLine($"linked: [{string.Join(", ", links)}]");
        if (KnowledgeSnapshot.FileNameOf(n) is { } file) sb.AppendLine($"file: {file}");

        var markdown = n.Data.Markdown;
        var start = Math.Clamp(offset, 0, markdown.Length);
        var length = Math.Min(Math.Clamp(maxChars, 1000, 100_000), markdown.Length - start);
        if (start > 0 || start + length < markdown.Length) sb.AppendLine($"chars: {start}-{start + length} of {markdown.Length}");
        sb.AppendLine("---").AppendLine().Append(markdown, start, length);
        if (start + length < markdown.Length)
            sb.AppendLine().AppendLine().Append($"[… truncated — call read_note again with offset={start + length} to continue]");
        return sb.ToString().ReplaceLineEndings("\n");
    }

    [McpServerTool(Name = "list_topics", ReadOnly = true), Description("Outline of the user's knowledge: nested topics with summaries and note titles. Good first call to orient yourself.")]
    public async Task<string> ListTopics([Description("Include note titles under each topic")] bool includeNotes = true, CancellationToken ct = default)
    {
        var s = await (await knowledge.StoreAsync()).GetSnapshotAsync(ct);
        var root = ViewService.Topics(s);
        var sb = new StringBuilder($"# Knowledge outline ({s.Notes.Count} notes)\n");
        void Walk(TopicTreeNode node, int depth)
        {
            foreach (var c in node.Children)
            {
                var indent = new string(' ', depth * 2);
                sb.AppendLine($"{indent}- **{c.Name}** ({c.NoteCount} notes){(string.IsNullOrWhiteSpace(c.Summary) ? "" : " — " + c.Summary)}");
                if (includeNotes)
                    foreach (var n in c.Notes) sb.AppendLine($"{indent}  - {n.Title} (note:{n.Id})");
                Walk(c, depth + 1);
            }
        }
        Walk(root, 0);
        return sb.ToString().ReplaceLineEndings("\n");
    }

    [McpServerTool(Name = "explore_entity", ReadOnly = true), Description("Look up a person, project, technology or concept in the user's knowledge graph: description, relations and the notes mentioning it.")]
    public async Task<string> ExploreEntity([Description("Entity name")] string name, CancellationToken ct = default)
    {
        var s = await (await knowledge.StoreAsync()).GetSnapshotAsync(ct);
        var key = EntityExtractor.EntityKey(name);
        var e = s.Entities.Values.FirstOrDefault(x => x.Data.Aliases.Append(x.Data.Name).Any(a => EntityExtractor.EntityKey(a) == key))
                ?? s.Entities.Values.FirstOrDefault(x => EntityExtractor.EntityKey(x.Data.Name).Contains(key));
        if (e is null) return $"No entity named '{name}'. Try search_knowledge instead.";

        var sb = new StringBuilder($"# {e.Data.Name} ({e.Data.Type})\n{e.Data.Description}\n");
        if (e.Data.Aliases.Count > 0) sb.AppendLine($"Also known as: {string.Join(", ", e.Data.Aliases)}");
        sb.AppendLine("\n## Relations");
        foreach (var r in s.Out(e.Id, Rel.RelatedTo).Where(r => s.Entities.ContainsKey(r.To)))
            sb.AppendLine($"- → {s.Entities[r.To].Data.Name}: {r.Description}");
        foreach (var r in s.In(e.Id, Rel.RelatedTo).Where(r => s.Entities.ContainsKey(r.From)))
            sb.AppendLine($"- ← {s.Entities[r.From].Data.Name}: {r.Description}");
        sb.AppendLine("\n## Mentioned in");
        foreach (var m in s.In(e.Id, Rel.Mentions).Where(m => s.Notes.ContainsKey(m.From)))
            sb.AppendLine($"- {s.Notes[m.From].Data.Title} (note:{m.From})");
        return sb.ToString().ReplaceLineEndings("\n");
    }

    [McpServerTool(Name = "remember", Destructive = false), Description(
        "Save new knowledge for the user as a markdown note. Use [[Note Title]] to link to existing notes. " +
        "Prefer one focused note per fact, decision or learning; the note is indexed and organized automatically.")]
    public async Task<string> Remember(
        [Description("Short descriptive title")] string title,
        [Description("Markdown content")] string content,
        [Description("Optional folder path like 'Projects/Alpha'; omit to let SixthSense organize it")] string? folder = null,
        CancellationToken ct = default)
    {
        var note = await (await knowledge.StoreAsync()).CreateNoteAsync(new NoteInput(title, content, folder, Source: "agent"), ct);
        queue.EnqueueNote(knowledge.UserKey, note.Id);
        return $"Saved note '{note.Title}' (note:{note.Id}).";
    }

    [McpServerTool(Name = "update_note"), Description("Replace or append to an existing note's markdown.")]
    public async Task<string> UpdateNote(
        [Description("Note id or exact title")] string note,
        [Description("Markdown content")] string content,
        [Description("'append' (default) or 'replace'")] string mode = "append",
        CancellationToken ct = default)
    {
        var store = await knowledge.StoreAsync();
        var s = await store.GetSnapshotAsync(ct);
        if (Resolve(s, note) is not { } n) return $"No note found for '{note}'.";
        var markdown = mode.Equals("replace", StringComparison.OrdinalIgnoreCase)
            ? content
            : n.Data.Markdown.TrimEnd() + "\n\n" + content;
        await store.UpdateNoteAsync(n.Id, new NotePatch(Markdown: markdown), ct);
        queue.EnqueueNote(knowledge.UserKey, n.Id);
        return $"Updated note '{n.Data.Title}' (note:{n.Id}).";
    }

    private static NoteNode? Resolve(KnowledgeSnapshot s, string idOrTitle)
    {
        var raw = idOrTitle.Trim();
        if (raw.StartsWith("note:", StringComparison.OrdinalIgnoreCase)) raw = raw[5..];
        return Guid.TryParse(raw, out var id) && s.Notes.TryGetValue(id, out var n) ? n : s.FindNoteByTitle(raw) ?? s.FindNoteByFileName(raw);
    }
}
