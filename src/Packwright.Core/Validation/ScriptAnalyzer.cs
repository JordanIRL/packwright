using System.Management.Automation.Language;
using Packwright.Core.Catalog;

namespace Packwright.Core.Validation;

public sealed record ScriptProblem(int Line, int Column, string Message);

/// <summary>
/// Parses PowerShell with the real PowerShell parser, reports syntax errors, and checks every call to a
/// toolkit (ADT) command against the command catalog.
/// </summary>
public static class ScriptAnalyzer
{
    public static IReadOnlyList<ScriptProblem> SyntaxErrors(string script)
    {
        Parser.ParseInput(script, out _, out var errors);
        return errors.Select(e => new ScriptProblem(e.Extent.StartLineNumber, e.Extent.StartColumnNumber, e.Message)).ToList();
    }

    public static IReadOnlyList<ScriptProblem> Analyze(string script, PsadtCommandCatalog? catalog = null)
    {
        catalog ??= PsadtCommandCatalog.Default;
        var ast = Parser.ParseInput(script, out _, out var errors);
        var problems = errors.Select(e => new ScriptProblem(e.Extent.StartLineNumber, e.Extent.StartColumnNumber, e.Message)).ToList();
        if (errors.Length > 0)
        {
            return problems;
        }

        foreach (var command in ast.FindAll(a => a is CommandAst, searchNestedScriptBlocks: true).Cast<CommandAst>())
        {
            var name = command.GetCommandName();
            if (name is null || !name.Contains("-ADT", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Functions defined in the script itself (Install-ADTDeployment, ...) are not toolkit commands.
            if (name.EndsWith("-ADTDeployment", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!catalog.Contains(name))
            {
                problems.Add(new ScriptProblem(command.Extent.StartLineNumber, command.Extent.StartColumnNumber, $"{name} isn't a PSAppDeployToolkit {catalog.ToolkitVersion} command."));
                continue;
            }

            var hasSplat = command.CommandElements.OfType<VariableExpressionAst>().Any(v => v.Splatted);
            var parameters = command.CommandElements.OfType<CommandParameterAst>().Select(p => p.ParameterName).ToList();
            var info = catalog.Get(name)!;
            var before = problems.Count;
            var resolved = new List<string>(parameters.Count);
            foreach (var p in parameters)
            {
                if (PsadtCommandCatalog.CommonParameters.Contains(p))
                {
                    resolved.Add(p);
                    continue;
                }

                if (ResolveParameter(info, p, out var ambiguous) is { } matched)
                {
                    resolved.Add(matched.Name);
                }
                else if (ambiguous)
                {
                    problems.Add(new ScriptProblem(command.Extent.StartLineNumber, command.Extent.StartColumnNumber, $"{name} parameter -{p} is ambiguous."));
                }
                else
                {
                    problems.Add(new ScriptProblem(command.Extent.StartLineNumber, command.Extent.StartColumnNumber, $"{name} has no parameter -{p}."));
                }
            }

            if (!hasSplat && parameters.Count > 0 && problems.Count == before)
            {
                // Positional arguments make the combination ambiguous, so only check fully named calls.
                var positional = command.CommandElements.Skip(1).Count(e => e is not CommandParameterAst) > resolved.Count(p => !IsSwitch(info, p));
                if (!positional)
                {
                    var check = catalog.Check(name, resolved);
                    if (!check.IsValid)
                    {
                        problems.Add(new ScriptProblem(command.Extent.StartLineNumber, command.Extent.StartColumnNumber, check.Message!));
                    }
                }
            }
        }

        return problems;
    }

    private static ParameterInfo? ResolveParameter(CommandInfo info, string name, out bool ambiguous)
    {
        ambiguous = false;
        if (info.Find(name) is { } exact)
        {
            return exact;
        }

        var prefixMatches = info.Parameters
            .Where(x => x.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)
                || x.Aliases.Any(a => a.StartsWith(name, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (prefixMatches.Count == 1)
        {
            return prefixMatches[0];
        }

        ambiguous = prefixMatches.Count > 1;
        return null;
    }

    private static readonly HashSet<string> CommonSwitchParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "Verbose", "Debug", "WhatIf", "Confirm",
    };

    private static bool IsSwitch(CommandInfo info, string parameter) =>
        CommonSwitchParameters.Contains(parameter) || (info.Find(parameter)?.IsSwitch ?? false);
}
