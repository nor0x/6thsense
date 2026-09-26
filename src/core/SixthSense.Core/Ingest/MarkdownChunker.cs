using System.Text;
using Markdig;
using Markdig.Syntax;

namespace SixthSense.Core.Ingest;

public sealed record MarkdownChunk(int Index, string HeadingPath, string Text);

/// <summary>
/// Splits markdown along its heading structure, then packs sections into chunks of roughly
/// <see cref="TargetChars"/> characters. Long sections are split on paragraph boundaries with overlap.
/// </summary>
public sealed class MarkdownChunker
{
    public int TargetChars { get; init; } = 2000;   // ~500 tokens
    public int MaxChars { get; init; } = 3000;
    public int OverlapChars { get; init; } = 200;

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePreciseSourceLocation().Build();

    public IReadOnlyList<MarkdownChunk> Chunk(string title, string markdown)
    {
        var sections = Sections(markdown);
        var chunks = new List<MarkdownChunk>();
        var buffer = new StringBuilder();
        string? bufferHeading = null;

        void Flush()
        {
            var text = buffer.ToString().Trim();
            if (text.Length > 0) chunks.Add(new MarkdownChunk(chunks.Count, bufferHeading ?? title, text));
            buffer.Clear();
            bufferHeading = null;
        }

        foreach (var (headingPath, body) in sections)
        {
            var path = headingPath.Length == 0 ? title : $"{title} > {headingPath}";
            if (body.Length > MaxChars)
            {
                Flush();
                foreach (var piece in SplitLong(body)) chunks.Add(new MarkdownChunk(chunks.Count, path, piece));
                continue;
            }
            if (buffer.Length > 0 && buffer.Length + body.Length > TargetChars) Flush();
            bufferHeading ??= path;
            if (buffer.Length > 0) buffer.Append("\n\n");
            buffer.Append(body);
        }
        Flush();
        return chunks;
    }

    private static List<(string HeadingPath, string Body)> Sections(string markdown)
    {
        var result = new List<(string, string)>();
        if (string.IsNullOrWhiteSpace(markdown)) return result;

        var doc = Markdown.Parse(markdown, Pipeline);
        var stack = new List<(int Level, string Text)>();
        var start = 0;
        var currentPath = "";

        void Add(int end)
        {
            var body = markdown[start..Math.Min(end, markdown.Length)].Trim();
            if (body.Length > 0) result.Add((currentPath, body));
        }

        foreach (var heading in doc.Descendants<HeadingBlock>())
        {
            Add(heading.Span.Start);
            var text = heading.Inline is null ? "" : string.Concat(heading.Inline.Descendants<Markdig.Syntax.Inlines.LiteralInline>().Select(l => l.Content.ToString()));
            stack.RemoveAll(h => h.Level >= heading.Level);
            stack.Add((heading.Level, text.Trim()));
            currentPath = string.Join(" > ", stack.Select(h => h.Text).Where(t => t.Length > 0));
            start = heading.Span.Start;
        }
        Add(markdown.Length);
        return result;
    }

    private IEnumerable<string> SplitLong(string body)
    {
        var paragraphs = body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var sb = new StringBuilder();
        foreach (var p in paragraphs.SelectMany(SplitParagraph))
        {
            if (sb.Length > 0 && sb.Length + p.Length > TargetChars)
            {
                var text = sb.ToString();
                yield return text;
                sb.Clear();
                if (OverlapChars > 0) sb.Append(text[Math.Max(0, text.Length - OverlapChars)..]).Append("\n\n");
            }
            if (sb.Length > 0 && !sb.ToString().EndsWith("\n\n")) sb.Append("\n\n");
            sb.Append(p);
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    private IEnumerable<string> SplitParagraph(string p)
    {
        if (p.Length <= MaxChars) { yield return p; yield break; }
        for (var i = 0; i < p.Length; i += TargetChars)
            yield return p.Substring(i, Math.Min(TargetChars, p.Length - i));
    }
}
