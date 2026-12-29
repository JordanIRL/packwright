using System.Collections.Concurrent;
using System.Management.Automation.Language;
using System.Text.Json;
using System.Text.Json.Serialization;
using Packwright.Core.Import;
using Packwright.Core.Validation;

namespace Packwright.Core.Catalog;

/// <summary>
/// The public PSAppDeployToolkit commands with their parameters and parameter sets, read from an
/// installed toolkit's module files or the bundled fallback catalogue. Used to validate the
/// parameters each step will pass before the package is built.
/// </summary>
public sealed class PsadtCommandCatalog
{
    internal const string AllSets = "__AllParameterSets";

    private static readonly Lazy<PsadtCommandCatalog> DefaultInstance = new(LoadEmbedded);
    private static readonly ConcurrentDictionary<string, CachedCatalog> ToolkitCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Common parameters every advanced function accepts.</summary>
    public static readonly IReadOnlySet<string> CommonParameters = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Verbose", "Debug", "ErrorAction", "WarningAction", "InformationAction", "ProgressAction", "ErrorVariable",
        "WarningVariable", "InformationVariable", "OutVariable", "OutBuffer", "PipelineVariable", "WhatIf", "Confirm",
    };

    private readonly Dictionary<string, CommandInfo> _commands;

    private PsadtCommandCatalog(string toolkitVersion, Dictionary<string, CommandInfo> commands, bool isFromToolkit = false)
    {
        ToolkitVersion = toolkitVersion;
        IsFromToolkit = isFromToolkit;
        _commands = new Dictionary<string, CommandInfo>(commands, StringComparer.OrdinalIgnoreCase);
    }

    public static PsadtCommandCatalog Default => DefaultInstance.Value;

    public string ToolkitVersion { get; }

    /// <summary>True when loaded directly from an installed toolkit folder rather than the bundled fallback.</summary>
    public bool IsFromToolkit { get; }

    public IEnumerable<CommandInfo> Commands => _commands.Values;

    public bool Contains(string command) => _commands.ContainsKey(command);

    public CommandInfo? Get(string command) => _commands.TryGetValue(command, out var c) ? c : null;

    /// <summary>
    /// Returns the command catalogue parsed directly from the installed toolkit's PSAppDeployToolkit.psd1
    /// and PSAppDeployToolkit.psm1, falling back to <see cref="Default"/> when no toolkit folder or module
    /// script is available. Results are cached by file modification timestamps.
    /// </summary>
    public static PsadtCommandCatalog ForToolkit(string? toolkitPath)
    {
        if (string.IsNullOrWhiteSpace(toolkitPath))
        {
            return Default;
        }

        string fullRoot;
        try
        {
            fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(toolkitPath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Default;
        }

        var moduleDir = Path.Combine(fullRoot, "PSAppDeployToolkit");
        var psd1 = Path.Combine(moduleDir, "PSAppDeployToolkit.psd1");
        var psm1 = Path.Combine(moduleDir, "PSAppDeployToolkit.psm1");
        if (!File.Exists(psd1) || !File.Exists(psm1))
        {
            return Default;
        }

        try
        {
            var psd1Time = File.GetLastWriteTimeUtc(psd1);
            var psm1Time = File.GetLastWriteTimeUtc(psm1);
            if (ToolkitCache.TryGetValue(fullRoot, out var cached)
                && cached.Psd1WriteUtc == psd1Time
                && cached.Psm1WriteUtc == psm1Time)
            {
                return cached.Catalog;
            }

            var loaded = LoadFromModuleFiles(psd1, psm1);
            if (loaded is null)
            {
                return Default;
            }

            ToolkitCache[fullRoot] = new CachedCatalog(psd1Time, psm1Time, loaded);
            return loaded;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Default;
        }
    }

    /// <summary>
    /// Checks that the given parameter names exist and that at least one parameter set accepts them together
    /// with all of that set's mandatory parameters.
    /// </summary>
    public ParameterCheck Check(string command, IEnumerable<string> parameterNames)
    {
        if (!_commands.TryGetValue(command, out var info))
        {
            return ParameterCheck.Fail($"{command} is not a PSAppDeployToolkit {ToolkitVersion} command.");
        }

        var names = parameterNames.Where(n => !CommonParameters.Contains(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var resolved = new List<ParameterInfo>();
        var seenCanonical = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            var p = info.Find(name);
            if (p is null)
            {
                return ParameterCheck.Fail($"{command} has no parameter -{name}.");
            }

            if (seenCanonical.TryGetValue(p.Name, out var earlier))
            {
                return ParameterCheck.Fail($"{command} can't specify -{earlier} and -{name} together (they refer to the same parameter -{p.Name}).");
            }

            seenCanonical[p.Name] = name;
            resolved.Add(p);
        }

        var setNames = info.Parameters.SelectMany(p => p.Sets.Keys)
            .Where(s => !s.Equals(AllSets, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Always evaluate the command's default parameter set first, including when it defines no set-only parameters.
        if (info.DefaultParameterSet is { Length: > 0 } defaultSet)
        {
            setNames.RemoveAll(s => s.Equals(defaultSet, StringComparison.OrdinalIgnoreCase));
            setNames.Insert(0, defaultSet);
        }

        if (setNames.Count == 0)
        {
            setNames.Add(AllSets);
        }

        string? lastProblem = null;
        foreach (var set in setNames)
        {
            var allInSet = resolved.All(p => p.Sets.ContainsKey(set) || p.Sets.ContainsKey(AllSets));
            if (!allInSet)
            {
                continue;
            }

            var missing = info.Parameters
                .Where(p => (p.Sets.TryGetValue(set, out var m) && m) || (p.Sets.TryGetValue(AllSets, out var am) && am))
                .Where(p => !resolved.Contains(p))
                .Select(p => p.Name)
                .ToList();
            if (missing.Count == 0)
            {
                return ParameterCheck.Ok();
            }

            lastProblem ??= $"{command} also needs -{string.Join(", -", missing)} with these options.";
        }

        return ParameterCheck.Fail(lastProblem ?? $"These options can't be used together in {command}: -{string.Join(", -", names)}.");
    }

    internal static PsadtCommandCatalog? LoadFromModuleFiles(string psd1Path, string psm1Path)
    {
        var manifest = Psd1Reader.Read(TextFiles.Read(psd1Path));
        var moduleVersion = Psd1Reader.GetString(manifest, "ModuleVersion")?.Trim();
        var prerelease = (Psd1Reader.GetString(manifest, "PrivateData.PSData.Prerelease")
            ?? Psd1Reader.GetString(manifest, "Prerelease"))?.Trim();
        var version = string.IsNullOrWhiteSpace(moduleVersion) ? "4.0.0"
            : !string.IsNullOrWhiteSpace(prerelease) ? $"{moduleVersion}-{prerelease}"
            : moduleVersion;

        var exported = ReadExportedFunctions(manifest, out var exportAll);
        if (!exportAll && exported.Count == 0)
        {
            return null;
        }

        var parsed = ScriptSyntax.Parse(TextFiles.Read(psm1Path), remember: false);
        var ast = parsed.Tree;
        if (parsed.Errors.Count > 0 && ast.EndBlock is null)
        {
            return null;
        }

        var commands = new Dictionary<string, CommandInfo>(StringComparer.OrdinalIgnoreCase);
        var functions = exportAll
            ? (ast.EndBlock?.Statements.OfType<FunctionDefinitionAst>() ?? [])
            : ast.FindAll(a => a is FunctionDefinitionAst, searchNestedScriptBlocks: true).Cast<FunctionDefinitionAst>();

        foreach (var fn in functions)
        {
            var fnName = ScriptSyntax.Restore(fn.Name);
            if (!exportAll && !exported.Contains(fnName))
            {
                continue;
            }

            if (commands.ContainsKey(fnName))
            {
                continue;
            }

            commands[fnName] = ExtractCommand(fn, fnName);
        }

        return commands.Count > 0 ? new PsadtCommandCatalog(version, commands, isFromToolkit: true) : null;
    }

    private static HashSet<string> ReadExportedFunctions(IReadOnlyDictionary<string, object?> manifest, out bool exportAll)
    {
        exportAll = false;
        var exported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var raw = Psd1Reader.Get(manifest, "FunctionsToExport");
        if (raw is string single)
        {
            if (single == "*")
            {
                exportAll = true;
            }
            else if (!string.IsNullOrWhiteSpace(single))
            {
                exported.Add(single.Trim());
            }
        }
        else if (raw is object?[] items)
        {
            foreach (var item in items)
            {
                if (item is string s && !string.IsNullOrWhiteSpace(s))
                {
                    if (s == "*")
                    {
                        exportAll = true;
                    }
                    else
                    {
                        exported.Add(s.Trim());
                    }
                }
            }
        }

        return exported;
    }

    private static CommandInfo ExtractCommand(FunctionDefinitionAst fn, string fnName)
    {
        var paramBlock = fn.Body.ParamBlock;
        string? defaultSet = null;
        if (paramBlock is not null)
        {
            foreach (var attr in paramBlock.Attributes.OfType<AttributeAst>())
            {
                if (!IsAttributeName(ScriptSyntax.Restore(attr.TypeName.Name), "CmdletBinding"))
                {
                    continue;
                }

                foreach (var named in attr.NamedArguments)
                {
                    if (ScriptSyntax.Restore(named.ArgumentName).Equals("DefaultParameterSetName", StringComparison.OrdinalIgnoreCase)
                        && ReadStringConstant(named.Argument) is { Length: > 0 } setName)
                    {
                        defaultSet = setName;
                    }
                }
            }
        }

        var parameters = new List<ParameterInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (paramBlock is not null)
        {
            foreach (var p in paramBlock.Parameters)
            {
                var info = ExtractParameter(p);
                if (seen.Add(info.Name))
                {
                    parameters.Add(info);
                }
            }
        }

        if (fn.Body.DynamicParamBlock is { } dynamicBlock)
        {
            foreach (var info in ExtractDynamicParameters(dynamicBlock))
            {
                if (seen.Add(info.Name))
                {
                    parameters.Add(info);
                }
            }
        }

        return new CommandInfo(fnName, defaultSet, parameters);
    }

    private static ParameterInfo ExtractParameter(ParameterAst p)
    {
        var name = ScriptSyntax.Restore(p.Name.VariablePath.UserPath);
        var type = "System.Object";
        var sets = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var validValues = new List<string>();
        var aliases = new List<string>();

        foreach (var attr in p.Attributes)
        {
            if (attr is TypeConstraintAst tc)
            {
                type = NormalizeTypeName(ScriptSyntax.Restore(tc.TypeName.FullName));
                continue;
            }

            if (attr is not AttributeAst a)
            {
                continue;
            }

            var attrName = ScriptSyntax.Restore(a.TypeName.Name);
            if (IsAttributeName(attrName, "Parameter"))
            {
                var setName = AllSets;
                var mandatory = false;
                foreach (var named in a.NamedArguments)
                {
                    var argName = ScriptSyntax.Restore(named.ArgumentName);
                    if (argName.Equals("ParameterSetName", StringComparison.OrdinalIgnoreCase)
                        && ReadStringConstant(named.Argument) is { Length: > 0 } psn)
                    {
                        setName = psn;
                    }
                    else if (argName.Equals("Mandatory", StringComparison.OrdinalIgnoreCase))
                    {
                        mandatory = named.ExpressionOmitted || ReadBoolConstant(named.Argument) == true;
                    }
                }

                sets[setName] = sets.TryGetValue(setName, out var existing) ? existing || mandatory : mandatory;
            }
            else if (IsAttributeName(attrName, "Alias"))
            {
                foreach (var arg in a.PositionalArguments)
                {
                    if (ReadStringConstant(arg) is { Length: > 0 } alias && !aliases.Contains(alias, StringComparer.OrdinalIgnoreCase))
                    {
                        aliases.Add(alias);
                    }
                }
            }
            else if (IsAttributeName(attrName, "ValidateSet"))
            {
                foreach (var arg in a.PositionalArguments)
                {
                    foreach (var val in ReadStringConstants(arg))
                    {
                        if (!validValues.Contains(val, StringComparer.OrdinalIgnoreCase))
                        {
                            validValues.Add(val);
                        }
                    }
                }
            }
        }

        if (sets.Count == 0)
        {
            sets[AllSets] = false;
        }

        return new ParameterInfo(name, type, sets, validValues, aliases);
    }

    private static IEnumerable<ParameterInfo> ExtractDynamicParameters(NamedBlockAst dynamicBlock)
    {
        foreach (var call in dynamicBlock.FindAll(a => a is InvokeMemberExpressionAst, searchNestedScriptBlocks: true).Cast<InvokeMemberExpressionAst>())
        {
            if (!call.Static
                || call.Member is not StringConstantExpressionAst { Value: var member }
                || !member.Equals("new", StringComparison.OrdinalIgnoreCase)
                || call.Expression is not TypeExpressionAst typeExpr
                || !typeExpr.TypeName.Name.EndsWith("RuntimeDefinedParameter", StringComparison.OrdinalIgnoreCase)
                || call.Arguments is null
                || call.Arguments.Count < 2)
            {
                continue;
            }

            var name = ReadStringConstant(call.Arguments[0]);
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var type = call.Arguments[1] is TypeExpressionAst paramType
                ? NormalizeTypeName(ScriptSyntax.Restore(paramType.TypeName.FullName))
                : "System.Object";

            var sets = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var validValues = new List<string>();
            var aliases = new List<string>();

            if (call.Arguments.Count >= 3)
            {
                var attrAst = call.Arguments[2];
                var attrSources = CollectDynamicAttributeSources(dynamicBlock, attrAst, call.Extent.StartOffset);
                foreach (var source in attrSources)
                {
                    CollectAttributesFromAst(source, sets, validValues, aliases);
                }
            }

            if (sets.Count == 0)
            {
                sets[AllSets] = false;
            }

            yield return new ParameterInfo(name, type, sets, validValues, aliases);
        }
    }

    private static List<Ast> CollectDynamicAttributeSources(NamedBlockAst dynamicBlock, Ast attrAst, int callStartOffset)
    {
        var sources = new List<Ast> { attrAst };
        var visitedVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();

        void EnqueueVars(Ast node)
        {
            foreach (var v in node.FindAll(a => a is VariableExpressionAst, searchNestedScriptBlocks: true).Cast<VariableExpressionAst>())
            {
                var varName = ScriptSyntax.Restore(v.VariablePath.UserPath);
                if (varName.Length > 0 && visitedVars.Add(varName))
                {
                    queue.Enqueue(varName);
                }
            }
        }

        EnqueueVars(attrAst);

        while (queue.Count > 0)
        {
            var varName = queue.Dequeue();
            var priorStatements = dynamicBlock
                .FindAll(a => a is StatementAst && a.Extent.EndOffset <= callStartOffset, searchNestedScriptBlocks: true)
                .Cast<StatementAst>()
                .OrderBy(s => s.Extent.StartOffset)
                .ToList();

            // When a variable like $attributeCollection is reused across dynamic parameters, only inspect
            // from its most recent full assignment before this RuntimeDefinedParameter::new call.
            var lastAssignOffset = 0;
            foreach (var stmt in priorStatements)
            {
                if (stmt is AssignmentStatementAst { Operator: TokenKind.Equals, Left: VariableExpressionAst lhs }
                    && ScriptSyntax.Restore(lhs.VariablePath.UserPath).Equals(varName, StringComparison.OrdinalIgnoreCase))
                {
                    lastAssignOffset = stmt.Extent.StartOffset;
                }
            }

            foreach (var stmt in priorStatements)
            {
                if (stmt.Extent.StartOffset < lastAssignOffset)
                {
                    continue;
                }

                if (stmt is AssignmentStatementAst assign)
                {
                    if (assign.Left is VariableExpressionAst lhs && ScriptSyntax.Restore(lhs.VariablePath.UserPath).Equals(varName, StringComparison.OrdinalIgnoreCase))
                    {
                        sources.Add(assign.Right);
                        EnqueueVars(assign.Right);
                    }
                    else if (assign.Left is MemberExpressionAst { Expression: VariableExpressionAst target, Member: StringConstantExpressionAst prop }
                        && ScriptSyntax.Restore(target.VariablePath.UserPath).Equals(varName, StringComparison.OrdinalIgnoreCase)
                        && (prop.Value.Equals("ParameterSetName", StringComparison.OrdinalIgnoreCase)
                            || prop.Value.Equals("Mandatory", StringComparison.OrdinalIgnoreCase)))
                    {
                        sources.Add(assign);
                    }
                }
                else if (ScriptImporter.PureExpression(stmt) is InvokeMemberExpressionAst { Static: false, Expression: VariableExpressionAst target, Member: StringConstantExpressionAst { Value: var method }, Arguments: { Count: > 0 } args }
                    && ScriptSyntax.Restore(target.VariablePath.UserPath).Equals(varName, StringComparison.OrdinalIgnoreCase)
                    && (method.Equals("Add", StringComparison.OrdinalIgnoreCase) || method.Equals("AddRange", StringComparison.OrdinalIgnoreCase)))
                {
                    foreach (var arg in args)
                    {
                        sources.Add(arg);
                        EnqueueVars(arg);
                    }
                }
            }
        }

        return sources;
    }

    private static void CollectAttributesFromAst(Ast attrAst, Dictionary<string, bool> sets, List<string> validValues, List<string> aliases)
    {
        if (attrAst is AssignmentStatementAst { Left: MemberExpressionAst { Member: StringConstantExpressionAst prop }, Right: var rhs })
        {
            var expr = ScriptImporter.PureExpression(rhs);
            if (prop.Value.Equals("ParameterSetName", StringComparison.OrdinalIgnoreCase)
                && ReadStringConstant(expr) is { Length: > 0 } psn)
            {
                var mandatory = sets.Remove(AllSets, out var allMandatory) && allMandatory;
                sets[psn] = sets.TryGetValue(psn, out var existing) ? existing || mandatory : mandatory;
            }
            else if (prop.Value.Equals("Mandatory", StringComparison.OrdinalIgnoreCase)
                && ReadBoolConstant(expr) == true)
            {
                if (sets.Count == 0)
                {
                    sets[AllSets] = true;
                }
                else
                {
                    foreach (var key in sets.Keys.ToList())
                    {
                        sets[key] = true;
                    }
                }
            }

            return;
        }

        foreach (var convert in attrAst.FindAll(a => a is ConvertExpressionAst, searchNestedScriptBlocks: true).Cast<ConvertExpressionAst>())
        {
            if (!IsAttributeName(convert.Type.TypeName.Name, "Parameter") || convert.Child is not HashtableAst table)
            {
                continue;
            }

            var setName = AllSets;
            var mandatory = false;
            foreach (var (keyAst, valueAst) in table.KeyValuePairs)
            {
                var key = ScriptSyntax.Restore(keyAst is StringConstantExpressionAst k ? k.Value : keyAst.Extent.Text);
                var expr = ScriptImporter.PureExpression(valueAst);
                if (key.Equals("ParameterSetName", StringComparison.OrdinalIgnoreCase)
                    && ReadStringConstant(expr) is { Length: > 0 } psn)
                {
                    setName = psn;
                }
                else if (key.Equals("Mandatory", StringComparison.OrdinalIgnoreCase))
                {
                    // Runtime expressions such as !$adtSession are false inside a deployment script where a session is active.
                    mandatory = ReadBoolConstant(expr) == true;
                }
            }

            sets[setName] = sets.TryGetValue(setName, out var existing) ? existing || mandatory : mandatory;
        }

        foreach (var ctor in attrAst.FindAll(a => a is InvokeMemberExpressionAst, searchNestedScriptBlocks: true).Cast<InvokeMemberExpressionAst>())
        {
            if (!ctor.Static
                || ctor.Member is not StringConstantExpressionAst { Value: var ctorMember }
                || !ctorMember.Equals("new", StringComparison.OrdinalIgnoreCase)
                || ctor.Expression is not TypeExpressionAst ctorType
                || ctor.Arguments is null)
            {
                continue;
            }

            if (IsAttributeName(ctorType.TypeName.Name, "Alias"))
            {
                foreach (var arg in ctor.Arguments)
                {
                    foreach (var value in ReadStringConstants(arg))
                    {
                        if (!aliases.Contains(value, StringComparer.OrdinalIgnoreCase))
                        {
                            aliases.Add(value);
                        }
                    }
                }
            }
            else if (IsAttributeName(ctorType.TypeName.Name, "ValidateSet"))
            {
                foreach (var arg in ctor.Arguments)
                {
                    foreach (var value in ReadStringConstants(arg))
                    {
                        if (!validValues.Contains(value, StringComparer.OrdinalIgnoreCase))
                        {
                            validValues.Add(value);
                        }
                    }
                }
            }
        }
    }

    private static string NormalizeTypeName(string typeName)
    {
        if (typeName.Equals("switch", StringComparison.OrdinalIgnoreCase)
            || typeName.Equals("SwitchParameter", StringComparison.OrdinalIgnoreCase)
            || typeName.EndsWith(".SwitchParameter", StringComparison.OrdinalIgnoreCase))
        {
            return "switch";
        }

        return typeName;
    }

    private static bool IsAttributeName(string actual, string shortName)
    {
        var leaf = actual.LastIndexOf('.') is var dot and >= 0 ? actual[(dot + 1)..] : actual;
        return leaf.Equals(shortName, StringComparison.OrdinalIgnoreCase)
            || leaf.Equals(shortName + "Attribute", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ReadStringConstant(Ast? ast) => ast switch
    {
        StringConstantExpressionAst s => ScriptSyntax.Restore(s.Value),
        ParenExpressionAst { Pipeline: PipelineAst p } => ReadStringConstant(p.GetPureExpression()),
        _ => null,
    };

    private static IEnumerable<string> ReadStringConstants(Ast? ast)
    {
        if (ReadStringConstant(ast) is { Length: > 0 } single)
        {
            yield return single;
            yield break;
        }

        if (ast is ParenExpressionAst { Pipeline: PipelineAst p } && p.GetPureExpression() is { } inner)
        {
            foreach (var item in ReadStringConstants(inner))
            {
                yield return item;
            }

            yield break;
        }

        if (ast is ArrayLiteralAst array)
        {
            foreach (var elem in array.Elements)
            {
                foreach (var item in ReadStringConstants(elem))
                {
                    yield return item;
                }
            }

            yield break;
        }

        if (ast is ArrayExpressionAst arrayExpr)
        {
            foreach (var stmt in arrayExpr.SubExpression.Statements)
            {
                if (ScriptImporter.PureExpression(stmt) is { } expr)
                {
                    foreach (var item in ReadStringConstants(expr))
                    {
                        yield return item;
                    }
                }
            }
        }
    }

    private static bool? ReadBoolConstant(Ast? ast) => ast switch
    {
        VariableExpressionAst v when v.VariablePath.UserPath.Equals("true", StringComparison.OrdinalIgnoreCase) => true,
        VariableExpressionAst v when v.VariablePath.UserPath.Equals("false", StringComparison.OrdinalIgnoreCase) => false,
        ConstantExpressionAst { Value: bool b } => b,
        ParenExpressionAst { Pipeline: PipelineAst p } => ReadBoolConstant(p.GetPureExpression()),
        _ => null,
    };

    private static PsadtCommandCatalog LoadEmbedded()
    {
        var asm = typeof(PsadtCommandCatalog).Assembly;
        var name = asm.GetManifestResourceNames().Single(n => n.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && n.Contains("psadt-commands", StringComparison.OrdinalIgnoreCase));
        using var stream = asm.GetManifestResourceStream(name)!;
        var raw = JsonSerializer.Deserialize<RawCatalog>(stream) ?? throw new InvalidOperationException("Command catalogue is empty.");
        var commands = raw.Commands.ToDictionary(
            kv => kv.Key,
            kv => new CommandInfo(
                kv.Key,
                kv.Value.Default,
                kv.Value.Params.Select(p => new ParameterInfo(
                    p.Name,
                    p.Type,
                    new Dictionary<string, bool>(p.Sets, StringComparer.OrdinalIgnoreCase),
                    p.ValidValues ?? [],
                    p.Aliases ?? [])).ToList()));
        return new PsadtCommandCatalog(raw.ToolkitVersion, commands);
    }

    private sealed record CachedCatalog(DateTime Psd1WriteUtc, DateTime Psm1WriteUtc, PsadtCommandCatalog Catalog);

    private sealed class RawCatalog
    {
        [JsonPropertyName("toolkitVersion")] public string ToolkitVersion { get; set; } = string.Empty;
        [JsonPropertyName("commands")] public Dictionary<string, RawCommand> Commands { get; set; } = [];
    }

    private sealed class RawCommand
    {
        [JsonPropertyName("default")] public string? Default { get; set; }
        [JsonPropertyName("params")] public List<RawParam> Params { get; set; } = [];
    }

    private sealed class RawParam
    {
        [JsonPropertyName("n")] public string Name { get; set; } = string.Empty;
        [JsonPropertyName("t")] public string Type { get; set; } = string.Empty;
        [JsonPropertyName("s")] public Dictionary<string, bool> Sets { get; set; } = [];
        [JsonPropertyName("v")] public string[]? ValidValues { get; set; }
        [JsonPropertyName("a")] public string[]? Aliases { get; set; }
    }
}

public sealed record CommandInfo(string Name, string? DefaultParameterSet, IReadOnlyList<ParameterInfo> Parameters)
{
    /// <summary>True when the command takes any other parameter for the command it runs, as Invoke-ADTCommandWithRetries does.</summary>
    public bool PassesParametersOn => Name.Equals("Invoke-ADTCommandWithRetries", StringComparison.OrdinalIgnoreCase);

    public ParameterInfo? Find(string name) =>
        Parameters.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
        ?? Parameters.FirstOrDefault(p => p.Aliases.Contains(name, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The parameters that can still be added to a call, and how much it needs each. Those that only belong to parameter
    /// sets the call has already ruled out are left out.
    /// </summary>
    /// <param name="used">Parameters the call has.</param>
    public IReadOnlyList<(ParameterInfo Parameter, ParameterNeed Need)> Remaining(IReadOnlyCollection<ParameterInfo> used)
    {
        static bool InEverySet(ParameterInfo p) => p.Sets.ContainsKey(PsadtCommandCatalog.AllSets);
        var sets = Parameters.SelectMany(p => p.Sets.Keys)
            .Where(s => !s.Equals(PsadtCommandCatalog.AllSets, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (DefaultParameterSet is { Length: > 0 } defaultSet && !sets.Any(s => s.Equals(defaultSet, StringComparison.OrdinalIgnoreCase)))
        {
            sets.Insert(0, defaultSet);
        }

        var open = sets.Where(s => used.All(p => InEverySet(p) || p.Sets.ContainsKey(s))).ToList();

        // The parameters already there don't go together, so nothing is ruled out until that's put right.
        open = open.Count == 0 ? sets : open;

        // Once a set has everything it needs, the call works without the parameters that others would need.
        var isComplete = open.Any(s => Parameters.All(p => !p.Sets.GetValueOrDefault(s) || used.Contains(p)));
        return Parameters
            .Where(p => !used.Contains(p) && (InEverySet(p) || open.Any(p.Sets.ContainsKey)))
            .Select(p => (p, p.Sets.GetValueOrDefault(PsadtCommandCatalog.AllSets) || (open.Count > 0 && open.All(s => p.Sets.GetValueOrDefault(s))) ? ParameterNeed.Required
                : !isComplete && open.Any(s => p.Sets.GetValueOrDefault(s)) ? ParameterNeed.OneOfSeveral
                : ParameterNeed.Optional))
            .ToList();
    }
}

public enum ParameterNeed
{
    Required,

    /// <summary>The call needs this parameter or another one like it.</summary>
    OneOfSeveral,
    Optional,
}
public sealed record ParameterInfo(string Name, string Type, IReadOnlyDictionary<string, bool> Sets, IReadOnlyList<string> ValidValues, IReadOnlyList<string> Aliases)
{
    public bool IsSwitch => Type == "switch";
}

public readonly record struct ParameterCheck(bool IsValid, string? Message)
{
    public static ParameterCheck Ok() => new(true, null);

    public static ParameterCheck Fail(string message) => new(false, message);
}
