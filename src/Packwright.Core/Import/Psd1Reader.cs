using System.Management.Automation.Language;

namespace Packwright.Core.Import;

/// <summary>Reads constant values from a PowerShell data file (.psd1) without running it.</summary>
public static class Psd1Reader
{
    /// <summary>Returns nested dictionaries of strings, longs, doubles, bools, nulls and object arrays.</summary>
    public static Dictionary<string, object?> Read(string content)
    {
        var ast = Parser.ParseInput(content, out _, out var errors);
        if (errors.Length > 0)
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
            result[key] = ReadValue(ScriptImporter.PureExpression(valueAst));
        }

        return result;
    }

    private static object? ReadValue(ExpressionAst? e) => e switch
    {
        null => null,
        HashtableAst h => ReadTable(h),
        StringConstantExpressionAst s => s.Value,
        ExpandableStringExpressionAst x => x.Value,
        ConstantExpressionAst { Value: int i } => (long)i,
        ConstantExpressionAst { Value: long l } => l,
        ConstantExpressionAst { Value: double d } => d,
        ConstantExpressionAst c => c.Value,
        VariableExpressionAst v when v.VariablePath.UserPath.Equals("true", StringComparison.OrdinalIgnoreCase) => true,
        VariableExpressionAst v when v.VariablePath.UserPath.Equals("false", StringComparison.OrdinalIgnoreCase) => false,
        VariableExpressionAst v when v.VariablePath.UserPath.Equals("null", StringComparison.OrdinalIgnoreCase) => null,
        ArrayLiteralAst a => a.Elements.Select(ReadValue).ToArray(),
        ArrayExpressionAst a => ReadArray(a),
        ParenExpressionAst p => ReadValue((p.Pipeline as PipelineAst)?.GetPureExpression()),
        _ => e.Extent.Text,
    };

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
