using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Packwright.Core.Library;

/// <summary>PowerShell kept under a name to put into Custom PowerShell steps. It's text until a package runs it.</summary>
public sealed partial class Snippet : SavedItem
{
    public const int MaxScriptLength = 200_000;
    public const int MaxPrefixLength = 20;
    public const int MaxTags = 20;

    public IReadOnlyList<string> Tags { get; set; } = [];

    /// <summary>A short word that finds the snippet. Typed before the caret, it's replaced by the snippet. Can be empty.</summary>
    public string Prefix { get; set; } = string.Empty;

    /// <summary>The PowerShell, with \n between lines.</summary>
    public string Script { get; set; } = string.Empty;

    protected override IEnumerable<string> SearchText => [.. base.SearchText, Prefix, .. Tags, Script];

    /// <summary>A copy has no prefix, because two snippets can't share one.</summary>
    protected internal override void OnCopied() => Prefix = string.Empty;

    /// <summary>Splits tags typed with commas or line breaks between them.</summary>
    public static IReadOnlyList<string> ParseTags(string? text) =>
        (text ?? string.Empty).Split([',', ';', '\r', '\n']).Select(SavedNames.Clean).Where(t => t.Length > 0)
            .Distinct(StringComparer.CurrentCultureIgnoreCase).Take(MaxTags).ToList();

    /// <summary>Says what's wrong with a prefix, or null when it can be used. An empty one is fine.</summary>
    public static string? PrefixProblem(string? prefix, IEnumerable<Snippet> others)
    {
        var clean = (prefix ?? string.Empty).Trim();
        return clean.Length == 0 ? null
            : clean.Length > MaxPrefixLength || !PrefixPattern().IsMatch(clean) ? $"Use up to {MaxPrefixLength} letters, numbers, hyphens or underscores for the prefix, starting with a letter."
            : others.FirstOrDefault(o => string.Equals(o.Prefix?.Trim(), clean, StringComparison.OrdinalIgnoreCase)) is { } used ? $"\"{used.Name}\" already uses the prefix {used.Prefix.Trim()}."
            : null;
    }

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_-]*\z")]
    private static partial Regex PrefixPattern();
}

/// <summary>Reads and writes snippets as .pwsnippet files.</summary>
public sealed class SnippetFormat : SavedFormat<Snippet>
{
    public const string FileExtension = ".pwsnippet";

    public override string Marker => "packwright-snippet";

    public override int CurrentVersion => 1;

    public override string Noun => "snippet";

    public override string Extension => FileExtension;

    public override string? Problem(Snippet item, IReadOnlyList<Snippet> others) =>
        string.IsNullOrWhiteSpace(item.Script) ? "Enter some PowerShell."
        : item.Script.Length > Snippet.MaxScriptLength ? "The PowerShell is too long for a snippet."
        : Snippet.PrefixProblem(item.Prefix, others);

    protected override void WriteBody(Snippet item, JsonObject root)
    {
        var prefix = (item.Prefix ?? string.Empty).Trim();
        if (prefix.Length > 0)
        {
            root["prefix"] = prefix;
        }

        if (item.Tags.Count > 0)
        {
            root["tags"] = new JsonArray([.. item.Tags.Select(t => (JsonNode)t)]);
        }

        root["script"] = item.Script.ReplaceLineEndings("\n");
    }

    protected override Snippet ReadBody(JsonObject root)
    {
        var tags = new List<string>();
        if (root["tags"] is { } saved)
        {
            if (saved is not JsonArray list)
            {
                throw new FormatException("The snippet's tags aren't a list.");
            }

            foreach (var tag in list)
            {
                tags.Add(tag is JsonValue value && value.TryGetValue<string>(out var text) ? text.Replace(',', ' ') : throw new FormatException("The snippet has a tag that isn't text."));
            }
        }

        var snippet = new Snippet
        {
            Prefix = ReadString(root, "prefix").Trim(),
            Tags = Snippet.ParseTags(string.Join(',', tags)),
            Script = ReadString(root, "script").ReplaceLineEndings("\n"),
        };
        return Problem(snippet, []) is { } problem ? throw new FormatException(problem) : snippet;
    }
}
