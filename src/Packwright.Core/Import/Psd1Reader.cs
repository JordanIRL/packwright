using System.Management.Automation.Language;
using System.Text;
using Packwright.Core.Validation;

namespace Packwright.Core.Import;

/// <summary>Reads constant values from a PowerShell data file (.psd1) without running it.</summary>
public static class Psd1Reader
{
    /// <summary>Returns nested dictionaries of strings, longs, doubles, bools, nulls and object arrays.</summary>
    public static Dictionary<string, object?> Read(string content)
    {
        var parsed = ScriptSyntax.Parse(content);
        var ast = parsed.Tree;
        if (parsed.Errors.Count > 0)
        {
            return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        }

        var table = ast.Find(a => a is HashtableAst, false) as HashtableAst;
        return table is null ? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) : ReadTable(table);
    }

    public static object? Get(IReadOnlyDictionary<string, object?> data, string dottedPath)
    {
        object? current = data;
        foreach (var part in dottedPath.Split('.'))
        {
            if (current is not IReadOnlyDictionary<string, object?> dict || !dict.TryGetValue(part, out current))
            {
                return null;
            }
        }

        return current;
    }

    public static string? GetString(IReadOnlyDictionary<string, object?> data, string dottedPath) => Get(data, dottedPath) as string;

    public static bool? GetBool(IReadOnlyDictionary<string, object?> data, string dottedPath) => Get(data, dottedPath) as bool?;

    private static Dictionary<string, object?> ReadTable(HashtableAst table)
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (keyAst, valueAst) in table.KeyValuePairs)
        {
            var key = keyAst switch
            {
                StringConstantExpressionAst s => s.Value,
                _ => keyAst.Extent.Text,
            };
            result[ScriptSyntax.Restore(key)] = ReadValue(ScriptImporter.PureExpression(valueAst));
        }

        return result;
    }

    private static object? ReadValue(ExpressionAst? e) => e switch
    {
        null => null,
        HashtableAst h => ReadTable(h),
        StringConstantExpressionAst s => ScriptSyntax.Restore(s.Value),
        ExpandableStringExpressionAst x => UnescapeExpandable(x),
        ConstantExpressionAst { Value: int i } => (long)i,
        ConstantExpressionAst { Value: long l } => l,
        ConstantExpressionAst { Value: double d } => d,
        ConstantExpressionAst c => c.Value,
        UnaryExpressionAst { TokenKind: TokenKind.Minus } u => Negate(ReadValue(u.Child), u.Extent.Text),
        UnaryExpressionAst { TokenKind: TokenKind.Plus } u => ReadValue(u.Child),
        VariableExpressionAst v when v.VariablePath.UserPath.Equals("true", StringComparison.OrdinalIgnoreCase) => true,
        VariableExpressionAst v when v.VariablePath.UserPath.Equals("false", StringComparison.OrdinalIgnoreCase) => false,
        VariableExpressionAst v when v.VariablePath.UserPath.Equals("null", StringComparison.OrdinalIgnoreCase) => null,
        ArrayLiteralAst a => a.Elements.Select(ReadValue).ToArray(),
        ArrayExpressionAst a => ReadArray(a),
        ParenExpressionAst p => ReadValue((p.Pipeline as PipelineAst)?.GetPureExpression()),
        _ => ScriptSyntax.Restore(e.Extent.Text),
    };

    private static object? Negate(object? value, string fallback) => value switch
    {
        long l => -l,
        double d => -d,
        _ => fallback,
    };

    /// <summary>
    /// Unescapes PowerShell backtick sequences (`", `n, `t, ``) outside nested variable and subexpression spans
    /// of an expandable double-quoted string so values round-trip without double-escaping.
    /// </summary>
    /// <param name="forField">True for a step's field, where a <c>$</c> that is only text keeps its backtick.</param>
    internal static string UnescapeExpandable(ExpandableStringExpressionAst x, bool forField = false)
    {
        var raw = ScriptSyntax.Restore(x.Extent.Text);
        var value = ScriptSyntax.Restore(x.Value);
        if (!raw.Contains('`'))
        {
            return value;
        }

        int innerStart;
        int innerEnd;
        if (x.StringConstantType == StringConstantType.DoubleQuoted && raw.Length >= 2)
        {
            innerStart = 1;
            innerEnd = raw.Length - 1;
        }
        else if (x.StringConstantType == StringConstantType.DoubleQuotedHereString)
        {
            var firstBreak = raw.IndexOfAny(['\r', '\n']);
            var lastBreak = raw.LastIndexOfAny(['\r', '\n']);
            if (firstBreak < 0 || lastBreak <= firstBreak)
            {
                return value;
            }

            innerStart = raw[firstBreak] == '\r' && firstBreak + 1 < raw.Length && raw[firstBreak + 1] == '\n'
                ? firstBreak + 2
                : firstBreak + 1;
            innerEnd = lastBreak > 0 && raw[lastBreak] == '\n' && raw[lastBreak - 1] == '\r'
                ? lastBreak - 1
                : lastBreak;
            if (innerEnd < innerStart)
            {
                return value;
            }
        }
        else
        {
            return value;
        }

        var collapseDoubledQuotes = x.StringConstantType == StringConstantType.DoubleQuoted;
        var baseOffset = x.Extent.StartOffset;
        var sb = new StringBuilder(innerEnd - innerStart);
        var cursor = innerStart;
        foreach (var nested in x.NestedExpressions.OrderBy(n => n.Extent.StartOffset))
        {
            var nStart = nested.Extent.StartOffset - baseOffset;
            var nEnd = nested.Extent.EndOffset - baseOffset;
            if (nStart < cursor || nEnd > innerEnd || nEnd < nStart)
            {
                return value;
            }

            AppendUnescaped(sb, raw.AsSpan(cursor, nStart - cursor), forField, collapseDoubledQuotes);
            if (forField)
            {
                sb.Append('`', Generation.Ps.TrailingBackticks(sb));
            }

            sb.Append(raw, nStart, nEnd - nStart);
            cursor = nEnd;
        }

        AppendUnescaped(sb, raw.AsSpan(cursor, innerEnd - cursor), forField, collapseDoubledQuotes);
        return sb.ToString();
    }

    private static bool IsDoubleQuote(char c) => c is '"' or '“' or '”' or '„';

    private static void AppendUnescaped(StringBuilder target, ReadOnlySpan<char> span, bool forField, bool collapseDoubledQuotes)
    {
        var sb = new StringBuilder(span.Length);
        for (var i = 0; i < span.Length; i++)
        {
            var c = span[i];
            if (collapseDoubledQuotes && IsDoubleQuote(c) && i + 1 < span.Length && IsDoubleQuote(span[i + 1]))
            {
                sb.Append(span[++i]);
                continue;
            }

            if (c != '`' || i + 1 >= span.Length)
            {
                sb.Append(c);
                continue;
            }

            var next = span[++i];
            sb.Append(next switch
            {
                '0' => '\0',
                'a' => '\a',
                'b' => '\b',
                'f' => '\f',
                'n' => '\n',
                'r' => '\r',
                't' => '\t',
                'v' => '\v',
                _ => next,
            });
        }

        target.Append(forField ? Generation.Ps.EscapeVariables(sb.ToString()) : sb.ToString());
    }

    private static object?[] ReadArray(ArrayExpressionAst array)
    {
        var items = new List<object?>();
        foreach (var statement in array.SubExpression.Statements)
        {
            var expression = ScriptImporter.PureExpression(statement);
            while (expression is ParenExpressionAst { Pipeline: PipelineAst p } && p.GetPureExpression() is { } inner)
            {
                expression = inner;
            }

            if (expression is ArrayLiteralAst literal)
            {
                items.AddRange(literal.Elements.Select(ReadValue));
            }
            else if (expression is not null)
            {
                items.Add(ReadValue(expression));
            }
        }

        return [.. items];
    }
}
