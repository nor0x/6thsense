using System.ComponentModel;
using Microsoft.Extensions.AI;

namespace SixthSense.Core.Ingest;

public sealed class ExtractedEntity
{
    [Description("Canonical name, e.g. 'PostgreSQL' or 'Ada Lovelace'")]
    public string Name { get; set; } = "";
    [Description("One of: person, organization, project, technology, concept, place, event, product, other")]
    public string Type { get; set; } = "concept";
    [Description("One sentence describing the entity as it appears in the note")]
    public string Description { get; set; } = "";
}

public sealed class ExtractedRelation
{
    public string Source { get; set; } = "";
    public string Target { get; set; } = "";
    [Description("Short description of how source relates to target")]
    public string Description { get; set; } = "";
}

public sealed class ExtractionResult
{
    public List<ExtractedEntity> Entities { get; set; } = [];
    public List<ExtractedRelation> Relations { get; set; } = [];
}

/// <summary>LLM based entity + relation extraction (the "graph" in Graph RAG).</summary>
public sealed class EntityExtractor(IChatClient chat)
{
    internal const int MaxInputChars = 12_000;
    internal const int MaxWindows = 6;
    private const int MaxEntities = 12;
    private const int MaxEntitiesMultiWindow = 20;

    private const string System = """
        You extract a knowledge graph from a personal note.
        Return the most important named entities and key concepts (at most 12) and the relations between them.
        Rules:
        - Use canonical, singular names; merge synonyms.
        - Skip generic words (e.g. "thing", "idea", "note") and the note's own formatting.
        - Relations must reference entity names from your list.
        - Write descriptions in the note's language.
        """;

    /// <summary>
    /// Extracts entities and relations. Long notes (imported documents) are read in up to <see cref="MaxWindows"/>
    /// windows so the graph covers more than the first pages; results are merged by entity name.
    /// </summary>
    public async Task<ExtractionResult> ExtractAsync(string title, string markdown, CancellationToken ct)
    {
        var windows = Windows(markdown);
        var merged = new ExtractionResult();
        for (var i = 0; i < windows.Count; i++)
        {
            var heading = windows.Count == 1 ? $"# {title}" : $"# {title} (part {i + 1} of {windows.Count})";
            var messages = new List<ChatMessage>
            {
                new(ChatRole.System, System),
                new(ChatRole.User, $"{heading}\n\n{windows[i]}"),
            };
            var response = await chat.GetResponseAsync<ExtractionResult>(messages, cancellationToken: ct);
            if (!response.TryGetResult(out var r)) continue;
            merged.Entities.AddRange(r.Entities);
            merged.Relations.AddRange(r.Relations);
        }

        // Entities from earlier windows win; later windows add what's new, up to a total cap.
        merged.Entities = merged.Entities
            .Where(e => !string.IsNullOrWhiteSpace(e.Name))
            .GroupBy(e => EntityKey(e.Name))
            .Select(g => g.First())
            .Take(windows.Count == 1 ? MaxEntities : MaxEntitiesMultiWindow)
            .ToList();
        var names = merged.Entities.Select(e => EntityKey(e.Name)).ToHashSet();
        merged.Relations = merged.Relations
            .Where(x => names.Contains(EntityKey(x.Source)) && names.Contains(EntityKey(x.Target)) && EntityKey(x.Source) != EntityKey(x.Target))
            .GroupBy(x => (EntityKey(x.Source), EntityKey(x.Target)))
            .Select(g => g.First())
            .ToList();
        return merged;
    }

    /// <summary>Splits markdown into windows of at most <see cref="MaxInputChars"/>, preferring paragraph boundaries.</summary>
    internal static List<string> Windows(string markdown)
    {
        var windows = new List<string>();
        var rest = markdown.AsSpan().Trim();
        while (rest.Length > 0 && windows.Count < MaxWindows)
        {
            if (rest.Length <= MaxInputChars) { windows.Add(rest.ToString()); break; }
            var cut = rest[..MaxInputChars].LastIndexOf("\n\n");
            if (cut < MaxInputChars / 2) cut = MaxInputChars;
            windows.Add(rest[..cut].ToString());
            rest = rest[cut..].Trim();
        }
        return windows.Count > 0 ? windows : [""];
    }

    public static string EntityKey(string name) =>
        string.Join(' ', name.Trim().ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
