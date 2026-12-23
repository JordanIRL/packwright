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

        var localFunctions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fn in ast.FindAll(a => a is FunctionDefinitionAst, searchNestedScriptBlocks: true).Cast<FunctionDefinitionAst>())
        {
            if (!string.IsNullOrWhiteSpace(fn.Name))
            {
                localFunctions.Add(fn.Name);
                localFunctions.Add(StripScopePrefix(fn.Name));
            }
        }

        foreach (var command in ast.FindAll(a => a is CommandAst, searchNestedScriptBlocks: true).Cast<CommandAst>())
        {
            var rawName = command.GetCommandName();
            if (rawName is null || !rawName.Contains("-ADT", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var name = NormalizeCommandName(rawName, out var hasForeignModulePrefix);
            if (hasForeignModulePrefix)
            {
                continue;
            }

            // Functions defined in the script itself (Install-ADTDeployment, local helpers) or attached extensions are not base toolkit commands.
            if (name.EndsWith("-ADTDeployment", StringComparison.OrdinalIgnoreCase)
                || localFunctions.Contains(rawName)
                || localFunctions.Contains(name)
                || (allowedCommands is not null && (allowedCommands.Contains(rawName) || allowedCommands.Contains(name))))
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

            var splatAsts = command.CommandElements.OfType<VariableExpressionAst>().Where(v => v.Splatted).ToList();
            var paramAsts = command.CommandElements.OfType<CommandParameterAst>().ToList();
            var info = catalog.Get(name)!;
            var before = problems.Count;
            var resolved = new List<string>(paramAsts.Count);
            var resolvedByAst = new Dictionary<CommandParameterAst, string>(paramAsts.Count);
            var seenByCanonical = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            void RecordParameter(string rawParam, int line, int column, CommandParameterAst? sourceAst = null)
            {
                if (ResolveParameterOrCommon(info, rawParam, out var isCommon, out var ambiguous) is { } canonicalName)
                {
                    if (seenByCanonical.TryGetValue(canonicalName, out var firstUsed))
                    {
                        var message = firstUsed.Equals(rawParam, StringComparison.OrdinalIgnoreCase)
                            ? $"{name} specifies -{rawParam} more than once."
                            : $"{name} can't specify -{firstUsed} and -{rawParam} together (they refer to the same parameter -{canonicalName}).";
                        problems.Add(new ScriptProblem(line, column, message));
                        return;
                    }

                    seenByCanonical[canonicalName] = rawParam;
                    if (!isCommon)
                    {
                        resolved.Add(canonicalName);
                    }

                    if (sourceAst is not null)
                    {
                        resolvedByAst[sourceAst] = canonicalName;
                    }
                }
                else if (ambiguous)
                {
                    problems.Add(new ScriptProblem(line, column, $"{name} parameter -{rawParam} is ambiguous."));
                }
                else
                {
                    problems.Add(new ScriptProblem(line, column, $"{name} has no parameter -{rawParam}."));
                }
            }

            foreach (var paramAst in paramAsts)
            {
                RecordParameter(paramAst.ParameterName, command.Extent.StartLineNumber, command.Extent.StartColumnNumber, paramAst);
            }

            var allSplatsStatic = true;
            foreach (var splatAst in splatAsts)
            {
                if (TryResolveStaticSplatKeys(command, splatAst) is { } splatKeys)
                {
                    foreach (var (key, line, column) in splatKeys)
                    {
                        RecordParameter(key, line, column);
                    }
                }
                else
                {
                    allSplatsStatic = false;
                }
            }

            if (allSplatsStatic && problems.Count == before && !IsPipelineTarget(command))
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

    private static string StripScopePrefix(string name)
    {
        foreach (var prefix in new[] { "global:", "script:", "local:", "private:" })
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return name[prefix.Length..];
            }
        }

        return name;
    }

    private static string NormalizeCommandName(string rawName, out bool hasForeignModulePrefix)
    {
        hasForeignModulePrefix = false;
        var stripped = StripScopePrefix(rawName);
        var slash = stripped.IndexOf('\\');
        if (slash >= 0)
        {
            var moduleName = stripped[..slash];
            if (moduleName.Equals("PSAppDeployToolkit", StringComparison.OrdinalIgnoreCase))
            {
                return StripScopePrefix(stripped[(slash + 1)..]);
            }

            hasForeignModulePrefix = true;
            return stripped;
        }

        return stripped;
    }

    private static bool IsPipelineTarget(CommandAst command) =>
        command.Parent is PipelineAst pipeline && pipeline.PipelineElements.Count > 1 && !ReferenceEquals(pipeline.PipelineElements[0], command);

    private static bool HasPositionalArguments(
        CommandAst command,
        CommandInfo info,
        Dictionary<CommandParameterAst, string> resolvedByAst)
    {
        var expectingArgument = false;
        foreach (var element in command.CommandElements.Skip(1))
        {
            if (element is VariableExpressionAst { Splatted: true })
            {
                expectingArgument = false;
                continue;
            }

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

    private static List<(string Key, int Line, int Column)>? TryResolveStaticSplatKeys(CommandAst command, VariableExpressionAst splatAst)
    {
        var varName = splatAst.VariablePath.UserPath;
        if (string.IsNullOrWhiteSpace(varName))
        {
            return null;
        }

        Ast? current = command;
        Ast? enclosingContainer = null;
        IReadOnlyList<StatementAst>? enclosingStatements = null;
        StatementAst? commandStatement = null;
        while (current is not null)
        {
            if (current is StatementAst stmt)
            {
                if (current.Parent is StatementBlockAst block)
                {
                    commandStatement = stmt;
                    enclosingContainer = block;
                    enclosingStatements = block.Statements;
                    break;
                }

                if (current.Parent is NamedBlockAst namedBlock)
                {
                    commandStatement = stmt;
                    enclosingContainer = namedBlock;
                    enclosingStatements = namedBlock.Statements;
                    break;
                }
            }

            current = current.Parent;
        }

        if (enclosingContainer is null || enclosingStatements is null || commandStatement is null)
        {
            return null;
        }

        AssignmentStatementAst? lastAssign = null;
        foreach (var stmt in enclosingStatements)
        {
            if (stmt.Extent.StartOffset >= commandStatement.Extent.StartOffset)
            {
                break;
            }

            if (stmt is AssignmentStatementAst { Operator: TokenKind.Equals, Left: VariableExpressionAst lhs } assign
                && lhs.VariablePath.UserPath.Equals(varName, StringComparison.OrdinalIgnoreCase))
            {
                lastAssign = assign;
            }
        }

        if (lastAssign is null)
        {
            return null;
        }

        var rhsExpr = lastAssign.Right switch
        {
            CommandExpressionAst ce => ce.Expression,
            PipelineAst { PipelineElements: [CommandExpressionAst ce] } => ce.Expression,
            _ => null,
        };
        if (rhsExpr is not HashtableAst table)
        {
            return null;
        }

        // Disqualify if the variable is referenced anywhere between the assignment and the command call (mutations/reassignments).
        var mutatedOrReferenced = enclosingContainer.FindAll(
            a => a is VariableExpressionAst v
                && a.Extent.StartOffset >= lastAssign.Extent.EndOffset
                && a.Extent.EndOffset <= command.Extent.StartOffset
                && !ReferenceEquals(a, splatAst)
                && v.VariablePath.UserPath.Equals(varName, StringComparison.OrdinalIgnoreCase),
            searchNestedScriptBlocks: true).Any();
        if (mutatedOrReferenced)
        {
            return null;
        }

        var keys = new List<(string Key, int Line, int Column)>(table.KeyValuePairs.Count);
        foreach (var (keyAst, _) in table.KeyValuePairs)
        {
            if (keyAst is not StringConstantExpressionAst constantKey)
            {
                return null;
            }

            keys.Add((constantKey.Value, keyAst.Extent.StartLineNumber, keyAst.Extent.StartColumnNumber));
        }

        return keys;
    }

    private static string? ResolveParameterOrCommon(CommandInfo info, string name, out bool isCommon, out bool ambiguous)
    {
        isCommon = false;
        ambiguous = false;

        if (info.Find(name) is { } exact)
        {
            return exact.Name;
        }

        if (CommonParametersByNameOrAlias.TryGetValue(name, out var exactCommon))
        {
            isCommon = true;
            return exactCommon;
        }

        var cmdPrefixMatches = info.Parameters
            .Where(x => x.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)
                || x.Aliases.Any(a => a.StartsWith(name, StringComparison.OrdinalIgnoreCase)))
            .Select(x => (Canonical: x.Name, IsCommon: false))
            .ToList();

        var commonPrefixMatches = CommonParameterDefinitions
            .Where(c => c.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)
                || c.Aliases.Any(a => a.StartsWith(name, StringComparison.OrdinalIgnoreCase)))
            .Select(c => (Canonical: c.Name, IsCommon: true))
            .ToList();

        var combined = cmdPrefixMatches.Concat(commonPrefixMatches)
            .GroupBy(m => m.Canonical, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        if (combined.Count == 1)
        {
            isCommon = combined[0].IsCommon;
            return combined[0].Canonical;
        }

        ambiguous = combined.Count > 1;
        return null;
    }

    private static readonly (string Name, string[] Aliases, bool IsSwitch)[] CommonParameterDefinitions =
    [
        ("Verbose", ["vb"], true),
        ("Debug", ["db"], true),
        ("ErrorAction", ["ea"], false),
        ("WarningAction", ["wa"], false),
        ("InformationAction", ["ia", "infa"], false),
        ("ProgressAction", ["proga"], false),
        ("ErrorVariable", ["ev"], false),
        ("WarningVariable", ["wv"], false),
        ("InformationVariable", ["iv"], false),
        ("OutVariable", ["ov"], false),
        ("OutBuffer", ["ob"], false),
        ("PipelineVariable", ["pv"], false),
        ("WhatIf", ["wi"], true),
        ("Confirm", ["cf"], true),
    ];

    private static readonly Dictionary<string, string> CommonParametersByNameOrAlias = BuildCommonParameterMap();

    private static Dictionary<string, string> BuildCommonParameterMap()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, aliases, _) in CommonParameterDefinitions)
        {
            map[name] = name;
            foreach (var alias in aliases)
            {
                map[alias] = name;
            }
        }

        return map;
    }

    private static readonly HashSet<string> CommonSwitchParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "Verbose", "Debug", "WhatIf", "Confirm",
    };

    private static bool IsSwitch(CommandInfo info, string parameter) =>
        CommonSwitchParameters.Contains(parameter) || (info.Find(parameter)?.IsSwitch ?? false);
}
