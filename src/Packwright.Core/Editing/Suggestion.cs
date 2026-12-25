using System.Text.RegularExpressions;
using Packwright.Core.Catalog;
using Packwright.Core.Library;

namespace Packwright.Core.Editing;

public enum SuggestionKind
{
    Command,
    Parameter,
    Value,
    Snippet,
}

/// <summary>Something that can go into a script at the caret.</summary>
/// <param name="Label">What the list shows.</param>
/// <param name="Text">What goes into the script. A snippet's text is in <see cref="Snippet"/>.</param>
/// <param name="Detail">A few words about it, or nothing.</param>
public sealed partial record Suggestion(SuggestionKind Kind, string Label, string Text, string Detail)
{
    /// <summary>What someone can type to find it, starting with its name.</summary>
    public IReadOnlyList<string> Names { get; private init; } = [Label];

    public Snippet? Snippet { get; private init; }

    /// <summary>Its place among suggestions that match equally well. Lower ones come first.</summary>
    internal int Order { get; private init; }

    public static Suggestion ForCommand(CommandInfo command)
    {
        var parameters = command.Remaining([]);
        List<string> Names(ParameterNeed need) => [.. parameters.Where(p => p.Need == need).Select(p => "-" + p.Parameter.Name)];
        var required = Names(ParameterNeed.Required);

        // A long list of alternatives says little. They come first when the parameters are listed.
        var oneOf = Names(ParameterNeed.OneOfSeveral) is { Count: 2 or 3 } several ? $"{string.Join(", ", several.SkipLast(1))} or {several[^1]}" : string.Empty;
        var needs = string.Join(", ", oneOf.Length == 0 ? required : required.Append(oneOf));
        return new(SuggestionKind.Command, command.Name, command.Name, needs.Length == 0 ? string.Empty : $"Needs {needs}");
    }

    public static Suggestion ForExtensionCommand(string name) => new(SuggestionKind.Command, name, name, "Extension");

    public static Suggestion ForParameter(ParameterInfo parameter, ParameterNeed need)
    {
        var type = parameter.IsSwitch ? "Switch" : TypeName(parameter.Type);
        var detail = need switch
        {
            ParameterNeed.Required => $"{type}, required",
            ParameterNeed.OneOfSeveral => $"{type}, one required",
            _ => type,
        };
        return new(SuggestionKind.Parameter, "-" + parameter.Name, "-" + parameter.Name, detail) { Names = [parameter.Name, .. parameter.Aliases], Order = (int)need };
    }

    /// <summary>A parameter that every command has, such as -ErrorAction.</summary>
    public static Suggestion ForCommonParameter(string name, IReadOnlyList<string> aliases) =>
        new(SuggestionKind.Parameter, "-" + name, "-" + name, "Any command") { Names = [name, .. aliases], Order = (int)ParameterNeed.Optional + 1 };

    public static Suggestion ForValue(string value) =>
        new(SuggestionKind.Value, value, $"'{value.Replace("'", "''", StringComparison.Ordinal)}'", string.Empty);

    /// <summary>A saved snippet or an example. Someone's own snippets come before the examples.</summary>
    public static Suggestion ForSnippet(Snippet snippet, bool isExample) =>
        new(SuggestionKind.Snippet, snippet.Name, snippet.Script, snippet.Prefix.Length == 0 ? "Snippet" : $"Snippet · {snippet.Prefix}")
        {
            Names = snippet.Prefix.Length == 0 ? [snippet.Name, .. snippet.Tags] : [snippet.Prefix, snippet.Name, .. snippet.Tags],
            Snippet = snippet,
            Order = isExample ? 2 : 1,
        };

    /// <summary>True when there's nothing left to complete: the whole name is there. A snippet still has to take the place of its prefix.</summary>
    internal bool IsWritten(string typed) => Kind != SuggestionKind.Snippet && Names.Contains(typed, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// How well this fits what was typed, from 0 for the best, or null when it doesn't. While someone is only typing, it has
    /// to be what they've started to write. In a list they opened, any part of a name will do.
    /// </summary>
    internal int? Rank(string typed, bool whileTyping)
    {
        if (typed.Length == 0)
        {
            return whileTyping ? null : 0;
        }

        if (whileTyping)
        {
            // Get- starts most commands, not only the toolkit's, and a word of one or two letters could be anything.
            var hyphen = typed.IndexOf('-');
            var starts = Kind switch
            {
                SuggestionKind.Command => hyphen > 0 && hyphen < typed.Length - 1 && Starts(Label, typed),
                SuggestionKind.Snippet => typed.Length >= 3 && Starts(Snippet!.Prefix, typed),
                _ => Names.Any(n => Starts(n, typed)),
            };
            return starts ? 0 : null;
        }

        // People who know older toolkits type Write-Log for Write-ADTLogEntry.
        var plain = Kind == SuggestionKind.Command ? Label.Replace("-ADT", "-", StringComparison.OrdinalIgnoreCase) : string.Empty;
        return Names.Contains(typed, StringComparer.OrdinalIgnoreCase) ? 0
            : Names.Any(n => Starts(n, typed)) ? 1
            : Starts(plain, typed) ? 2
            : Names.Append(plain).Any(n => n.Contains(typed, StringComparison.OrdinalIgnoreCase)) ? 3
            : null;
    }

    private static bool Starts(string name, string typed) => name.StartsWith(typed, StringComparison.OrdinalIgnoreCase);

    private static string TypeName(string type) => Namespace().Replace(Nullable().Replace(type, "$1"), string.Empty);

    [GeneratedRegex(@"^(?:System\.)?Nullable\[(.+)\]$", RegexOptions.IgnoreCase)]
    private static partial Regex Nullable();

    [GeneratedRegex(@"(?:\w+\.)+")]
    private static partial Regex Namespace();
}
