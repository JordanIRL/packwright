using System.Management.Automation.Language;
using Packwright.Core.Generation;
using Packwright.Core.Validation;

namespace Packwright.Core.Packaging;

/// <summary>What a saved Detect.ps1 says about the app it looks for.</summary>
/// <param name="AppName">The app's name, or empty when the script doesn't say it.</param>
/// <param name="Rules">The name and publisher patterns it matches in Installed apps, plug-ins' included.</param>
/// <param name="Codes">MSI product codes, and upgrade codes in the packed form.</param>
/// <param name="MsixPackages">MSIX package names.</param>
internal sealed record SavedRemovalScript(
    string AppName,
    IReadOnlyList<(string Pattern, string Publisher)> Rules,
    IReadOnlyList<string> Codes,
    IReadOnlyList<string> MsixPackages)
{
    /// <summary>Reads Detect.ps1 in <paramref name="folder"/> without running it. Null when there is none or it can't be read.</summary>
    public static SavedRemovalScript? Read(string folder)
    {
        string text;
        try
        {
            var path = Path.Combine(folder, RemovalRemediation.DetectionFile);
            if (!File.Exists(path))
            {
                return null;
            }

            text = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var appName = string.Empty;
        var rules = new List<(string Pattern, string Publisher)>();
        var codes = new List<string>();
        var msix = new List<string>();
        foreach (var assignment in ScriptSyntax.Parse(text, remember: false).Tree.EndBlock?.Statements.OfType<AssignmentStatementAst>() ?? [])
        {
            switch ((assignment.Left as VariableExpressionAst)?.VariablePath.UserPath)
            {
                case "appName":
                    appName = Text(assignment.Right);
                    break;
                case "nameRules":
                    rules.AddRange(assignment.Right.FindAll(a => a is HashtableAst, searchNestedScriptBlocks: false).Cast<HashtableAst>()
                        .Select(rule => (Value(rule, "Pattern"), Value(rule, "Publisher")))
                        .Where(rule => rule.Item1.Length > 0));
                    break;
                case "productCodes" or "upgradeCodes":
                    codes.AddRange(Items(assignment.Right));
                    break;
                case "msixPackages":
                    msix.AddRange(Items(assignment.Right));
                    break;
            }
        }

        return new SavedRemovalScript(appName.Trim(), rules, codes, msix);
    }

    private static string Value(HashtableAst rule, string key) =>
        rule.KeyValuePairs.FirstOrDefault(p => p.Item1 is StringConstantExpressionAst name && name.Value.Equals(key, StringComparison.OrdinalIgnoreCase))?.Item2 is { } value
            ? Text(value)
            : string.Empty;

    private static IEnumerable<string> Items(Ast list) =>
        list.FindAll(a => a is StringConstantExpressionAst, searchNestedScriptBlocks: false).Cast<StringConstantExpressionAst>().Select(s => ScriptSyntax.Restore(s.Value));

    /// <summary>The text of a literal as <see cref="RemovalRemediation.Lit"/> writes it: a string, or strings and character codes joined.</summary>
    private static string Text(Ast literal) => ScriptSyntax.Restore(string.Concat(literal
        .FindAll(a => a is ConstantExpressionAst, searchNestedScriptBlocks: false)
        .Select(a => a switch
        {
            StringConstantExpressionAst text => text.Value,
            ConstantExpressionAst { Value: int code and >= 0 and <= char.MaxValue } => ((char)code).ToString(),
            _ => string.Empty,
        })));
}
