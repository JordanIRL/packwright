using System.Globalization;
using System.Management.Automation.Language;
using System.Text.RegularExpressions;
using Packwright.Core.Catalog;
using Packwright.Core.Models;
using Packwright.Core.Packaging;

namespace Packwright.Core.Validation;

public sealed record ScriptProblem(int Line, string Message)
{
    public bool IsUnknownCommand { get; init; }

    /// <summary>True for something that runs, but hardly ever does what was meant.</summary>
    public bool IsWarning { get; init; }

    /// <summary>Where the problem starts in the script, counted in characters.</summary>
    public int Start { get; init; }

    /// <summary>How many characters it covers.</summary>
    public int Length { get; init; }

    internal static ScriptProblem At(IScriptExtent extent, string message)
    {
        // Something that's missing at the end is said to be after the last character.
        var end = extent.StartScriptPosition?.GetFullScript()?.Length ?? 0;
        var start = Math.Clamp(extent.StartOffset, 0, end);
        return new(extent.StartLineNumber, ScriptSyntax.Restore(message)) { Start = start, Length = Math.Clamp(extent.EndOffset, start, end) - start };
    }
}

/// <summary>
/// Parses PowerShell with the real PowerShell parser, reports syntax errors, and checks every call to a
/// toolkit (ADT) command against the command catalog.
/// </summary>
public static partial class ScriptAnalyzer
{
    private static readonly RecentResults<(string Script, PsadtCommandCatalog Catalog, string Commands), IReadOnlyList<ScriptProblem>> RecentSteps = new(capacity: 40, maxLength: 2_000_000);

    /// <summary>What stops a script from running.</summary>
    public static IReadOnlyList<ScriptProblem> SyntaxErrors(string script) => ScriptSyntax.Parse(script).Problems.Where(p => !p.IsWarning).ToList();

    /// <summary>
    /// The functions with a toolkit command's name that the steps before this one define. All steps of a deployment run in
    /// one function, so a step can use what an earlier one defined.
    /// </summary>
    public static HashSet<string> FunctionsBefore(PackageProject project, Step step)
    {
        var functions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var steps = project.AllSteps().ToList();
        var current = steps.FirstOrDefault(s => ReferenceEquals(s.Step, step));
        if (current.Step is null && step.Id != Guid.Empty)
        {
            current = steps.FirstOrDefault(s => s.Step.Id == step.Id);
        }

        if (current.Step is null)
        {
            return functions;
        }

        var type = current.Type;
        foreach (var earlier in steps.Where(s => s.Type == type).Select(s => s.Step).TakeWhile(s => !ReferenceEquals(s, current.Step)))
        {
            var script = earlier.Type == "custom" && earlier.Enabled ? earlier.Get("Script") : string.Empty;
            if (script.Contains("function", StringComparison.OrdinalIgnoreCase) && script.Contains("-ADT", StringComparison.OrdinalIgnoreCase))
            {
                functions.UnionWith(ScriptSyntax.Parse(OneCharacterLines(script)).Tree.FindAll(a => a is FunctionDefinitionAst, searchNestedScriptBlocks: false)
                    .Select(a => StripScopePrefix(ScriptSyntax.Restore(((FunctionDefinitionAst)a).Name))).Where(n => n.Contains("-ADT", StringComparison.OrdinalIgnoreCase)));
            }
        }

        return functions;
    }

    /// <summary>A text box puts a carriage return between lines. With a line feed there, every position stays the same and the script is only read once.</summary>
    private static string OneCharacterLines(string script) => script.Contains("\r\n", StringComparison.Ordinal) ? script : script.Replace('\r', '\n');

    /// <summary>Checks PowerShell that goes into a step, where some things that are fine in a script of their own don't work.</summary>
    public static IReadOnlyList<ScriptProblem> AnalyzeStep(
        string script,
        PsadtCommandCatalog? catalog = null,
        IReadOnlySet<string>? allowedCommands = null,
        CancellationToken ct = default)
    {
        script = OneCharacterLines(script);
        catalog ??= PsadtCommandCatalog.Default;
        var commands = allowedCommands is null ? string.Empty : string.Join('\n', allowedCommands.Order(StringComparer.OrdinalIgnoreCase));
        return RecentSteps.Get((script, catalog, commands), script.Length, () => ReadStep(script, catalog, allowedCommands, ct));
    }

    private static IReadOnlyList<ScriptProblem> ReadStep(string script, PsadtCommandCatalog catalog, IReadOnlySet<string>? allowedCommands, CancellationToken ct)
    {
        var parsed = ScriptSyntax.Parse(script);
        var problems = NotInAStep(parsed).ToList();

        // These say what's wrong better than the errors they lead to.
        return problems.Count > 0 ? problems
            : [.. Analyze(parsed, catalog, allowedCommands, ct).Concat(parsed.Problems.Any(p => !p.IsWarning) ? [] : EndsTheDeployment(parsed)).OrderBy(p => p.Start)];
    }

    /// <summary>All steps are in one function, so leaving a step early leaves the whole deployment.</summary>
    private static IEnumerable<ScriptProblem> EndsTheDeployment(ParsedScript parsed) =>
        parsed.Tree.FindAll(a => a is ExitStatementAst or ReturnStatementAst, searchNestedScriptBlocks: false).Select(a => ScriptProblem.At(a.Extent, a is ExitStatementAst
            ? "exit ends PowerShell on the spot, so the toolkit can't close its log or let people open blocked apps again. Use Close-ADTSession -ExitCode with the code instead."
            : "return skips every step after this one, also the install, and the package still reports success. Put what should be skipped in an if block, or set When to run on the step.") with { IsWarning = true });

    /// <summary>What only works in a script of its own. A step's PowerShell ends up in the middle of the deployment script.</summary>
    private static IEnumerable<ScriptProblem> NotInAStep(ParsedScript parsed)
    {
        ScriptProblem? AtComment(Func<string, bool> matches, string message) =>
            parsed.Tokens.FirstOrDefault(t => t.Kind == TokenKind.Comment && matches(t.Text)) is { } comment ? ScriptProblem.At(comment.Extent, message) : null;

        var tree = parsed.Tree;
        NamedBlockAst?[] blocks = [tree.DynamicParamBlock, tree.BeginBlock, tree.ProcessBlock, tree.EndBlock is { Unnamed: false } end ? end : null, tree.CleanBlock];
        return new[]
        {
            parsed.Usings is [var first, ..] ? ScriptProblem.At(first, "A using statement only works at the very top of a script, so it can't go in a step.") : null,
            tree.ParamBlock is { } param ? ScriptProblem.At(param.Extent, "A param block only works at the start of a script or function, so it can't go in a step. Set the values as variables instead.") : null,
            blocks.FirstOrDefault(b => b is not null) is { } block ? ScriptProblem.At(block.Extent, $"A {block.BlockKind.ToString().ToLowerInvariant()} block only works in a script or function of its own, so it can't go in a step.") : null,
            tree.ScriptRequirements is { } needs && (needs.RequiredPSVersion > new Version(5, 1) || needs.RequiredPSEditions is { Count: > 0 } editions && !editions.Contains("Desktop", StringComparer.OrdinalIgnoreCase))
                ? (AtComment(IsNewerRequiresComment, "This stops the whole package, because it runs in Windows PowerShell 5.1 and this asks for a newer PowerShell.")
                    ?? AtComment(c => c.StartsWith("#requires", StringComparison.OrdinalIgnoreCase), "This stops the whole package, because it runs in Windows PowerShell 5.1 and this asks for a newer PowerShell.")) : null,
            AtComment(ScriptSigning.HasSignature, "PowerShell refuses to run anything after a signature block. Take the block out of the step."),
        }.OfType<ScriptProblem>();
    }

    public static IReadOnlyList<ScriptProblem> Analyze(
        string script,
        PsadtCommandCatalog? catalog = null,
        IReadOnlySet<string>? allowedCommands = null,
        CancellationToken ct = default) => Analyze(ScriptSyntax.Parse(script), catalog, allowedCommands, ct);

    private static List<ScriptProblem> Analyze(ParsedScript parsed, PsadtCommandCatalog? catalog, IReadOnlySet<string>? allowedCommands, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        catalog ??= PsadtCommandCatalog.Default;
        var ast = parsed.Tree;
        var problems = parsed.Problems.ToList();
        if (problems.Any(p => !p.IsWarning))
        {
            return problems;
        }

        var localFunctions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fn in ast.FindAll(a => a is FunctionDefinitionAst, searchNestedScriptBlocks: true).Cast<FunctionDefinitionAst>())
        {
            if (!string.IsNullOrWhiteSpace(fn.Name))
            {
                var restoredFn = ScriptSyntax.Restore(fn.Name);
                localFunctions.Add(restoredFn);
                localFunctions.Add(StripScopePrefix(restoredFn));
            }
        }

        var variables = new Lazy<IReadOnlyDictionary<string, VariableExpressionAst[]>>(() => VariablesByName(ast));
        foreach (var command in ast.FindAll(a => a is CommandAst, searchNestedScriptBlocks: true).Cast<CommandAst>())
        {
            ct.ThrowIfCancellationRequested();
            var rawName = command.GetCommandName() is { } cmdText ? ScriptSyntax.Restore(cmdText) : null;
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
                problems.Add(ScriptProblem.At(command.CommandElements[0].Extent, $"{name} isn't a PSAppDeployToolkit {catalog.ToolkitVersion} command.") with { IsUnknownCommand = true });
                continue;
            }

            var splatAsts = command.CommandElements.OfType<VariableExpressionAst>().Where(v => v.Splatted).ToList();
            var paramAsts = command.CommandElements.OfType<CommandParameterAst>().ToList();
            var info = catalog.Get(name)!;
            var before = problems.Count;
            var resolved = new List<string>(paramAsts.Count);
            var resolvedByAst = new Dictionary<CommandParameterAst, string>(paramAsts.Count);
            var seenByCanonical = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            void RecordParameter(string rawParam, IScriptExtent extent, CommandParameterAst? sourceAst = null)
            {
                rawParam = ScriptSyntax.Restore(rawParam);
                if (ResolveParameterOrCommon(info, rawParam, out var isCommon, out var ambiguous) is { } canonicalName)
                {
                    if (seenByCanonical.TryGetValue(canonicalName, out var firstUsed))
                    {
                        var message = firstUsed.Equals(rawParam, StringComparison.OrdinalIgnoreCase)
                            ? $"{name} specifies -{rawParam} more than once."
                            : $"{name} can't specify -{firstUsed} and -{rawParam} together (they refer to the same parameter -{canonicalName}).";
                        problems.Add(ScriptProblem.At(extent, message));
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
                else if (info.PassesParametersOn)
                {
                    // It's for the command that this one runs.
                }
                else if (ambiguous)
                {
                    problems.Add(ScriptProblem.At(extent, $"{name} parameter -{rawParam} is ambiguous."));
                }
                else
                {
                    problems.Add(ScriptProblem.At(extent, $"{name} has no parameter -{rawParam}."));
                }
            }

            (CommandParameterAst Ast, string RawName)? expectingValue = null;
            var afterEndOfParameters = false;
            for (var i = 1; i < command.CommandElements.Count; i++)
            {
                var element = command.CommandElements[i];
                if (!afterEndOfParameters && IsEndOfParameters(element))
                {
                    afterEndOfParameters = true;
                    continue;
                }

                if (!afterEndOfParameters && element is VariableExpressionAst { Splatted: true })
                {
                    if (expectingValue is { } missingBeforeSplat)
                    {
                        problems.Add(ScriptProblem.At(missingBeforeSplat.Ast.Extent, $"{name} parameter -{missingBeforeSplat.RawName} needs a value."));
                        expectingValue = null;
                    }

                    continue;
                }

                if (!afterEndOfParameters && element is CommandParameterAst paramAst)
                {
                    var rawParam = ScriptSyntax.Restore(paramAst.ParameterName);
                    var resolvedParam = ResolveParameterOrCommon(info, rawParam, out _, out var isAmbiguous);
                    if (expectingValue is { } pending)
                    {
                        if (paramAst.Argument is null && resolvedParam is null && !isAmbiguous && !info.PassesParametersOn)
                        {
                            expectingValue = null;
                            continue;
                        }

                        problems.Add(ScriptProblem.At(pending.Ast.Extent, $"{name} parameter -{pending.RawName} needs a value."));
                        expectingValue = null;
                    }

                    RecordParameter(paramAst.ParameterName, paramAst.Extent, paramAst);
                    if (paramAst.Argument is null && resolvedByAst.TryGetValue(paramAst, out var canonical) && !IsSwitch(info, canonical))
                    {
                        expectingValue = (paramAst, rawParam);
                    }
                }
                else
                {
                    expectingValue = null;
                }
            }

            if (expectingValue is { } trailing)
            {
                problems.Add(ScriptProblem.At(trailing.Ast.Extent, $"{name} parameter -{trailing.RawName} needs a value."));
            }

            var allSplatsStatic = true;
            foreach (var splatAst in splatAsts)
            {
                if (TryResolveStaticSplatKeys(command, splatAst, variables.Value) is { } splatKeys)
                {
                    foreach (var key in splatKeys)
                    {
                        RecordParameter(key.Value, key.Extent);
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
                if (!HasPositionalArguments(command.CommandElements.Skip(1), info, resolvedByAst))
                {
                    var check = catalog.Check(name, resolved);
                    if (!check.IsValid)
                    {
                        problems.Add(ScriptProblem.At(command.CommandElements[0].Extent, check.Message!));
                    }
                }
            }
        }

        return problems;
    }

    internal static bool IsNewerRequiresComment(string comment)
    {
        if (!comment.StartsWith("#requires", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (RequiresVersion().Match(comment) is { Success: true } verMatch)
        {
            var raw = verMatch.Groups["v"].Value;
            var parsed = Version.TryParse(raw, out var v) ? v
                : int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var major) ? new Version(major, 0)
                : null;
            if (parsed is not null && parsed > new Version(5, 1))
            {
                return true;
            }
        }

        if (RequiresEdition().Match(comment) is { Success: true } edMatch)
        {
            var editions = edMatch.Groups["e"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (editions.Length > 0 && !editions.Any(e => e.Trim('\'', '"').Equals("Desktop", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"(?:^|\s)-version(?:\s+|:)['""]?(?<v>\d+(?:\.\d+)*)['""]?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RequiresVersion();

    [GeneratedRegex(@"(?:^|\s)-psedition(?:\s+|:)(?<e>[^\r\n-]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RequiresEdition();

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

    internal static string NormalizeCommandName(string rawName, out bool hasForeignModulePrefix)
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

    internal static bool IsEndOfParameters(CommandElementAst element) =>
        element is CommandParameterAst { ParameterName: "-", Argument: null, Extent.Text: "--" };

    internal static bool HasPositionalArguments(
        IEnumerable<CommandElementAst> elements,
        CommandInfo info,
        IReadOnlyDictionary<CommandParameterAst, string> resolvedByAst)
    {
        var expectingArgument = false;
        var afterEndOfParameters = false;
        foreach (var element in elements)
        {
            if (!afterEndOfParameters && IsEndOfParameters(element))
            {
                afterEndOfParameters = true;
                continue;
            }

            if (!afterEndOfParameters && element is VariableExpressionAst { Splatted: true })
            {
                expectingArgument = false;
                continue;
            }

            if (!afterEndOfParameters && element is CommandParameterAst paramAst)
            {
                if (expectingArgument && paramAst.Argument is null && !resolvedByAst.ContainsKey(paramAst))
                {
                    expectingArgument = false;
                    continue;
                }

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

    /// <summary>Where each variable is used, in the order of the script.</summary>
    internal static IReadOnlyDictionary<string, VariableExpressionAst[]> VariablesByName(Ast tree) =>
        tree.FindAll(a => a is VariableExpressionAst, searchNestedScriptBlocks: true).Cast<VariableExpressionAst>()
            .GroupBy(v => ScriptSyntax.Restore(v.VariablePath.UserPath), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderBy(v => v.Extent.StartOffset).ToArray(), StringComparer.OrdinalIgnoreCase);

    /// <summary>The index of the first item that starts at a position or after it. A long script can have thousands, one for every call.</summary>
    private static int FirstFrom(IReadOnlyList<Ast> items, int position)
    {
        var (low, high) = (0, items.Count);
        while (low < high)
        {
            var middle = (low + high) / 2;
            (low, high) = items[middle].Extent.StartOffset < position ? (middle + 1, high) : (low, middle);
        }

        return low;
    }

    /// <summary>The keys a splatted hashtable has for certain, or null when it can't be told without running the script.</summary>
    /// <param name="variables">All variables in the script, from <see cref="VariablesByName"/>.</param>
    internal static List<StringConstantExpressionAst>? TryResolveStaticSplatKeys(CommandAst command, VariableExpressionAst splatAst, IReadOnlyDictionary<string, VariableExpressionAst[]> variables)
    {
        var varName = ScriptSyntax.Restore(splatAst.VariablePath.UserPath);
        if (string.IsNullOrWhiteSpace(varName))
        {
            return null;
        }

        Ast? current = command;
        IReadOnlyList<StatementAst>? enclosingStatements = null;
        StatementAst? commandStatement = null;
        while (current is not null)
        {
            if (current is StatementAst stmt)
            {
                if (current.Parent is StatementBlockAst block)
                {
                    commandStatement = stmt;
                    enclosingStatements = block.Statements;
                    break;
                }

                if (current.Parent is NamedBlockAst namedBlock)
                {
                    commandStatement = stmt;
                    enclosingStatements = namedBlock.Statements;
                    break;
                }
            }

            current = current.Parent;
        }

        if (enclosingStatements is null || commandStatement is null)
        {
            return null;
        }

        AssignmentStatementAst? lastAssign = null;
        for (var i = FirstFrom(enclosingStatements, commandStatement.Extent.StartOffset) - 1; i >= 0 && lastAssign is null; i--)
        {
            if (enclosingStatements[i] is AssignmentStatementAst { Operator: TokenKind.Equals, Left: VariableExpressionAst lhs } assign
                && ScriptSyntax.Restore(lhs.VariablePath.UserPath).Equals(varName, StringComparison.OrdinalIgnoreCase))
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
        var uses = variables[varName];
        var next = FirstFrom(uses, lastAssign.Extent.EndOffset);
        var mutatedOrReferenced = next < uses.Length && uses[next].Extent.EndOffset <= command.Extent.StartOffset;
        if (mutatedOrReferenced)
        {
            return null;
        }

        var keys = new List<StringConstantExpressionAst>(table.KeyValuePairs.Count);
        foreach (var (keyAst, _) in table.KeyValuePairs)
        {
            if (keyAst is not StringConstantExpressionAst constantKey)
            {
                return null;
            }

            keys.Add(constantKey);
        }

        return keys;
    }

    internal static string? ResolveParameterOrCommon(CommandInfo info, string name, out bool isCommon, out bool ambiguous)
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

    internal static readonly (string Name, string[] Aliases, bool IsSwitch)[] CommonParameterDefinitions =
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

    private static readonly HashSet<string> CommonSwitchParameters =
        new(CommonParameterDefinitions.Where(p => p.IsSwitch).Select(p => p.Name), StringComparer.OrdinalIgnoreCase);

    private static bool IsSwitch(CommandInfo info, string parameter) =>
        CommonSwitchParameters.Contains(parameter) || (info.Find(parameter)?.IsSwitch ?? false);
}
