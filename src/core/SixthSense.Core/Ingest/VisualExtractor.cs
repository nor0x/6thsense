using System.Text;
using Microsoft.Extensions.AI;
using SixthSense.Core.AI;
using SixthSense.Core.Model;
using SixthSense.Core.Storage;
using Xberg;

namespace SixthSense.Core.Ingest;

/// <param name="Title">A title for the note when the file itself has none (a photo, a scan).</param>
/// <param name="Markdown">The file's text with every described image in its place; null if no image could be described.</param>
/// <param name="Descriptions">Descriptions by image hash, kept on the note so unchanged images aren't sent again.</param>
public sealed record VisualExtraction(string? Title, string? Markdown, Dictionary<string, ImageDescription> Descriptions);

/// <summary>
/// Makes what is only visible in a file searchable: a photo or screenshot, scanned pages, charts and diagrams in
/// documents. Xberg extracts the images (with placeholders in the markdown where they were), a vision model
/// describes each one and transcribes its text, and the descriptions replace the placeholders.
/// </summary>
public sealed class VisualExtractor(IChatClient vision, VisionOptions options)
{
    private static readonly Dictionary<string, string> SupportedMediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["png"] = "image/png", ["jpeg"] = "image/jpeg", ["jpg"] = "image/jpeg", ["gif"] = "image/gif", ["webp"] = "image/webp",
    };

    private const string System = """
        You describe images from a person's files for their personal knowledge base, so they can find them by searching
        and AI assistants can answer questions about them without seeing the image.
        Be factual and specific: say what is shown, read out the labels, numbers and trends of charts and the parts and
        connections of diagrams, and transcribe all legible text. Don't speculate about things you can't see.
        Write in the language of the text in the image, or English if it has none.
        """;

    /// <summary>Skips masks, decorations, logos and icons, and images smaller than <paramref name="minArea"/> pixels.</summary>
    public static bool IsWorthDescribing(ExtractedImage image, int minArea) =>
        !image.IsMask && image.Data is { Length: > 0 }
        && image.ImageKind is not (ImageKind.Decoration or ImageKind.Logo or ImageKind.Icon or ImageKind.TileFragment or ImageKind.Mask)
        && (image.Width is not { } w || image.Height is not { } h || (long)w * h >= minArea);

    public async Task<VisualExtraction> ExtractAsync(string fileName, byte[] bytes, IReadOnlyDictionary<string, ImageDescription>? known, CancellationToken ct)
    {
        var doc = await DocumentImporter.ExtractAsync(bytes, fileName);
        var selected = (doc.Images ?? [])
            .Where(i => IsWorthDescribing(i, options.MinImageArea))
            .DistinctBy(i => i.ImageIndex)
            .OrderBy(i => i.ImageIndex)
            .Take(options.MaxImagesPerFile)
            .ToList();

        Dictionary<uint, ExtractedImage>? jpegs = null;
        var used = new Dictionary<string, ImageDescription>();
        var byIndex = new Dictionary<int, ImageDescription>();
        for (var n = 0; n < selected.Count; n++)
        {
            var image = selected[n];
            var data = image.Data;
            var mediaType = SupportedMediaTypes.GetValueOrDefault(image.Format ?? "");
            if (mediaType is null || data.LongLength > options.MaxImageBytes)
            {
                // A format the providers don't take (EMF, TIFF, …) or too large: try it as JPEG.
                jpegs ??= ((await DocumentImporter.ExtractAsync(bytes, fileName, jpeg: true)).Images ?? [])
                    .DistinctBy(i => i.ImageIndex).ToDictionary(i => i.ImageIndex);
                if (!jpegs.TryGetValue(image.ImageIndex, out var jpeg) || jpeg.Data is not { Length: > 0 } || jpeg.Data.LongLength > options.MaxImageBytes) continue;
                (data, mediaType) = (jpeg.Data, "image/jpeg");
            }

            var key = KnowledgeStore.Sha256(data)[..16];
            if (!used.TryGetValue(key, out var description) && known?.TryGetValue(key, out description) != true)
                description = await DescribeAsync(data, mediaType, Context(fileName, image, n, selected.Count), ct);
            used[key] = description!;
            byIndex[(int)image.ImageIndex] = description!;
        }
        if (byIndex.Count == 0) return new VisualExtraction(null, null, used);

        string markdown;
        string? title;
        if (DocumentImporter.IsImage(fileName))
        {
            var d = byIndex.Values.First();
            markdown = Standalone(d);
            title = d.Title;
        }
        else
        {
            markdown = DocumentImporter.ReplaceImagePlaceholders(doc.Content ?? "", (index, _) => byIndex.TryGetValue(index, out var d) ? Embedded(d) : "");
            title = byIndex.Values.Select(d => d.Title).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
        }
        return new VisualExtraction(string.IsNullOrWhiteSpace(title) ? null : title.Trim(), markdown.Trim() + "\n", used);
    }

    private async Task<ImageDescription> DescribeAsync(byte[] data, string mediaType, string context, CancellationToken ct)
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, System),
            new(ChatRole.User, [new TextContent(context), new DataContent(data, mediaType)]),
        };
        var response = await vision.GetResponseAsync<ImageDescription>(messages, cancellationToken: ct);
        return response.TryGetResult(out var d) ? d : throw new InvalidDataException("The vision model returned no description.");
    }

    private static string Context(string fileName, ExtractedImage image, int n, int count)
    {
        var sb = new StringBuilder(count == 1 ? "Image" : $"Image {n + 1} of {count}").Append($" from the file \"{fileName}\"");
        if (image.PageNumber is { } page) sb.Append($", page {page}");
        return sb.Append('.').ToString();
    }

    /// <summary>A photo, screenshot or scan imported on its own: the note is about the image.</summary>
    private static string Standalone(ImageDescription d)
    {
        var sb = new StringBuilder($"# {OneLine(d.Title, "Image")}\n\n");
        if (d.IsDocumentPage && d.Text.Trim() is { Length: > 0 } page)
            return sb.Append($"*{OneLine(d.Description, "")}*\n\n{page}\n").ToString();
        sb.Append(d.Description.Trim()).Append('\n');
        if (d.Text.Trim() is { Length: > 0 } text) sb.Append($"\n## Text in image\n\n{text}\n");
        return sb.ToString();
    }

    /// <summary>An image inside a document: a scanned page becomes its text, a figure a quoted caption.</summary>
    private static string Embedded(ImageDescription d)
    {
        if (d.IsDocumentPage && d.Text.Trim() is { Length: > 0 } page) return $"\n\n{page}\n\n";
        var sb = new StringBuilder($"\n\n> **Figure: {OneLine(d.Title, "Image").TrimEnd('.')}.** {OneLine(d.Description, "")}\n");
        if (d.Text.Trim() is { Length: > 0 } text)
            sb.Append(">\n").Append(string.Join("\n", text.ReplaceLineEndings("\n").Split('\n').Select(l => l.Length == 0 ? ">" : "> " + l))).Append('\n');
        return sb.Append('\n').ToString();
    }

    private static string OneLine(string s, string fallback) =>
        string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) is { Length: > 0 } t ? t : fallback;
}
