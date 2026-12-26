using Packwright.Core.Generation;

namespace Packwright.Core.Library;

/// <summary>A change to a script: replace <paramref name="Length"/> characters at <paramref name="Start"/> with <paramref name="Text"/>.</summary>
public sealed record SnippetEdit(int Start, int Length, string Text)
{
    /// <summary>Where the caret goes: after the inserted text, unless something else is set.</summary>
    public int Caret { get; init; } = Start + Text.Length;

    public string ApplyTo(string script) => string.Concat(script.AsSpan(0, Start), Text, script.AsSpan(Start + Length));
}

/// <summary>Puts a snippet into a script the way someone would type it. Scripts are only read as text here.</summary>
public static class SnippetText
{
    /// <summary>
    /// Works out the change that puts <paramref name="snippet"/> at the caret or in place of the selection. Its lines
    /// line up with the line the caret is on, and use the script's own line endings. A prefix typed before the caret goes.
    /// </summary>
    public static SnippetEdit Insert(string script, int start, int length, Snippet snippet, string newLine = "\n")
    {
        start = Math.Clamp(start, 0, script.Length);
        length = Math.Clamp(length, 0, script.Length - start);
        var prefix = (snippet.Prefix ?? string.Empty).Trim();
        if (length == 0 && prefix.Length > 0 && string.Equals(WordBefore(script, start), prefix, StringComparison.OrdinalIgnoreCase))
        {
            start -= prefix.Length;
            length = prefix.Length;
        }

        // Whole lines are often selected with the break after them. Taking it would join the next line to the snippet.
        if (length > 0 && script[start + length - 1] is '\n' or '\r')
        {
            length -= length > 1 && script[start + length - 1] == '\n' && script[start + length - 2] == '\r' ? 2 : 1;
        }

        // The first selected line keeps its indentation too, so the snippet takes the place of the code after it.
        var lineStart = start == 0 ? 0 : script.LastIndexOfAny(['\r', '\n'], start - 1) + 1;
        if (string.IsNullOrWhiteSpace(script[lineStart..start]) && !string.IsNullOrWhiteSpace(script.Substring(start, length)))
        {
            while (script[start] is ' ' or '\t')
            {
                start++;
                length--;
            }
        }

        return new SnippetEdit(start, length, string.Join(LineEnding(script, newLine), Indent(Outdent(snippet.Script), IndentationAt(script, start))));
    }

    /// <summary>A line break in the script's own style, with the indentation of the line that a position is on.</summary>
    internal static string LineBreakAt(string script, int position, string newLine) => LineEnding(script, newLine) + IndentationAt(script, position);

    private static string IndentationAt(string script, int position)
    {
        var lineStart = position == 0 ? 0 : script.LastIndexOfAny(['\r', '\n'], position - 1) + 1;
        return new string(script.AsSpan(lineStart, position - lineStart).ToArray().TakeWhile(c => c is ' ' or '\t').ToArray());
    }

    /// <summary>The word directly before the caret, such as a prefix someone typed, or nothing.</summary>
    public static string WordBefore(string script, int caret)
    {
        caret = Math.Clamp(caret, 0, script.Length);
        var start = caret;
        while (start > 0 && caret - start <= Snippet.MaxPrefixLength && (char.IsAsciiLetterOrDigit(script[start - 1]) || script[start - 1] is '-' or '_'))
        {
            start--;
        }

        // $name and Verb-Noun parts belong to code that's already there.
        return caret - start > Snippet.MaxPrefixLength || (start > 0 && script[start - 1] is '$' or '.' or ':' or '\\' or '/' or '"' or '\'') ? string.Empty : script[start..caret];
    }

    /// <summary>
    /// Selected text as a snippet: without blank lines around it, or the indentation all its lines share. The first
    /// line's indentation counts even when the selection starts after it.
    /// </summary>
    public static string FromSelection(string script, int start, int length)
    {
        start = Math.Clamp(start, 0, script.Length);
        length = Math.Clamp(length, 0, script.Length - start);
        if (length == 0)
        {
            (start, length) = (0, script.Length);
        }

        var lineStart = start == 0 ? 0 : script.LastIndexOfAny(['\r', '\n'], start - 1) + 1;
        var before = script[lineStart..start];
        return Outdent((before.Trim().Length == 0 ? before : string.Empty) + script.Substring(start, length));
    }

    /// <summary>The text without the indentation its lines share, and without blank lines at the start and end.</summary>
    public static string Outdent(string script)
    {
        var lines = script.ReplaceLineEndings("\n").TrimEnd().Split('\n').SkipWhile(l => l.Trim().Length == 0).ToArray();
        var fixedLines = ScriptLines.InsideText(string.Join('\n', lines));
        var free = lines.Where((l, i) => !fixedLines.Contains(i) && l.Trim().Length > 0).ToList();
        var shared = free.Count == 0 ? 0 : free.Min(l => l.Length - l.TrimStart(' ', '\t').Length);

        // Tabs and spaces can't be compared by length, so only take away what every line really starts with.
        while (shared > 0 && free.Any(l => l[..shared] != free[0][..shared]))
        {
            shared--;
        }

        return string.Join('\n', lines.Select((l, i) => fixedLines.Contains(i) ? l : l.Trim().Length == 0 ? string.Empty : l[shared..]));
    }

    private static IEnumerable<string> Indent(string script, string indent)
    {
        var fixedLines = ScriptLines.InsideText(script);
        return script.Split('\n').Select((line, i) => i == 0 || line.Length == 0 || fixedLines.Contains(i) ? line : indent + line);
    }

    private static string LineEnding(string script, string newLine) =>
        script.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : script.Contains('\r') ? "\r" : script.Contains('\n') ? "\n" : newLine;
}
