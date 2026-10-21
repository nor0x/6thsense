using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace SixthSense.Core.Skills;

/// <summary>The frontmatter of a SKILL.md (https://agentskills.io/specification).</summary>
public sealed record SkillManifest(
    string Name,
    string Description,
    string? License,
    string? Compatibility,
    string? AllowedTools,
    IReadOnlyDictionary<string, string> Metadata);

/// <summary>Reads and writes SKILL.md: YAML frontmatter (name, description, …) followed by markdown instructions.</summary>
public static partial class SkillMarkdown
{
    public const string FileName = "SKILL.md";
    public const int MaxNameLength = 64;
    public const int MaxDescriptionLength = 1024;
    public const int MaxCompatibilityLength = 500;

    /// <summary>1-64 lowercase letters, digits and single hyphens, not at either end.</summary>
    public static bool IsValidName(string? name) => name is { Length: > 0 and <= MaxNameLength } && NamePattern().IsMatch(name);

    public static string NameRules => "lowercase letters, numbers and single hyphens (not at the start or end), at most 64 characters, e.g. 'pdf-processing'";

    /// <summary>Validates SKILL.md and returns its frontmatter; throws <see cref="SkillException"/> with a readable reason.</summary>
    public static SkillManifest Parse(string text)
    {
        if (Split(text) is not var (yaml, _))
            throw SkillException.Invalid("SKILL.md must start with YAML frontmatter between '---' lines, with at least 'name' and 'description'.");
        var root = LoadMapping(yaml);

        var name = Scalar(root, "name")?.Trim();
        if (string.IsNullOrEmpty(name)) throw SkillException.Invalid("SKILL.md frontmatter has no 'name'.");
        if (!IsValidName(name)) throw SkillException.Invalid($"Skill name '{name}' is not valid: use {NameRules}.");

        var description = Scalar(root, "description")?.Trim();
        if (string.IsNullOrEmpty(description)) throw SkillException.Invalid("SKILL.md frontmatter has no 'description' (what the skill does and when to use it).");
        if (description.Length > MaxDescriptionLength)
            throw SkillException.Invalid($"The description is {description.Length} characters long; at most {MaxDescriptionLength} are allowed.");

        var compatibility = Scalar(root, "compatibility")?.Trim();
        if (compatibility?.Length > MaxCompatibilityLength)
            throw SkillException.Invalid($"'compatibility' is {compatibility.Length} characters long; at most {MaxCompatibilityLength} are allowed.");

        // allowed-tools is a space-separated string; a list is accepted too.
        var allowedTools = Scalar(root, "allowed-tools")?.Trim()
            ?? (Child(root, "allowed-tools") is YamlSequenceNode tools ? string.Join(' ', tools.OfType<YamlScalarNode>().Select(t => t.Value)) : null);

        var metadata = new Dictionary<string, string>();
        if (Child(root, "metadata") is YamlMappingNode meta)
            foreach (var (k, v) in meta.Children)
                if (k is YamlScalarNode { Value: { } key } && v is YamlScalarNode { Value: { } value })
                    metadata[key] = value;

        return new SkillManifest(name, description, NullIfEmpty(Scalar(root, "license")), NullIfEmpty(compatibility), NullIfEmpty(allowedTools), metadata);
    }

    /// <summary>The markdown after the frontmatter (the instructions an agent loads when it activates the skill).</summary>
    public static string Body(string text) => (Split(text)?.Body ?? text).TrimStart('\r', '\n');

    /// <summary>A new SKILL.md.</summary>
    public static string Create(string name, string description, string? body) => With("", name, description, body ?? "");

    /// <summary>
    /// Replaces the name, description and / or body of a SKILL.md, keeping every other frontmatter field
    /// (license, metadata, allowed-tools, client-specific keys) as it was.
    /// </summary>
    public static string With(string text, string? name = null, string? description = null, string? body = null)
    {
        var (yaml, oldBody) = Split(text) ?? ("", text);
        var root = yaml.Trim().Length == 0 ? new YamlMappingNode() : LoadMapping(yaml);
        if (name is not null) Set(root, "name", name.Trim());
        if (description is not null) Set(root, "description", description.Trim());

        var sb = new StringBuilder();
        using (var w = new StringWriter(sb) { NewLine = "\n" })
            new YamlStream(new YamlDocument(root)).Save(w, assignAnchors: false);
        // The emitter ends the document with "..."; frontmatter is closed by "---" instead.
        var frontmatter = DocumentEnd().Replace(sb.ToString().ReplaceLineEndings("\n"), "").TrimEnd('\n');
        var content = (body ?? oldBody).ReplaceLineEndings("\n").TrimStart('\n');
        return $"---\n{frontmatter}\n---\n\n{content}".TrimEnd('\n') + "\n";
    }

    /// <summary>Splits off the frontmatter: the first line is "---" and a later line is "---" (or "...").</summary>
    private static (string Yaml, string Body)? Split(string text)
    {
        text = text.TrimStart('﻿');
        var lines = text.Split('\n');
        if (lines.Length < 2 || lines[0].TrimEnd() != "---") return null;
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd();
            if (line is not ("---" or "...")) continue;
            return (string.Join('\n', lines[1..i]), string.Join('\n', lines[(i + 1)..]));
        }
        return null;
    }

    private static YamlMappingNode LoadMapping(string yaml)
    {
        try { return Load(yaml); }
        catch (YamlException)
        {
            // Skills written for other clients often have unquoted values with ": " in them, which strict YAML
            // rejects (e.g. "description: Use when: the user asks"). Quote those and try once more.
            try { return Load(QuoteColonValues().Replace(yaml, m => $"{m.Groups[1].Value}: \"{m.Groups[2].Value.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"")); }
            catch (YamlException e) { throw SkillException.Invalid($"SKILL.md frontmatter is not valid YAML: {e.Message}"); }
        }

        static YamlMappingNode Load(string yaml)
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(yaml));
            return stream.Documents.FirstOrDefault()?.RootNode as YamlMappingNode
                ?? throw SkillException.Invalid("SKILL.md frontmatter must be a YAML mapping (key: value lines).");
        }
    }

    private static YamlNode? Child(YamlMappingNode map, string key) =>
        map.Children.FirstOrDefault(c => c.Key is YamlScalarNode { Value: { } k } && k == key).Value;

    private static string? Scalar(YamlMappingNode map, string key) => (Child(map, key) as YamlScalarNode)?.Value;

    private static void Set(YamlMappingNode map, string key, string value)
    {
        var existing = map.Children.FirstOrDefault(c => c.Key is YamlScalarNode { Value: { } k } && k == key).Key;
        if (existing is not null) map.Children[existing] = new YamlScalarNode(value);
        else map.Add(key, value);
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$")]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"^\.\.\.\s*$", RegexOptions.Multiline)]
    private static partial Regex DocumentEnd();

    [GeneratedRegex("""^([A-Za-z][\w-]*):[ \t]+([^'"\s|>\[{&*!%@`#][^\n]*?:\s[^\n]*?)\s*$""", RegexOptions.Multiline)]
    private static partial Regex QuoteColonValues();
}

public enum SkillError { Invalid, NotFound, Conflict }

/// <summary>A skill could not be saved or found; the message is meant for the user (or the agent).</summary>
public sealed class SkillException(SkillError kind, string message) : Exception(message)
{
    public SkillError Kind { get; } = kind;
    public static SkillException Invalid(string message) => new(SkillError.Invalid, message);
    public static SkillException NotFound(string name) => new(SkillError.NotFound, $"No skill named '{name}'.");
    public static SkillException Conflict(string name) => new(SkillError.Conflict, $"A skill named '{name}' already exists.");
}
