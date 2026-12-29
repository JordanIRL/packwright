using System.Globalization;
using System.Management.Automation.Language;
using System.Text;
using System.Text.RegularExpressions;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.Core.Import;

/// <summary>Walks a parsed deployment script and fills a project.</summary>
internal sealed partial class Importer
{
    private static readonly Dictionary<string, List<StepDefinition>> StepsByCommand = BuildStepsByCommand();

    private static readonly HashSet<string> V3Switches = new(StringComparer.OrdinalIgnoreCase)
    {
        "AllowDefer", "AllowDeferCloseApps", "CheckDiskSpace", "PersistPrompt", "PromptToSave", "BlockExecution", "Silent", "NoWait", "PassThru",
        "Recurse", "Flatten", "SkipMSIAlreadyInstalledCheck", "IncludeUpdatesAndHotfixes", "SecureParameters",
        "CreateNoWindow", "WaitForMsiExec", "UseShellExecute", "Wait", "RunAsAdmin", "Exact", "WildCard", "RegEx", "NoCountdown", "Wow6432Node",
        "SkipServiceExistsTest", "SkipDependentServices", "DisableRecursion", "ExcludeDefaultUser", "CustomText", "Add", "Remove",
        "DisableActiveSetup", "PurgeActiveSetupKey", "EnableInheritance", "LogDebugMessage", "Quiet",
    };

    private static readonly string[] TemplateComments =
    [
        "<Perform ", "Show Welcome Message", "Show Progress Message", "Update progress", "Handle Zero-Config MSI", "Display a message at the end of the install",
        "If there are processes to close", "MARK:", "Prompt the user to restart the device", "Repair-ADTDeployment", "Install-ADTDeployment",
    ];

    private readonly string _text;
    private readonly ScriptBlockAst _ast;
    private readonly Token[] _comments;
    private readonly ImportResult _result;
    private readonly PackageProject _project;
    private readonly string? _folder;
    private readonly PsadtCommandCatalog _catalog;
    private ScriptFormat _format;
    private int _commentCursor;

    public Importer(string text, ScriptBlockAst ast, IReadOnlyList<Token> tokens, ImportResult result, string? folder)
    {
        _text = text;
        _ast = ast;
        _comments = tokens.Where(t => t.Kind == TokenKind.Comment).ToArray();
        _result = result;
        _project = result.Project;
        _folder = folder;
        _catalog = PsadtCommandCatalog.ForToolkit(folder);
    }

    private bool IsV3 => _format == ScriptFormat.V3;

    public void Run()
    {
        _format = ScriptImporter.DetectFormat(_ast);
        _result.Format = _format;
        if (_format == ScriptFormat.Unknown)
        {
            _result.Add(IssueSeverity.Error, "This doesn't look like a PSAppDeployToolkit deployment script. Choose Invoke-AppDeployToolkit.ps1 (v4) or Deploy-Application.ps1 (v3).");
            return;
        }

        // Nothing is shown unless the script asks for it.
        var ux = _project.Experience;
        ux.InstallWelcome = new WelcomeOptions { Mode = WelcomeMode.Never };
        ux.UninstallWelcome = new WelcomeOptions { Mode = WelcomeMode.Never };
        ux.RepairWelcome = new WelcomeOptions { Mode = WelcomeMode.Never };
        ux.InstallProgress.Enabled = false;
        ux.UninstallProgress.Enabled = false;
        ux.RepairProgress.Enabled = false;
        ux.CompletionPrompt.Enabled = false;
        ux.RestartPrompt.Enabled = false;

        if (_format == ScriptFormat.V4)
        {
            ImportV4();
        }
        else
        {
            ImportV3();
        }

        CarryOverVariables();
        ReportFilesLeftBehind();
        foreach (var (_, _, step) in _project.AllSteps())
        {
            _result.StepCount++;
            if (step.Type == "custom")
            {
                _result.CustomStepCount++;
            }
        }
    }

    /// <summary>
    /// Steps can use variables that the script sets at its top, such as a licence key. Each deployment that uses one gets a
    /// step that sets it first. Without it, the value would be empty and nobody would notice.
    /// </summary>
    private void CarryOverVariables()
    {
        // An if or a loop at the top can set a variable too, and has to come along as a whole. The part of a 3.x script that
        // loads the toolkit isn't needed any more.
        var deployment = IsV3 ? ScriptImporter.FindV3DeploymentIf(_ast) : null;
        var statements = AtTheTop(_ast.EndBlock?.Statements ?? [], deployment)
            .Where(s => s is AssignmentStatementAst or IfStatementAst or SwitchStatementAst or LoopStatementAst or TryStatementAst or PipelineAst
                && !Contains(s, deployment) && !TextAt(s.Extent).Contains("AppDeployToolkitMain", StringComparison.OrdinalIgnoreCase))
            .Select(s => (Names: ScriptVariables.SetBy(s).Concat(ChangedBy(s)).Select(ScriptSyntax.Restore).Where(n => !n.Equals("null", StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase), Statement: s))
            .ToList();
        foreach (var (_, statement) in statements.Where(s => s.Names.Count == 0 && s.Statement.Find(a => a is CommandAst { InvocationOperator: TokenKind.Dot }, searchNestedScriptBlocks: true) is not null))
        {
            _result.Add(IssueSeverity.Warning, $"The script runs another script at its top, which wasn't imported: {TextAt(statement.Extent).ReplaceLineEndings("\n").Split('\n')[0]}. Steps that need something from it need a script step that runs it first.");
        }

        // The app's details can't be changed any more once the deployment runs, and every generated script sets the others.
        string[] details = ["adtSession", .. (IsV3 ? V3CommandMap.Variables.Keys : Enumerable.Empty<string>())];
        var mixed = new List<(HashSet<string> Names, StatementAst Statement)>();
        foreach (var statement in statements)
        {
            var hasDetails = statement.Names.Overlaps(details);
            statement.Names.ExceptWith([.. details, "iadtParams", "ErrorActionPreference", "ProgressPreference"]);
            if (hasDetails && statement.Names.Count > 0)
            {
                mixed.Add(statement);
            }
        }

        statements.RemoveAll(s => s.Names.Count == 0 || mixed.Contains(s));
        if (statements.Count + mixed.Count == 0)
        {
            return;
        }

        var carried = new List<string>();
        var allNeeded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var type in Enum.GetValues<DeploymentType>())
        {
            var steps = _project.AllSteps().Where(s => s.Type == type).Select(s => s.Step).ToList();
            var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var texts = new Queue<(string Text, bool IsStep)>(steps.SelectMany(TextsOf).Select(t => (t, true)));

            // Everything that's started gets the environment variables, also when no step mentions them.
            foreach (var (names, statement) in statements.Where(s => steps.Count > 0 && s.Names.Any(IsEnvironment)))
            {
                needed.UnionWith(names.Where(IsEnvironment));
                texts.Enqueue((TextAt(statement.Extent), false));
            }

            while (texts.TryDequeue(out var next))
            {
                foreach (var name in UsedVariables(next.Text))
                {
                    // One variable can be made from another.
                    if (!needed.Contains(name) && !(next.IsStep && IsSetBeforeUse(steps, name)) && needed.Add(name))
                    {
                        statements.Where(s => s.Names.Contains(name)).ToList().ForEach(s => texts.Enqueue((TextAt(s.Statement.Extent), false)));
                    }
                }
            }

            allNeeded.UnionWith(needed);
            var used = statements.Where(s => s.Names.Overlaps(needed)).ToList();
            if (used.Count == 0)
            {
                continue;
            }

            // The step runs inside a function, where $script:Key isn't the same variable as $Key.
            var scoped = steps.SelectMany(TextsOf).Concat(used.Select(s => TextAt(s.Statement.Extent))).SelectMany(t => UsedVariable().Matches(t))
                .Where(m => m.Groups["scope"].Value.ToLowerInvariant() is "script" or "global")
                .Select(m => (Scope: m.Groups["scope"].Value.ToLowerInvariant(), Name: m.Groups["name"].Value))
                .DistinctBy(v => $"{v.Scope}:{v.Name}", StringComparer.OrdinalIgnoreCase).ToList();
            var lines = new List<string>();
            foreach (var (names, statement) in used)
            {
                var set = statement.FindAll(a => a is AssignmentStatementAst, searchNestedScriptBlocks: true).SelectMany(a => ScriptVariables.Targets(((AssignmentStatementAst)a).Left))
                    .Select(v => ScriptSyntax.Restore(v.VariablePath.UserPath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                lines.Add(Dedent(IsV3 ? RewriteV3(statement.Extent) : TextAt(statement.Extent), statement.Extent.StartColumnNumber - 1));
                lines.AddRange(scoped.Where(v => names.Contains(v.Name) && !set.Contains($"{v.Scope}:{v.Name}")).Select(v => $"${v.Scope}:{v.Name} = ${v.Name}"));
            }

            var step = StepCatalog.Create("custom", new Dictionary<string, string> { ["Script"] = string.Join('\n', lines) });
            step.Note = "Variables the script set before the deployment started.";
            _result.StepsToReview.Add(step.Id);
            _project.GetFlow(type).Pre.Insert(0, step);
            carried.AddRange(used.SelectMany(s => s.Names).Where(needed.Contains).Select(n => "$" + n).Distinct(StringComparer.OrdinalIgnoreCase).Where(n => !carried.Contains(n, StringComparer.OrdinalIgnoreCase)));
        }

        // Also when only something else that's set at the top is made from them.
        foreach (var (names, statement) in mixed.Where(m => m.Names.Overlaps(allNeeded)))
        {
            _result.Add(IssueSeverity.Warning, $"The script sets {string.Join(", ", names.Select(n => "$" + n))} together with the app's details, so that part wasn't imported. Set what the steps need in a script step at the start of the deployment.");
        }

        if (carried.Count > 0)
        {
            _result.Add(IssueSeverity.Info, $"The steps use variables that the script set at its top: {string.Join(", ", carried)}. A script step at the start of each deployment sets them now.");
        }
    }

    /// <summary>
    /// The statements that run before a deployment starts. The templates have a try block of their own around them. Any
    /// other one belongs together with its catch.
    /// </summary>
    private static IEnumerable<StatementAst> AtTheTop(IEnumerable<StatementAst> statements, IfStatementAst? deployment) =>
        statements.SelectMany(s => s is TryStatementAst { Body: var body } && (Contains(s, deployment) || OpensSession(body)) ? AtTheTop(body.Statements, deployment) : [s]);

    private static bool Contains(Ast outer, Ast? inner) =>
        inner is not null && outer.Extent.StartOffset <= inner.Extent.StartOffset && inner.Extent.EndOffset <= outer.Extent.EndOffset;

    private static bool OpensSession(StatementBlockAst body) =>
        body.Find(a => a is CommandAst command && command.GetCommandName() is { } name && (name.Equals("Open-ADTSession", StringComparison.OrdinalIgnoreCase) || name.Equals("Close-ADTSession", StringComparison.OrdinalIgnoreCase)), searchNestedScriptBlocks: true) is not null;

    /// <summary>A part of the script as it was written.</summary>
    private string TextAt(IScriptExtent extent) => _text[extent.StartOffset..extent.EndOffset];

    private static IEnumerable<string> UsedVariables(string text) =>
        UsedVariable().Matches(text).Select(m => m.Groups["scope"].Value.Equals("env", StringComparison.OrdinalIgnoreCase) ? "env:" + m.Groups["name"].Value : m.Groups["name"].Value);

    private static bool IsEnvironment(string name) => name.StartsWith("env:", StringComparison.OrdinalIgnoreCase);

    /// <summary>What a statement changes without giving a variable a new value: $list in $list.Add('x'), and env:NAME in $env:NAME = 'x'.</summary>
    private static IEnumerable<string> ChangedBy(StatementAst statement)
    {
        foreach (var call in statement.FindAll(a => a is InvokeMemberExpressionAst { Static: false, Expression: VariableExpressionAst }, searchNestedScriptBlocks: true).Cast<InvokeMemberExpressionAst>())
        {
            // In $b = $a.Trim() nothing happens to $a.
            var use = call.Parent;
            while (use is ConvertExpressionAst or ParenExpressionAst or CommandExpressionAst or PipelineAst)
            {
                use = use.Parent;
            }

            if (use is NamedBlockAst or StatementBlockAst or null || use is AssignmentStatementAst { Left: VariableExpressionAst { VariablePath.UserPath: var target } } && target.Equals("null", StringComparison.OrdinalIgnoreCase))
            {
                yield return ScriptVariables.Name(((VariableExpressionAst)call.Expression).VariablePath);
            }
        }

        foreach (var assignment in statement.FindAll(a => a is AssignmentStatementAst, searchNestedScriptBlocks: true).Cast<AssignmentStatementAst>())
        {
            foreach (var variable in ScriptVariables.Targets(assignment.Left).Where(v => IsEnvironment(v.VariablePath.UserPath)))
            {
                yield return "env:" + ScriptVariables.Name(variable.VariablePath);
            }
        }
    }

    /// <summary>Only Files and SupportFiles are imported, so a script step that uses another file next to the script won't find it.</summary>
    private void ReportFilesLeftBehind()
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var texts = _project.AllSteps().Select(s => s.Step).SelectMany(s => s.Values
            .Select(v => (Text: v.Value, IsPath: StepCatalog.Find(s.Type)?.Fields.FirstOrDefault(f => f.Name == v.Key)?.Kind is FieldKind.Path or FieldKind.PackageFile or FieldKind.List))
            .Append((Text: s.Condition.Value, IsPath: s.Condition.Kind is ConditionKind.FileExists or ConditionKind.FolderExists)));
        foreach (var (text, isPath) in texts)
        {
            foreach (Match match in FileNextToScript().Matches(text))
            {
                // A log that the script writes there itself isn't missing. What a command in brackets reads for it is.
                var before = match.Groups["joined"].Success ? JoinPathBefore().Replace(text[..match.Index], string.Empty) : text[..match.Index];
                if (WritesFile().IsMatch(before[(before.LastIndexOfAny(['\n', ';', '|', '(', '{']) + 1)..]))
                {
                    continue;
                }

                // Without quotes, a path ends at the first space, unless it's all there is in a field for one.
                var isWhole = match.Groups["joined"].Success || (match.Index > 0 && text[match.Index - 1] is not '\n' ? text[match.Index - 1] == '"' : isPath);
                var file = match.Groups["file"].Success ? match.Groups["file"].Value : match.Groups["joined"].Value;
                file = (isWhole ? file : file.Split(' ', '\t', ',')[0]).Trim().TrimEnd('\\', '/');
                var folder = file.Split('\\', '/')[0];
                if (folder.Length > 0 && !PackageFolders.Contains(folder) && !folder.StartsWith("PSAppDeployToolkit", StringComparison.OrdinalIgnoreCase) && files.Add(file))
                {
                    _result.Add(IssueSeverity.Warning, $"A script step uses {file} from the package's own folder, which wasn't imported. Add it to the support files under Installer & files, and change its path in the step.");
                }
            }
        }
    }

    private static readonly HashSet<string> PackageFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Files", "SupportFiles", "Assets", "Config", "Strings", "AppDeployToolkit", "Invoke-AppDeployToolkit.ps1", "Invoke-AppDeployToolkit.exe", "Deploy-Application.ps1", "Deploy-Application.exe",
    };

    [GeneratedRegex(@"(?:\$\{?PSScriptRoot\}?|\$\(\$adtSession\.ScriptDirectory\)|\$adtSession\.ScriptDirectory|\$\{?scriptDirectory\}?)(?:[\\/]+(?<file>[^""'`$(){};|<>\r\n]+)|""?\s+(?:-ChildPath\s+)?['""][\\/]*(?<joined>[^""'`$\r\n]+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FileNextToScript();

    [GeneratedRegex(@"\b(?:Start-Transcript|Out-File|Set-Content|Add-Content|New-Item|Tee-Object|Export-\w+)\b|>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WritesFile();

    [GeneratedRegex(@"\(\s*Join-Path\s+(?:-Path\s+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JoinPathBefore();

    /// <summary>
    /// What a variable holds when the script sets it once at its top and writes the value out, or else the value itself. For
    /// settings, where a variable wouldn't work.
    /// </summary>
    private ExpressionAst? Known(ExpressionAst? value)
    {
        if (Unwrap(value) is not VariableExpressionAst { VariablePath: { IsDriveQualified: false } path })
        {
            return value;
        }

        var name = ScriptVariables.Name(path);
        bool IsIt(Ast ast) => ast is VariableExpressionAst v && ScriptVariables.Name(v.VariablePath).Equals(name, StringComparison.OrdinalIgnoreCase);
        var changes = _ast.FindAll(a => a is InvokeMemberExpressionAst { Static: false, Expression: var list, Member: StringConstantExpressionAst { Value: var method } } && IsIt(list) && method.ToLowerInvariant() is "add" or "addrange" or "insert" or "remove" or "removeat" or "clear"
            || a is AssignmentStatementAst x && ScriptVariables.Targets(x.Left).Any(IsIt), searchNestedScriptBlocks: true).ToList();
        return changes is [AssignmentStatementAst { Operator: TokenKind.Equals } only] && AssignedVariable(only.Left) is not null
            && AtTheTop(_ast.EndBlock?.Statements ?? [], IsV3 ? ScriptImporter.FindV3DeploymentIf(_ast) : null).Contains(only)
            && ScriptImporter.PureExpression(only.Right) is { } known && (Unwrap(known) is ConstantExpressionAst or ArrayLiteralAst or ArrayExpressionAst || BoolValue(known) is not null)
            ? known : value;
    }

    private static IEnumerable<string> TextsOf(Step step) => step.Values.Values.Append(step.Condition.Value).Append(step.Condition.Value2);

    /// <summary>True when the first step that has the variable is a script that gives it a new value, so what it was doesn't matter.</summary>
    private static bool IsSetBeforeUse(List<Step> steps, string name)
    {
        bool IsIt(Ast ast) => ast is VariableExpressionAst { VariablePath.IsDriveQualified: false } v
            && ScriptSyntax.Restore(v.VariablePath.UserPath[(v.VariablePath.UserPath.LastIndexOf(':') + 1)..]).Equals(name, StringComparison.OrdinalIgnoreCase);
        var first = steps.FirstOrDefault(s => TextsOf(s).Any(t => UsedVariables(t).Contains(name, StringComparer.OrdinalIgnoreCase)));
        return first is { Type: "custom", Enabled: true, Condition.IsActive: false }
            && ScriptSyntax.Parse(first.Get("Script")).Tree is { EndBlock: { } block }
            && block.Statements.FirstOrDefault(s => s.Find(IsIt, searchNestedScriptBlocks: true) is not null) is AssignmentStatementAst { Operator: TokenKind.Equals } assignment
            && AssignedVariable(assignment.Left) is not null && IsIt(assignment.Left is ConvertExpressionAst convert ? convert.Child : assignment.Left)
            && assignment.Right.Find(IsIt, searchNestedScriptBlocks: true) is null;
    }

    [GeneratedRegex(@"(?<!`)(?:``)*[$@]\{?(?:(?<scope>script|global|local|private|env):)?(?<name>\w+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UsedVariable();

    // ================================================================== v4

    private void ImportV4()
    {
        if (_ast.ParamBlock?.Parameters is { } scriptParams)
        {
            var tsParam = scriptParams.FirstOrDefault(p => p.Name.VariablePath.UserPath.Equals("TerminalServerMode", StringComparison.OrdinalIgnoreCase));
            if (tsParam?.DefaultValue is { } tsDefault && BoolValue(tsDefault) == true)
            {
                _project.Toolkit.TerminalServerMode = true;
            }
        }

        var session = ScriptImporter.FindSessionHashtable(_ast);
        if (session is null)
        {
            _result.Add(IssueSeverity.Warning, "The $adtSession block wasn't found, so the application details are empty.");
        }
        else
        {
            ImportSessionTable(session);
        }

        var phaseVariables = FindV4PhaseVariables();
        foreach (var (type, name) in new[] { (DeploymentType.Install, "Install-ADTDeployment"), (DeploymentType.Uninstall, "Uninstall-ADTDeployment"), (DeploymentType.Repair, "Repair-ADTDeployment") })
        {
            var fn = _ast.Find(a => a is FunctionDefinitionAst f && f.Name.Equals(name, StringComparison.OrdinalIgnoreCase), true) as FunctionDefinitionAst;
            if (fn?.Body.EndBlock is not null)
            {
                _commentCursor = 0;
                ImportBlock(type, fn.Body.EndBlock.Statements, fn.Body.EndBlock.Extent.StartOffset);
                continue;
            }

            var hasPhaseVar = false;
            foreach (var phase in Enum.GetValues<Phase>())
            {
                if (phaseVariables.TryGetValue((type, phase), out var block) && block.EndBlock is not null)
                {
                    hasPhaseVar = true;
                    _commentCursor = 0;
                    ImportBlock(type, block.EndBlock.Statements, block.EndBlock.Extent.StartOffset, phase);
                }
            }

            if (!hasPhaseVar && type != DeploymentType.Repair)
            {
                _result.Add(IssueSeverity.Warning, $"The function {name} wasn't found.");
            }
        }

        ReportUnknownTopLevelFunctions();
    }

    /// <summary>Finds PSAppDeployToolkit 4.2+ phase scriptblocks declared with New-Variable -Name Pre-Install -Value { ... }.</summary>
    private Dictionary<(DeploymentType Type, Phase Phase), ScriptBlockAst> FindV4PhaseVariables()
    {
        var result = new Dictionary<(DeploymentType, Phase), ScriptBlockAst>();
        if (_ast.EndBlock is null)
        {
            return result;
        }

        foreach (var statement in _ast.EndBlock.Statements)
        {
            if (statement is not PipelineAst { PipelineElements: [CommandAst cmd] }
                || !string.Equals(cmd.GetCommandName(), "New-Variable", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? varName = null;
            ScriptBlockAst? block = null;
            var positional = new List<CommandElementAst>();
            for (var i = 1; i < cmd.CommandElements.Count; i++)
            {
                if (cmd.CommandElements[i] is CommandParameterAst param)
                {
                    var pName = param.ParameterName;
                    ExpressionAst? arg = param.Argument;
                    if (arg is null && !pName.Equals("Force", StringComparison.OrdinalIgnoreCase) && i + 1 < cmd.CommandElements.Count && cmd.CommandElements[i + 1] is ExpressionAst next)
                    {
                        arg = next;
                        i++;
                    }

                    if (pName.Equals("Name", StringComparison.OrdinalIgnoreCase) && arg is not null)
                    {
                        varName = Scalar(arg);
                    }
                    else if (pName.Equals("Value", StringComparison.OrdinalIgnoreCase) && arg is ScriptBlockExpressionAst sb)
                    {
                        block = sb.ScriptBlock;
                    }
                }
                else
                {
                    positional.Add(cmd.CommandElements[i]);
                }
            }

            if (varName is null && positional.Count > 0 && positional[0] is ExpressionAst posName)
            {
                varName = Scalar(posName);
            }

            if (block is null && positional.Count > 1 && positional[1] is ScriptBlockExpressionAst posBlock)
            {
                block = posBlock.ScriptBlock;
            }

            if (block is not null && TryParsePhaseVariable(varName, out var key))
            {
                result[key] = block;
            }
        }

        return result;
    }

    private static bool TryParsePhaseVariable(string? name, out (DeploymentType Type, Phase Phase) key)
    {
        key = default;
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        (DeploymentType, Phase)? mapped = name.Trim().ToLowerInvariant() switch
        {
            "pre-install" => (DeploymentType.Install, Phase.Pre),
            "install" => (DeploymentType.Install, Phase.Main),
            "post-install" => (DeploymentType.Install, Phase.Post),
            "pre-uninstall" => (DeploymentType.Uninstall, Phase.Pre),
            "uninstall" => (DeploymentType.Uninstall, Phase.Main),
            "post-uninstall" or "post-uninstallation" => (DeploymentType.Uninstall, Phase.Post),
            "pre-repair" => (DeploymentType.Repair, Phase.Pre),
            "repair" => (DeploymentType.Repair, Phase.Main),
            "post-repair" => (DeploymentType.Repair, Phase.Post),
            _ => null,
        };
        if (mapped is null)
        {
            return false;
        }

        key = mapped.Value;
        return true;
    }

    private void ImportSessionTable(HashtableAst table)
    {
        var app = _project.App;
        var staysSilent = false;

        foreach (var (keyAst, valueAst) in table.KeyValuePairs)
        {
            var key = keyAst is StringConstantExpressionAst k ? k.Value : keyAst.Extent.Text;
            var value = Known(ScriptImporter.PureExpression(valueAst));
            var text = value is null ? null : PlainText(value);
            switch (key.ToLowerInvariant())
            {
                case "appvendor": SetIfValue(text, v => app.Vendor = v); break;
                case "appname": SetIfValue(text, v => app.Name = v); break;
                case "appversion": SetIfValue(text, v => app.Version = v); break;
                case "apparch": SetIfValue(text, v => app.Architecture = v); break;
                case "applang": SetIfValue(text, v => app.Language = v); break;
                case "apprevision": SetIfValue(text, v => app.Revision = v); break;
                case "appscriptversion": SetIfValue(text, v => app.ScriptVersion = v); break;
                case "appscriptdate": app.ScriptDate = ParseDate(text) ?? DateTime.Today; break;
                case "appscriptauthor": SetIfValue(text == "<author name>" ? null : text, v => app.ScriptAuthor = v); break;
                case "installname": SetIfValue(text, v => app.InstallName = v); break;
                case "installtitle": SetIfValue(text, v => app.InstallTitle = v); break;
                case "requireadmin": app.RequireAdmin = value is null || (BoolValue(value) ?? true); break;
                case "nosessiondetection": _project.Toolkit.NoSessionDetection = value is not null && BoolValue(value) == true; break;
                case "nooobedetection": _project.Toolkit.NoOobeDetection = value is not null && BoolValue(value) == true; break;
                case "noprocessdetection":
                    _project.Toolkit.NoProcessDetection = value is not null && BoolValue(value) == true;
                    staysSilent = value is not null && BoolValue(value) == false;
                    break;
                case "terminalservermode":
                    if (value is not null && BoolValue(value) is { } tsBool)
                    {
                        _project.Toolkit.TerminalServerMode = tsBool;
                    }

                    break;
                case "logname": SetIfValue(text, v => _project.Toolkit.CustomLogName = v); break;
                case "appsuccessexitcodes": app.SuccessExitCodes = IntListText(value) ?? app.SuccessExitCodes; break;
                case "apprebootexitcodes": app.RebootExitCodes = IntListText(value) ?? app.RebootExitCodes; break;
                case "appprocessestoclose": ImportProcesses(value); break;
                default:
                    if (key.StartsWith("DeployApp", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }

                    _result.Add(IssueSeverity.Warning, $"The session setting '{key}' isn't available in Packwright and was not imported.");
                    break;
            }
        }

        if (staysSilent && _project.Experience.ProcessesToClose.Count == 0)
        {
            _result.Add(IssueSeverity.Warning, "The script never shows its dialogs, because it lists no apps to close and sets NoProcessDetection to $false. Packwright shows the dialogs a package has, so turn off any that people shouldn't see.");
        }

        if (string.Equals(app.InstallTitle.Trim(), app.DefaultInstallTitle, StringComparison.Ordinal))
        {
            app.InstallTitle = string.Empty;
        }
    }

    private void ImportProcesses(ExpressionAst? value)
    {
        if (value is null)
        {
            return;
        }

        foreach (var element in Elements(Known(value) ?? value).Select(e => Known(e) ?? e))
        {
            switch (element)
            {
                case HashtableAst h:
                    string? name = null, description = null;
                    foreach (var (k, v) in h.KeyValuePairs)
                    {
                        var keyName = k is StringConstantExpressionAst ks ? ks.Value : k.Extent.Text;
                        var keyValue = ScriptImporter.PureExpression(v) is { } ve ? PlainText(ve) : null;
                        if (keyName.Equals("Name", StringComparison.OrdinalIgnoreCase))
                        {
                            name = keyValue;
                        }
                        else if (keyName.Equals("Description", StringComparison.OrdinalIgnoreCase))
                        {
                            description = keyValue;
                        }
                    }

                    AddProcess(name, description);
                    break;
                case StringConstantExpressionAst or ExpandableStringExpressionAst:
                    AddProcess(PlainText(element), null);
                    break;
                default:
                    _result.Add(IssueSeverity.Warning, $"The apps to close couldn't be read from {TextAt(element.Extent).ReplaceLineEndings("\n").Split('\n')[0]}. Add them under User experience → Welcome & apps.");
                    break;
            }
        }
    }

    private void AddProcess(string? name, string? description)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        name = name.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        if (_project.Experience.ProcessesToClose.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        _project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = name, Description = description?.Trim() ?? string.Empty });
    }

    private void ReportUnknownTopLevelFunctions()
    {
        var standard = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Install-ADTDeployment",
            "Uninstall-ADTDeployment",
            "Repair-ADTDeployment",
            "Update-PackwrightRegistryEntry",
        };
        standard.UnionWith(LiveProgress.HelperFunctionNames);
        standard.UnionWith(UpgradeScript.FunctionNames);
        foreach (var fn in _ast.EndBlock.Statements.OfType<FunctionDefinitionAst>().Where(f => !standard.Contains(f.Name)))
        {
            _result.Add(IssueSeverity.Warning, $"The script defines its own function {fn.Name}. Move it into PSAppDeployToolkit.Extensions or a script step so the steps that use it keep working.");
        }
    }

    // ================================================================== v3

    private void ImportV3()
    {
        ImportV3Variables();
        var deploymentIf = ScriptImporter.FindV3DeploymentIf(_ast)!;
        foreach (var (condition, body) in deploymentIf.Clauses)
        {
            var text = condition.Extent.Text;
            var type = Regex.IsMatch(text, @"-i?eq\s+['""]Uninstall['""]", RegexOptions.IgnoreCase) ? DeploymentType.Uninstall
                : Regex.IsMatch(text, @"-i?eq\s+['""]Repair['""]", RegexOptions.IgnoreCase) ? DeploymentType.Repair
                : DeploymentType.Install;
            _commentCursor = 0;
            ImportBlock(type, body.Statements, body.Extent.StartOffset);
        }

        if (deploymentIf.ElseClause is not null)
        {
            _result.Add(IssueSeverity.Warning, "The script's final Else block isn't part of install, uninstall or repair and was not imported.");
        }

        var extensions = _folder is null ? null : Path.Combine(_folder, "AppDeployToolkit", "AppDeployToolkitExtensions.ps1");
        if (extensions is not null && File.Exists(extensions) && Regex.Matches(TextFiles.Read(extensions), @"^\s*function\s", RegexOptions.Multiline | RegexOptions.IgnoreCase).Count > 0)
        {
            _result.Add(IssueSeverity.Warning, "AppDeployToolkitExtensions.ps1 contains custom functions. Version 4 loads extensions from PSAppDeployToolkit.Extensions, so move them there if the script uses them.");
        }

        _result.Add(IssueSeverity.Info, "Converted from PSAppDeployToolkit 3 to 4. Script steps carried over as PowerShell use the new function and variable names, and are marked for review.");
    }

    private void ImportV3Variables()
    {
        var app = _project.App;
        var assignments = _ast.FindAll(a => a is AssignmentStatementAst, true).Cast<AssignmentStatementAst>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var assignment in assignments)
        {
            var name = AssignedVariable(assignment.Left);
            if (name is null || !seen.Add(name))
            {
                continue;
            }

            var value = Known(ScriptImporter.PureExpression(assignment.Right));
            var text = value is null ? null : PlainText(value);
            switch (name.ToLowerInvariant())
            {
                case "appvendor": SetIfValue(text, v => app.Vendor = v); break;
                case "appname": SetIfValue(text, v => app.Name = v); break;
                case "appversion": SetIfValue(text, v => app.Version = v); break;
                case "apparch": SetIfValue(text, v => app.Architecture = v); break;
                case "applang": SetIfValue(text, v => app.Language = v); break;
                case "apprevision": SetIfValue(text, v => app.Revision = v); break;
                case "appscriptversion": SetIfValue(text, v => app.ScriptVersion = v); break;
                case "appscriptdate": app.ScriptDate = ParseDate(text) ?? DateTime.Today; break;
                case "appscriptauthor": SetIfValue(text == "<author name>" ? null : text, v => app.ScriptAuthor = v); break;
                case "installname": SetIfValue(text, v => app.InstallName = v); break;
                case "installtitle": SetIfValue(text, v => app.InstallTitle = v); break;
                default:
                    seen.Remove(name);
                    break;
            }
        }

        if (string.Equals(app.InstallTitle.Trim(), app.DefaultInstallTitle, StringComparison.Ordinal))
        {
            app.InstallTitle = string.Empty;
        }
    }

    private static string? AssignedVariable(ExpressionAst left) => left switch
    {
        VariableExpressionAst v => ScriptSyntax.Restore(v.VariablePath.UserPath),
        ConvertExpressionAst { Child: VariableExpressionAst v } => ScriptSyntax.Restore(v.VariablePath.UserPath),
        _ => null,
    };

    // ================================================================== deployment blocks

    private void ImportBlock(DeploymentType type, IReadOnlyList<StatementAst> statements, int blockStart, Phase initialPhase = Phase.Pre)
    {
        var phase = initialPhase;
        var flow = _project.GetFlow(type);
        var custom = new List<StatementAst>();
        var previousEnd = blockStart;
        var customNotes = string.Empty;

        void FlushCustom()
        {
            if (custom.Count == 0)
            {
                return;
            }

            var step = CustomStep(custom);
            step.Note = DropSummaryLine(customNotes, StepCatalog.Get("custom").GetSummary(step));
            flow.Get(phase).Add(step);
            custom.Clear();
            customNotes = string.Empty;
        }

        for (var i = 0; i < statements.Count; i++)
        {
            var statement = statements[i];
            if (PhaseOf(statement) is { } newPhase)
            {
                FlushCustom();
                phase = newPhase;
                previousEnd = statement.Extent.EndOffset;
                continue;
            }

            // Code written as one block (no comment in between) stays together in one script step.
            var commented = _comments.Any(t => t.Extent.StartOffset >= previousEnd && t.Extent.EndOffset <= statement.Extent.StartOffset);
            var remaining = RemainingInPhase(statements, i + 1);
            var outcome = custom.Count > 0 && !commented ? null : TryImport(type, phase, statements, i, remaining);
            var consumed = outcome?.Consumed ?? 1;
            var lastStatement = statements[i + consumed - 1];
            var notes = NotesBetween(previousEnd, statement.Extent.StartOffset);

            if (outcome is null)
            {
                if (custom.Count == 0)
                {
                    customNotes = notes;
                }

                custom.Add(statement);
            }
            else
            {
                FlushCustom();
                if (outcome.UsesLiveProgress)
                {
                    _project.Experience.GetProgress(type).LiveProgress = true;
                }

                foreach (var step in outcome.Steps)
                {
                    var summary = StepCatalog.Find(step.Type)?.GetSummary(step) ?? string.Empty;
                    step.Note = DropSummaryLine(notes, summary);
                    flow.Get(phase).Add(step);
                }
            }

            previousEnd = lastStatement.Extent.EndOffset;
            i += consumed - 1;
        }

        FlushCustom();
    }

    private Phase? PhaseOf(StatementAst statement)
    {
        if (statement is not AssignmentStatementAst assignment)
        {
            return null;
        }

        var isPhase = assignment.Left switch
        {
            MemberExpressionAst { Expression: VariableExpressionAst v, Member: StringConstantExpressionAst m } =>
                v.VariablePath.UserPath.Equals("adtSession", StringComparison.OrdinalIgnoreCase) && m.Value.Equals("InstallPhase", StringComparison.OrdinalIgnoreCase),
            _ => AssignedVariable(assignment.Left)?.Equals("installPhase", StringComparison.OrdinalIgnoreCase) == true,
        };
        if (!isPhase)
        {
            return null;
        }

        var text = assignment.Right.Extent.Text;
        return text.Contains("Pre-", StringComparison.OrdinalIgnoreCase) ? Phase.Pre
            : text.Contains("Post-", StringComparison.OrdinalIgnoreCase) ? Phase.Post
            : Phase.Main;
    }

    private List<StatementAst> RemainingInPhase(IReadOnlyList<StatementAst> statements, int start)
    {
        var list = new List<StatementAst>();
        for (var i = start; i < statements.Count && PhaseOf(statements[i]) is null; i++)
        {
            list.Add(statements[i]);
        }

        return list;
    }

    private sealed class Outcome
    {
        public List<Step> Steps { get; } = [];

        public int Consumed { get; set; } = 1;

        public bool UsesLiveProgress { get; set; }
    }

    private Outcome? TryImport(DeploymentType type, Phase phase, IReadOnlyList<StatementAst> statements, int index, List<StatementAst> remaining, bool allowExperience = true)
    {
        var outcome = TryImportStep(type, phase, statements, index, remaining, allowExperience);

        // The loop that Packwright writes after an uninstall step to wait until the app is gone.
        if (outcome is { Steps: [{ Type: "uninstall-app", Condition.IsActive: false, ContinueOnError: false, RetryCount: 0 } uninstall] }
            && statements.ElementAtOrDefault(index + outcome.Consumed) is ForStatementAst wait
            && !_comments.Any(c => c.Extent.StartOffset >= statements[index + outcome.Consumed - 1].Extent.EndOffset && c.Extent.EndOffset <= wait.Extent.StartOffset))
        {
            var waiting = uninstall.Clone();
            waiting.Set("WaitUntilRemoved", "true");
            if (SameLines(wait.Extent.Text, string.Join('\n', StepCatalog.WaitUntilRemovedLines(waiting))))
            {
                uninstall.Set("WaitUntilRemoved", "true");
                outcome.Consumed++;
            }
        }

        return outcome;
    }

    private static bool SameLines(string left, string right) =>
        left.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(l => l.Trim()).SequenceEqual(right.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(l => l.Trim()), StringComparer.Ordinal);

    private Outcome? TryImportStep(DeploymentType type, Phase phase, IReadOnlyList<StatementAst> statements, int index, List<StatementAst> remaining, bool allowExperience = true)
    {
        var statement = statements[index];

        // Packwright's own upgrade rules. They hold patterns rather than what someone typed, so they're chosen again.
        if (allowExperience && statement is AssignmentStatementAst { Left: var left } && AssignedVariable(left) is UpgradeScript.RulesVariable or UpgradeScript.AppsVariable)
        {
            if (AssignedVariable(left) == UpgradeScript.RulesVariable)
            {
                _result.Add(IssueSeverity.Warning, "The package's upgrade rules weren't imported. Choose them again under Deployment → Upgrade.");
            }

            return new Outcome();
        }

        // Packwright's generated retry wrapper ($retryAttempt = 0; while ($true) { try { ...; break } catch { ... } }).
        if (TryImportRetry(type, phase, statements, index) is { } retryOutcome)
        {
            return retryOutcome;
        }

        // Packwright's generated MSIX provisioning and removal step sequences.
        if (TryImportMsixInstall(statements, index) is { } msixInstallOutcome)
        {
            return msixInstallOutcome;
        }

        if (TryImportMsixRemove(statements, index) is { } msixRemoveOutcome)
        {
            return msixRemoveOutcome;
        }

        // A splat built over several statements and then passed to a command.
        if (TryCollectSplat(statements, index, out var splatCall, out var consumed))
        {
            if (splatCall is null)
            {
                return null;
            }

            var result = ImportCall(type, phase, splatCall, remaining.Skip(consumed - 1).ToList(), whenAppsToClose: false, allowExperience);
            if (result is not null)
            {
                result.Consumed = consumed;
            }

            return result;
        }

        switch (statement)
        {
            case IfStatementAst ifStatement:
                return ImportIf(type, phase, ifStatement, remaining, allowExperience);
            case TryStatementAst tryStatement:
                return ImportTry(type, phase, tryStatement);
            case AssignmentStatementAst assignment when AssignedVariable(assignment.Left) is { } variable
                && (variable.Equals("dialogResult", StringComparison.OrdinalIgnoreCase)
                    || variable.Equals("promptResult", StringComparison.OrdinalIgnoreCase))
                && assignment.Right is PipelineAst { PipelineElements.Count: 1 } p && p.PipelineElements[0] is CommandAst assignedCmd:
                var call = ParseCommand(assignedCmd);
                if (call is not null
                    && ((variable.Equals("dialogResult", StringComparison.OrdinalIgnoreCase)
                            && call.Command.Equals(IsV3 ? "Show-DialogBox" : "Show-ADTDialogBox", StringComparison.OrdinalIgnoreCase))
                        || (variable.Equals("promptResult", StringComparison.OrdinalIgnoreCase)
                            && call.Command.Equals("Show-ADTInstallationPrompt", StringComparison.OrdinalIgnoreCase)
                            && (call.Has("RequestInput") || call.Has("ListItems")))))
                {
                    return ImportCall(type, phase, call, remaining, whenAppsToClose: false, allowExperience);
                }

                return null;
            case PipelineAst { PipelineElements.Count: 1 } pipeline when pipeline.PipelineElements[0] is CommandAst command && command.InvocationOperator == TokenKind.Unknown:
                var parsed = ParseCommand(command);
                return parsed is null ? null : ImportCall(type, phase, parsed, remaining, whenAppsToClose: false, allowExperience);
            default:
                return null;
        }
    }

    private Outcome? ImportIf(DeploymentType type, Phase phase, IfStatementAst ifStatement, List<StatementAst> remaining, bool allowExperience = true)
    {
        if (ifStatement.Clauses.Count != 1 || ifStatement.ElseClause is not null)
        {
            return null;
        }

        var (condition, body) = ifStatement.Clauses[0];
        var conditionText = Regex.Replace(condition.Extent.Text, @"\s+", " ").Trim();

        // Zero-config MSI handling from the template.
        if (allowExperience && Regex.IsMatch(conditionText, @"^\$(adtSession\.)?useDefaultMsi$", RegexOptions.IgnoreCase))
        {
            return ImportZeroConfigMsi(type);
        }

        var inner = body.Statements;
        if (inner.Count == 0)
        {
            return new Outcome();
        }

        // Template: welcome only when there are processes to close.
        if (allowExperience && Regex.IsMatch(conditionText, @"^\$adtSession\.AppProcessesToClose\.Count -gt 0$", RegexOptions.IgnoreCase)
            && SingleCall(inner) is { } welcome && IsWelcome(welcome.Command))
        {
            return ImportCall(type, phase, welcome, remaining, whenAppsToClose: true, allowExperience: true);
        }

        // Template: completion prompt only when no zero-config MSI was used.
        if (allowExperience && Regex.IsMatch(conditionText, @"^(!|-not )\s*\$(adtSession\.)?useDefaultMsi$", RegexOptions.IgnoreCase) && SingleCall(inner) is { } prompt)
        {
            return ImportCall(type, phase, prompt, remaining, whenAppsToClose: false, allowExperience: true);
        }

        var innerOutcome = TryImport(type, phase, inner, 0, [.. inner.Skip(1)], allowExperience: false);
        if (innerOutcome is null || innerOutcome.Consumed != inner.Count || innerOutcome.Steps.Count != 1 || innerOutcome.Steps[0].Condition.IsActive)
        {
            return null;
        }

        innerOutcome.Steps[0].Condition = ParseCondition(condition);
        innerOutcome.Consumed = 1;
        return innerOutcome;
    }

    private Outcome? ImportTry(DeploymentType type, Phase phase, TryStatementAst tryStatement)
    {
        if (tryStatement.CatchClauses.Count != 1 || tryStatement.Finally is not null || !tryStatement.CatchClauses[0].IsCatchAll)
        {
            return null;
        }

        var catchBody = WithoutExitCode(tryStatement.CatchClauses[0].Body.Statements);
        var onlyLogs = catchBody.All(s => s is PipelineAst { PipelineElements.Count: 1 } p && p.PipelineElements[0] is CommandAst c
            && c.GetCommandName() is { } n && (n.Equals("Write-ADTLogEntry", StringComparison.OrdinalIgnoreCase) || n.Equals("Write-Log", StringComparison.OrdinalIgnoreCase)));
        if (!onlyLogs)
        {
            return null;
        }

        var inner = WithoutExitCode(tryStatement.Body.Statements);
        var innerOutcome = inner.Count == 0 ? null : TryImport(type, phase, inner, 0, [.. inner.Skip(1)], allowExperience: false);
        if (innerOutcome is null || innerOutcome.Consumed != inner.Count || innerOutcome.Steps.Count != 1)
        {
            return null;
        }

        innerOutcome.Steps[0].ContinueOnError = true;
        innerOutcome.Consumed = 1;
        return innerOutcome;
    }

    /// <summary>The statements without the ones that keep a step's exit code from counting, which every such step gets again.</summary>
    private static List<StatementAst> WithoutExitCode(IEnumerable<StatementAst> statements) =>
        statements.Where(s => s.Extent.Text is not (StepEmitter.SaveExitCode or StepEmitter.RestoreExitCode or "$adtSession.SetExitCode($exitCodeBefore)")).ToList();

    private Outcome? TryImportRetry(DeploymentType type, Phase phase, IReadOnlyList<StatementAst> statements, int index)
    {
        if (index + 1 >= statements.Count)
        {
            return null;
        }

        if (statements[index] is not AssignmentStatementAst { Operator: TokenKind.Equals } init
            || !string.Equals(AssignedVariable(init.Left), "retryAttempt", StringComparison.OrdinalIgnoreCase)
            || ScriptImporter.PureExpression(init.Right) is not ConstantExpressionAst { Value: 0 })
        {
            return null;
        }

        if (statements[index + 1] is not WhileStatementAst whileStmt
            || ScriptImporter.PureExpression(whileStmt.Condition) is not { } whileCond
            || BoolValue(whileCond) != true
            || whileStmt.Body.Statements is not [TryStatementAst { CatchClauses.Count: 1, Finally: null } tryStmt]
            || !tryStmt.CatchClauses[0].IsCatchAll)
        {
            return null;
        }

        var tryStatements = WithoutExitCode(tryStmt.Body.Statements);
        if (tryStatements.Count < 2 || tryStatements[^1] is not BreakStatementAst { Label: null })
        {
            return null;
        }

        var catchStatements = WithoutExitCode(tryStmt.CatchClauses[0].Body.Statements);
        int? maxRetries = null;
        var delaySeconds = 0;
        var sawIncrement = false;
        foreach (var stmt in catchStatements)
        {
            if (ScriptImporter.PureExpression(stmt) is UnaryExpressionAst { TokenKind: TokenKind.PostfixPlusPlus or TokenKind.PlusPlus, Child: VariableExpressionAst incVar }
                && incVar.VariablePath.UserPath.Equals("retryAttempt", StringComparison.OrdinalIgnoreCase))
            {
                sawIncrement = true;
                continue;
            }

            if (stmt is IfStatementAst { Clauses.Count: 1, ElseClause: null } limitIf
                && limitIf.Clauses[0].Item2.Statements is [ThrowStatementAst { Pipeline: null }]
                && ScriptImporter.PureExpression(limitIf.Clauses[0].Item1) is BinaryExpressionAst
                {
                    Operator: TokenKind.Igt or TokenKind.Cgt,
                    Left: VariableExpressionAst cmpVar,
                    Right: ConstantExpressionAst { Value: int limit },
                }
                && cmpVar.VariablePath.UserPath.Equals("retryAttempt", StringComparison.OrdinalIgnoreCase)
                && limit > 0)
            {
                maxRetries = limit;
                continue;
            }

            if (stmt is PipelineAst { PipelineElements: [CommandAst cmd] } && cmd.GetCommandName() is { } cmdName)
            {
                if (cmdName.Equals("Write-ADTLogEntry", StringComparison.OrdinalIgnoreCase)
                    || cmdName.Equals("Write-Log", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (cmdName.Equals("Start-Sleep", StringComparison.OrdinalIgnoreCase)
                    && ParseCommand(cmd) is { } sleepCall
                    && ArgInt(sleepCall, "Seconds") is { } secs and >= 0)
                {
                    delaySeconds = secs;
                    continue;
                }
            }

            return null;
        }

        if (!sawIncrement || maxRetries is null)
        {
            return null;
        }

        var inner = tryStatements.Take(tryStatements.Count - 1).ToList();
        var innerOutcome = TryImport(type, phase, inner, 0, [.. inner.Skip(1)], allowExperience: false);
        Step step;
        var usesLiveProgress = false;
        if (innerOutcome is { Steps.Count: 1 } && innerOutcome.Consumed == inner.Count && innerOutcome.Steps[0].RetryCount == 0)
        {
            step = innerOutcome.Steps[0];
            usesLiveProgress = innerOutcome.UsesLiveProgress;
        }
        else
        {
            step = CustomStep(inner);
        }

        step.RetryCount = maxRetries.Value;
        step.RetryDelaySeconds = delaySeconds;
        var outcome = new Outcome { Consumed = 2, UsesLiveProgress = usesLiveProgress };
        outcome.Steps.Add(step);
        return outcome;
    }

    private Outcome ImportZeroConfigMsi(DeploymentType type)
    {
        var outcome = new Outcome();
        var msi = _project.Files.FirstOrDefault(f => !f.IsDirectory && f.Folder == PackageFolder.Files && f.FileName.EndsWith(".msi", StringComparison.OrdinalIgnoreCase));
        if (msi is null)
        {
            if (type == DeploymentType.Install)
            {
                _result.Add(IssueSeverity.Warning, "The script relies on zero-config MSI handling, but no MSI was found in the Files folder. Add the MSI and an MSI step.");
            }

            return outcome;
        }

        var mst = _project.Files.FirstOrDefault(f => !f.IsDirectory && f.Folder == PackageFolder.Files && f.FileName.EndsWith(".mst", StringComparison.OrdinalIgnoreCase));
        var step = StepCatalog.Create("msi", new Dictionary<string, string>
        {
            ["Action"] = type.ToString(),
            ["FilePath"] = msi.FileName,
            ["Transforms"] = mst?.FileName ?? string.Empty,
        });
        outcome.Steps.Add(step);

        if (type == DeploymentType.Install)
        {
            foreach (var msp in _project.Files.Where(f => !f.IsDirectory && f.Folder == PackageFolder.Files && f.FileName.EndsWith(".msp", StringComparison.OrdinalIgnoreCase)))
            {
                outcome.Steps.Add(StepCatalog.Create("msi", new Dictionary<string, string> { ["Action"] = "Patch", ["FilePath"] = msp.FileName }));
            }
        }

        return outcome;
    }

    private Outcome? TryImportMsixInstall(IReadOnlyList<StatementAst> statements, int index)
    {
        if (statements[index] is not AssignmentStatementAst { Operator: TokenKind.Equals } init
            || AssignedVariable(init.Left) is not { } varName
            || !varName.Equals("appxParams", StringComparison.OrdinalIgnoreCase)
            || ScriptImporter.PureExpression(init.Right) is not HashtableAst table)
        {
            return null;
        }

        string? packagePath = null;
        string? licensePath = null;
        var dependencies = new List<string>();
        var sawOnline = false;

        bool ApplyKeyValue(string key, ExpressionAst? expr)
        {
            if (expr is null)
            {
                return false;
            }

            switch (key.ToLowerInvariant())
            {
                case "online":
                    if (BoolValue(expr) != true)
                    {
                        return false;
                    }

                    sawOnline = true;
                    return true;
                case "skiplicense":
                    return BoolValue(expr) is not null;
                case "packagepath":
                    if (Scalar(expr) is not { } pkg)
                    {
                        return false;
                    }

                    packagePath = StripFilesFolder(pkg);
                    return true;
                case "licensepath":
                    if (Scalar(expr) is not { } lic)
                    {
                        return false;
                    }

                    licensePath = StripFilesFolder(lic);
                    return true;
                case "dependencypackagepath":
                    if (ListOf(expr) is not { } deps)
                    {
                        return false;
                    }

                    dependencies = deps.Select(StripFilesFolder).ToList();
                    return true;
                default:
                    return false;
            }
        }

        foreach (var (k, v) in table.KeyValuePairs)
        {
            var key = k is StringConstantExpressionAst ks ? ks.Value : k.Extent.Text;
            if (!ApplyKeyValue(key, ScriptImporter.PureExpression(v)))
            {
                return null;
            }
        }

        for (var j = index + 1; j < statements.Count; j++)
        {
            var st = statements[j];
            if (SplatAddition(st, varName) is { Value: not null } added)
            {
                if (!ApplyKeyValue(added.Name, added.Value))
                {
                    return null;
                }

                continue;
            }

            if (st is PipelineAst { PipelineElements: [CommandAst logCmd] }
                && logCmd.GetCommandName()?.Equals("Write-ADTLogEntry", StringComparison.OrdinalIgnoreCase) == true)
            {
                continue;
            }

            CommandAst? provisionCmd = st switch
            {
                PipelineAst { PipelineElements: [CommandAst c] } => c,
                AssignmentStatementAst { Left: VariableExpressionAst lhs, Right: PipelineAst { PipelineElements: [CommandAst c] } }
                    when lhs.VariablePath.UserPath.Equals("null", StringComparison.OrdinalIgnoreCase) => c,
                _ => null,
            };

            if (provisionCmd is not null
                && provisionCmd.GetCommandName()?.Equals("Add-AppxProvisionedPackage", StringComparison.OrdinalIgnoreCase) == true
                && provisionCmd.CommandElements.Count == 2
                && provisionCmd.CommandElements[1] is VariableExpressionAst { Splatted: true } splatVar
                && splatVar.VariablePath.UserPath.Equals(varName, StringComparison.OrdinalIgnoreCase)
                && sawOnline && !string.IsNullOrWhiteSpace(packagePath))
            {
                var step = StepCatalog.Create("msix-install", new Dictionary<string, string>
                {
                    ["PackagePath"] = packagePath,
                    ["Dependencies"] = string.Join('\n', dependencies),
                    ["LicensePath"] = licensePath ?? string.Empty,
                });
                var outcome = new Outcome { Consumed = j - index + 1 };
                outcome.Steps.Add(step);
                return outcome;
            }

            break;
        }

        return null;
    }

    private Outcome? TryImportMsixRemove(IReadOnlyList<StatementAst> statements, int index)
    {
        var cur = index;
        if (cur < statements.Count
            && statements[cur] is PipelineAst { PipelineElements: [CommandAst logCmd] }
            && logCmd.GetCommandName()?.Equals("Write-ADTLogEntry", StringComparison.OrdinalIgnoreCase) == true
            && ParseCommand(logCmd) is { Positional.Count: 0 } logCall
            && ArgText(logCall, "Message") is { } msg
            && msg.StartsWith("Removing package [", StringComparison.Ordinal))
        {
            cur++;
        }

        if (cur + 1 >= statements.Count
            || statements[cur] is not PipelineAst { PipelineElements: [CommandAst getProv, CommandAst whereCmd, CommandAst forEachCmd] }
            || statements[cur + 1] is not PipelineAst { PipelineElements: [CommandAst getPkg, CommandAst removePkg] })
        {
            return null;
        }

        if (getProv.GetCommandName()?.Equals("Get-AppxProvisionedPackage", StringComparison.OrdinalIgnoreCase) != true
            || whereCmd.GetCommandName()?.Equals("Where-Object", StringComparison.OrdinalIgnoreCase) != true
            || forEachCmd.GetCommandName()?.Equals("ForEach-Object", StringComparison.OrdinalIgnoreCase) != true
            || getPkg.GetCommandName()?.Equals("Get-AppxPackage", StringComparison.OrdinalIgnoreCase) != true
            || removePkg.GetCommandName()?.Equals("Remove-AppxPackage", StringComparison.OrdinalIgnoreCase) != true)
        {
            return null;
        }

        if (!forEachCmd.Extent.Text.Contains("Remove-AppxProvisionedPackage", StringComparison.OrdinalIgnoreCase)
            || ParseCommand(getPkg) is not { Positional.Count: 0 } getPkgCall
            || !SwitchOn(getPkgCall, "AllUsers")
            || ArgText(getPkgCall, "Name") is not { Length: > 0 } packageName)
        {
            return null;
        }

        var whereBlock = whereCmd.CommandElements.OfType<ScriptBlockExpressionAst>().FirstOrDefault();
        if (whereBlock?.ScriptBlock.EndBlock?.Statements is not [var whereStmt]
            || ScriptImporter.PureExpression(whereStmt) is not BinaryExpressionAst { Operator: TokenKind.Ieq or TokenKind.Ceq } bin
            || Scalar(bin.Right) is not { } provName
            || !string.Equals(provName, packageName, StringComparison.Ordinal))
        {
            return null;
        }

        var step = StepCatalog.Create("msix-remove", new Dictionary<string, string> { ["PackageName"] = packageName });
        var outcome = new Outcome { Consumed = cur - index + 2 };
        outcome.Steps.Add(step);
        return outcome;
    }

    // ================================================================== commands

    private sealed record ParsedArg(string Name, ExpressionAst? Value, string? Raw = null);

    private sealed class ParsedCall
    {
        public required string Command { get; set; }

        public List<ParsedArg> Args { get; } = [];

        public List<ExpressionAst> Positional { get; } = [];

        public bool UnresolvedSplat { get; set; }

        public bool ContinueOnError { get; set; }

        public ParsedArg? Arg(string name) => Args.LastOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

        public bool Has(string name) => Arg(name) is not null;

        public void Remove(string name) => Args.RemoveAll(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

        public void Set(string name, string raw)
        {
            Remove(name);
            Args.Add(new ParsedArg(name, null, raw));
        }
    }

    private ParsedCall? SingleCall(IReadOnlyList<StatementAst> statements)
    {
        if (TryCollectSplat(statements, 0, out var splat, out var consumed))
        {
            return consumed == statements.Count ? splat : null;
        }

        return statements.Count == 1 && statements[0] is PipelineAst { PipelineElements.Count: 1 } p && p.PipelineElements[0] is CommandAst c ? ParseCommand(c) : null;
    }

    private ParsedCall? ParseCommand(CommandAst command)
    {
        var rawName = command.GetCommandName();
        if (rawName is null)
        {
            return null;
        }

        var restoredName = ScriptSyntax.Restore(rawName);
        var normalizedName = restoredName.Contains('\\')
            ? ScriptAnalyzer.NormalizeCommandName(restoredName, out var hasForeignModule) is var norm && !hasForeignModule ? norm : restoredName
            : restoredName;
        var call = new ParsedCall { Command = normalizedName };
        var elements = command.CommandElements;
        for (var i = 1; i < elements.Count; i++)
        {
            switch (elements[i])
            {
                case CommandParameterAst p when p.Argument is not null:
                    call.Args.Add(new ParsedArg(ScriptSyntax.Restore(p.ParameterName), p.Argument));
                    break;
                case CommandParameterAst p:
                    if (i + 1 < elements.Count && elements[i + 1] is ExpressionAst next && !IsSwitch(normalizedName, ScriptSyntax.Restore(p.ParameterName)))
                    {
                        call.Args.Add(new ParsedArg(ScriptSyntax.Restore(p.ParameterName), next));
                        i++;
                    }
                    else
                    {
                        call.Args.Add(new ParsedArg(ScriptSyntax.Restore(p.ParameterName), null));
                    }

                    break;
                case VariableExpressionAst { Splatted: true }:
                    call.UnresolvedSplat = true;
                    break;
                case ExpressionAst e:
                    call.Positional.Add(e);
                    break;
            }
        }

        return call;
    }

    private bool IsSwitch(string command, string parameter)
    {
        if (V3CommandMap.Find(command) is { } v3)
        {
            if (V3Switches.Contains(parameter))
            {
                return true;
            }

            if (v3.BoolParameters.Contains(parameter))
            {
                return false;
            }

            var mapped = v3.Parameters.TryGetValue(parameter, out var to) ? to ?? parameter : parameter;
            return _catalog.Get(v3.V4Name)?.Find(mapped)?.IsSwitch ?? false;
        }

        return _catalog.Get(command)?.Find(parameter)?.IsSwitch ?? false;
    }

    /// <summary>
    /// Recognises "$x = @{...}", optional "$x.Add(...)" / "$x.Key = ..." / "if (...) { $x.Add(...) }" and a final "Command @x".
    /// Returns true when statement <paramref name="index"/> starts such a group; the call is null when it can't be represented.
    /// </summary>
    private bool TryCollectSplat(IReadOnlyList<StatementAst> statements, int index, out ParsedCall? call, out int consumed)
    {
        call = null;
        consumed = 0;
        if (statements[index] is not AssignmentStatementAst { Operator: TokenKind.Equals } assignment
            || AssignedVariable(assignment.Left) is not { } variable
            || ScriptImporter.PureExpression(assignment.Right) is not HashtableAst table)
        {
            return false;
        }

        var args = new List<ParsedArg>();
        foreach (var (k, v) in table.KeyValuePairs)
        {
            args.Add(new ParsedArg(ScriptSyntax.Restore(k is StringConstantExpressionAst ks ? ks.Value : k.Extent.Text), ScriptImporter.PureExpression(v)));
        }

        var representable = args.All(a => a.Value is not null);
        for (var j = index + 1; j < statements.Count; j++)
        {
            var st = statements[j];
            if (SplatAddition(st, variable, out var overwrites) is { } added)
            {
                if (overwrites)
                {
                    args.RemoveAll(a => a.Name.Equals(added.Name, StringComparison.OrdinalIgnoreCase));
                }
                else if (args.Any(a => a.Name.Equals(added.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    representable = false;
                }

                args.Add(added);
                representable &= added.Value is not null;
                continue;
            }

            if (st is IfStatementAst { Clauses.Count: 1, ElseClause: null } conditional
                && conditional.Clauses[0].Item2.Statements.Count > 0
                && conditional.Clauses[0].Item2.Statements.All(s => SplatAddition(s, variable) is not null))
            {
                var conditionText = Regex.Replace(conditional.Clauses[0].Item1.Extent.Text, @"\s+", " ").Trim();
                var harmless = Regex.IsMatch(conditionText, @"^\$adtSession\.AppProcessesToClose\.Count -gt 0$|^\$(adtSession\.)?defaultMstFile$", RegexOptions.IgnoreCase);
                representable &= harmless;
                foreach (var s in conditional.Clauses[0].Item2.Statements)
                {
                    var condAdded = SplatAddition(s, variable, out var condOverwrites)!;
                    if (condOverwrites)
                    {
                        args.RemoveAll(a => a.Name.Equals(condAdded.Name, StringComparison.OrdinalIgnoreCase));
                    }

                    args.Add(condAdded);
                }

                continue;
            }

            string? assignedResultVar = null;
            CommandAst? splatTarget = null;
            if (st is PipelineAst { PipelineElements: [CommandAst cmd] })
            {
                splatTarget = cmd;
            }
            else if (st is AssignmentStatementAst { Left: VariableExpressionAst v, Right: PipelineAst { PipelineElements: [CommandAst assignedCmd] } }
                && (v.VariablePath.UserPath.Equals("dialogResult", StringComparison.OrdinalIgnoreCase)
                    || v.VariablePath.UserPath.Equals("promptResult", StringComparison.OrdinalIgnoreCase)))
            {
                assignedResultVar = v.VariablePath.UserPath;
                splatTarget = assignedCmd;
            }

            if (splatTarget is not null
                && splatTarget.CommandElements.OfType<VariableExpressionAst>().Count(v => v.Splatted) == 1
                && ScriptSyntax.Restore(splatTarget.CommandElements.OfType<VariableExpressionAst>().First(v => v.Splatted).VariablePath.UserPath).Equals(variable, StringComparison.OrdinalIgnoreCase))
            {
                consumed = j - index + 1;
                var usedInsideCall = st.Find(
                    a => a is VariableExpressionAst { Splatted: false } v
                        && ScriptSyntax.Restore(v.VariablePath.UserPath).Equals(variable, StringComparison.OrdinalIgnoreCase),
                    searchNestedScriptBlocks: true) is not null;
                var parsed = ParseCommand(splatTarget);
                if (parsed is null || !representable || usedInsideCall || IsVariableUsedBeforeReassignment(st, variable))
                {
                    return true;
                }

                parsed.UnresolvedSplat = false;
                var explicitArgs = parsed.Args.ToList();
                parsed.Args.Clear();
                parsed.Args.AddRange(args);
                parsed.Args.AddRange(explicitArgs);

                if (assignedResultVar is not null)
                {
                    var isDialogResult = assignedResultVar.Equals("dialogResult", StringComparison.OrdinalIgnoreCase)
                        && parsed.Command.Equals(IsV3 ? "Show-DialogBox" : "Show-ADTDialogBox", StringComparison.OrdinalIgnoreCase);
                    var isPromptResult = assignedResultVar.Equals("promptResult", StringComparison.OrdinalIgnoreCase)
                        && parsed.Command.Equals("Show-ADTInstallationPrompt", StringComparison.OrdinalIgnoreCase)
                        && (parsed.Has("RequestInput") || parsed.Has("ListItems"));
                    if (!isDialogResult && !isPromptResult)
                    {
                        return true;
                    }
                }

                call = parsed;
                return true;
            }

            break;
        }

        return false;
    }

    private static ParsedArg? SplatAddition(StatementAst statement, string variable) =>
        SplatAddition(statement, variable, out _);

    private static ParsedArg? SplatAddition(StatementAst statement, string variable, out bool overwrites)
    {
        overwrites = false;

        // $x.Add('Key', value)
        if (ScriptImporter.PureExpression(statement) is InvokeMemberExpressionAst { Expression: VariableExpressionAst target, Member: StringConstantExpressionAst { Value: var method }, Arguments.Count: 2 } invoke
            && target.VariablePath.UserPath.Equals(variable, StringComparison.OrdinalIgnoreCase)
            && method.Equals("Add", StringComparison.OrdinalIgnoreCase)
            && invoke.Arguments[0] is StringConstantExpressionAst key)
        {
            return new ParsedArg(ScriptSyntax.Restore(key.Value), invoke.Arguments[1]);
        }

        // $x.Key = value  /  $x['Key'] = value
        if (statement is AssignmentStatementAst { Operator: TokenKind.Equals } assignment)
        {
            var name = assignment.Left switch
            {
                MemberExpressionAst { Expression: VariableExpressionAst v, Member: StringConstantExpressionAst m } when v.VariablePath.UserPath.Equals(variable, StringComparison.OrdinalIgnoreCase) => m.Value,
                IndexExpressionAst { Target: VariableExpressionAst v, Index: StringConstantExpressionAst m } when v.VariablePath.UserPath.Equals(variable, StringComparison.OrdinalIgnoreCase) => m.Value,
                _ => null,
            };
            if (name is not null && ScriptImporter.PureExpression(assignment.Right) is { } value)
            {
                overwrites = true;
                return new ParsedArg(ScriptSyntax.Restore(name), value);
            }
        }

        return null;
    }

    private bool IsVariableUsedBeforeReassignment(StatementAst afterStatement, string variable)
    {
        var deploymentIf = IsV3 ? ScriptImporter.FindV3DeploymentIf(_ast) : null;
        var cleanVar = ScriptSyntax.Restore(variable);
        bool ReferencesVar(Ast node) =>
            node.Find(a => a is VariableExpressionAst v
                && ScriptSyntax.Restore(v.VariablePath.UserPath).Equals(cleanVar, StringComparison.OrdinalIgnoreCase), searchNestedScriptBlocks: true) is not null;

        bool IsCleanReassignment(StatementAst stmt) =>
            stmt is AssignmentStatementAst { Operator: TokenKind.Equals } assign
            && AssignedVariable(assign.Left) is { } target
            && ScriptSyntax.Restore(target).Equals(cleanVar, StringComparison.OrdinalIgnoreCase)
            && !ReferencesVar(assign.Right);

        for (Ast? current = afterStatement; current?.Parent is not null; current = current.Parent)
        {
            IReadOnlyList<StatementAst>? siblings = current.Parent switch
            {
                StatementBlockAst block => block.Statements,
                NamedBlockAst named => named.Statements,
                _ => null,
            };
            if (siblings is not null)
            {
                foreach (var stmt in siblings)
                {
                    if (stmt.Extent.StartOffset < current.Extent.EndOffset)
                    {
                        continue;
                    }

                    if (IsCleanReassignment(stmt))
                    {
                        return false;
                    }

                    if (ReferencesVar(stmt))
                    {
                        return true;
                    }
                }
            }

            if (current.Parent is FunctionDefinitionAst or ScriptBlockAst
                || (deploymentIf is not null && current.Parent is StatementBlockAst && ReferenceEquals(current.Parent.Parent, deploymentIf)))
            {
                break;
            }
        }

        return false;
    }

    private static bool IsWelcome(string command) =>
        command.Equals("Show-ADTInstallationWelcome", StringComparison.OrdinalIgnoreCase) || command.Equals("Show-InstallationWelcome", StringComparison.OrdinalIgnoreCase);

    private static void StripWrapperParameters(ParsedCall call)
    {
        foreach (var name in LiveProgress.WrapperParameterNames)
        {
            call.Remove(name);
        }
    }

    private Outcome? ImportCall(DeploymentType type, Phase phase, ParsedCall call, List<StatementAst> remaining, bool whenAppsToClose, bool allowExperience = true)
    {
        if (call.UnresolvedSplat)
        {
            return null;
        }

        if (IsV3)
        {
            if (!ConvertV3Call(call))
            {
                return null;
            }
        }

        var command = call.Command;

        if (command.Equals("Update-PackwrightProgress", StringComparison.OrdinalIgnoreCase))
        {
            return allowExperience ? new Outcome { UsesLiveProgress = true } : null;
        }

        if (command.Equals("Remove-PackwrightUpgradeApp", StringComparison.OrdinalIgnoreCase))
        {
            return allowExperience ? new Outcome() : null;
        }

        var usesLiveProgress = false;
        if (command.Equals("Invoke-PackwrightMsi", StringComparison.OrdinalIgnoreCase))
        {
            usesLiveProgress = true;
            StripWrapperParameters(call);
            command = "Start-ADTMsiProcess";
            call.Command = command;
        }
        else if (command.Equals("Invoke-PackwrightProcess", StringComparison.OrdinalIgnoreCase))
        {
            usesLiveProgress = true;
            StripWrapperParameters(call);
            command = "Start-ADTProcess";
            call.Command = command;
        }

        var catalogCommand = _catalog.Get(command);

        // Built-in experience settings, recognised in their usual places.
        if (allowExperience && command.Equals("Show-ADTInstallationWelcome", StringComparison.OrdinalIgnoreCase))
        {
            var welcome = _project.Experience.GetWelcome(type);
            if (phase != Phase.Pre || welcome.Mode != WelcomeMode.Never || call.Positional.Count > 0)
            {
                return null;
            }

            ApplyWelcome(type, call, whenAppsToClose);
            return new Outcome();
        }

        if (allowExperience && command.Equals("Show-ADTInstallationProgress", StringComparison.OrdinalIgnoreCase) && phase == Phase.Pre && !_project.Experience.GetProgress(type).Enabled
            && call.Positional.Count == 0 && OnlyArgs(call, "StatusMessage", "StatusMessageDetail", "StatusBarPercentage", "WindowLocation", "NotTopMost", "AllowMove")
            && (call.Arg("StatusBarPercentage") is null || ArgInt(call, "StatusBarPercentage") == 0))
        {
            // What can't be read stays a script step.
            if (new[] { "StatusMessage", "StatusMessageDetail", "WindowLocation" }.Any(n => call.Has(n) && ArgText(call, n) is null)
                || !TrySwitchOn(call, "NotTopMost", out var notTopMost)
                || !TrySwitchOn(call, "AllowMove", out var allowMove))
            {
                return null;
            }

            var progress = _project.Experience.GetProgress(type);
            progress.Enabled = true;
            progress.StatusMessage = ArgText(call, "StatusMessage") ?? string.Empty;
            progress.StatusMessageDetail = ArgText(call, "StatusMessageDetail") ?? string.Empty;
            progress.WindowLocation = ArgText(call, "WindowLocation") ?? string.Empty;
            progress.NotTopMost = notTopMost;
            progress.AllowMove = allowMove;
            if (ArgInt(call, "StatusBarPercentage") == 0)
            {
                progress.LiveProgress = true;
            }

            return new Outcome();
        }

        if (allowExperience && type == DeploymentType.Install && phase == Phase.Post)
        {
            if (command.Equals("Show-ADTInstallationPrompt", StringComparison.OrdinalIgnoreCase) && !_project.Experience.CompletionPrompt.Enabled
                && remaining.All(IsRestartPromptStatement)
                && call.Positional.Count == 0 && OnlyArgs(call, "Message", "ButtonRightText", "NoWait", "Icon")
                && (!call.Has("Icon") || string.Equals(ArgText(call, "Icon"), "Information", StringComparison.OrdinalIgnoreCase))
                && (!call.Has("ButtonRightText") || (ArgText(call, "ButtonRightText") is { } buttonText && !Ps.ContainsVariable(buttonText)))
                && TrySwitchOn(call, "NoWait", out var noWait)
                && ArgText(call, "Message") is { Length: > 0 } message)
            {
                var completion = _project.Experience.CompletionPrompt;
                completion.Enabled = true;
                completion.Message = message;
                completion.ButtonText = Ps.UnescapeVariables(ArgText(call, "ButtonRightText") ?? "OK");
                completion.NoWait = noWait;
                return new Outcome();
            }

            if (command.Equals("Show-ADTInstallationRestartPrompt", StringComparison.OrdinalIgnoreCase) && !_project.Experience.RestartPrompt.Enabled
                && remaining.Count == 0 && call.Positional.Count == 0
                && OnlyArgs(call, "CountdownSeconds", "Countdown", "InteractiveCountdown", "CountdownNoHideSeconds", "CountdownNoHide", "InteractiveCountdownNoHide",
                    "NoCountdown", "NoInteractiveCountdown", "SilentRestart", "AllowSilentRestart", "SilentCountdownSeconds", "SilentCountdown",
                    "AllowCancel", "NoForceCloseApps", "PersistPrompt", "ShutdownReasonText"))
            {
                if (!TryCountdownSeconds(call, out var countdown, "CountdownSeconds", "InteractiveCountdown", "Countdown")
                    || !TryCountdownSeconds(call, out var noHide, "CountdownNoHideSeconds", "InteractiveCountdownNoHide", "CountdownNoHide")
                    || !TryCountdownSeconds(call, out var silentCountdown, "SilentCountdownSeconds", "SilentCountdown")
                    || (call.Has("ShutdownReasonText") && ArgText(call, "ShutdownReasonText") is null)
                    || !TrySwitchOn(call, "NoCountdown", out var noCountdown)
                    || !TrySwitchOn(call, "NoInteractiveCountdown", out var noInteractiveCountdown)
                    || !TrySwitchOn(call, "SilentRestart", out var silentRestart)
                    || !TrySwitchOn(call, "AllowSilentRestart", out var allowSilentRestart)
                    || !TrySwitchOn(call, "AllowCancel", out var allowCancel)
                    || !TrySwitchOn(call, "NoForceCloseApps", out var noForceCloseApps)
                    || !TrySwitchOn(call, "PersistPrompt", out var persistPrompt))
                {
                    return null;
                }

                var restart = _project.Experience.RestartPrompt;
                restart.Enabled = true;
                restart.NoCountdown = noCountdown || noInteractiveCountdown;
                restart.CountdownSeconds = restart.NoCountdown ? null : countdown;
                restart.CountdownNoHideSeconds = restart.NoCountdown ? null : noHide;
                restart.SilentRestart = silentRestart || allowSilentRestart;
                restart.SilentCountdownSeconds = silentCountdown;
                restart.AllowCancel = allowCancel;
                restart.NoForceCloseApps = noForceCloseApps;
                restart.PersistPrompt = persistPrompt;
                restart.ShutdownReasonText = ArgText(call, "ShutdownReasonText") ?? string.Empty;
                return new Outcome();
            }
        }

        // HKCU for every user.
        if (command.Equals("Invoke-ADTAllUsersRegistryAction", StringComparison.OrdinalIgnoreCase))
        {
            return ImportAllUsersRegistry(call);
        }

        if (command.Equals("Remove-ADTDesktopShortcut", StringComparison.OrdinalIgnoreCase))
        {
            return ImportRemoveDesktopShortcut(call);
        }

        if (command.Equals("Show-ADTInstallationPrompt", StringComparison.OrdinalIgnoreCase))
        {
            if (call.Has("RequestInput"))
            {
                call.Remove("RequestInput");
                var inputStep = BuildStep(StepCatalog.Get("prompt-input"), call, catalogCommand);
                if (inputStep is not null)
                {
                    inputStep.ContinueOnError = call.ContinueOnError;
                    var outcome = new Outcome();
                    outcome.Steps.Add(inputStep);
                    return outcome;
                }

                return null;
            }

            if (call.Has("ListItems"))
            {
                var listStep = BuildStep(StepCatalog.Get("prompt-list"), call, catalogCommand);
                if (listStep is not null)
                {
                    listStep.ContinueOnError = call.ContinueOnError;
                    var outcome = new Outcome();
                    outcome.Steps.Add(listStep);
                    return outcome;
                }

                return null;
            }
        }

        if (!StepsByCommand.TryGetValue(command, out var definitions))
        {
            return null;
        }

        // Start-ADTMsiProcess accepts a product code in -FilePath in v3 scripts; keep the dedicated field.
        if ((command.Equals("Start-ADTMsiProcess", StringComparison.OrdinalIgnoreCase)
                || command.Equals("Start-ADTMsiProcessAsUser", StringComparison.OrdinalIgnoreCase))
            && !call.Has("ProductCode")
            && ArgText(call, "FilePath") is { } msiPath
            && Guid.TryParse(msiPath, out _))
        {
            call.Set("ProductCode", msiPath);
            call.Remove("FilePath");
        }

        foreach (var definition in definitions)
        {
            var step = BuildStep(definition, call, catalogCommand);
            if (step is null)
            {
                continue;
            }

            step.ContinueOnError = call.ContinueOnError;
            var outcome = new Outcome { UsesLiveProgress = usesLiveProgress };
            outcome.Steps.Add(step);
            return outcome;
        }

        return null;
    }

    private static bool OnlyArgs(ParsedCall call, params string[] names) =>
        call.Args.All(a => names.Contains(a.Name, StringComparer.OrdinalIgnoreCase));

    private static bool IsRestartPromptStatement(StatementAst statement) =>
        statement is PipelineAst { PipelineElements.Count: 1 } p && p.PipelineElements[0] is CommandAst c
        && c.GetCommandName() is { } n
        && (n.Equals("Show-ADTInstallationRestartPrompt", StringComparison.OrdinalIgnoreCase) || n.Equals("Show-InstallationRestartPrompt", StringComparison.OrdinalIgnoreCase));

    private Step? BuildStep(StepDefinition definition, ParsedCall call, CommandInfo? catalogCommand)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var positional = call.Positional.ToList();
        if (positional.Count > 0)
        {
            if (positional.Count == 1 && definition.Id == "log")
            {
                if (Scalar(positional[0]) is not { } message)
                {
                    return null;
                }

                values["Message"] = message;
            }
            else
            {
                return null;
            }
        }

        // The other fields of a step that keeps text exactly as it is can't hold variables either.
        var textList = definition.Id == "set-reg" && ArgText(call, "Type")?.Equals("MultiString", StringComparison.OrdinalIgnoreCase) == true
            && !Ps.ContainsVariable($"{ArgText(call, "LiteralPath") ?? ArgText(call, "Key")} {ArgText(call, "Name")}") ? TextList(call.Arg("Value")) : null;
        var bare = new List<string>();
        foreach (var arg in call.Args)
        {
            var field = definition.Fields.FirstOrDefault(f => f.Parameter is not null && f.Parameter.Equals(arg.Name, StringComparison.OrdinalIgnoreCase));
            if (field is null && catalogCommand?.Find(arg.Name) is { } parameter)
            {
                field = definition.Fields.FirstOrDefault(f => f.Parameter is not null
                    && (f.Parameter.Equals(parameter.Name, StringComparison.OrdinalIgnoreCase)
                        || parameter.Aliases.Any(alias => f.Parameter.Equals(alias, StringComparison.OrdinalIgnoreCase))));
            }

            if (field is null)
            {
                return null;
            }


            var raw = definition.Id is "set-reg" && field.Name == "Value"
                ? textList is not null ? string.Join('\n', textList) : RegistryValue(arg, ArgText(call, "Type"))
                : (definition.Id is "new-mst" && field.Name == "TransformProperties") || (definition.Id is "ini-set-section" && field.Name == "Content")
                    ? KeyValueLines(arg)
                    : definition.Id == "restart-prompt" && field.Name is "CountdownSeconds" or "CountdownNoHideSeconds" or "SilentCountdownSeconds"
                        ? SecondsOf(arg, allowBareInteger: true)?.ToString(CultureInfo.InvariantCulture)
                        : FieldValue(arg, field);

            // A step leaves out an empty value, and trims outer spaces on single-line fields.
            var keepsEmpty = definition.Id == "set-reg" && field.Name == "Value"
                && !string.IsNullOrWhiteSpace(ArgText(call, "Name"));
            if (raw is null
                || (field.Kind != FieldKind.Switch && string.IsNullOrWhiteSpace(raw) && !keepsEmpty)
                || (definition.Id == "ini-set" && field.Name is "Section" or "Key" or "Value" && raw != raw.Trim())
                || (definition.Id == "remove-reg" && field.Name == "Name" && raw != raw.Trim()))
            {
                return null;
            }

            if (TakesList(catalogCommand, arg.Name) || (definition.Id == "set-reg" && field.Name == "Value"))
            {
                if (HasBareVariable(arg) is not { } isBare)
                {
                    return null;
                }

                if (isBare)
                {
                    bare.Add(field.Name);
                }
            }

            values[field.Name] = raw;
        }

        var step = StepCatalog.Create(definition.Id);
        if (bare.Count > 0)
        {
            step.Set(StepCatalog.BareVariables, string.Join(',', bare));
        }

        // Imported steps only carry what the script set, not the catalogue's suggested defaults.
        foreach (var field in definition.Fields)
        {
            step.Set(field.Name, values.TryGetValue(field.Name, out var v) ? textList is not null && field.Name is "LiteralPath" or "Name" ? Ps.UnescapeVariables(v) : v : string.Empty);
        }

        if (textList is not null)
        {
            step.Set("LiteralData", "true");
        }

        return step;
    }

    private Outcome? ImportAllUsersRegistry(ParsedCall call)
    {
        ScriptBlockExpressionAst? block = null;
        if (call.Args.Count == 1 && call.Positional.Count == 0
            && call.Args[0].Name.Equals("ScriptBlock", StringComparison.OrdinalIgnoreCase)
            && call.Args[0].Value is ScriptBlockExpressionAst namedBlock)
        {
            block = namedBlock;
        }
        else if (call.Args.Count == 0 && call.Positional.Count == 1
            && call.Positional[0] is ScriptBlockExpressionAst positionalBlock)
        {
            block = positionalBlock;
        }

        if (block is null
            || block.ScriptBlock.EndBlock?.Statements is not { Count: 1 } inner
            || inner[0] is not PipelineAst { PipelineElements.Count: 1 } pipeline
            || pipeline.PipelineElements[0] is not CommandAst command
            || ParseCommand(command) is not { Positional.Count: 0, UnresolvedSplat: false } innerCall)
        {
            return null;
        }

        if (IsV3 && !ConvertV3Call(innerCall))
        {
            return null;
        }

        var sid = innerCall.Arg("SID");
        if (sid?.Value is null || !Regex.IsMatch(sid.Value.Extent.Text, @"^\$(_|UserProfile|PSItem)\.SID$", RegexOptions.IgnoreCase))
        {
            return null;
        }

        innerCall.Remove("SID");
        var id = innerCall.Command.Equals("Set-ADTRegistryKey", StringComparison.OrdinalIgnoreCase) ? "set-reg-allusers"
            : innerCall.Command.Equals("Remove-ADTRegistryKey", StringComparison.OrdinalIgnoreCase) ? "remove-reg-allusers"
            : null;
        if (id is null)
        {
            return null;
        }

        var innerCatalog = _catalog.Get(innerCall.Command);
        var definition = StepCatalog.Get(id);
        var textList = id == "set-reg-allusers" && ArgText(innerCall, "Type")?.Equals("MultiString", StringComparison.OrdinalIgnoreCase) == true
            && !Ps.ContainsVariable($"{ArgText(innerCall, "LiteralPath") ?? ArgText(innerCall, "Key")} {ArgText(innerCall, "Name")}")
            ? TextList(innerCall.Arg("Value"))
            : null;
        var step = StepCatalog.Create(id);
        foreach (var field in definition.Fields)
        {
            step.Set(field.Name, string.Empty);
        }

        foreach (var arg in innerCall.Args)
        {
            var field = definition.Fields.FirstOrDefault(f => f.Name.Equals(arg.Name, StringComparison.OrdinalIgnoreCase));
            if (field is null && innerCatalog?.Find(arg.Name) is { } param)
            {
                field = definition.Fields.FirstOrDefault(f =>
                    f.Name.Equals(param.Name, StringComparison.OrdinalIgnoreCase)
                    || param.Aliases.Any(alias => f.Name.Equals(alias, StringComparison.OrdinalIgnoreCase)));
            }

            if (field is null && arg.Name.Equals("Key", StringComparison.OrdinalIgnoreCase))
            {
                field = definition.Fields.FirstOrDefault(f => f.Name.Equals("LiteralPath", StringComparison.OrdinalIgnoreCase));
            }
            else if (field is null && id == "remove-reg-allusers" && arg.Name.Equals("Path", StringComparison.OrdinalIgnoreCase))
            {
                if (TextOf(arg) is { } pathText && !pathText.Contains('*') && !pathText.Contains('?'))
                {
                    field = definition.Fields.FirstOrDefault(f => f.Name.Equals("LiteralPath", StringComparison.OrdinalIgnoreCase));
                }
            }

            var raw = field is null ? null
                : field.Name == "Value" ? (textList is not null ? string.Join('\n', textList) : RegistryValue(arg, ArgText(innerCall, "Type")))
                : FieldValue(arg, field);
            var keepsEmpty = id == "set-reg-allusers" && field?.Name == "Value"
                && !string.IsNullOrWhiteSpace(ArgText(innerCall, "Name"));
            var isBare = field?.Name == "Value" ? HasBareVariable(arg) : false;
            if (field is null || raw is null || isBare is null
                || (field.Kind != FieldKind.Switch && string.IsNullOrWhiteSpace(raw) && !keepsEmpty))
            {
                return null;
            }

            if (isBare == true)
            {
                step.Set(StepCatalog.BareVariables, field.Name);
            }

            step.Set(field.Name, textList is not null && field.Name is "LiteralPath" or "Name" ? Ps.UnescapeVariables(raw) : raw);
        }

        if (!step.Has("LiteralPath"))
        {
            return null;
        }

        if (textList is not null)
        {
            step.Set("LiteralData", "true");
        }

        step.ContinueOnError = call.ContinueOnError || innerCall.ContinueOnError;
        var outcome = new Outcome();
        outcome.Steps.Add(step);
        return outcome;
    }

    private Outcome? ImportRemoveDesktopShortcut(ParsedCall call)
    {
        if (call.Positional.Count > 0 || !OnlyArgs(call, "Scope", "SinceSessionStart", "RemoveAllShortcuts", "FilterScript"))
        {
            return null;
        }

        var step = StepCatalog.Create("remove-desktop-shortcut");
        step.Set("Scope", ArgText(call, "Scope") ?? string.Empty);
        if (SwitchOn(call, "RemoveAllShortcuts"))
        {
            step.Set("Mode", "All desktop shortcuts");
        }
        else if (call.Arg("FilterScript") is { Value: ScriptBlockExpressionAst block })
        {
            step.Set("Mode", "Matching filter");
            step.Set("FilterScript", ScriptBlockBody(block));
        }
        else if (SwitchOn(call, "SinceSessionStart"))
        {
            step.Set("Mode", "Since install started");
        }
        else
        {
            return null;
        }

        step.ContinueOnError = call.ContinueOnError;
        var outcome = new Outcome();
        outcome.Steps.Add(step);
        return outcome;
    }

    private void ApplyWelcome(DeploymentType type, ParsedCall call, bool whenAppsToClose)
    {
        var o = new WelcomeOptions { Mode = whenAppsToClose ? WelcomeMode.WhenAppsToClose : WelcomeMode.Always };
        void NotRead(ParsedArg a) => _result.Add(IssueSeverity.Warning, $"The welcome option -{a.Name} ({type}) couldn't be read from {(a.Value is null ? a.Raw : TextAt(a.Value.Extent))}. Set it under User experience → Welcome & apps.");
        bool On(ParsedArg a)
        {
            if (a.Raw is null && a.Value is not null && BoolValue(a.Value) is null)
            {
                NotRead(a);
            }

            return SwitchOn(a);
        }

        T? Read<T>(ParsedArg a, T? value)
        {
            if (value is null)
            {
                NotRead(a);
            }

            return value;
        }

        foreach (var given in call.Args)
        {
            var arg = given with { Value = Known(given.Value) };
            switch (arg.Name.ToLowerInvariant())
            {
                case "closeprocesses":
                    if (arg.Raw is not null)
                    {
                        foreach (var entry in arg.Raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            var parts = entry.Split('=', 2, StringSplitOptions.TrimEntries);
                            AddProcess(parts[0], parts.Length > 1 ? parts[1] : null);
                        }
                    }
                    else if (arg.Value is not null && !Regex.IsMatch(arg.Value.Extent.Text, @"^\$adtSession\.AppProcessesToClose$", RegexOptions.IgnoreCase))
                    {
                        ImportProcesses(arg.Value);
                    }

                    break;
                case "silent": o.Silent = On(arg); break;
                case "allowdefer": o.AllowDefer = On(arg); break;
                case "allowdefercloseprocesses": o.AllowDeferOnlyWhenAppsOpen = On(arg); break;
                case "defertimes": o.DeferTimes = Read(arg, IntOf(arg)); break;
                case "deferdays": o.DeferDays = Read<double?>(arg, double.TryParse(TextOf(arg), NumberStyles.Float, CultureInfo.InvariantCulture, out var days) ? days : null); break;
                case "deferdeadline": o.DeferDeadline = Read(arg, ParseDate(TextOf(arg))); break;
                case "deferruninterval": o.DeferRunIntervalMinutes = Read<int?>(arg, SecondsOf(arg) is { } s ? Math.Max(1, s / 60) : null); break;
                case "closeprocessescountdown": o.CloseProcessesCountdown = Read(arg, SecondsOf(arg, allowBareInteger: true)); break;
                case "forcecloseprocessescountdown": o.ForceCloseProcessesCountdown = Read(arg, SecondsOf(arg, allowBareInteger: true)); break;
                case "forcecountdown": o.ForceCountdown = Read(arg, SecondsOf(arg, allowBareInteger: true)); break;
                case "prompttosave": o.PromptToSave = On(arg); break;
                case "persistprompt": o.PersistPrompt = On(arg); break;
                case "continueonprocessclosure": o.ContinueOnProcessClosure = On(arg); break;
                case "blockexecution": o.BlockExecution = On(arg); break;
                case "minimizewindows": o.MinimizeWindows = On(arg); break;
                case "nominimizewindows":
                    if (On(arg))
                    {
                        o.MinimizeWindows = false;
                    }

                    break;
                case "allowminimize": o.AllowMinimize = On(arg); break;
                case "hideclosebutton": o.HideCloseButton = On(arg); break;
                case "nottopmost": o.NotTopMost = On(arg); break;
                case "allowmove": o.AllowMove = On(arg); break;
                case "windowlocation": o.WindowLocation = Read(arg, TextOf(arg)) ?? string.Empty; break;
                case "checkdiskspace": o.CheckDiskSpace = On(arg); break;
                case "requireddiskspace": o.RequiredDiskSpaceMB = Read(arg, IntOf(arg)); break;
                case "customtext" or "custommessage": break;
                case "custommessagetext": SetIfValue(Read(arg, TextOf(arg)), v => _project.Experience.WelcomeCustomMessage = Ps.UnescapeVariables(v)); break;
                default:
                    _result.Add(IssueSeverity.Warning, $"The welcome option -{arg.Name} ({type}) isn't available in Packwright and was not imported.");
                    break;
            }
        }

        if (o.AllowDeferOnlyWhenAppsOpen)
        {
            o.AllowDefer = true;
        }

        switch (type)
        {
            case DeploymentType.Install: _project.Experience.InstallWelcome = o; break;
            case DeploymentType.Uninstall: _project.Experience.UninstallWelcome = o; break;
            default: _project.Experience.RepairWelcome = o; break;
        }
    }

    /// <summary>Rewrites a v3 call into its v4 command and parameters. Returns false when it can't be represented as a step.</summary>
    private bool ConvertV3Call(ParsedCall call)
    {
        var map = V3CommandMap.Find(call.Command);
        if (map is null)
        {
            return !call.Command.Contains('-') || call.Command.Contains("-ADT", StringComparison.OrdinalIgnoreCase);
        }

        var original = call.Command;
        var args = call.Args.ToList();
        call.Args.Clear();

        // Error handling: 3.x continued on error for many functions unless told otherwise.
        var continueArg = args.LastOrDefault(a => a.Name.Equals("ContinueOnError", StringComparison.OrdinalIgnoreCase));
        if (continueArg is null)
        {
            call.ContinueOnError = map.ContinueOnErrorByDefault;
        }
        else if (BoolOf(continueArg) is { } continueBool)
        {
            call.ContinueOnError = continueBool;
        }
        else
        {
            return false;
        }

        if (args.LastOrDefault(a => a.Name.Equals("ExitOnProcessFailure", StringComparison.OrdinalIgnoreCase)) is { } exitOnFailure)
        {
            if (BoolOf(exitOnFailure) is not { } exitBool)
            {
                return false;
            }

            if (!exitBool)
            {
                call.ContinueOnError = true;
            }
        }

        call.Command = map.V4Name;
        foreach (var arg in args)
        {
            var target = map.Parameters.TryGetValue(arg.Name, out var to) ? to : arg.Name;
            if (target is null)
            {
                continue;
            }

            call.Args.Add(arg with { Name = target });
        }

        switch (original.ToLowerInvariant())
        {
            case "execute-msi":
                if (call.Arg("Transforms") is { } transform && TextOf(transform) is { } t)
                {
                    call.Set("Transforms", string.Join('\n', t.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
                }

                if (call.Arg("Patches") is { } patch && TextOf(patch) is { } pt)
                {
                    call.Set("Patches", string.Join('\n', pt.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
                }

                if (call.Arg("RepairFromSource") is { } rfs)
                {
                    if (BoolOf(rfs) is not { } rfsBool)
                    {
                        return false;
                    }

                    call.Set("RepairFromSource", rfsBool ? "true" : "false");
                }

                if (call.Arg("IgnoreExitCodes") is { } ignore && TextOf(ignore) is { } codes)
                {
                    // 3.x takes one text with commas in it, and only the device knows what a variable holds.
                    if (Ps.ContainsVariable(codes))
                    {
                        return false;
                    }

                    call.Set("IgnoreExitCodes", codes);
                }

                break;
            case "execute-msp":
            {
                var additionalArgs = call.Args.Where(a => a.Name.Equals("AdditionalArgumentList", StringComparison.OrdinalIgnoreCase)).ToList();
                if (additionalArgs.Count > 1)
                {
                    var parts = new List<string>();
                    foreach (var extra in additionalArgs)
                    {
                        if (TextOf(extra) is not { } part)
                        {
                            return false;
                        }

                        if (!string.IsNullOrWhiteSpace(part))
                        {
                            parts.Add(part.Trim());
                        }
                    }

                    call.Args.RemoveAll(a => a.Name.Equals("AdditionalArgumentList", StringComparison.OrdinalIgnoreCase));
                    if (parts.Count > 0)
                    {
                        call.Set("AdditionalArgumentList", string.Join(' ', parts));
                    }
                }

                break;
            }
            case "execute-process":
                if (call.Arg("MsiExecWaitTime") is { } wait && SecondsOf(wait, allowBareInteger: true) is { } seconds)
                {
                    call.Set("MsiExecWaitTime", seconds.ToString(CultureInfo.InvariantCulture));
                }

                if (call.Arg("IgnoreExitCodes") is { } ignoreCodes && TextOf(ignoreCodes) is { } list)
                {
                    if (Ps.ContainsVariable(list))
                    {
                        return false;
                    }

                    call.Set("IgnoreExitCodes", list);
                }

                break;
            case "execute-processasuser":
                var waitArg = args.LastOrDefault(a => a.Name.Equals("Wait", StringComparison.OrdinalIgnoreCase));
                if (waitArg is null)
                {
                    call.Set("NoWait", "true");
                }
                else if (BoolOf(waitArg) is { } waitBool)
                {
                    if (!waitBool)
                    {
                        call.Set("NoWait", "true");
                    }
                }
                else
                {
                    return false;
                }

                if (args.LastOrDefault(a => a.Name.Equals("RunLevel", StringComparison.OrdinalIgnoreCase)) is { } runLevel)
                {
                    if (TextOf(runLevel)?.Equals("HighestAvailable", StringComparison.OrdinalIgnoreCase) == true)
                    {
                        call.Set("UseHighestAvailableToken", "true");
                    }
                }

                break;
            case "remove-msiapplications":
                if (call.Arg("FilterApplication") is not null || call.Arg("ExcludeFromUninstall") is not null)
                {
                    return false;
                }

                var exact = args.LastOrDefault(a => a.Name.Equals("Exact", StringComparison.OrdinalIgnoreCase));
                var wildcard = args.LastOrDefault(a => a.Name.Equals("WildCard", StringComparison.OrdinalIgnoreCase));
                var regex = args.LastOrDefault(a => a.Name.Equals("RegEx", StringComparison.OrdinalIgnoreCase));
                if ((exact is not null && BoolOf(exact) is null)
                    || (wildcard is not null && BoolOf(wildcard) is null)
                    || (regex is not null && BoolOf(regex) is null))
                {
                    return false;
                }

                if (exact is not null && BoolOf(exact) == true)
                {
                    call.Set("NameMatch", "Exact");
                }
                else if (wildcard is not null && BoolOf(wildcard) == true)
                {
                    call.Set("NameMatch", "Wildcard");
                }
                else if (regex is not null && BoolOf(regex) == true)
                {
                    call.Set("NameMatch", "Regex");
                }

                call.Set("ApplicationType", "MSI");
                break;
            case "show-installationwelcome":
                if (call.Arg("CloseProcesses") is { } apps && TextOf(apps with { Value = Known(apps.Value) }) is { } appList && !Ps.ContainsVariable(appList))
                {
                    call.Set("CloseProcesses", appList);
                }

                var minimize = call.Arg("MinimizeWindows");
                call.Remove("MinimizeWindows");
                if (minimize is null)
                {
                    call.Set("MinimizeWindows", "true");
                }
                else if (BoolOf(minimize) is { } minimizeBool)
                {
                    if (minimizeBool)
                    {
                        call.Set("MinimizeWindows", "true");
                    }
                }
                else
                {
                    return false;
                }

                if (!ConvertTopMost(call))
                {
                    return false;
                }

                break;
            case "show-installationprogress" or "show-dialogbox":
                if (!ConvertTopMost(call))
                {
                    return false;
                }

                break;
            case "show-installationprompt":
                if (!ConvertTopMost(call))
                {
                    return false;
                }

                if (call.Arg("ExitOnTimeout") is { } exitOnTimeout)
                {
                    call.Remove("ExitOnTimeout");
                    if (BoolOf(exitOnTimeout) is not { } exitTimeoutBool)
                    {
                        return false;
                    }

                    if (!exitTimeoutBool)
                    {
                        call.Set("NoExitOnTimeout", "true");
                    }
                }

                if (call.Arg("MinimizeWindows") is { } minimizePrompt)
                {
                    call.Remove("MinimizeWindows");
                    if (BoolOf(minimizePrompt) is not { } minimizePromptBool)
                    {
                        return false;
                    }

                    if (minimizePromptBool)
                    {
                        call.Set("MinimizeWindows", "true");
                    }
                }

                break;
            case "show-installationrestartprompt":
                if (!ConvertTopMost(call))
                {
                    return false;
                }

                if (call.Arg("NoSilentRestart") is { } noSilent)
                {
                    call.Remove("NoSilentRestart");
                    if (BoolOf(noSilent) is not { } noSilentBool)
                    {
                        return false;
                    }

                    if (!noSilentBool)
                    {
                        call.Set("SilentRestart", "true");
                    }
                }

                break;
            case "copy-file" or "copy-filetouserprofiles":
                if (call.Arg("UseRobocopy") is { } robocopy)
                {
                    call.Remove("UseRobocopy");
                    if (BoolOf(robocopy) is not { } robocopyBool)
                    {
                        return false;
                    }

                    call.Set("FileCopyMode", robocopyBool ? "Robocopy" : "Native");
                }

                if (call.Arg("ContinueFileCopyOnError") is { } continueCopy)
                {
                    call.Remove("ContinueFileCopyOnError");
                    if (BoolOf(continueCopy) is not { } continueCopyBool)
                    {
                        return false;
                    }

                    if (continueCopyBool)
                    {
                        call.Set("ContinueFileCopyOnError", "true");
                    }
                }

                if (!ConvertExcludeProfiles(call))
                {
                    return false;
                }

                break;
            case "remove-filefromuserprofiles":
                if (!ConvertExcludeProfiles(call))
                {
                    return false;
                }

                break;
            case "stop-serviceanddependencies" or "start-serviceanddependencies":
                if (call.Arg("PendingStatusWait") is { } pendingWait && SecondsOf(pendingWait, allowBareInteger: true) is { } waitSeconds)
                {
                    call.Set("PendingStatusWait", waitSeconds.ToString(CultureInfo.InvariantCulture));
                }

                break;
            case "set-activesetup":
                if (call.Arg("ExecuteForCurrentUser") is { } forCurrentUser)
                {
                    call.Remove("ExecuteForCurrentUser");
                    if (BoolOf(forCurrentUser) is not { } forCurrentUserBool)
                    {
                        return false;
                    }

                    if (!forCurrentUserBool)
                    {
                        call.Set("NoExecuteForCurrentUser", "true");
                    }
                }

                break;
            case "write-log":
                if (call.Arg("Severity") is { } severity && IntOf(severity) is { } level)
                {
                    call.Set("Severity", level switch { 0 => "Success", 2 => "Warning", 3 => "Error", _ => "Info" });
                }

                call.Remove("DebugMessage");
                break;
            case "set-itempermission":
                if (call.Arg("Method") is { } method && TextOf(method) is { } m)
                {
                    call.Set("Method", Regex.Replace(m, "^(Add|Set|Reset|Remove)(Specific|All)?$", "$1AccessRule$2", RegexOptions.IgnoreCase));
                }

                break;
            case "configure-edgeextension":
                var add = call.Arg("Add");
                var remove = call.Arg("Remove");
                if ((add is not null && BoolOf(add) is null) || (remove is not null && BoolOf(remove) is null))
                {
                    return false;
                }

                call.Remove("Add");
                call.Remove("Remove");
                if (remove is not null && BoolOf(remove) == true)
                {
                    call.Command = "Remove-ADTEdgeExtension";
                }

                break;
        }

        return true;
    }

    private bool ConvertTopMost(ParsedCall call)
    {
        if (call.Arg("TopMost") is { } topMost)
        {
            call.Remove("TopMost");
            if (BoolOf(topMost) is not { } topMostBool)
            {
                return false;
            }

            if (!topMostBool)
            {
                call.Set("NotTopMost", "true");
            }
        }

        return true;
    }

    private bool ConvertExcludeProfiles(ParsedCall call)
    {
        foreach (var kind in new[] { "System", "Service" })
        {
            if (call.Arg($"Exclude{kind}Profiles") is { } exclude)
            {
                call.Remove($"Exclude{kind}Profiles");
                if (BoolOf(exclude) is not { } excludeBool)
                {
                    return false;
                }

                if (!excludeBool)
                {
                    call.Set($"Include{kind}Profiles", "true");
                }
            }
        }

        return true;
    }

    // ================================================================== conditions

    private StepCondition ParseCondition(PipelineBaseAst condition)
    {
        var c = new StepCondition();
        var pipeline = condition as PipelineAst;
        var expression = pipeline?.GetPureExpression();

        if (expression is UnaryExpressionAst { TokenKind: TokenKind.Exclaim or TokenKind.Not } unary)
        {
            var inner = unary.Child is ParenExpressionAst paren ? paren.Pipeline : null;
            var innerCondition = inner is not null ? ParseCondition(inner) : ParseSimpleCondition(null, unary.Child);
            if (innerCondition.Kind != ConditionKind.Expression)
            {
                innerCondition.Negate = !innerCondition.Negate;
                return innerCondition;
            }

            c.Kind = ConditionKind.Expression;
            c.Value = ConditionText(condition);
            return c;
        }

        return ParseSimpleCondition(pipeline, expression) is { Kind: not ConditionKind.Expression } simple ? simple : new StepCondition { Kind = ConditionKind.Expression, Value = ConditionText(condition) };
    }

    private StepCondition ParseSimpleCondition(PipelineAst? pipeline, ExpressionAst? expression)
    {
        if (expression is VariableExpressionAst variable)
        {
            switch (variable.VariablePath.UserPath.ToLowerInvariant())
            {
                case "is64bit": return new StepCondition { Kind = ConditionKind.OperatingSystem64Bit };
                case "runasactiveuser": return new StepCondition { Kind = ConditionKind.UserLoggedOn };
            }
        }

        if (expression is MemberExpressionAst
            {
                Member: StringConstantExpressionAst { Value: var memberName },
                Expression: ParenExpressionAst { Pipeline: PipelineAst { PipelineElements: [CommandAst innerCmd] } },
            }
            && memberName.Equals("IsSystemRebootPending", StringComparison.OrdinalIgnoreCase)
            && ParseCommand(innerCmd) is { Command: var pendingCmd, Args.Count: 0, Positional.Count: 0 }
            && pendingCmd.Equals("Get-ADTPendingReboot", StringComparison.OrdinalIgnoreCase))
        {
            return new StepCondition { Kind = ConditionKind.PendingRestart };
        }

        if (pipeline is not { PipelineElements.Count: 1 } || pipeline.PipelineElements[0] is not CommandAst command
            || ParseCommand(command) is not { Positional.Count: 0, UnresolvedSplat: false } call)
        {
            return new StepCondition { Kind = ConditionKind.Expression };
        }

        string? A(string name) => call.Arg(name) is { } a ? TextOf(a) : null;
        var names = call.Args.Select(a => a.Name.ToLowerInvariant()).ToHashSet();
        switch (call.Command.ToLowerInvariant())
        {
            case "get-adtapplication" or "get-installedapplication" when A("Name") is { Length: > 0 } app && (!call.Has("NameMatch") || A("NameMatch") is not null) && names.IsSubsetOf(["name", "namematch", "exact", "wildcard", "regex"]):
                var nameMatch = A("NameMatch")
                    ?? (SwitchOn(call, "Exact") ? "Exact" : SwitchOn(call, "WildCard") ? "Wildcard" : SwitchOn(call, "RegEx") ? "Regex" : string.Empty);
                return new StepCondition { Kind = ConditionKind.ApplicationInstalled, Value = app, Value2 = nameMatch };
            case "test-path" when (A("LiteralPath") ?? A("Path")) is { Length: > 0 } path && (!call.Has("PathType") || A("PathType") is not null) && names.IsSubsetOf(["literalpath", "path", "pathtype"]):
                if (A("LiteralPath") is null && (path.Contains('*') || path.Contains('?')))
                {
                    return new StepCondition { Kind = ConditionKind.Expression };
                }

                var pathType = A("PathType");
                if (pathType is null && Regex.IsMatch(path, @"^(HK[A-Z_]*:?\\|Registry::)", RegexOptions.IgnoreCase))
                {
                    return new StepCondition { Kind = ConditionKind.RegistryKeyExists, Value = path };
                }

                return pathType?.Equals("Leaf", StringComparison.OrdinalIgnoreCase) == true ? new StepCondition { Kind = ConditionKind.FileExists, Value = path }
                    : pathType?.Equals("Container", StringComparison.OrdinalIgnoreCase) == true ? new StepCondition { Kind = ConditionKind.FolderExists, Value = path }
                    : new StepCondition { Kind = ConditionKind.Expression };
            case "test-adtregistryvalue" or "test-registryvalue" when A("Key") is { Length: > 0 } key && A("Value") is null && A("Name") is { } valueName && names.IsSubsetOf(["key", "name"]):
                return new StepCondition { Kind = ConditionKind.RegistryValueExists, Value = key, Value2 = valueName };
            case "test-adtregistryvalue" or "test-registryvalue" when A("Key") is { Length: > 0 } key && A("Value") is { } valueName && names.IsSubsetOf(["key", "value"]):
                return new StepCondition { Kind = ConditionKind.RegistryValueExists, Value = key, Value2 = valueName };
            case "get-process" when A("Name") is { Length: > 0 } process && (!call.Has("ErrorAction") || A("ErrorAction")?.ToLowerInvariant() is "ignore" or "silentlycontinue" or "0" or "4") && names.IsSubsetOf(["name", "erroraction"]):
                return new StepCondition { Kind = ConditionKind.ProcessRunning, Value = process };
            case "test-adtserviceexists" or "test-serviceexists" when A("Name") is { Length: > 0 } service && names.IsSubsetOf(["name"]):
                return new StepCondition { Kind = ConditionKind.ServiceExists, Value = service };
            case "test-adtbattery" or "test-battery" when names.Count == 0:
                return new StepCondition { Kind = ConditionKind.OnAcPower };
            case "test-adtnetworkconnection" or "test-networkconnection" when names.Count == 0:
                return new StepCondition { Kind = ConditionKind.NetworkConnected };
            case "test-adtuserisbusy" when names.Count == 0:
                return new StepCondition { Kind = ConditionKind.UserIsBusy };
            case "test-adtespactive" when names.Count == 0:
                return new StepCondition { Kind = ConditionKind.AutopilotEspActive };
            case "test-adtoobecompleted" when names.Count == 0:
                return new StepCondition { Kind = ConditionKind.OobeCompleted };
            case "test-adtpowerpoint" or "test-powerpoint" when names.Count == 0:
                return new StepCondition { Kind = ConditionKind.PowerPointRunning };
            case "test-adtmicrophoneinuse" when names.Count == 0:
                return new StepCondition { Kind = ConditionKind.MicrophoneInUse };
            case "test-adtuserinfocusmode" when names.Count == 0:
                return new StepCondition { Kind = ConditionKind.UserInFocusMode };
            case "test-adtcallerisadmin" when names.Count == 0:
                return new StepCondition { Kind = ConditionKind.CallerIsAdmin };
        }

        return new StepCondition { Kind = ConditionKind.Expression };
    }

    private string ConditionText(PipelineBaseAst condition) => IsV3 ? RewriteV3(condition.Extent) : TextAt(condition.Extent).Trim();

    // ================================================================== custom steps

    private Step CustomStep(List<StatementAst> statements)
    {
        var first = statements[0].Extent;
        var last = statements[^1].Extent;
        var text = IsV3 ? RewriteV3(first, last) : _text[first.StartOffset..last.EndOffset];
        text = Dedent(text, first.StartColumnNumber - 1);
        var step = StepCatalog.Create("custom", new Dictionary<string, string> { ["Script"] = text });
        if (IsV3)
        {
            _result.StepsToReview.Add(step.Id);
        }

        return step;
    }

    private string RewriteV3(IScriptExtent first, IScriptExtent? last = null)
    {
        last ??= first;
        var start = first.StartOffset;
        var end = last.EndOffset;
        var edits = new List<(int Start, int Length, string Replacement)>();
        var removed = new List<(int Start, int End)>();

        foreach (var command in _ast.FindAll(a => a is CommandAst c && c.Extent.StartOffset >= start && c.Extent.EndOffset <= end, true).Cast<CommandAst>())
        {
            if (command.CommandElements[0] is not StringConstantExpressionAst nameAst || V3CommandMap.Find(nameAst.Value) is not { } map)
            {
                continue;
            }

            var isEdge = nameAst.Value.Equals("Configure-EdgeExtension", StringComparison.OrdinalIgnoreCase);
            var isRunAsUser = nameAst.Value.Equals("Execute-ProcessAsUser", StringComparison.OrdinalIgnoreCase);
            var isNameMatchCmd = nameAst.Value.Equals("Remove-MSIApplications", StringComparison.OrdinalIgnoreCase)
                || nameAst.Value.Equals("Get-InstalledApplication", StringComparison.OrdinalIgnoreCase);
            var isCopyFile = nameAst.Value.Equals("Copy-File", StringComparison.OrdinalIgnoreCase)
                || nameAst.Value.Equals("Copy-FileToUserProfiles", StringComparison.OrdinalIgnoreCase);
            var isExecuteMsp = nameAst.Value.Equals("Execute-MSP", StringComparison.OrdinalIgnoreCase);
            var mspAdditionalParams = new List<(CommandParameterAst Parameter, ExpressionAst Value)>();
            var sawWaitSwitch = false;

            // "true", or what the script says decides it.
            string? carriesOn = null;
            bool Has(string name) => command.CommandElements.OfType<CommandParameterAst>().Any(p => p.ParameterName.Equals(name, StringComparison.OrdinalIgnoreCase));

            // PowerShell takes -EA and -ErrorA for it too, but never two of them.
            var hasErrorAction = Has("EA") || command.CommandElements.OfType<CommandParameterAst>().Any(p => p.ParameterName.Length > 5 && "ErrorAction".StartsWith(p.ParameterName, StringComparison.OrdinalIgnoreCase));
            void Replace(int from, int to, string replacement)
            {
                if (replacement.Length == 0)
                {
                    // Also remove the space in front of the parameter.
                    while (from > start && _text[from - 1] == ' ')
                    {
                        from--;
                    }
                }

                edits.Add((from, to - from, replacement));
                removed.Add((from, to));
            }

            var v4Name = isEdge
                ? (command.CommandElements.OfType<CommandParameterAst>().Any(p => p.ParameterName.Equals("Remove", StringComparison.OrdinalIgnoreCase) && (p.Argument is null || BoolValue(p.Argument) != false)) ? "Remove-ADTEdgeExtension" : "Add-ADTEdgeExtension")
                : map.V4Name;
            edits.Add((nameAst.Extent.StartOffset, nameAst.Extent.EndOffset - nameAst.Extent.StartOffset, v4Name));
            var elements = command.CommandElements;
            for (var i = 1; i < elements.Count; i++)
            {
                if (elements[i] is not CommandParameterAst parameter)
                {
                    continue;
                }

                var value = parameter.Argument ?? (i + 1 < elements.Count && elements[i + 1] is ExpressionAst following && !IsSwitch(nameAst.Value, parameter.ParameterName) ? following : null);
                if (value is not null && map.BoolParameters.Contains(parameter.ParameterName) && BoolValue(value) is { } isOn && V3Bools.TryGetValue(parameter.ParameterName, out var switches))
                {
                    Replace(parameter.Extent.StartOffset, value.Extent.EndOffset, isOn ? switches.On : switches.Off);
                    continue;
                }

                if (value is not null && RewriteV3Value(nameAst.Value, parameter.ParameterName, value) is { } rewritten)
                {
                    edits.Add((value.Extent.StartOffset, value.Extent.EndOffset - value.Extent.StartOffset, rewritten));
                }
                else if (value is not null && parameter.Argument is null && map.BoolParameters.Contains(parameter.ParameterName)
                    && _catalog.Get(v4Name)?.Find(map.Parameters.TryGetValue(parameter.ParameterName, out var renamed) ? renamed ?? string.Empty : parameter.ParameterName)?.IsSwitch == true)
                {
                    // It's a switch now, which only takes a value after a colon.
                    edits.Add((parameter.Extent.EndOffset, value.Extent.StartOffset - parameter.Extent.EndOffset, ":"));
                }

                var isEdgeActionSwitch = isEdge && (parameter.ParameterName.Equals("Add", StringComparison.OrdinalIgnoreCase) || parameter.ParameterName.Equals("Remove", StringComparison.OrdinalIgnoreCase));
                var isCopyContinueParam = isCopyFile && parameter.ParameterName.Equals("ContinueFileCopyOnError", StringComparison.OrdinalIgnoreCase)
                    && (value is null || BoolValue(value) is not null);
                string? to;
                if (isEdgeActionSwitch || isCopyContinueParam)
                {
                    to = null;
                }
                else if (nameAst.Value.Equals("Execute-MSI", StringComparison.OrdinalIgnoreCase)
                    && parameter.ParameterName.Equals("Path", StringComparison.OrdinalIgnoreCase)
                    && value is not null && Scalar(value) is { } msiTarget && Guid.TryParse(msiTarget, out _))
                {
                    to = "ProductCode";
                }
                else if (!map.Parameters.TryGetValue(parameter.ParameterName, out to))
                {
                    continue;
                }
                else if (parameter.ParameterName.Equals("PassThru", StringComparison.OrdinalIgnoreCase) && _catalog.Get(v4Name)?.Find("PassThru") is not null)
                {
                    // A step has no use for what comes back, but a script can.
                    continue;
                }

                if (isExecuteMsp && value is not null && to is not null && to.Equals("AdditionalArgumentList", StringComparison.OrdinalIgnoreCase))
                {
                    mspAdditionalParams.Add((parameter, value));
                    continue;
                }

                if (to is null)
                {
                    // Parameters that no longer exist are dropped with their value; some translate to v4 equivalents.
                    var argument = parameter.Argument;
                    if (argument is null && i + 1 < elements.Count && elements[i + 1] is ExpressionAst next && !isEdgeActionSwitch && !IsSwitch(nameAst.Value, parameter.ParameterName))
                    {
                        argument = next;
                    }

                    var replacement = string.Empty;
                    if (isCopyContinueParam)
                    {
                        if (argument is null || BoolValue(argument) != false)
                        {
                            replacement = "-ContinueFileCopyOnError";
                        }
                    }
                    else if (parameter.ParameterName.Equals("ContinueOnError", StringComparison.OrdinalIgnoreCase) && argument is not null)
                    {
                        carriesOn = BoolValue(argument) switch { true => "true", false => carriesOn, null => RewriteV3(argument.Extent) };
                    }
                    else if (parameter.ParameterName.Equals("ExitOnProcessFailure", StringComparison.OrdinalIgnoreCase) && argument is not null && BoolValue(argument) == false)
                    {
                        carriesOn = "true";
                    }
                    else if (isRunAsUser && parameter.ParameterName.Equals("RunLevel", StringComparison.OrdinalIgnoreCase))
                    {
                        if (argument is not null && Scalar(argument)?.Equals("HighestAvailable", StringComparison.OrdinalIgnoreCase) == true)
                        {
                            replacement = "-UseHighestAvailableToken";
                        }
                    }
                    else if (isRunAsUser && parameter.ParameterName.Equals("Wait", StringComparison.OrdinalIgnoreCase))
                    {
                        sawWaitSwitch = true;
                        if (argument is not null && BoolValue(argument) == false)
                        {
                            replacement = "-NoWait";
                        }
                    }
                    else if (isNameMatchCmd && parameter.ParameterName.Equals("Exact", StringComparison.OrdinalIgnoreCase))
                    {
                        if (argument is null || BoolValue(argument) == true)
                        {
                            replacement = "-NameMatch 'Exact'";
                        }
                    }
                    else if (isNameMatchCmd && parameter.ParameterName.Equals("WildCard", StringComparison.OrdinalIgnoreCase))
                    {
                        if (argument is null || BoolValue(argument) == true)
                        {
                            replacement = "-NameMatch 'Wildcard'";
                        }
                    }
                    else if (isNameMatchCmd && parameter.ParameterName.Equals("RegEx", StringComparison.OrdinalIgnoreCase))
                    {
                        if (argument is null || BoolValue(argument) == true)
                        {
                            replacement = "-NameMatch 'Regex'";
                        }
                    }

                    Replace(parameter.Extent.StartOffset, argument?.Extent.EndOffset ?? parameter.Extent.EndOffset, replacement);
                }
                else if (!to.Equals(parameter.ParameterName, StringComparison.OrdinalIgnoreCase))
                {
                    edits.Add((parameter.Extent.StartOffset + 1, parameter.ParameterName.Length, to));
                }
            }

            if (mspAdditionalParams.Count == 1)
            {
                var (parameter, _) = mspAdditionalParams[0];
                if (!parameter.ParameterName.Equals("AdditionalArgumentList", StringComparison.OrdinalIgnoreCase))
                {
                    edits.Add((parameter.Extent.StartOffset + 1, parameter.ParameterName.Length, "AdditionalArgumentList"));
                }
            }
            else if (mspAdditionalParams.Count > 1)
            {
                var (firstParam, firstVal) = mspAdditionalParams[0];
                var scalars = mspAdditionalParams.Select(p => Scalar(p.Value)).ToList();
                string mergedExpr;
                if (scalars.All(s => s is not null))
                {
                    mergedExpr = Ps.SingleQuote(string.Join(' ', scalars.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim())));
                }
                else
                {
                    var parts = mspAdditionalParams.Select(p => RewriteV3(p.Value.Extent));
                    mergedExpr = $"(@({string.Join(", ", parts)}) -join ' ')";
                }

                Replace(firstParam.Extent.StartOffset, firstVal.Extent.EndOffset, $"-AdditionalArgumentList {mergedExpr}");
                for (var m = 1; m < mspAdditionalParams.Count; m++)
                {
                    var (extraParam, extraVal) = mspAdditionalParams[m];
                    Replace(extraParam.Extent.StartOffset, extraVal.Extent.EndOffset, string.Empty);
                }
            }

            if (isRunAsUser && !sawWaitSwitch)
            {
                edits.Add((command.Extent.EndOffset, 0, " -NoWait"));
            }

            // It only ever removed MSI apps, and many functions carried on after an error unless they were told not to.
            if (nameAst.Value.Equals("Remove-MSIApplications", StringComparison.OrdinalIgnoreCase))
            {
                edits.Add((command.Extent.EndOffset, 0, " -ApplicationType 'MSI'"));
            }

            if (map.ContinueOnErrorByDefault && !Has("ContinueOnError") && !hasErrorAction)
            {
                carriesOn = "true";
            }

            if (carriesOn is null)
            {
                continue;
            }

            // Two of them never stop with this. For most others it isn't enough, for example when a file isn't there.
            var errorAction = hasErrorAction ? string.Empty : carriesOn == "true" ? " -ErrorAction SilentlyContinue" : $" -ErrorAction $(if ({carriesOn}) {{ 'SilentlyContinue' }} else {{ 'Stop' }})";
            if (v4Name.Equals("Get-ADTRegistryKey", StringComparison.OrdinalIgnoreCase) || v4Name.StartsWith("Test-", StringComparison.OrdinalIgnoreCase))
            {
                edits.Add((command.Extent.EndOffset, 0, errorAction));
                continue;
            }

            StatementAst? statement = command.Parent is PipelineAst { PipelineElements.Count: 1 } pipeline ? pipeline.Parent as AssignmentStatementAst ?? (StatementAst)pipeline : null;
            if (statement?.Parent is not (NamedBlockAst or StatementBlockAst) || statement.Extent.StartOffset < start || statement.Extent.EndOffset > end)
            {
                if (command.Parent is PipelineAst { PipelineElements: [var firstElement, ..] } && ReferenceEquals(firstElement, command))
                {
                    edits.Add((command.Extent.StartOffset, 0, "$(try { "));
                    edits.Add((command.Extent.EndOffset, 0, errorAction + (carriesOn == "true" ? " } catch { })" : $" }} catch {{ if (!({carriesOn})) {{ throw }} }})")));
                }
                else
                {
                    edits.Add((command.Extent.EndOffset, 0, errorAction));
                }

                continue;
            }

            if (Has("PassThru"))
            {
                // Only then does the result come back when the process fails.
                edits.Add((command.Extent.EndOffset, 0, errorAction));
            }

            var setsExitCode = StepEmitter.ProcessCommand().IsMatch(v4Name);
            string[] before = setsExitCode ? [StepEmitter.SaveExitCode] : [];
            string[] after =
            [
                .. carriesOn == "true" ? Array.Empty<string>() : [$"if (!({carriesOn})) {{ throw }}"],

                // It would still have what it was before, such as the version of the last file in a loop.
                .. statement is AssignmentStatementAst { Operator: TokenKind.Equals, Left: var left } && !TextAt(left.Extent).Equals("$null", StringComparison.OrdinalIgnoreCase) ? [$"{RewriteV3(left.Extent)} = $null"] : Array.Empty<string>(),
                .. setsExitCode ? [StepEmitter.RestoreExitCode] : Array.Empty<string>(),
                $"Write-ADTLogEntry -Message \"{v4Name} failed and was skipped: $($_.Exception.Message)\" -Severity 2",
            ];
            var indent = _text[(_text.LastIndexOfAny(['\r', '\n'], Math.Max(0, statement.Extent.StartOffset - 1)) + 1)..statement.Extent.StartOffset];
            if (string.IsNullOrWhiteSpace(indent))
            {
                var line = "\n" + indent;
                edits.Add((statement.Extent.StartOffset, 0, $"try{line}{{{string.Concat(before.Select(b => $"{line}    {b}"))}{line}    "));
                edits.Add((statement.Extent.EndOffset, 0, $"{line}}}{line}catch{line}{{{string.Concat(after.Select(a => $"{line}    {a}"))}{line}}}"));
            }
            else
            {
                edits.Add((statement.Extent.StartOffset, 0, $"try {{ {string.Concat(before.Select(b => b + "; "))}"));
                edits.Add((statement.Extent.EndOffset, 0, $" }} catch {{ {string.Join("; ", after)} }}"));
            }
        }

        foreach (var variable in _ast.FindAll(a => a is VariableExpressionAst v && v.Extent.StartOffset >= start && v.Extent.EndOffset <= end, true).Cast<VariableExpressionAst>())
        {
            if (variable.Splatted || !V3CommandMap.Variables.TryGetValue(variable.VariablePath.UserPath, out var replacement)
                || removed.Any(r => variable.Extent.StartOffset >= r.Start && variable.Extent.EndOffset <= r.End))
            {
                continue;
            }

            if (variable.Parent is ConvertExpressionAst convert && convert.Parent is AssignmentStatementAst assignment && ReferenceEquals(assignment.Left, convert))
            {
                // [String]$appName = ... becomes $adtSession.AppName = ...
                edits.Add((convert.Extent.StartOffset, convert.Extent.EndOffset - convert.Extent.StartOffset, "$" + replacement));
                continue;
            }

            var inString = HasAncestor<ExpandableStringExpressionAst>(variable) && !HasAncestor<SubExpressionAst>(variable, stopAt: typeof(ExpandableStringExpressionAst));
            edits.Add((variable.Extent.StartOffset, variable.Extent.EndOffset - variable.Extent.StartOffset, inString ? $"$(${replacement})" : "$" + replacement));
        }

        // Discard edits nested inside a wider removal/replacement so offsets never overlap.
        var nonOverlapping = new List<(int Start, int Length, string Replacement)>();
        var lastEnd = -1;
        foreach (var edit in edits.OrderBy(e => e.Start).ThenBy(e => e.Length > 0).ThenByDescending(e => e.Length))
        {
            if (edit.Start < lastEnd)
            {
                continue;
            }

            nonOverlapping.Add(edit);
            lastEnd = edit.Start + edit.Length;
        }

        var sb = new StringBuilder(_text[start..end]);
        for (var i = nonOverlapping.Count - 1; i >= 0; i--)
        {
            var (editStart, length, replacement) = nonOverlapping[i];
            sb.Remove(editStart - start, length).Insert(editStart - start, replacement);
        }

        return sb.ToString();
    }

    /// <summary>True or false for these in 3.x is a switch, or the lack of one, in 4.x.</summary>
    private static readonly Dictionary<string, (string On, string Off)> V3Bools = new(StringComparer.OrdinalIgnoreCase)
    {
        ["TopMost"] = (string.Empty, "-NotTopMost"),
        ["NoSilentRestart"] = (string.Empty, "-SilentRestart"),
        ["ExitOnTimeout"] = (string.Empty, "-NoExitOnTimeout"),
        ["UseRobocopy"] = ("-FileCopyMode 'Robocopy'", "-FileCopyMode 'Native'"),
        ["ExcludeSystemProfiles"] = (string.Empty, "-IncludeSystemProfiles"),
        ["ExcludeServiceProfiles"] = (string.Empty, "-IncludeServiceProfiles"),
        ["ExecuteForCurrentUser"] = (string.Empty, "-NoExecuteForCurrentUser"),
    };

    /// <summary>A value that 4.x takes in another form: a list where 3.x had one text with commas or semicolons in it.</summary>
    private string? RewriteV3Value(string command, string parameter, ExpressionAst value)
    {
        if (command.Equals("Set-ItemPermission", StringComparison.OrdinalIgnoreCase))
        {
            return parameter.Equals("Method", StringComparison.OrdinalIgnoreCase) && Unwrap(value) is StringConstantExpressionAst { Value: var method }
                ? Ps.Literal(Regex.Replace(method, "^(Add|Set|Reset|Remove)(Specific|All)?$", "$1AccessRule$2", RegexOptions.IgnoreCase)) : null;
        }

        if (((command.Equals("Execute-Process", StringComparison.OrdinalIgnoreCase) && parameter.Equals("MsiExecWaitTime", StringComparison.OrdinalIgnoreCase))
                || ((command.Equals("Stop-ServiceAndDependencies", StringComparison.OrdinalIgnoreCase) || command.Equals("Start-ServiceAndDependencies", StringComparison.OrdinalIgnoreCase))
                    && parameter.Equals("PendingStatusWait", StringComparison.OrdinalIgnoreCase))
                || (command.Equals("Install-SCCMSoftwareUpdates", StringComparison.OrdinalIgnoreCase) && parameter.Equals("WaitForPendingUpdatesTimeout", StringComparison.OrdinalIgnoreCase)))
            && Unwrap(value) is ConstantExpressionAst { Value: int or long } secsConst)
        {
            return Ps.TimeSpanFromSeconds(Convert.ToInt32(secsConst.Value, CultureInfo.InvariantCulture));
        }

        if (command.Equals("Show-InstallationWelcome", StringComparison.OrdinalIgnoreCase)
            && parameter.Equals("CloseApps", StringComparison.OrdinalIgnoreCase)
            && Unwrap(value) is StringConstantExpressionAst closeAppsText)
        {
            var entries = ScriptSyntax.Restore(closeAppsText.Value)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (entries.Length > 1 || entries.Any(e => e.Contains('=')))
            {
                return string.Join(", ", entries.Select(e =>
                {
                    var parts = e.Split('=', 2, StringSplitOptions.TrimEntries);
                    var proc = parts[0].EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? parts[0][..^4] : parts[0];
                    return parts.Length == 2 && parts[1].Length > 0
                        ? $"@{{ Name = {Ps.Literal(proc)}; Description = {Ps.Literal(parts[1])} }}"
                        : Ps.Literal(proc);
                }));
            }
        }

        var separator = !command.StartsWith("Execute-", StringComparison.OrdinalIgnoreCase) ? null
            : parameter.ToLowerInvariant() switch { "ignoreexitcodes" => ",", "transform" or "patch" => ";", _ => null };
        if (separator is null)
        {
            return null;
        }

        switch (Unwrap(value))
        {
            case StringConstantExpressionAst text:
                var items = ScriptSyntax.Restore(text.Value).Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                return items.Length > 1 ? string.Join(", ", items.Select(Ps.Literal)) : null;
            case ConstantExpressionAst or ArrayLiteralAst or ArrayExpressionAst:
            case ExpandableStringExpressionAst expandable when !expandable.Extent.Text.Contains(separator, StringComparison.Ordinal):
                return null;
            default:
                return $"({RewriteV3(value.Extent)} -split '{separator}')";
        }
    }

    private static bool HasAncestor<T>(Ast ast, Type? stopAt = null)
        where T : Ast
    {
        for (var parent = ast.Parent; parent is not null; parent = parent.Parent)
        {
            if (stopAt is not null && stopAt.IsInstanceOfType(parent))
            {
                return false;
            }

            if (parent is T)
            {
                return true;
            }
        }

        return false;
    }

    private static string Dedent(string text, int firstLineIndent)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();
        lines[0] = new string(' ', Math.Max(0, firstLineIndent)) + lines[0];
        var indent = lines.Where(l => l.Trim().Length > 0).Select(l => l.Length - l.TrimStart(' ', '\t').Length).DefaultIfEmpty(0).Min();
        return string.Join('\n', lines.Select(l => l.Length >= indent && l[..indent].Trim().Length == 0 ? l[indent..] : l.TrimStart())).TrimEnd();
    }

    // ================================================================== comments

    private string NotesBetween(int start, int end)
    {
        var lines = new List<string>();
        for (; _commentCursor < _comments.Length && _comments[_commentCursor].Extent.StartOffset < end; _commentCursor++)
        {
            var token = _comments[_commentCursor];
            if (token.Extent.StartOffset < start)
            {
                continue;
            }

            foreach (var raw in ScriptSyntax.Restore(token.Text).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("<#", StringComparison.Ordinal) || line.StartsWith("#>", StringComparison.Ordinal) || line.StartsWith("#region", StringComparison.OrdinalIgnoreCase) || line.StartsWith("#endregion", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                line = line.TrimStart('#', '*').Trim();
                if (line.Length == 0 || line.All(ch => ch is '=' or '-' or '*') || TemplateComments.Any(t => line.Contains(t, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                lines.Add(line);
            }
        }

        return string.Join('\n', lines);
    }

    private static string DropSummaryLine(string notes, string summary)
    {
        if (notes.Length == 0)
        {
            return notes;
        }

        var lines = notes.Split('\n').ToList();
        if (lines[0].TrimEnd('.').Equals(summary.TrimEnd('.'), StringComparison.OrdinalIgnoreCase))
        {
            lines.RemoveAt(0);
        }

        return string.Join('\n', lines);
    }

    // ================================================================== values

    private string? FieldValue(ParsedArg arg, FieldDefinition field)
    {
        if (arg.Raw is not null)
        {
            return arg.Raw;
        }

        if (field.Kind == FieldKind.Switch)
        {
            return arg.Value is null ? "true" : BoolValue(arg.Value) switch { true => "true", false => "false", null => null };
        }

        if (arg.Value is null)
        {
            return null;
        }

        switch (field.Kind)
        {
            case FieldKind.Integer:
                return IntOf(arg)?.ToString(CultureInfo.InvariantCulture);
            case FieldKind.Number:
                return double.TryParse(TextOf(arg), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d.ToString(CultureInfo.InvariantCulture) : null;
            case FieldKind.Seconds:
                return SecondsOf(arg)?.ToString(CultureInfo.InvariantCulture);
            case FieldKind.List:
                return ListOf(arg.Value) is { Count: > 0 } items && items.All(i => Ps.SplitList(i).SequenceEqual([i])) ? string.Join('\n', items) : null;
            case FieldKind.IntList:
                return IntListText(arg.Value) is { Length: > 0 } codes ? codes : null;
            case FieldKind.CsvStrings:
                return ListOf(arg.Value) is { Count: > 0 } values && values.All(v => Ps.SplitCsv(v).SequenceEqual([v])) ? string.Join(", ", values) : null;
            case FieldKind.Code:
                return arg.Value is ScriptBlockExpressionAst block ? ScriptBlockBody(block) : null;
            case FieldKind.Choice:
                var choice = Scalar(arg.Value);
                if (choice is null)
                {
                    return null;
                }

                if (field.Name == "Severity" && int.TryParse(choice, out var level))
                {
                    return level switch { 0 => "Success", 2 => "Warning", 3 => "Error", _ => "Info" };
                }

                return field.Choices.FirstOrDefault(c => c.Equals(choice, StringComparison.OrdinalIgnoreCase)) ?? choice;
            case FieldKind.PackageFile:
                return Scalar(arg.Value) is { } file ? StripFilesFolder(file) : null;
            case FieldKind.Guid:
                return Scalar(arg.Value);
            default:
                return Scalar(arg.Value);
        }
    }

    private static string StripFilesFolder(string path)
    {
        foreach (var prefix in new[] { "$($adtSession.DirFiles)\\", "$($adtSession.DirFiles)/" })
        {
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !Ps.ContainsVariable(path[prefix.Length..]))
            {
                return path[prefix.Length..];
            }
        }

        return path;
    }

    private string? KeyValueLines(ParsedArg arg)
    {
        if (arg.Raw is not null)
        {
            return arg.Raw;
        }

        if (Unwrap(arg.Value) is not HashtableAst table)
        {
            return null;
        }

        var lines = new List<string>();
        foreach (var (k, v) in table.KeyValuePairs)
        {
            var key = k is StringConstantExpressionAst ks ? ks.Value : k.Extent.Text;
            var val = ScriptImporter.PureExpression(v) is { } ve ? Scalar(ve) : null;
            if (val is null || val.Contains('\n') || val.Contains('\r') || val != val.Trim()
                || key.Length == 0 || key.Contains('\n') || key.Contains('\r') || key.Contains('=') || key.StartsWith('#') || key != key.Trim())
            {
                return null;
            }

            lines.Add($"{ScriptSyntax.Restore(key)}={val}");
        }

        return string.Join('\n', lines);
    }

    /// <summary>The value as a registry step has it, or null when the step would write something else than the script does.</summary>
    private string? RegistryValue(ParsedArg arg, string? type)
    {
        if (arg.Raw is not null)
        {
            return arg.Raw;
        }

        if (Unwrap(arg.Value) is not { } value)
        {
            return null;
        }

        switch (type?.ToLowerInvariant())
        {
            case "binary" or "none":
                // The field takes hexadecimal numbers, and 10 in a script is ten.
                var items = value is ConvertExpressionAst { Type.TypeName: var name } convert && name.FullName.ToLowerInvariant() is "byte[]" or "system.byte[]" ? Elements(convert.Child) : Elements(value);
                var bytes = items.Select(i => Unwrap(i) is ConstantExpressionAst { Value: int and >= 0 and <= 255 and var number } ? $"0x{number:X2}" : null).ToList();
                return !bytes.Contains(null) ? string.Join(", ", bytes) : value is VariableExpressionAst or MemberExpressionAst ? Scalar(value) : null;
            case "multistring":
                // A field with one item on each line can't hold them all. Without variables, TextList takes care of those.
                return ListOf(value) is { } list && !list.Any(NeedsLiteralList) ? string.Join('\n', list) : null;
            default:
                return Scalar(value);
        }
    }

    private static bool TakesList(CommandInfo? command, string parameter) => command?.Find(parameter)?.Type.EndsWith("[]", StringComparison.Ordinal) == true;

    /// <summary>
    /// True when the variables that stand alone in a value have no quotes around them, and false when they do or there are
    /// none. Null when there are both, which one field can't tell apart.
    /// </summary>
    private bool? HasBareVariable(ParsedArg arg)
    {
        if (arg.Raw is not null || arg.Value is null)
        {
            return false;
        }

        var items = Elements(arg.Value).Select(Unwrap).ToList();
        var isBare = items.Any(i => i is VariableExpressionAst or MemberExpressionAst);
        var isQuoted = items.Any(i => i is ExpandableStringExpressionAst && Ps.IsOnlyVariable(Scalar(i)));
        return isBare && isQuoted ? null : isBare;
    }

    private static bool NeedsLiteralList(string item) => item.Length == 0 || item.AsSpan().ContainsAny(";\r\n") || item != item.Trim();

    /// <summary>
    /// The items of a list that only holds plain text, when a step has to keep them exactly as they are: [string[]] lists,
    /// as Packwright writes them for registry exports, and those with items that are empty or have semicolons or outer spaces.
    /// </summary>
    private static List<string>? TextList(ParsedArg? argument)
    {
        var value = Unwrap(argument?.Value);
        var isTyped = value is ConvertExpressionAst { Type.TypeName: var type } && type.FullName.ToLowerInvariant() is "string[]" or "system.string[]";
        var list = isTyped ? Unwrap(((ConvertExpressionAst)value!).Child) : value;
        if (list is not (ArrayLiteralAst or ArrayExpressionAst or StringConstantExpressionAst) || Elements(list).Select(Unwrap).ToList() is not { } items || !items.All(i => i is StringConstantExpressionAst))
        {
            return null;
        }

        var texts = items.Select(i => ScriptSyntax.Restore(((StringConstantExpressionAst)i!).Value)).ToList();

        // One empty text would look like no text at all in the field.
        return texts is not [""] && !texts.Any(t => t.Contains('\n') || t.Contains('\r')) && (isTyped || texts.Any(NeedsLiteralList)) ? texts : null;
    }

    private string? ArgText(ParsedCall call, string name) => call.Arg(name) is { } a ? TextOf(a) : null;

    private int? ArgInt(ParsedCall call, string name) => call.Arg(name) is { } a ? IntOf(a) : null;

    private bool SwitchOn(ParsedCall call, string name) => call.Arg(name) is { } a && SwitchOn(a);

    private bool TrySwitchOn(ParsedCall call, string name, out bool value)
    {
        if (call.Arg(name) is not { } arg)
        {
            value = false;
            return true;
        }

        if (BoolOf(arg) is { } parsed)
        {
            value = parsed;
            return true;
        }

        value = false;
        return false;
    }

    private bool SwitchOn(ParsedArg arg) => arg.Raw is not null ? arg.Raw.Equals("true", StringComparison.OrdinalIgnoreCase) : arg.Value is null || BoolValue(arg.Value) == true;

    private bool? BoolOf(ParsedArg arg) => arg.Raw is not null ? bool.TryParse(arg.Raw, out var b) ? b : null : arg.Value is null ? true : BoolValue(arg.Value);

    private string? TextOf(ParsedArg arg) => arg.Raw ?? (arg.Value is null ? null : Scalar(arg.Value));

    private int? IntOf(ParsedArg arg) => int.TryParse(TextOf(arg), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : null;

    private bool TryCountdownSeconds(ParsedCall call, out int? value, params string[] names)
    {
        foreach (var name in names)
        {
            if (call.Arg(name) is { } arg)
            {
                var parsed = SecondsOf(arg, allowBareInteger: true);
                if (parsed is null)
                {
                    value = null;
                    return false;
                }

                value = parsed;
                return true;
            }
        }

        value = null;
        return true;
    }

    private int? SecondsOf(ParsedArg arg, bool allowBareInteger = false)
    {
        static int? WholeSeconds(double totalSeconds) =>
            double.IsFinite(totalSeconds) && totalSeconds >= 0 && totalSeconds <= int.MaxValue && totalSeconds == Math.Truncate(totalSeconds)
                ? (int)totalSeconds
                : null;

        if (arg.Raw is not null)
        {
            if (int.TryParse(arg.Raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var r))
            {
                return r;
            }

            if (arg.Raw.Contains(':') && TimeSpan.TryParse(arg.Raw, CultureInfo.InvariantCulture, out var rawTs))
            {
                return WholeSeconds(rawTs.TotalSeconds);
            }

            return null;
        }

        if (arg.Value is null)
        {
            return null;
        }

        if (allowBareInteger && IntOf(arg) is { } integerSeconds)
        {
            return integerSeconds;
        }

        var unwrapped = Unwrap(arg.Value);
        if (unwrapped is InvokeMemberExpressionAst { Static: true, Expression: TypeExpressionAst type, Member: StringConstantExpressionAst member, Arguments.Count: 1 } invoke
            && type.TypeName.FullName.TrimStart('[').TrimEnd(']').Replace("System.", string.Empty, StringComparison.OrdinalIgnoreCase).Equals("TimeSpan", StringComparison.OrdinalIgnoreCase)
            && invoke.Arguments[0] is ConstantExpressionAst { Value: int or long or double } constant)
        {
            var n = Convert.ToDouble(constant.Value, CultureInfo.InvariantCulture);
            double? total = member.Value.ToLowerInvariant() switch
            {
                "fromseconds" => n,
                "fromminutes" => n * 60,
                "fromhours" => n * 3600,
                "fromdays" => n * 86400,
                "frommilliseconds" => n / 1000,
                _ => null,
            };
            return total is { } seconds ? WholeSeconds(seconds) : null;
        }

        if (arg.Value is ParenExpressionAst { Pipeline: PipelineAst { PipelineElements: [CommandAst tsCmd] } }
            && tsCmd.GetCommandName()?.Equals("New-TimeSpan", StringComparison.OrdinalIgnoreCase) == true
            && ParseCommand(tsCmd) is { Positional.Count: 0 } tsCall
            && tsCall.Args.Count > 0)
        {
            double total = 0;
            foreach (var a in tsCall.Args)
            {
                if (!double.TryParse(TextOf(a), NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
                {
                    return null;
                }

                switch (a.Name.ToLowerInvariant())
                {
                    case "days": total += num * 86400; break;
                    case "hours": total += num * 3600; break;
                    case "minutes": total += num * 60; break;
                    case "seconds": total += num; break;
                    default: return null;
                }
            }

            return WholeSeconds(total);
        }

        if (unwrapped is StringConstantExpressionAst { Value: var tsText }
            && tsText.Contains(':')
            && TimeSpan.TryParse(tsText, CultureInfo.InvariantCulture, out var parsedTs))
        {
            return WholeSeconds(parsedTs.TotalSeconds);
        }

        return null;
    }

    private static ExpressionAst? Unwrap(ExpressionAst? e)
    {
        while (e is ParenExpressionAst { Pipeline: PipelineAst p } && p.GetPureExpression() is { } inner)
        {
            e = inner;
        }

        return e;
    }

    private static IEnumerable<ExpressionAst> Elements(ExpressionAst value)
    {
        switch (Unwrap(value))
        {
            case ArrayLiteralAst array:
                foreach (var e in array.Elements)
                {
                    yield return e;
                }

                break;
            case ArrayExpressionAst arrayExpression:
                foreach (var statement in arrayExpression.SubExpression.Statements)
                {
                    if (ScriptImporter.PureExpression(statement) is { } inner)
                    {
                        foreach (var e in Elements(inner))
                        {
                            yield return e;
                        }
                    }
                    else
                    {
                        // Only the device knows what a command returns, so this is something that nobody can read as a value.
                        yield return arrayExpression;
                    }
                }

                break;
            case { } single:
                yield return single;
                break;
        }
    }

    private List<string>? ListOf(ExpressionAst value)
    {
        var items = new List<string>();
        foreach (var element in Elements(value))
        {
            if (Scalar(element) is not { } text)
            {
                return null;
            }

            items.Add(text);
        }

        return items;
    }


    private string? IntListText(ExpressionAst? value) => value is not null && ListOf(value) is { } list && list.All(v => int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) ? string.Join(", ", list) : null;

    private static bool? BoolValue(ExpressionAst value) => Unwrap(value) switch
    {
        VariableExpressionAst v when v.VariablePath.UserPath.Equals("true", StringComparison.OrdinalIgnoreCase) => true,
        VariableExpressionAst v when v.VariablePath.UserPath.Equals("false", StringComparison.OrdinalIgnoreCase) => false,
        ConstantExpressionAst { Value: int i } => i != 0,
        _ => null,
    };

    /// <summary>The value for a setting that never holds variables, such as the app's name.</summary>
    private string? PlainText(ExpressionAst value) => Scalar(value) is { } text ? Ps.UnescapeVariables(text) : null;

    /// <summary>The value of a literal, variable or simple member expression, written the way a user would type it into a field.</summary>
    private string? Scalar(ExpressionAst value)
    {
        var unwrapped = Unwrap(value);
        if (unwrapped is ExpandableStringExpressionAst expandable && !expandable.NestedExpressions.All(n => Ps.IsOnlyVariable(n.Extent.Text)))
        {
            return null;
        }

        string? text = unwrapped switch
        {
            // PowerShell never looks for variables in these, so a $ in a password has to stay one.
            StringConstantExpressionAst s => Ps.EscapeVariables(s.Value),
            ExpandableStringExpressionAst x => Psd1Reader.UnescapeExpandable(x, forField: true),
            ConstantExpressionAst c => Convert.ToString(c.Value, CultureInfo.InvariantCulture),
            UnaryExpressionAst { TokenKind: TokenKind.Minus } u when Unwrap(u.Child) is ConstantExpressionAst { Value: int or long or double } neg =>
                "-" + Convert.ToString(neg.Value, CultureInfo.InvariantCulture),
            UnaryExpressionAst { TokenKind: TokenKind.Plus } u when Unwrap(u.Child) is ConstantExpressionAst { Value: int or long or double } pos =>
                Convert.ToString(pos.Value, CultureInfo.InvariantCulture),
            VariableExpressionAst v when v.VariablePath.UserPath.ToLowerInvariant() is "true" or "false" or "null" => null,
            VariableExpressionAst v => v.VariablePath.UserPath.All(c => c is '_' or ':' || char.IsLetterOrDigit(c)) ? "$" + v.VariablePath.UserPath : $"${{{v.VariablePath.UserPath}}}",
            MemberExpressionAst { Static: false, Expression: VariableExpressionAst, Member: StringConstantExpressionAst } m when !m.Extent.Text.Contains('"') && !m.Extent.Text.Contains('\'') => $"$({m.Extent.Text})",
            _ => null,
        };

        text = text is null ? null : ScriptSyntax.Restore(text);
        return text is not null && IsV3 ? V3CommandMap.RenameVariablesInText(text) : text;
    }

    private string ScriptBlockBody(ScriptBlockExpressionAst block)
    {
        var extent = block.ScriptBlock.Extent;
        var inner = IsV3 ? RewriteV3(extent) : TextAt(extent);
        inner = inner.Trim();
        if (inner.StartsWith('{') && inner.EndsWith('}'))
        {
            inner = inner[1..^1];
        }

        var lines = inner.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').ToList();
        while (lines.Count > 0 && lines[0].Trim().Length == 0)
        {
            lines.RemoveAt(0);
        }

        var indent = lines.Where(l => l.Trim().Length > 0).Select(l => l.Length - l.TrimStart().Length).DefaultIfEmpty(0).Min();
        return string.Join('\n', lines.Select(l => l.Length >= indent ? l[indent..] : l.TrimStart())).Trim();
    }

    // ================================================================== helpers

    private static void SetIfValue(string? value, Action<string> set)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            set(value.Trim());
        }
    }

    private static DateTime? ParseDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string[] formats = ["yyyy-MM-dd", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ss", "MM/dd/yyyy", "dd/MM/yyyy", "M/d/yyyy", "d/M/yyyy", "dd.MM.yyyy", "yyyy/MM/dd"];
        if (DateTime.TryParseExact(text.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
        {
            return exact;
        }

        return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
    }

    private static Dictionary<string, List<StepDefinition>> BuildStepsByCommand()
    {
        var map = new Dictionary<string, List<StepDefinition>>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in StepCatalog.All)
        {
            if (definition.Command is null || (definition.Emit is not null && definition.Id is not ("set-reg" or "dialog-box" or "mount-wim" or "new-mst" or "ini-set-section")))
            {
                continue;
            }

            if (!map.TryGetValue(definition.Command, out var list))
            {
                map[definition.Command] = list = [];
            }

            list.Add(definition);
        }

        return map;
    }
}
