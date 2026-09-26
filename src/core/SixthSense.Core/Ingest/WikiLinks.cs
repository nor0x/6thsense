using System.Text.RegularExpressions;

namespace SixthSense.Core.Ingest;

/// <summary>Parses Obsidian-style <c>[[Target]]</c>, <c>[[Target|alias]]</c> and <c>[[Target#Heading]]</c> links.</summary>
public static partial class WikiLinks
{
    [GeneratedRegex(@"\[\[([^\[\]\|#\n]+)(?:#[^\[\]\|\n]*)?(?:\|[^\[\]\n]*)?\]\]")]
    private static partial Regex LinkRegex();

    [GeneratedRegex(@"```.*?```|`[^`\n]*`", RegexOptions.Singleline)]
    private static partial Regex CodeRegex();

    public static IReadOnlyList<string> Parse(string markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return [];
        var withoutCode = CodeRegex().Replace(markdown, "");
        return LinkRegex().Matches(withoutCode)
            .Select(m => m.Groups[1].Value.Trim())
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
