using System.Management.Automation.Language;
using Packwright.Core.Catalog;

namespace Packwright.Core.Validation;

public sealed record ScriptProblem(int Line, int Column, string Message)
{
    public bool IsUnknownCommand { get; init; }
}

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

    public static IReadOnlyList<ScriptProblem> Analyze(
        string script,
        PsadtCommandCatalog? catalog = null,
        IReadOnlySet<string>? allowedCommands = null)
    {
        catalog ??= PsadtCommandCatalog.Default;
        var ast = Parser.ParseInput(script, out _, out var errors);
        var problems = errors.Select(e => new ScriptProblem(e.Extent.StartLineNumber, e.Extent.StartColumnNumber, e.Message)).ToList();
        if (errors.Length > 0)
        {
            return problems;
        }

        var localFunctions = ast.FindAll(a => a is FunctionDefinitionAst, searchNestedScriptBlocks: true)
            .Cast<FunctionDefinitionAst>()
            .Select(f => f.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var command in ast.FindAll(a => a is CommandAst, searchNestedScriptBlocks: true).Cast<CommandAst>())
        {
            var name = command.GetCommandName();
            if (name is null || !name.Contains("-ADT", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Functions defined in the script itself (Install-ADTDeployment, local helpers) or attached extensions are not base toolkit commands.
            if (name.EndsWith("-ADTDeployment", StringComparison.OrdinalIgnoreCase)
                || localFunctions.Contains(name)
                || (allowedCommands is not null && allowedCommands.Contains(name)))
            {
                continue;
            }

            if (!catalog.Contains(name))
            {
                problems.Add(new ScriptProblem(
                    command.Extent.StartLineNumber,
                    command.Extent.StartColumnNumber,
                    $"{name} isn't a PSAppDeployToolkit {catalog.ToolkitVersion} command.")
                {
                    IsUnknownCommand = true,
                });
                continue;
            }

            var hasSplat = command.CommandElements.OfType<VariableExpressionAst>().Any(v => v.Splatted);
            var paramAsts = command.CommandElements.OfType<CommandParameterAst>().ToList();
            var info = catalog.Get(name)!;
            var before = problems.Count;
            var resolved = new List<string>(paramAsts.Count);
            var resolvedByAst = new Dictionary<CommandParameterAst, string>(paramAsts.Count);
            foreach (var paramAst in paramAsts)
            {
                var p = paramAst.ParameterName;
                if (PsadtCommandCatalog.CommonParameters.Contains(p))
                {
                    resolved.Add(p);
                    resolvedByAst[paramAst] = p;
                    continue;
                }

                if (ResolveParameter(info, p, out var ambiguous) is { } matched)
                {
                    resolved.Add(matched.Name);
                    resolvedByAst[paramAst] = matched.Name;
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

            if (!hasSplat && paramAsts.Count > 0 && problems.Count == before)
            {
                // Positional arguments make the combination ambiguous, so only check fully named calls.
                if (!HasPositionalArguments(command, info, resolvedByAst))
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

    private static bool HasPositionalArguments(
        CommandAst command,
        CommandInfo info,
        Dictionary<CommandParameterAst, string> resolvedByAst)
    {
        var expectingArgument = false;
        foreach (var element in command.CommandElements.Skip(1))
        {
            if (element is CommandParameterAst paramAst)
            {
                expectingArgument = paramAst.Argument is null
                    && resolvedByAst.TryGetValue(paramAst, out var resolvedName)
                    && !IsSwitch(info, resolvedName);
            }
            else if (expectingArgument)
            {
                expectingArgument = false;
            }
            else
            {
                return true;
            }
        }

        return false;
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
