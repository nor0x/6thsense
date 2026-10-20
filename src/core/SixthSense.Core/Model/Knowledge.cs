using System.ComponentModel;

namespace SixthSense.Core.Model;

/// <summary>Node labels used inside a knowledge file.</summary>
public static class Labels
{
    public const string Note = "Note";
    public const string Chunk = "Chunk";
    public const string Entity = "Entity";
    public const string Topic = "Topic";
}

/// <summary>Edge names (also stored as the single edge label).</summary>
public static class Rel
{
    public const string PartOf = "PART_OF";         // Chunk -> Note
    public const string LinksTo = "LINKS_TO";       // Note -> Note
    public const string Mentions = "MENTIONS";      // Note -> Entity
    public const string RelatedTo = "RELATED_TO";   // Entity -> Entity
    public const string InTopic = "IN_TOPIC";       // Note -> Topic
    public const string SubtopicOf = "SUBTOPIC_OF"; // Topic -> Topic
}

public sealed record CanvasPosition(double X, double Y, double? W = null, double? H = null);

public sealed class NoteData
{
    public string Title { get; set; } = "";
    public string Markdown { get; set; } = "";
    public string? FolderPath { get; set; }
    public List<string> Tags { get; set; } = [];
    public CanvasPosition? Canvas { get; set; }
    public string Source { get; set; } = "user";
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public string? IngestHash { get; set; }
    public string? IngestModel { get; set; }
    public string? IngestError { get; set; }

    // ---- original file (imports keep their bytes in the knowledge file, see KnowledgeStore.PutBlobAsync)
    public string? FileName { get; set; }
    public long? FileSize { get; set; }
    public string? FileHash { get; set; }
    public bool HasBlob { get; set; }
    /// <summary>The original has images (a photo, scanned pages, figures) that a vision model has not described yet.</summary>
    public bool ExtractionPending { get; set; }
    /// <summary>Where the markdown of an imported file came from: <c>text</c>, <c>vision:&lt;model&gt;</c> or <c>agent</c>.</summary>
    public string? ExtractedBy { get; set; }
    /// <summary>Descriptions of the file's images by content hash, so a replaced file only sends new images to the model.</summary>
    public Dictionary<string, ImageDescription>? ImageDescriptions { get; set; }

    // ---- automatic placement (desktop folder drops)
    /// <summary>Waiting for <c>PlacementService</c> to pick a folder once the note is embedded.</summary>
    public bool PlacementPending { get; set; }
    /// <summary>Where the file came from, e.g. the relative path inside a dropped folder; a hint for placement.</summary>
    public string? PlacementHint { get; set; }
    /// <summary>Client-generated id of the upload that created this note, so sync clients can retry safely.</summary>
    public string? SyncClientId { get; set; }

    /// <summary>The item in a connected service (an email, an event, a OneDrive file, …) this note was saved from.</summary>
    public NoteOrigin? Origin { get; set; }
}

/// <summary>
/// Where a note came from when it was saved from a connected service. Saving the same item again updates the note
/// (matched by <see cref="Ref"/>), and the note can be refreshed from its source.
/// </summary>
public sealed class NoteOrigin
{
    /// <summary>Connector id, e.g. <c>microsoft</c>.</summary>
    public string Connector { get; set; } = "";
    /// <summary>Source within the connector, e.g. <c>mail</c>, <c>calendar</c>, <c>files</c>.</summary>
    public string Source { get; set; } = "";
    /// <summary>Human-readable source, e.g. <c>Outlook mail</c>.</summary>
    public string SourceName { get; set; } = "";
    /// <summary>Stable reference of the item, <c>&lt;connector&gt;:&lt;source&gt;:&lt;id&gt;</c>.</summary>
    public string Ref { get; set; } = "";
    /// <summary>The account it was read from, e.g. <c>ada@contoso.com</c>.</summary>
    public string? Account { get; set; }
    /// <summary>Opens the item in its own app (Outlook on the web, OneDrive, …).</summary>
    public string? Url { get; set; }
    /// <summary>Sender, organizer or last editor.</summary>
    public string? Author { get; set; }
    /// <summary>When it was sent, starts, or was last changed at the source.</summary>
    public DateTime? DateUtc { get; set; }
    /// <summary>When SixthSense last fetched it.</summary>
    public DateTime SavedUtc { get; set; }

    /// <summary>One line for agents and citations: <c>Outlook mail, from Bob, 2026-10-12 (https://…)</c>.</summary>
    public string Describe()
    {
        var parts = new List<string> { SourceName.Length > 0 ? SourceName : Source };
        if (!string.IsNullOrWhiteSpace(Author)) parts.Add("from " + Author);
        if (DateUtc is { } d) parts.Add(d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        return string.Join(", ", parts) + (string.IsNullOrWhiteSpace(Url) ? "" : $" ({Url})");
    }
}

/// <summary>What a vision model saw in an image (also the structured output it is asked for).</summary>
public sealed class ImageDescription
{
    [Description("Short title for the image, at most 8 words")]
    public string Title { get; set; } = "";
    [Description("1-4 sentences on what the image shows; for charts and diagrams include the key values, labels and relationships")]
    public string Description { get; set; } = "";
    [Description("All legible text in the image as markdown (keep headings, lists and tables); empty if there is none")]
    public string Text { get; set; } = "";
    [Description("True if the image is mainly a page of text, e.g. a scanned page or a screenshot of a document")]
    public bool IsDocumentPage { get; set; }
}

public sealed class ChunkData
{
    public Guid NoteId { get; set; }
    public int Index { get; set; }
    public string HeadingPath { get; set; } = "";
    public string Text { get; set; } = "";
}

public sealed class EntityData
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "concept";
    public string Description { get; set; } = "";
    public List<string> Aliases { get; set; } = [];
}

public sealed class RelationData
{
    public string Description { get; set; } = "";
    public List<Guid> SourceNotes { get; set; } = [];
}

public sealed class TopicData
{
    public string Name { get; set; } = "";
    public string Summary { get; set; } = "";
    public int Level { get; set; }
    public bool Locked { get; set; }
}

/// <summary>Stored on the LiteGraph graph object; describes the file itself.</summary>
public sealed class KnowledgeMeta
{
    public int SchemaVersion { get; set; } = 1;
    public string? EmbeddingModel { get; set; }
    public int? EmbeddingDimensions { get; set; }
    public DateTime? LastReclusterUtc { get; set; }
    /// <summary>Folders the user created explicitly (may be empty); folders holding pinned notes need no entry.</summary>
    public List<string> Folders { get; set; } = [];
}

// ---- Public DTOs ----

public sealed record Note(
    Guid Id,
    string Title,
    string Markdown,
    string? FolderPath,
    IReadOnlyList<string> Tags,
    CanvasPosition? Canvas,
    string Source,
    DateTime CreatedUtc,
    DateTime UpdatedUtc,
    Guid? TopicId,
    string? IngestError,
    NoteFile? File = null,
    NoteOrigin? Origin = null);

/// <summary>The original file a note was imported from (kept in the knowledge file).</summary>
/// <param name="ExtractionPending">Its images still wait for a vision model to describe them.</param>
/// <param name="ExtractedBy"><c>text</c>, <c>vision:&lt;model&gt;</c> or <c>agent</c>.</param>
public sealed record NoteFile(string Name, string ContentType, long Size, bool ExtractionPending, string? ExtractedBy);

public sealed record NoteSummary(Guid Id, string Title, string Snippet, string? FolderPath, Guid? TopicId, DateTime UpdatedUtc, string? FileName = null);

public sealed record NoteInput(string Title, string? Markdown = null, string? FolderPath = null, IReadOnlyList<string>? Tags = null, string? Source = null);

public sealed record NotePatch(
    string? Title = null,
    string? Markdown = null,
    string? FolderPath = null,
    bool ClearFolderPath = false,
    IReadOnlyList<string>? Tags = null,
    CanvasPosition? Canvas = null);

public sealed record Entity(Guid Id, string Name, string Type, string Description);

public sealed record Topic(Guid Id, string Name, string Summary, int Level, bool Locked, Guid? ParentId);

public sealed record TopicPatch(string? Name = null, string? Summary = null, Guid? ParentId = null, bool ClearParent = false, bool? Locked = null);

public sealed record GraphEdge(Guid Id, Guid From, Guid To, string Type, string? Description);
