using System.Globalization;
using System.Management.Automation.Language;
using System.Text;
using Packwright.Core.Validation;

namespace Packwright.Core.Generation;

/// <summary>Helpers that turn user input into PowerShell literals.</summary>
public static class Ps
{
    /// <summary>
    /// Quotes a value. Values that reference variables (for example <c>$envProgramFiles\App</c> or
    /// <c>$($adtSession.DirFiles)\x</c>) become expandable double-quoted strings; multi-line values become
    /// single-line escaped double-quoted strings so indentation never corrupts them; everything else becomes a
    /// literal single-quoted string. As in PowerShell, a backtick before a <c>$</c> keeps it as text.
    /// </summary>
    public static string Quote(string? value)
    {
        value ??= string.Empty;
        if (ContainsVariable(value))
        {
            return DoubleQuote(value, literal: false);
        }

        value = UnescapeVariables(value);
        if (value.Contains('\n') || value.Contains('\r'))
        {
            return DoubleQuote(value, literal: true);
        }

        return SingleQuote(value);
    }

    /// <summary>
    /// Quotes a literal value that must never expand variables or execute subexpressions.
    /// Single-line values stay single-quoted; multi-line values use a literal double-quoted string with `n escapes
    /// so indentation never alters line content.
    /// </summary>
    public static string Literal(string? value)
    {
        value ??= string.Empty;
        return value.Contains('\n') || value.Contains('\r')
            ? DoubleQuote(value, literal: true)
            : SingleQuote(value);
    }

    public static bool ContainsVariable(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '`' && BackticksBeforeVariable(value, i) is > 0 and var ticks)
            {
                i += ticks - (ticks % 2 == 0 ? 1 : 0);
            }
            else if (value[i] == '$' && TryMatchVariable(value, i, out _))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Text for a field where variables expand, written so it stays exactly as it is. A password such as P@$word gets a
    /// backtick before the <c>$</c>, as it would in PowerShell.
    /// </summary>
    public static string EscapeVariables(string text)
    {
        if (!text.Contains('$'))
        {
            return text;
        }

        var sb = new StringBuilder(text.Length + 4);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '$' && StartsVariable(text, i))
            {
                sb.Append('`', TrailingBackticks(sb) + 1);
            }

            sb.Append(text[i]);
        }

        return sb.ToString();
    }

    /// <summary>How many backticks text ends with. Before a variable each of them needs another one to stay as it is.</summary>
    internal static int TrailingBackticks(StringBuilder text)
    {
        var count = 0;
        while (count < text.Length && text[text.Length - 1 - count] == '`')
        {
            count++;
        }

        return count;
    }

    /// <summary>The text that a value without variables stands for, once <see cref="EscapeVariables"/> is undone.</summary>
    public static string UnescapeVariables(string value)
    {
        if (!value.Contains("`$", StringComparison.Ordinal))
        {
            return value;
        }

        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '`' && BackticksBeforeVariable(value, i) is > 0 and var ticks)
            {
                sb.Append('`', ticks / 2);
                i += ticks - 1;
            }
            else
            {
                sb.Append(value[i]);
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// How many backticks there are from here to the start of a variable, or 0 when none follows. As in PowerShell, two of
    /// them are one backtick, and one that's left over keeps the variable as text. Elsewhere a backtick is only a character.
    /// </summary>
    private static int BackticksBeforeVariable(string value, int index)
    {
        var end = index;
        while (end < value.Length && value[end] == '`')
        {
            end++;
        }

        return end < value.Length && value[end] == '$' && StartsVariable(value, end) ? end - index : 0;
    }

    /// <summary>True when what comes after a <c>$</c> can be the start of a variable or an expression.</summary>
    private static bool StartsVariable(string value, int dollarIndex) =>
        dollarIndex + 1 < value.Length && (value[dollarIndex + 1] is '_' or '{' or '(' || char.IsAsciiLetter(value[dollarIndex + 1]));

    public static string SingleQuote(string value)
    {
        value ??= string.Empty;
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('\'');
        foreach (var c in value)
        {
            // Smart quotes are also string delimiters in PowerShell, so they must be doubled too.
            if (c is '\'' or '‘' or '’' or '‚' or '‛')
            {
                sb.Append(c);
            }

            sb.Append(c);
        }

        sb.Append('\'');
        return sb.ToString();
    }

    public static string DoubleQuote(string value) => DoubleQuote(value, literal: false);

    /// <summary>
    /// A double-quoted string. Backticks and double quotes are always escaped so user text cannot break out of the
    /// string or trigger unintended escape sequences. With <paramref name="literal"/>, every <c>$</c> is also escaped
    /// so the text stays exactly as typed; otherwise balanced variable references such as <c>$envProgramFiles</c>,
    /// <c>${env:ProgramFiles(x86)}</c> or <c>$($adtSession.AppName)</c> expand, inner quotes inside balanced
    /// <c>$(...)</c> subexpressions are preserved verbatim, and any unbalanced or non-variable <c>$</c> is escaped.
    /// </summary>
    public static string DoubleQuote(string value, bool literal)
    {
        value ??= string.Empty;
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            switch (c)
            {
                case '"' or '“' or '”' or '„':
                    sb.Append('`').Append(c);
                    break;
                case '`' when !literal && BackticksBeforeVariable(value, i) is > 0 and var ticks:
                    // The value is already written the way PowerShell reads it.
                    sb.Append('`', ticks);
                    i += ticks - 1;
                    if (ticks % 2 == 1)
                    {
                        sb.Append('$');
                        i++;
                    }

                    break;
                case '`':
                    sb.Append("``");
                    break;
                case '$':
                    if (!literal && TryMatchVariable(value, i, out var end))
                    {
                        if (end > i)
                        {
                            sb.Append(value, i, end - i + 1);
                            i = end;
                        }
                        else
                        {
                            sb.Append('$');
                        }
                    }
                    else
                    {
                        sb.Append("`$");
                    }

                    break;
                case '\n':
                    sb.Append("`n");
                    break;
                case '\r':
                    if (i + 1 >= value.Length || value[i + 1] != '\n')
                    {
                        sb.Append("`n");
                    }

                    break;
                case '\t':
                    sb.Append("`t");
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }

        sb.Append('"');
        return sb.ToString();
    }

    private static bool TryMatchVariable(string value, int dollarIndex, out int endIndex)
    {
        endIndex = dollarIndex;
        var nextIndex = dollarIndex + 1;
        if (nextIndex >= value.Length)
        {
            return false;
        }

        var next = value[nextIndex];
        if (next == '_' || char.IsAsciiLetter(next))
        {
            return true;
        }

        if (next == '{')
        {
            var close = FindClosingBrace(value, nextIndex);
            if (close < 0 || !IsValidExpandableToken(value, dollarIndex, close))
            {
                return false;
            }

            endIndex = close;
            return true;
        }

        if (next == '(')
        {
            var close = FindClosingParen(value, nextIndex);
            if (close < 0 || !IsValidExpandableToken(value, dollarIndex, close))
            {
                return false;
            }

            endIndex = close;
            return true;
        }

        return false;
    }

    private static bool IsValidExpandableToken(string value, int startIndex, int endIndex)
    {
        var quoted = "\"" + value.Substring(startIndex, endIndex - startIndex + 1) + "\"";
        var parsed = ScriptSyntax.Parse(quoted, remember: false);
        return parsed.Errors.Count == 0
            && parsed.Usings.Count == 0
            && !parsed.Problems.Any(p => !p.IsWarning && !p.Message.StartsWith("Windows PowerShell 5.1", StringComparison.Ordinal))
            && parsed.Tree.EndBlock?.Statements is [PipelineAst { PipelineElements: [CommandExpressionAst { Expression: ExpandableStringExpressionAst str }] }]
            && str.Extent.Text.Length == quoted.Length;
    }

    private static int FindClosingBrace(string value, int openIndex)
    {
        var i = openIndex + 1;
        while (i < value.Length)
        {
            var c = value[i];
            if (c is '\r' or '\n' or '"' or '“' or '”' or '„')
            {
                return -1;
            }

            if (c == '`' && i + 1 < value.Length)
            {
                if (value[i + 1] is '\r' or '\n' or '"' or '“' or '”' or '„')
                {
                    return -1;
                }

                i += 2;
                continue;
            }

            if (c == '}')
            {
                return i > openIndex + 1 ? i : -1;
            }

            i++;
        }

        return -1;
    }

    /// <summary>Nobody nests expressions deeper by hand, and each level is parsed again, so more could hang the app.</summary>
    private const int MaxNesting = 50;

    private static int FindClosingParen(string value, int openIndex)
    {
        var depth = 1;
        var i = openIndex + 1;
        while (i < value.Length)
        {
            var c = value[i];
            if (c is '\r' or '\n' or '#')
            {
                return -1;
            }

            if (c is '\'' or '‘' or '’' or '‚' or '‛')
            {
                var openQuote = c;
                i++;
                var closed = false;
                while (i < value.Length)
                {
                    var sc = value[i];
                    if (sc is '\r' or '\n')
                    {
                        return -1;
                    }

                    if (sc is '\'' or '‘' or '’' or '‚' or '‛')
                    {
                        if (i + 1 < value.Length && value[i + 1] == sc)
                        {
                            i += 2;
                            continue;
                        }

                        if (sc != openQuote)
                        {
                            return -1;
                        }

                        closed = true;
                        i++;
                        break;
                    }

                    i++;
                }

                if (!closed)
                {
                    return -1;
                }

                continue;
            }

            if (c is '"' or '“' or '”' or '„')
            {
                var openQuote = c;
                i++;
                var closed = false;
                while (i < value.Length)
                {
                    var dc = value[i];
                    if (dc is '\r' or '\n')
                    {
                        return -1;
                    }

                    if (dc == '`' && i + 1 < value.Length)
                    {
                        if (value[i + 1] is '\r' or '\n')
                        {
                            return -1;
                        }

                        i += 2;
                        continue;
                    }

                    if (dc is '"' or '“' or '”' or '„')
                    {
                        if (dc != openQuote)
                        {
                            return -1;
                        }

                        closed = true;
                        i++;
                        break;
                    }

                    i++;
                }

                if (!closed)
                {
                    return -1;
                }

                continue;
            }

            if (c == '(')
            {
                depth++;
                if (depth > MaxNesting)
                {
                    return -1;
                }

            }
            else if (c == ')')
            {
                depth--;
                if (depth == 0)
                {
                    return value.AsSpan(openIndex + 1, i - openIndex - 1).IsWhiteSpace() ? -1 : i;
                }
            }

            i++;
        }

        return -1;
    }

    /// <summary>
    /// Quotes a message. One line without variable references stays a literal single-quoted string; line breaks become
    /// `n inside a double-quoted string, which expands variable references only when the message has some.
    /// </summary>
    public static string QuoteMessage(string? value)
    {
        // Text typed in the app has a lone carriage return between lines.
        value = (value ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (!value.Contains('\n') && !value.Contains('\t'))
        {
            return Quote(value);
        }

        return ContainsVariable(value) ? DoubleQuote(value, literal: false) : DoubleQuote(UnescapeVariables(value), literal: true);
    }

    /// <summary>
    /// A value for a .psd1 data file, such as strings.psd1. Data files can't reference variables, so the value is always
    /// a single-quoted literal; line breaks stay as they are inside it.
    /// </summary>
    public static string DataString(string? value) => SingleQuote((value ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n"));

    public static IEnumerable<string> SplitList(string? value) =>
        (value ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => s.Length > 0);

    public static IEnumerable<string> SplitCsv(string? value) =>
        (value ?? string.Empty)
            .Split([',', ';', ' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => s.Length > 0);

    /// <summary>Splits on commas, semicolons and line breaks only, so values may contain spaces.</summary>
    public static IEnumerable<string> SplitCsvKeepSpaces(string? value) =>
        (value ?? string.Empty)
            .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => s.Length > 0);

    /// <summary>True for text that is one variable, such as $files, or one $( ), and nothing else.</summary>
    public static bool IsOnlyVariable(string? value)
    {
        value = value?.Trim() ?? string.Empty;
        return value switch
        {
            ['$', '(' or '{', ..] => TryMatchVariable(value, 0, out var end) && end == value.Length - 1,
            ['$', '_' or (>= 'a' and <= 'z') or (>= 'A' and <= 'Z'), ..] => value.AsSpan(1).Count(':') <= 1 && value[^1] != ':' && value.Skip(1).All(c => c is '_' or ':' || char.IsLetterOrDigit(c)),
            _ => false,
        };
    }

    /// <summary>
    /// A value for a parameter that takes a list. With <paramref name="bare"/>, a variable on its own goes in without quotes,
    /// so that a list in it stays one. In quotes, its items become one text.
    /// </summary>
    public static string ListItem(string value, bool bare) => bare && IsOnlyVariable(value) ? value.Trim() : Quote(value);

    public static string QuoteList(IEnumerable<string> values, bool bare = false)
    {
        var items = values.Select(v => ListItem(v, bare)).ToList();
        return items.Count switch
        {
            0 => "@()",
            _ => string.Join(", ", items),
        };
    }

    public static string IntList(IEnumerable<string> values)
    {
        var items = values.Select(v => int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i.ToString(CultureInfo.InvariantCulture) : null)
            .Where(v => v is not null)
            .ToList();
        return items.Count == 0 ? "@()" : string.Join(", ", items);
    }

    /// <summary>Formats an array for use inside a hashtable or assignment (always wrapped in @()).</summary>
    public static string ArrayLiteral(string list) => list.StartsWith("@(", StringComparison.Ordinal) ? list : $"@({list})";

    public static string Number(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    public static string Guid(string value)
    {
        var trimmed = value.Trim();
        if (System.Guid.TryParse(trimmed, out var g))
        {
            return SingleQuote(g.ToString("B").ToUpperInvariant());
        }

        return Quote(trimmed);
    }

    public static string TimeSpanFromSeconds(int seconds) => $"([System.TimeSpan]::FromSeconds({seconds.ToString(CultureInfo.InvariantCulture)}))";

    public static string TimeSpanFromMinutes(int minutes) => $"([System.TimeSpan]::FromMinutes({minutes.ToString(CultureInfo.InvariantCulture)}))";

    /// <summary>Indents every line of a block.</summary>
    public static IEnumerable<string> Indent(IEnumerable<string> lines, int levels = 1)
    {
        var pad = new string(' ', 4 * levels);
        foreach (var line in lines)
        {
            yield return line.Length == 0 ? line : pad + line;
        }
    }

    /// <summary>
    /// A -like pattern in which only * and ? are wildcards, as Packwright describes name patterns.
    /// Brackets and backticks match themselves, so a name such as "Contoso Agent [x64]*" still matches.
    /// </summary>
    public static string LikePattern(string pattern) =>
        pattern.Replace("`", "``", StringComparison.Ordinal)
            .Replace("[", "`[", StringComparison.Ordinal)
            .Replace("]", "`]", StringComparison.Ordinal);

    /// <summary>Text that is safe to put in a single-line # comment.</summary>
    public static string Comment(string text) => text.Replace("\r", string.Empty).Replace("\n", " ").Replace("#>", "# >").Trim();
}
