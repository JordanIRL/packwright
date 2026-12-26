using Packwright.Core.Library;

namespace Packwright.Core.Editing;

/// <summary>What can go into a script where the caret is. It follows what's typed there without reading the script again.</summary>
public sealed class SuggestionList
{
    private readonly IReadOnlyList<Suggestion> _all;
    private readonly bool _whileTyping;
    private readonly string _gap;

    /// <param name="start">Where the word at the caret starts.</param>
    /// <param name="caret">Where the caret is. What's between the start and here was typed to find something.</param>
    /// <param name="end">Where the text that a suggestion replaces ends.</param>
    /// <param name="gap">A space, when what follows would otherwise become part of the suggestion.</param>
    internal SuggestionList(string script, int start, int caret, int end, string gap, IReadOnlyList<Suggestion> all, bool whileTyping)
    {
        Script = script;
        Start = start;
        Caret = caret;
        End = end;
        _gap = gap;
        _all = all;
        _whileTyping = whileTyping;
        Typed = script[start..caret];
        var isParameter = all is [{ Kind: SuggestionKind.Parameter }, ..];
        var validPrefix = isParameter
            ? Typed.Length == 0 || (Typed.StartsWith('-') && !Typed.StartsWith("--", StringComparison.Ordinal))
            : !Typed.StartsWith('-');
        var name = isParameter ? Typed.TrimStart('-') : Typed;
        Matches = !validPrefix ? []
            : _whileTyping && Typed == "-" ? Sort(all.Select(s => (s, 0)))
            : Sort(all.Select(s => (Suggestion: s, Rank: s.Rank(name, whileTyping))).Where(m => m.Rank is not null).Select(m => (m.Suggestion, m.Rank!.Value)));
        IsWritten = validPrefix && Typed.Length > 0 && Matches.Any(s => s.IsWritten(name));
    }

    public string Script { get; }

    public int Start { get; }

    public int Caret { get; }

    public int End { get; }

    public string Typed { get; }

    /// <summary>The suggestions that fit what was typed, the best first.</summary>
    public IReadOnlyList<Suggestion> Matches { get; }

    /// <summary>
    /// The suggestion to select, or null. A list that opened by itself doesn't select a snippet, because its prefix can be a
    /// PowerShell word such as try, and Enter should then start a new line.
    /// </summary>
    public Suggestion? Best => Matches.Count == 0 || (_whileTyping && Matches[0].Kind == SuggestionKind.Snippet) ? null : Matches[0];

    /// <summary>True when what was typed is already the whole name of a command, parameter or value.</summary>
    internal bool IsWritten { get; }

    /// <summary>The list after a change to the script, or null when the change was somewhere else or nothing is left to suggest.</summary>
    public SuggestionList? Follow(string script, int caret)
    {
        if (caret == Caret && script == Script)
        {
            return this;
        }

        var end = End + script.Length - Script.Length;
        if (caret < Start || caret > end || end > script.Length
            || !script.AsSpan(0, Start).SequenceEqual(Script.AsSpan(0, Start))
            || !script.AsSpan(end).SequenceEqual(Script.AsSpan(End))
            || !script.AsSpan(Start, end - Start).ToArray().All(ScriptSuggestions.IsWordCharacter)
            || (Typed.StartsWith('-') && !script.AsSpan(Start, caret - Start).StartsWith("-")))
        {
            return null;
        }

        var next = new SuggestionList(script, Start, caret, end, _gap, _all, _whileTyping);
        return next.Matches.Count == 0 || next.IsWritten ? null : next;
    }

    /// <summary>The change that puts a suggestion in place of what was typed.</summary>
    /// <param name="newLine">What goes between the lines of a snippet when the script has only one line.</param>
    public SnippetEdit Edit(Suggestion suggestion, string newLine = "\n")
    {
        if (suggestion.Snippet is not { } snippet)
        {
            return new SnippetEdit(Start, End - Start, suggestion.Text + _gap) { Caret = Start + suggestion.Text.Length };
        }

        // Code right after a snippet goes on its own line, lined up with it.
        var edit = SnippetText.Insert(Script, Start, End - Start, snippet, newLine);
        return _gap.Length == 0 ? edit : edit with { Text = edit.Text + SnippetText.LineBreakAt(Script, Start, newLine), Caret = edit.Caret };
    }

    // With nothing typed, snippets come first: there are few of them, and more than a hundred commands. After that, commands do.
    private List<Suggestion> Sort(IEnumerable<(Suggestion Suggestion, int Rank)> found) =>
        [.. found.OrderBy(m => m.Rank)
            .ThenBy(m => Typed.Length == 0 && m.Suggestion.Kind == SuggestionKind.Command)
            .ThenBy(m => m.Suggestion.Order)
            .ThenBy(m => m.Suggestion.Label, StringComparer.OrdinalIgnoreCase)
            .Select(m => m.Suggestion)];
}
