using System.Text;
using System.Text.RegularExpressions;
using Xberg;

namespace SixthSense.Core.Ingest;

public sealed record ImportedDocument(string Title, string Markdown);

/// <summary>
/// Turns a dropped / uploaded file into markdown for a new note. Markdown and text go in as-is, source code is
/// fenced, and documents (PDF, Office, OpenDocument, HTML, …) are converted in-process by Xberg.
/// </summary>
public static partial class DocumentImporter
{
    private static readonly HashSet<string> MarkdownExtensions = [".md", ".markdown", ".mdx"];
    private static readonly HashSet<string> TextExtensions = [".txt", ".text", ".log"];

    private static readonly Dictionary<string, string> CodeLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        [".cs"] = "csharp", [".fs"] = "fsharp", [".ts"] = "typescript", [".tsx"] = "tsx", [".js"] = "javascript",
        [".jsx"] = "jsx", [".mjs"] = "javascript", [".py"] = "python", [".go"] = "go", [".rs"] = "rust",
        [".java"] = "java", [".kt"] = "kotlin", [".swift"] = "swift", [".rb"] = "ruby", [".php"] = "php",
        [".c"] = "c", [".h"] = "c", [".cpp"] = "cpp", [".hpp"] = "cpp", [".sh"] = "bash", [".ps1"] = "powershell",
        [".sql"] = "sql", [".json"] = "json", [".yaml"] = "yaml", [".yml"] = "yaml", [".toml"] = "toml",
        [".xml"] = "xml", [".css"] = "css", [".scss"] = "scss", [".svelte"] = "svelte", [".vue"] = "vue",
    };

    private static readonly Dictionary<string, string> DocumentMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".pdf"] = "application/pdf",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".doc"] = "application/msword",
        [".xls"] = "application/vnd.ms-excel",
        [".ppt"] = "application/vnd.ms-powerpoint",
        [".odt"] = "application/vnd.oasis.opendocument.text",
        [".ods"] = "application/vnd.oasis.opendocument.spreadsheet",
        [".odp"] = "application/vnd.oasis.opendocument.presentation",
        [".rtf"] = "application/rtf",
        [".epub"] = "application/epub+zip",
        [".html"] = "text/html",
        [".htm"] = "text/html",
        [".csv"] = "text/csv",
    };

    private static readonly ExtractionConfig Config = new() { OutputFormat = OutputFormat.Markdown, DisableOcr = true };

    /// <summary>File extensions accepted by <see cref="ImportAsync"/>, with the leading dot.</summary>
    public static IReadOnlyList<string> SupportedExtensions { get; } =
        [.. MarkdownExtensions, .. TextExtensions, .. CodeLanguages.Keys, .. DocumentMimeTypes.Keys];

    private static readonly Dictionary<string, string> OtherMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif",
        [".webp"] = "image/webp", [".svg"] = "image/svg+xml", [".zip"] = "application/zip", [".mp3"] = "audio/mpeg",
        [".mp4"] = "video/mp4", [".json"] = "application/json",
    };

    /// <summary>Media type used when serving the original file.</summary>
    public static string ContentType(string fileName)
    {
        var ext = Path.GetExtension(fileName);
        if (MarkdownExtensions.Contains(ext.ToLowerInvariant())) return "text/markdown; charset=utf-8";
        if (TextExtensions.Contains(ext.ToLowerInvariant()) || CodeLanguages.ContainsKey(ext)) return "text/plain; charset=utf-8";
        return DocumentMimeTypes.GetValueOrDefault(ext) ?? OtherMimeTypes.GetValueOrDefault(ext) ?? "application/octet-stream";
    }

    /// <summary>Markdown and plain text: the note's markdown <em>is</em> the file, so no separate original is kept.</summary>
    public static bool IsPlainText(string fileName) =>
        Path.GetExtension(fileName).ToLowerInvariant() is var ext && (MarkdownExtensions.Contains(ext) || TextExtensions.Contains(ext));

    public static bool IsSupported(string fileName) =>
        Path.GetExtension(fileName) is var ext && SupportedExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase);

    public static async Task<ImportedDocument> ImportAsync(string fileName, Stream content, CancellationToken ct = default)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        var fallbackTitle = Path.GetFileNameWithoutExtension(fileName).Trim() is { Length: > 0 } t ? t : "Imported";

        string markdown;
        if (MarkdownExtensions.Contains(ext) || TextExtensions.Contains(ext))
            markdown = await ReadTextAsync(content, ct);
        else if (CodeLanguages.TryGetValue(ext, out var lang))
            markdown = $"```{lang}\n{(await ReadTextAsync(content, ct)).TrimEnd()}\n```\n";
        else if (DocumentMimeTypes.TryGetValue(ext, out var mime))
            markdown = await ConvertAsync(content, mime, fileName, ct);
        else
            throw new NotSupportedException($"'{ext}' files are not supported.");

        markdown = markdown.ReplaceLineEndings("\n").Trim() + "\n";
        return new ImportedDocument(FirstHeading(markdown) ?? fallbackTitle, markdown);
    }

    private static async Task<string> ConvertAsync(Stream content, string mime, string fileName, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        var result = await XbergConverter.ExtractAsync(ExtractInput.FromBytes(buffer.ToArray(), mime, fileName), Config);
        if (result.Errors is { Count: > 0 } errors) throw new InvalidDataException(errors[0].Message);
        var text = result.Results.FirstOrDefault()?.Content;
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("No text could be extracted (scanned documents are not supported).");
        return text;
    }

    private static async Task<string> ReadTextAsync(Stream content, CancellationToken ct)
    {
        using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(ct);
    }

    [GeneratedRegex(@"^#[ \t]+(.+?)[ \t#]*$", RegexOptions.Multiline)]
    private static partial Regex H1Regex();

    [GeneratedRegex(@"```.*?```", RegexOptions.Singleline)]
    private static partial Regex FenceRegex();

    private static string? FirstHeading(string markdown)
    {
        var match = H1Regex().Match(FenceRegex().Replace(markdown, ""));
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }
}
