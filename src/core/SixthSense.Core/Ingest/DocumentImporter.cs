using System.Text;
using System.Text.RegularExpressions;
using SixthSense.Core.AI;
using Xberg;

namespace SixthSense.Core.Ingest;

/// <param name="Images">Images in the file worth describing (photos, scans, figures); see <see cref="VisualExtractor"/>.</param>
public sealed record ImportedDocument(string Title, string Markdown, int Images = 0);

/// <summary>
/// Turns a dropped / uploaded file into markdown for a new note. Markdown and text go in as-is, source code is
/// fenced, and documents (PDF, Office, OpenDocument, HTML, …) and images are converted in-process by Xberg.
/// Images are not described here (that needs a vision model and runs during ingest); the text around them is kept.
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

    private static readonly Dictionary<string, string> ImageMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif",
        [".webp"] = "image/webp", [".bmp"] = "image/bmp", [".tif"] = "image/tiff", [".tiff"] = "image/tiff",
    };

    /// <summary>File extensions accepted by <see cref="ImportAsync"/>, with the leading dot.</summary>
    public static IReadOnlyList<string> SupportedExtensions { get; } =
        [.. MarkdownExtensions, .. TextExtensions, .. CodeLanguages.Keys, .. DocumentMimeTypes.Keys, .. ImageMimeTypes.Keys];

    private static readonly Dictionary<string, string> OtherMimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".svg"] = "image/svg+xml", [".zip"] = "application/zip", [".mp3"] = "audio/mpeg", [".wav"] = "audio/wav",
        [".mp4"] = "video/mp4", [".webm"] = "video/webm", [".mov"] = "video/quicktime", [".json"] = "application/json",
    };

    /// <summary>Media type used when serving the original file.</summary>
    public static string ContentType(string fileName)
    {
        var ext = Path.GetExtension(fileName);
        if (MarkdownExtensions.Contains(ext.ToLowerInvariant())) return "text/markdown; charset=utf-8";
        if (TextExtensions.Contains(ext.ToLowerInvariant()) || CodeLanguages.ContainsKey(ext)) return "text/plain; charset=utf-8";
        return DocumentMimeTypes.GetValueOrDefault(ext) ?? ImageMimeTypes.GetValueOrDefault(ext) ?? OtherMimeTypes.GetValueOrDefault(ext) ?? "application/octet-stream";
    }

    public static bool IsImage(string fileName) => ImageMimeTypes.ContainsKey(Path.GetExtension(fileName));

    /// <summary>Documents and images: converted by Xberg, so they may hold images to describe.</summary>
    public static bool IsConverted(string fileName) =>
        Path.GetExtension(fileName) is var ext && (DocumentMimeTypes.ContainsKey(ext) || ImageMimeTypes.ContainsKey(ext));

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
        var images = 0;
        if (MarkdownExtensions.Contains(ext) || TextExtensions.Contains(ext))
            markdown = await ReadTextAsync(content, ct);
        else if (CodeLanguages.TryGetValue(ext, out var lang))
            markdown = $"```{lang}\n{(await ReadTextAsync(content, ct)).TrimEnd()}\n```\n";
        else if (IsConverted(fileName))
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, ct);
            var doc = await ExtractAsync(buffer.ToArray(), fileName);
            images = doc.Images?.Count(i => VisualExtractor.IsWorthDescribing(i, new VisionOptions().MinImageArea)) ?? 0;
            markdown = StripImagePlaceholders(doc.Content ?? "");
            if (string.IsNullOrWhiteSpace(markdown) && images == 0)
                throw new InvalidDataException("No text could be extracted (scanned documents need a vision model).");
        }
        else
            throw new NotSupportedException($"'{ext}' files are not supported.");

        markdown = markdown.ReplaceLineEndings("\n").Trim();
        markdown = markdown.Length == 0 ? "" : markdown + "\n";
        return new ImportedDocument(FirstHeading(markdown) ?? fallbackTitle, markdown, images);
    }

    /// <summary>
    /// Converts a document or image with Xberg. Images are extracted too, each marked in the markdown by a placeholder
    /// <c>![alt](image_N.ext)</c> (see <see cref="ImagePlaceholderRegex"/>); <paramref name="jpeg"/> re-encodes them.
    /// </summary>
    internal static async Task<ExtractedDocument> ExtractAsync(byte[] bytes, string fileName, bool jpeg = false)
    {
        var ext = Path.GetExtension(fileName);
        var mime = DocumentMimeTypes.GetValueOrDefault(ext) ?? ImageMimeTypes.GetValueOrDefault(ext)
            ?? throw new NotSupportedException($"'{ext}' files are not supported.");
        var images = new ImageExtractionConfig { ExtractImages = true, InjectPlaceholders = true };
        if (jpeg) images = images with { OutputFormat = new ImageOutputFormat.Jpeg(85) };
        var config = new ExtractionConfig { OutputFormat = OutputFormat.Markdown, DisableOcr = true, Images = images };
        var result = await XbergConverter.ExtractAsync(ExtractInput.FromBytes(bytes, mime, fileName), config);
        if (result.Errors is { Count: > 0 } errors) throw new InvalidDataException(errors[0].Message);
        return result.Results.FirstOrDefault() ?? throw new InvalidDataException("Nothing could be extracted.");
    }

    /// <summary>Image placeholders Xberg puts in the markdown: group 1 is the alt text, group 2 the image index.</summary>
    [GeneratedRegex(@"!\[([^\]\n]*)\]\(image_(\d+)\.[A-Za-z0-9]+\)")]
    internal static partial Regex ImagePlaceholderRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex BlankLinesRegex();

    /// <summary>Replaces each image placeholder (by image index) and tidies the blank lines left behind.</summary>
    internal static string ReplaceImagePlaceholders(string markdown, Func<int, string, string> replacement) =>
        BlankLinesRegex().Replace(
            ImagePlaceholderRegex().Replace(markdown.ReplaceLineEndings("\n"), m => replacement(int.Parse(m.Groups[2].Value), m.Groups[1].Value)),
            "\n\n").Trim();

    internal static string StripImagePlaceholders(string markdown) => ReplaceImagePlaceholders(markdown, (_, _) => "");

    private static async Task<string> ReadTextAsync(Stream content, CancellationToken ct)
    {
        using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(ct);
    }

    [GeneratedRegex(@"^#[ \t]+(.+?)[ \t#]*$", RegexOptions.Multiline)]
    private static partial Regex H1Regex();

    [GeneratedRegex(@"```.*?```", RegexOptions.Singleline)]
    private static partial Regex FenceRegex();

    internal static string? FirstHeading(string markdown)
    {
        var match = H1Regex().Match(FenceRegex().Replace(markdown, ""));
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }
}
