using System.Globalization;
using System.Text;

namespace SixthSense.Core.Connectors;

/// <summary>
/// Compact markdown for agents (MCP tools, and the REST API with <c>format=markdown</c>): every item carries the ref
/// to read or save it with, and whether it is already in the knowledge.
/// </summary>
public static class ConnectorMarkdown
{
    public static string Connections(IReadOnlyList<ConnectorStatus> connectors)
    {
        var sb = new StringBuilder("# Connected services\n");
        var connected = connectors.Where(c => c.Connection is not null).ToList();
        if (connected.Count == 0) sb.AppendLine("\nNothing is connected yet. The user can connect services in SixthSense under **Connectors**.");
        foreach (var c in connected)
        {
            var conn = c.Connection!;
            sb.AppendLine().Append($"## {c.Name} (`{c.Id}`): {conn.Account}");
            if (conn.DisplayName is { Length: > 0 } name && name != conn.Account) sb.Append($" ({name})");
            sb.AppendLine();
            if (conn.LastError is { } error) sb.AppendLine($"**Needs to be connected again** in SixthSense → Connectors: {error}");
            sb.AppendLine("Sources:");
            foreach (var s in c.Sources) sb.AppendLine($"- `{s.Id}` {s.Name}: {s.Hint}");
            if (c.Api is { } api)
            {
                var tool = c.Id == MicrosoftGraphConnector.ConnectorId ? "MCP tool `microsoft_graph_get`; " : "";
                sb.AppendLine($"Direct API: {api}, read-only as the user, for anything the sources don't cover ({tool}REST `GET /api/v1/connectors/{c.Id}/api?path=…`). Granted: {c.ApiPermissions}.");
            }
        }
        var others = connectors.Where(c => c.Connection is null).ToList();
        if (others.Count > 0)
        {
            sb.AppendLine().AppendLine("## Not connected");
            foreach (var c in others)
                sb.AppendLine($"- {c.Name} (`{c.Id}`): {(c.Configured ? "the user can connect it in SixthSense → Connectors" : "not set up on this server")}");
        }
        if (connected.Count > 0)
            sb.AppendLine().AppendLine("search_connected finds items (a ref each); read_connected returns one in full; save_connected adds items to the user's knowledge, which remembers where they came from.");
        return sb.ToString();
    }

    public static string Results(ConnectorStatus connector, ExternalQuery query, ExternalPage page)
    {
        var sb = new StringBuilder($"# {connector.Name}");
        if (connector.Connection is { } conn) sb.Append($" ({conn.Account})");
        sb.Append($": {page.Items.Count} result{(page.Items.Count == 1 ? "" : "s")}");
        if (query.Text is { Length: > 0 } text) sb.Append($" for \"{text}\"");
        if (query.Since is { } since) sb.Append($", since {since:yyyy-MM-dd}");
        if (query.Until is { } until) sb.Append($", until {until:yyyy-MM-dd}");
        sb.AppendLine();

        foreach (var group in page.Items.GroupBy(i => i.Source))
        {
            sb.AppendLine().AppendLine($"## {connector.Sources.FirstOrDefault(s => s.Id == group.Key)?.Name ?? group.Key}");
            var n = 0;
            foreach (var i in group)
            {
                var meta = new[] { i.Author, Date(i.DateUtc, group.Key), i.Details }.Where(x => !string.IsNullOrWhiteSpace(x));
                sb.AppendLine($"{++n}. **{i.Title}** — {string.Join(" · ", meta)}");
                sb.Append($"   ref: `{i.Ref}`");
                if (i.NoteId is { } note) sb.Append($" · saved as note:{note}");
                sb.AppendLine();
                if (i.Snippet is { Length: > 0 } snippet) sb.AppendLine($"   > {snippet}");
            }
        }
        if (page.Items.Count == 0) sb.AppendLine().AppendLine("_Nothing found._");
        if (page.Warnings is { Count: > 0 } warnings)
        {
            sb.AppendLine().AppendLine("Skipped:");
            foreach (var w in warnings) sb.AppendLine($"- {w}");
        }
        if (page.Next is { } next) sb.AppendLine().AppendLine($"More results: search again with cursor=\"{next}\".");
        return sb.ToString();
    }

    /// <summary>One item in full, paged like read_note.</summary>
    public static string Document(ExternalDocument doc, ConnectorStatus connector, int offset = 0, int maxChars = 20_000)
    {
        var i = doc.Item;
        var sb = new StringBuilder("---\n")
            .AppendLine($"ref: {i.Ref}")
            .Append($"source: {connector.Sources.FirstOrDefault(s => s.Id == i.Source)?.Name ?? i.Source}");
        if (connector.Connection is { } conn) sb.Append($" ({conn.Account})");
        sb.AppendLine();
        if (i.Url is { Length: > 0 } url) sb.AppendLine($"url: {url}");
        if (i.DateUtc is { } date) sb.AppendLine($"date: {date.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)}");
        if (i.FileName is { } file) sb.AppendLine($"file: {file}");
        sb.AppendLine(i.NoteId is { } note ? $"saved: note:{note}" : "saved: no (save_connected adds it to the knowledge)");

        var markdown = doc.Markdown;
        var start = Math.Clamp(offset, 0, markdown.Length);
        var length = Math.Min(Math.Clamp(maxChars, 1000, 100_000), markdown.Length - start);
        if (start > 0 || start + length < markdown.Length) sb.AppendLine($"chars: {start}-{start + length} of {markdown.Length}");
        sb.AppendLine("---").AppendLine().Append(markdown, start, length);
        if (start + length < markdown.Length)
            sb.AppendLine().AppendLine().Append($"[… truncated — read again with offset={start + length} to continue]");
        return sb.ToString().ReplaceLineEndings("\n");
    }

    public static string Saved(IReadOnlyList<SaveResult> results)
    {
        var sb = new StringBuilder();
        foreach (var r in results)
            sb.AppendLine(r.Error is { } error
                ? $"- Could not save `{r.Ref}`: {error}"
                : $"- {(r.Updated ? "Updated" : "Saved")} '{r.Title}' (note:{r.NoteId}) from `{r.Ref}`");
        if (results.Any(r => r.Error is null)) sb.AppendLine("Saved items are indexed in the background; search_knowledge finds them shortly.");
        return sb.ToString();
    }

    /// <summary>The item's date in a result line. Events and tasks carry their times and due dates in the details already.</summary>
    private static string? Date(DateTime? utc, string source) => (utc, source) switch
    {
        (null, _) or (_, "todo") => null,
        ({ } d, "mail") => d.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture),
        ({ } d, "calendar") => d.ToString("ddd yyyy-MM-dd", CultureInfo.InvariantCulture),
        ({ } d, _) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
    };
}
