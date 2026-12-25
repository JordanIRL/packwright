using System.Management.Automation.Language;
using Packwright.Core.Validation;

namespace Packwright.Core.Generation;

/// <summary>Works out which lines of a script can be indented or trimmed without changing what it does.</summary>
public static class ScriptLines
{
    /// <summary>
    /// Lines that start inside a string, counted from 0. Spaces there are part of the text, and a here-string only ends at
    /// the very start of a line, so these lines can't move.
    /// </summary>
    public static HashSet<int> InsideText(string script)
    {
        return ScriptSyntax.Parse(script).Tokens
            .Where(t => t is StringToken && t.Extent.EndLineNumber > t.Extent.StartLineNumber)
            .SelectMany(t => Enumerable.Range(t.Extent.StartLineNumber, t.Extent.EndLineNumber - t.Extent.StartLineNumber))
            .ToHashSet();
    }

    /// <summary>
    /// Splits a script into pieces that can each be indented on their first line. A line that starts inside a string stays
    /// joined to the one before it, so a piece can hold line breaks. Spaces at the end of a line go, except in strings.
    /// </summary>
    public static List<string> Split(string script)
    {
        var lines = script.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var inside = lines.Length == 1 ? [] : InsideText(string.Join('\n', lines));
        var pieces = new List<string>();
        for (var i = 0; i < lines.Length; i++)
        {
            var line = inside.Contains(i + 1) ? lines[i] : lines[i].TrimEnd();
            if (inside.Contains(i))
            {
                pieces[^1] += "\n" + line;
            }
            else
            {
                pieces.Add(line);
            }
        }

        return pieces;
    }
}
