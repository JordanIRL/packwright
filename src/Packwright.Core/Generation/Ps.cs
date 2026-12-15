using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Packwright.Core.Generation;

/// <summary>Helpers that turn user input into PowerShell literals.</summary>
public static partial class Ps
{
    [GeneratedRegex(@"\$(\{|\(|[A-Za-z_])")]
    private static partial Regex VariableReference();

    /// <summary>
    /// Quotes a value. Values that reference variables (for example <c>$envProgramFiles\App</c> or
    /// <c>$($adtSession.DirFiles)\x</c>) become expandable double-quoted strings; everything else becomes a
    /// literal single-quoted string.
    /// </summary>
    public static string Quote(string? value)
    {
        value ??= string.Empty;
        return ContainsVariable(value) ? DoubleQuote(value) : SingleQuote(value);
    }

    public static bool ContainsVariable(string value) => VariableReference().IsMatch(value);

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
    /// so the text stays exactly as typed; otherwise variable references such as <c>$envProgramFiles</c> or
    /// <c>$($adtSession.AppName)</c> expand, and only a <c>$</c> that can't start one (such as in "$5") is escaped.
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
                case '`':
                    sb.Append("``");
                    break;
                case '$' when literal || !StartsVariable(value, i + 1):
                    sb.Append("`$");
                    break;
                case '\n':
                    sb.Append("`n");
                    break;
                case '\r':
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

    private static bool StartsVariable(string value, int index) =>
        index < value.Length && (value[index] is '{' or '(' or '_' || char.IsAsciiLetter(value[index]));

    /// <summary>
    /// Quotes a message. One line without variable references stays a literal single-quoted string; line breaks become
    /// `n inside a double-quoted string, which expands variable references only when the message has some.
    /// </summary>
    public static string QuoteMessage(string? value)
    {
        value ??= string.Empty;
        if (!value.Contains('\n') && !value.Contains('\t'))
        {
            return Quote(value);
        }

        return DoubleQuote(value, literal: !ContainsVariable(value));
    }

    /// <summary>
    /// A value for a .psd1 data file, such as strings.psd1. Data files can't reference variables, so the value is always
    /// a single-quoted literal; line breaks stay as they are inside it.
    /// </summary>
    public static string DataString(string? value) => SingleQuote((value ?? string.Empty).Replace("\r\n", "\n").Replace("\n", "\r\n"));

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

    public static string QuoteList(IEnumerable<string> values)
    {
        var items = values.Select(Quote).ToList();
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

    /// <summary>Text that is safe to put in a single-line # comment.</summary>
    public static string Comment(string text) => text.Replace("\r", string.Empty).Replace("\n", " ").Replace("#>", "# >").Trim();
}
