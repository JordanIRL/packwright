using System.Globalization;
using System.Management.Automation.Language;
using System.Text;
using Packwright.Core.Catalog;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Validation;

namespace Packwright.Core.Generation;

public sealed class ScriptGeneratorOptions
{
    /// <summary>The toolkit version the package ships with. Used for DeployAppScriptVersion and the module import.</summary>
    public string ToolkitVersion { get; init; } = DefaultToolkitVersion;

    public const string DefaultToolkitVersion = "4.1.8";

    /// <summary>PSAppDeployToolkit module GUID (stable across 4.x releases).</summary>
    public const string ModuleGuid = "8c3c366b-8606-4576-9f2d-4051144f7ca2";
}

/// <summary>
/// Generates Invoke-AppDeployToolkit.ps1 for PSAppDeployToolkit v4, following the structure of the
/// toolkit's own v4 template so that packages stay familiar to anyone who knows PSADT.
/// </summary>
public static class ScriptGenerator
{
    public static string Generate(PackageProject project, ScriptGeneratorOptions? options = null)
    {
        options ??= new ScriptGeneratorOptions();
        var w = new ScriptWriter();

        WriteHeader(w, project);
        WriteParamBlock(w, project);
        WriteVariables(w, project, options);

        if (RegistryTarget.Markers(project, DeploymentType.Install).Any())
        {
            foreach (var line in RegistryMarker.Function.Split('\n'))
            {
                w.Line(line.TrimEnd('\r'));
            }

            w.Line();
        }

        if (project.Upgrade.IsActive)
        {
            foreach (var line in UpgradeScript.Functions.Split('\n'))
            {
                w.Line(line.TrimEnd('\r'));
            }

            w.Line();
        }

        foreach (var helper in LiveProgress.HelperFunctionsFor(project))
        {
            foreach (var line in helper.Split('\n'))
            {
                w.Line(line.TrimEnd('\r'));
            }

            w.Line();
        }

        foreach (var type in Enum.GetValues<DeploymentType>())
        {
            WriteDeploymentFunction(w, project, type, options.ToolkitVersion);
            w.Line();
        }

        WriteInitialization(w, options);
        WriteInvocation(w);
        return w.ToString();
    }

    private static void WriteHeader(ScriptWriter w, PackageProject project)
    {
        var app = project.App;
        w.Line("<#");
        w.Line();
        w.Line(".SYNOPSIS");
        w.Line($"PSAppDeployToolkit - This script performs the installation or uninstallation of {HelpText(app.DisplayTitle.Length > 0 ? app.DisplayTitle : "an application")}.");
        w.Line();
        w.Line(".DESCRIPTION");
        w.Line("- The script is provided as a template to perform an install, uninstall, or repair of an application(s).");
        w.Line("- The script either performs an \"Install\", \"Uninstall\", or \"Repair\" deployment type.");
        w.Line("- The install deployment type is broken down into 3 main sections/phases: Pre-Install, Install, and Post-Install.");
        if (!string.IsNullOrWhiteSpace(app.Description))
        {
            w.Line();
            foreach (var line in app.Description.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
            {
                w.Line(HelpText(line));
            }
        }

        w.Line();
        w.Line("The script imports the PSAppDeployToolkit module which contains the logic and functions required to install or uninstall an application.");
        w.Line();
        w.Line(".PARAMETER DeploymentType");
        w.Line("The type of deployment to perform.");
        w.Line();
        w.Line(".PARAMETER DeployMode");
        w.Line("Specifies whether the installation should be run in Interactive (shows dialogs), Silent (no dialogs), NonInteractive (dialogs without prompts) mode, or Auto (shows dialogs if a user is logged on, device is not in the OOBE, and there's no running apps to close).");
        w.Line();
        w.Line("Silent mode is automatically set if it is detected that the process is not user interactive, no users are logged on, the device is in Autopilot mode, or there's specified processes to close that are currently running.");
        w.Line();
        w.Line(".PARAMETER SuppressRebootPassThru");
        w.Line("Suppresses the 3010 return code (requires restart) from being passed back to the parent process (e.g. SCCM) if detected from an installation. If 3010 is passed back to SCCM, a reboot prompt will be triggered.");
        w.Line();
        w.Line(".PARAMETER TerminalServerMode");
        w.Line("Changes to \"user install mode\" and back to \"user execute mode\" for installing/uninstalling applications for Remote Desktop Session Hosts/Citrix servers.");
        w.Line();
        w.Line(".PARAMETER DisableLogging");
        w.Line("Disables logging to file for the script.");
        w.Line();
        w.Line(".EXAMPLE");
        w.Line("powershell.exe -File Invoke-AppDeployToolkit.ps1");
        w.Line();
        w.Line(".EXAMPLE");
        w.Line("powershell.exe -File Invoke-AppDeployToolkit.ps1 -DeployMode Silent");
        w.Line();
        w.Line(".EXAMPLE");
        w.Line("powershell.exe -File Invoke-AppDeployToolkit.ps1 -DeploymentType Uninstall");
        w.Line();
        w.Line(".EXAMPLE");
        w.Line("Invoke-AppDeployToolkit.exe -DeploymentType Install -DeployMode Silent");
        w.Line();
        w.Line(".INPUTS");
        w.Line("None. You cannot pipe objects to this script.");
        w.Line();
        w.Line(".OUTPUTS");
        w.Line("None. This script does not generate any output.");
        w.Line();
        w.Line(".NOTES");
        w.Line("Toolkit Exit Code Ranges:");
        w.Line("- 60000 - 68999: Reserved for built-in exit codes in Invoke-AppDeployToolkit.ps1, and Invoke-AppDeployToolkit.exe");
        w.Line("- 69000 - 69999: Recommended for user customized exit codes in Invoke-AppDeployToolkit.ps1");
        w.Line("- 70000 - 79999: Recommended for user customized exit codes in PSAppDeployToolkit.Extensions module.");

        // The project's notes are for the people who work on the package and stay out of the script every device runs.
        w.Line();
        w.Line(".LINK");
        w.Line("https://psappdeploytoolkit.com");
        w.Line();
        w.Line("#>");
        w.Line();
    }

    private static string HelpText(string text) => text.Replace("#>", "# >").TrimEnd();

    private static void WriteParamBlock(ScriptWriter w, PackageProject project)
    {
        w.Line("[CmdletBinding()]");
        w.Line("param");
        w.Line("(");
        w.Line("    # Default is 'Install'.");
        w.Line("    [Parameter(Mandatory = $false)]");
        w.Line("    [ValidateSet('Install', 'Uninstall', 'Repair')]");
        w.Line("    [System.String]$DeploymentType,");
        w.Line();
        w.Line("    # Default is 'Auto'. Don't hard-code this unless required.");
        w.Line("    [Parameter(Mandatory = $false)]");
        w.Line("    [ValidateSet('Auto', 'Interactive', 'NonInteractive', 'Silent')]");
        w.Line("    [System.String]$DeployMode,");
        w.Line();
        w.Line("    [Parameter(Mandatory = $false)]");
        w.Line("    [System.Management.Automation.SwitchParameter]$SuppressRebootPassThru,");
        w.Line();
        w.Line("    [Parameter(Mandatory = $false)]");
        w.Line(project.Toolkit.TerminalServerMode
            ? "    [System.Management.Automation.SwitchParameter]$TerminalServerMode = $true,"
            : "    [System.Management.Automation.SwitchParameter]$TerminalServerMode,");
        w.Line();
        w.Line("    [Parameter(Mandatory = $false)]");
        w.Line("    [System.Management.Automation.SwitchParameter]$DisableLogging");
        w.Line(")");
        w.Line();
        w.Line();
    }

    private static void WriteVariables(ScriptWriter w, PackageProject project, ScriptGeneratorOptions options)
    {
        var app = project.App;
        w.Mark("Variables", 0);
        w.Line();
        w.Line("$adtSession = @{");
        w.Line("    # App variables.");
        w.Line($"    AppVendor = {Ps.Literal(app.Vendor)}");
        w.Line($"    AppName = {Ps.Literal(app.Name)}");
        w.Line($"    AppVersion = {Ps.Literal(app.Version)}");
        w.Line($"    AppArch = {Ps.Literal(app.Architecture)}");
        w.Line($"    AppLang = {Ps.Literal(app.Language)}");
        w.Line($"    AppRevision = {Ps.Literal(app.Revision)}");
        w.Line($"    AppSuccessExitCodes = {Ps.ArrayLiteral(Ps.IntList(Ps.SplitCsv(app.SuccessExitCodes)))}");
        w.Line($"    AppRebootExitCodes = {Ps.ArrayLiteral(Ps.IntList(Ps.SplitCsv(app.RebootExitCodes)))}");
        w.Line($"    AppProcessesToClose = {ProcessesLiteral(project.Experience.ProcessesToClose)}");
        w.Line($"    AppScriptVersion = {Ps.Literal(Version.TryParse(app.ScriptVersion, out _) ? app.ScriptVersion : "1.0.0")}");
        w.Line($"    AppScriptDate = {Ps.Literal(app.ScriptDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))}");
        w.Line($"    AppScriptAuthor = {Ps.Literal(app.ScriptAuthor)}");
        w.Line($"    RequireAdmin = {(app.RequireAdmin ? "$true" : "$false")}");
        var tk = project.Toolkit;
        if (tk.NoSessionDetection)
        {
            w.Line("    NoSessionDetection = $true");
        }

        if (tk.NoOobeDetection)
        {
            w.Line("    NoOobeDetection = $true");
        }

        if (tk.NoProcessDetection || (IsV42OrLater(options.ToolkitVersion) && NeedsNoProcessDetection(project)))
        {
            w.Line("    NoProcessDetection = $true");
        }

        if (!string.IsNullOrWhiteSpace(tk.CustomLogName))
        {
            w.Line($"    LogName = {Ps.Literal(tk.CustomLogName.Trim())}");
        }

        w.Line();
        w.Line("    # Install Titles (Only set here to override defaults set by the toolkit).");
        w.Line($"    InstallName = {Ps.Literal(app.InstallName)}");
        w.Line($"    InstallTitle = {Ps.Literal(app.EffectiveInstallTitle)}");
        w.Line();
        w.Line("    # Script variables.");
        w.Line("    DeployAppScriptFriendlyName = $MyInvocation.MyCommand.Name");
        w.Line("    DeployAppScriptParameters = $PSBoundParameters");
        w.Line($"    DeployAppScriptVersion = {Ps.SingleQuote(ToolkitLibrary.CoreVersionText(options.ToolkitVersion))}");
        w.Line("}");
        w.Line();
    }

    private static bool IsV42OrLater(string toolkitVersion) =>
        ToolkitLibrary.ParseCoreVersion(toolkitVersion) >= new Version(4, 2, 0, 0);

    /// <summary>
    /// From PSAppDeployToolkit 4.2, DeployMode = Auto switches to Silent when AppProcessesToClose is empty unless
    /// NoProcessDetection is set. Enable it when the package configures interactive UI, in its settings or its steps, so
    /// progress and prompts still show for logged-on users outside OOBE/Autopilot.
    /// A restart prompt that may also restart a silent deployment needs it even with apps to close: when none of them is open,
    /// going silent would restart the device without asking the person using it.
    /// </summary>
    private static bool NeedsNoProcessDetection(PackageProject project)
    {
        var ux = project.Experience;
        if (Enum.GetValues<DeploymentType>().Select(ux.GetWelcome).Any(w => w.Mode == WelcomeMode.Always && !w.Silent))
        {
            return true;
        }

        if (ux.RestartPrompt is { Enabled: true, SilentRestart: true }
            || project.AllSteps().Any(s => s.Step is { Enabled: true, Type: "restart-prompt" } && s.Step.GetBool("SilentRestart")))
        {
            return true;
        }

        if (ux.ProcessesToClose.Any(p => !string.IsNullOrWhiteSpace(p.Name)))
        {
            return false;
        }

        return Enum.GetValues<DeploymentType>().Any(t => ux.GetProgress(t).Enabled)
            || (ux.CompletionPrompt.Enabled && !string.IsNullOrWhiteSpace(ux.CompletionPrompt.Message))
            || ux.RestartPrompt.Enabled
            || project.AllSteps().Any(s => s.Step.Enabled && ShowsSomething(s.Step));
    }

    /// <summary>True for a step with a dialog or notification, which the toolkit leaves out of a silent deployment.</summary>
    private static bool ShowsSomething(Step step)
    {
        if (step.Type != "custom")
        {
            return StepCatalog.Find(step.Type)?.Command is { } command && IsDialogCommand(command);
        }

        var script = step.Get("Script");
        return script.Contains("Show-ADT", StringComparison.OrdinalIgnoreCase)
            && ScriptSyntax.Parse(script).Tree.Find(
                a => a is CommandAst call && call.GetCommandName() is { } name && IsDialogCommand(ScriptAnalyzer.NormalizeCommandName(name, out _)),
                searchNestedScriptBlocks: true) is not null;
    }

    /// <summary>Every toolkit command that shows something starts with this. The help console isn't part of a deployment.</summary>
    private static bool IsDialogCommand(string command) =>
        command.StartsWith("Show-ADT", StringComparison.OrdinalIgnoreCase)
        && !command.Equals("Show-ADTHelpConsole", StringComparison.OrdinalIgnoreCase);

    public static string ProcessesLiteral(IEnumerable<ProcessToClose> processes)
    {
        var items = processes
            .Where(p => !string.IsNullOrWhiteSpace(p.Name))
            .Select(p =>
            {
                var name = Ps.Literal(NormalizeProcessName(p.Name));
                return string.IsNullOrWhiteSpace(p.Description)
                    ? $"@{{ Name = {name} }}"
                    : $"@{{ Name = {name}; Description = {Ps.Literal(p.Description.Trim())} }}";
            })
            .ToList();
        return items.Count == 0 ? "@()" : $"@({string.Join(", ", items)})";
    }

    public static string NormalizeProcessName(string name)
    {
        var n = name.Trim();
        return n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n;
    }

    private static string PhaseLabel(DeploymentType type, Phase phase) => (type, phase) switch
    {
        (DeploymentType.Install, Phase.Pre) => "Pre-Install",
        (DeploymentType.Install, Phase.Main) => "Install",
        (DeploymentType.Install, Phase.Post) => "Post-Install",
        (DeploymentType.Uninstall, Phase.Pre) => "Pre-Uninstall",
        (DeploymentType.Uninstall, Phase.Main) => "Uninstall",
        (DeploymentType.Uninstall, Phase.Post) => "Post-Uninstallation",
        (DeploymentType.Repair, Phase.Pre) => "Pre-Repair",
        (DeploymentType.Repair, Phase.Main) => "Repair",
        _ => "Post-Repair",
    };

    private static string Placeholder(DeploymentType type, Phase phase) => (type, phase) switch
    {
        (DeploymentType.Install, Phase.Pre) => "## <Perform Pre-Installation tasks here>",
        (DeploymentType.Install, Phase.Main) => "## <Perform Installation tasks here>",
        (DeploymentType.Install, Phase.Post) => "## <Perform Post-Installation tasks here>",
        (DeploymentType.Uninstall, Phase.Pre) => "## <Perform Pre-Uninstallation tasks here>",
        (DeploymentType.Uninstall, Phase.Main) => "## <Perform Uninstallation tasks here>",
        (DeploymentType.Uninstall, Phase.Post) => "## <Perform Post-Uninstallation tasks here>",
        (DeploymentType.Repair, Phase.Pre) => "## <Perform Pre-Repair tasks here>",
        (DeploymentType.Repair, Phase.Main) => "## <Perform Repair tasks here>",
        _ => "## <Perform Post-Repair tasks here>",
    };

    private static void WriteDeploymentFunction(ScriptWriter w, PackageProject project, DeploymentType type, string toolkitVersion)
    {
        var flow = project.GetFlow(type);
        var progress = project.Experience.GetProgress(type);
        var plan = LiveProgress.PlanFor(project, type);
        var upgrade = type == DeploymentType.Install && project.Upgrade.IsActive ? UpgradePlan.For(project) : null;
        var postMarkers = RegistryTarget.Markers(project, type).ToList();
        var lastWorkWasMsi = false;
        w.Line($"function {type}-ADTDeployment");
        w.Line("{");
        w.Line("    [CmdletBinding()]");
        w.Line("    param");
        w.Line("    (");
        w.Line("    )");
        w.Line();

        foreach (var phase in Enum.GetValues<Phase>())
        {
            w.Mark(PhaseLabel(type, phase), 1);
            w.Line(phase switch
            {
                Phase.Pre => "    $adtSession.InstallPhase = \"Pre-$($adtSession.DeploymentType)\"",
                Phase.Main => "    $adtSession.InstallPhase = $adtSession.DeploymentType",
                _ => "    $adtSession.InstallPhase = \"Post-$($adtSession.DeploymentType)\"",
            });
            w.Line();

            var wroteSomething = false;
            if (phase == Phase.Pre)
            {
                if (upgrade is not null)
                {
                    WriteLines(w, UpgradeScript.CheckLines(project, upgrade));
                }

                wroteSomething |= upgrade is not null;
                wroteSomething |= WriteWelcome(w, project, type);
                wroteSomething |= WriteProgress(w, progress, plan);
            }

            var removesApps = phase == Phase.Pre && upgrade is { RemovesApps: true };
            var enabledSteps = flow.Get(phase).Where(s => s.Enabled).ToList();
            var phaseHasWork = removesApps || enabledSteps.Any(s => !LiveProgress.IsManualProgressStep(s))
                || (phase == Phase.Post && postMarkers.Count > 0);
            if (plan.UsesStages && phaseHasWork)
            {
                WriteProgressUpdate(w, progress, percent: null, stageMessage: LiveProgress.PhaseStageMessage(type, phase));
                wroteSomething = true;
            }

            if (removesApps)
            {
                WriteLines(w, UpgradeScript.RemoveLines(project, upgrade!));
            }

            foreach (var step in enabledSteps)
            {
                if (plan.UsesPercentage && LiveProgress.IsLiveMsiStep(step))
                {
                    var (start, end) = plan.StepRanges[step];
                    var extra = LiveWrapperParams(progress, step, start, end);
                    foreach (var line in StepEmitter.Emit(step, commandOverride: "Invoke-PackwrightMsi", extraParameters: extra))
                    {
                        w.Line(line.Length == 0 ? string.Empty : "    " + line);
                    }

                    lastWorkWasMsi = true;
                }
                else if (plan.UsesProcessTimer && LiveProgress.IsLiveProcessStep(step))
                {
                    int? stepPercent = null;
                    if (plan.UsesStepPercentages && plan.StepRanges.TryGetValue(step, out var range))
                    {
                        stepPercent = range.Start;
                        WriteProgressUpdate(w, progress, percent: range.Start, stageMessage: null);
                    }

                    var stageOverride = plan.UsesStages && phase != Phase.Main ? LiveProgress.PhaseStageMessage(type, phase) : null;
                    var extra = LiveWrapperParams(progress, step, progressPercent: stepPercent, stageMessage: stageOverride);
                    foreach (var line in StepEmitter.Emit(step, commandOverride: "Invoke-PackwrightProcess", extraParameters: extra))
                    {
                        w.Line(line.Length == 0 ? string.Empty : "    " + line);
                    }

                    lastWorkWasMsi = false;
                }
                else
                {
                    if (plan.UsesStepPercentages && plan.StepRanges.TryGetValue(step, out var range))
                    {
                        WriteProgressUpdate(w, progress, percent: range.Start, stageMessage: null);
                    }

                    foreach (var line in StepEmitter.Emit(step))
                    {
                        w.Line(line.Length == 0 ? string.Empty : "    " + line);
                    }

                    if (!LiveProgress.IsManualProgressStep(step))
                    {
                        lastWorkWasMsi = false;
                    }
                }

                w.Line();
                wroteSomething = true;
            }

            if (phase == Phase.Post)
            {
                if (postMarkers.Count > 0 && plan.UsesStepPercentages && plan.PostMarkerStart is { } markerStart)
                {
                    WriteProgressUpdate(w, progress, percent: markerStart, stageMessage: null);
                }

                foreach (var rule in postMarkers)
                {
                    w.Line("    ## Registry entry managed on the Detection page.");
                    w.Line(RegistryTarget.CheckMarker(project, rule) is { } problem
                        ? "    throw " + Ps.Literal(problem)
                        : "    " + RegistryMarker.Command(rule, type));
                    w.Line();
                    wroteSomething = true;
                    lastWorkWasMsi = false;
                }

                if (plan.UsesStepPercentages && !lastWorkWasMsi)
                {
                    WriteProgressUpdate(w, progress, percent: 100, stageMessage: null);
                    wroteSomething = true;
                }
            }

            if (phase == Phase.Post && type == DeploymentType.Install)
            {
                wroteSomething |= WriteCompletion(w, project.Experience, toolkitVersion);
            }

            if (!wroteSomething)
            {
                w.Line("    " + Placeholder(type, phase));
                w.Line();
            }

            if (phase != Phase.Post)
            {
                w.Line();
            }
        }

        w.TrimTrailingBlankLines();
        w.Line("}");
    }

    private static void WriteLines(ScriptWriter w, IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            w.Line("    " + line);
        }

        w.Line();
    }

    private static List<(string Name, string Value)> LiveWrapperParams(
        ProgressOptions progress,
        Step step,
        int? progressStart = null,
        int? progressEnd = null,
        int? progressPercent = null,
        string? stageMessage = null)
    {
        var inv = CultureInfo.InvariantCulture;
        var extra = new List<(string, string)>();
        if (progressStart is { } start && start != 0)
        {
            extra.Add(("ProgressStart", start.ToString(inv)));
        }

        if (progressEnd is { } end && end != 100)
        {
            extra.Add(("ProgressEnd", end.ToString(inv)));
        }

        if (progressPercent is { } percent)
        {
            extra.Add(("ProgressPercent", percent.ToString(inv)));
        }

        var message = !string.IsNullOrWhiteSpace(stageMessage) ? stageMessage : progress.StatusMessage;
        if (!string.IsNullOrWhiteSpace(message))
        {
            extra.Add(("ProgressMessage", Ps.Quote(message)));
        }

        if (!string.IsNullOrWhiteSpace(progress.StatusMessageDetail))
        {
            extra.Add(("ProgressDetail", Ps.Quote(progress.StatusMessageDetail)));
        }

        if (step.ContinueOnError || step.RetryCount > 0)
        {
            extra.Add(("ThrowOnFailure", string.Empty));
        }

        return extra;
    }

    private static void WriteProgressUpdate(ScriptWriter w, ProgressOptions progress, int? percent, string? stageMessage)
    {
        var p = new List<(string, string)>();
        if (percent is { } pct)
        {
            p.Add(("Percent", pct.ToString(CultureInfo.InvariantCulture)));
        }

        var message = !string.IsNullOrWhiteSpace(stageMessage) ? stageMessage : progress.StatusMessage;
        if (!string.IsNullOrWhiteSpace(message))
        {
            p.Add(("StatusMessage", Ps.Quote(message)));
        }

        if (!string.IsNullOrWhiteSpace(progress.StatusMessageDetail))
        {
            p.Add(("StatusMessageDetail", Ps.Quote(progress.StatusMessageDetail)));
        }

        w.Line("    ## Update progress.");
        foreach (var line in StepEmitter.FormatCall("Update-PackwrightProgress", p, "progressUpdate"))
        {
            w.Line("    " + line);
        }

        w.Line();
    }

    private static bool WriteWelcome(ScriptWriter w, PackageProject project, DeploymentType type)
    {
        var o = project.Experience.GetWelcome(type);
        if (o.Mode == WelcomeMode.Never)
        {
            return false;
        }

        var hasProcesses = project.Experience.ProcessesToClose.Any(p => !string.IsNullOrWhiteSpace(p.Name));
        if (o.Mode == WelcomeMode.WhenAppsToClose && !hasProcesses)
        {
            return false;
        }

        var parameters = WelcomeParameters(project, type);
        var describe = DescribeWelcome(o, hasProcesses);
        w.Line($"    ## {describe}");
        if (parameters.Count <= 2)
        {
            w.Line("    " + Catalog.StepCatalog.CommandLine("Show-ADTInstallationWelcome", parameters));
        }
        else
        {
            w.Line("    $saiwParams = @{");
            foreach (var (name, value) in parameters)
            {
                w.Line($"        {name} = {(value.Length == 0 ? "$true" : value)}");
            }

            w.Line("    }");
            w.Line("    Show-ADTInstallationWelcome @saiwParams");
        }

        w.Line();
        return true;
    }

    /// <summary>The parameters passed to Show-ADTInstallationWelcome for a deployment type.</summary>
    public static List<(string Name, string Value)> WelcomeParameters(PackageProject project, DeploymentType type)
    {
        var o = project.Experience.GetWelcome(type);
        var hasProcesses = project.Experience.ProcessesToClose.Any(p => !string.IsNullOrWhiteSpace(p.Name));
        var inv = CultureInfo.InvariantCulture;
        var p = new List<(string, string)>();
        if (hasProcesses)
        {
            p.Add(("CloseProcesses", "$adtSession.AppProcessesToClose"));
        }

        if (o.Silent)
        {
            p.Add(("Silent", string.Empty));
        }
        else
        {
            // The deferral options only go with a Defer button, and the dialog shows one countdown at most: the toolkit
            // has no parameter set for any other combination, so the call would fail when the package runs.
            var defers = false;
            if (o.AllowDeferOnlyWhenAppsOpen && hasProcesses)
            {
                p.Add(("AllowDeferCloseProcesses", string.Empty));
                defers = true;
            }
            else if (o.AllowDefer)
            {
                p.Add(("AllowDefer", string.Empty));
                defers = true;
            }

            if (defers)
            {
                if (o.DeferTimes is > 0)
                {
                    p.Add(("DeferTimes", o.DeferTimes.Value.ToString(inv)));
                }

                if (o.DeferDays is > 0)
                {
                    p.Add(("DeferDays", Ps.Number(o.DeferDays.Value)));
                }

                if (o.DeferDeadline is { } deadline)
                {
                    p.Add(("DeferDeadline", Ps.SingleQuote(deadline.ToString("yyyy-MM-dd HH:mm:ss", inv))));
                }

                if (o.DeferRunIntervalMinutes is > 0)
                {
                    p.Add(("DeferRunInterval", Ps.TimeSpanFromMinutes(o.DeferRunIntervalMinutes.Value)));
                }
            }

            if (WelcomeCountdown(o, hasProcesses) is { } countdown)
            {
                p.Add((countdown.Parameter, countdown.Seconds.ToString(inv)));
            }

            if (hasProcesses)
            {
                if (o.PromptToSave)
                {
                    p.Add(("PromptToSave", string.Empty));
                }

                if (o.HideCloseButton)
                {
                    p.Add(("HideCloseButton", string.Empty));
                }
            }

            if (o.PersistPrompt)
            {
                p.Add(("PersistPrompt", string.Empty));
            }

            if (hasProcesses && o.ContinueOnProcessClosure && !o.AllowDeferOnlyWhenAppsOpen)
            {
                p.Add(("ContinueOnProcessClosure", string.Empty));
            }

            if (o.MinimizeWindows)
            {
                p.Add(("MinimizeWindows", string.Empty));
            }

            if (o.AllowMinimize)
            {
                p.Add(("AllowMinimize", string.Empty));
            }

            if (o.NotTopMost)
            {
                p.Add(("NotTopMost", string.Empty));
            }

            if (o.AllowMove)
            {
                p.Add(("AllowMove", string.Empty));
            }

            if (!string.IsNullOrWhiteSpace(o.WindowLocation))
            {
                p.Add(("WindowLocation", Ps.SingleQuote(o.WindowLocation)));
            }

            if (!string.IsNullOrWhiteSpace(project.Experience.WelcomeCustomMessage))
            {
                p.Add(("CustomText", string.Empty));
            }
        }

        if (hasProcesses && o.BlockExecution)
        {
            p.Add(("BlockExecution", string.Empty));
        }

        if (o.CheckDiskSpace)
        {
            p.Add(("CheckDiskSpace", string.Empty));
            if (o.RequiredDiskSpaceMB is > 0)
            {
                p.Add(("RequiredDiskSpace", o.RequiredDiskSpaceMB.Value.ToString(inv)));
            }
        }

        return p;
    }

    /// <summary>
    /// The one countdown the welcome dialog shows, as the parameter that sets it and its seconds. The dialog can show
    /// only one: closing apps without deferrals wins over closing apps, which wins over continuing on its own.
    /// </summary>
    public static (string Parameter, int Seconds)? WelcomeCountdown(WelcomeOptions o, bool hasProcesses)
    {
        if (o.Silent)
        {
            return null;
        }

        if (hasProcesses && o.ForceCloseProcessesCountdown is > 0)
        {
            return ("ForceCloseProcessesCountdown", o.ForceCloseProcessesCountdown.Value);
        }

        if (hasProcesses && o.CloseProcessesCountdown is > 0)
        {
            return ("CloseProcessesCountdown", o.CloseProcessesCountdown.Value);
        }

        var defers = (o.AllowDeferOnlyWhenAppsOpen && hasProcesses) || o.AllowDefer;
        return defers && o.ForceCountdown is > 0 ? ("ForceCountdown", o.ForceCountdown.Value) : null;
    }

    private static string DescribeWelcome(WelcomeOptions o, bool hasProcesses)
    {
        var parts = new List<string> { "Show Welcome Message" };
        if (hasProcesses)
        {
            parts.Add(o.Silent ? "close processes without prompting" : "close processes if specified");
        }

        if (!o.Silent && (o.AllowDefer || (o.AllowDeferOnlyWhenAppsOpen && hasProcesses)))
        {
            parts.Add(o.DeferTimes is > 0 ? $"allow up to {o.DeferTimes} deferrals" : "allow deferral");
        }

        if (o.CheckDiskSpace)
        {
            parts.Add("verify there is enough disk space to complete the install");
        }

        if (o.PersistPrompt && !o.Silent)
        {
            parts.Add("persist the prompt");
        }

        return parts.Count == 1 ? parts[0] + "." : $"{parts[0]}, {string.Join(", ", parts.Skip(1).Take(parts.Count - 2))}{(parts.Count > 2 ? ", and " : string.Empty)}{parts[^1]}.";
    }

    private static bool WriteProgress(ScriptWriter w, ProgressOptions progress, LiveProgressPlan plan)
    {
        if (!progress.Enabled)
        {
            return false;
        }

        var p = new List<(string, string)>();
        if (!string.IsNullOrWhiteSpace(progress.StatusMessage))
        {
            p.Add(("StatusMessage", Ps.Quote(progress.StatusMessage)));
        }

        if (!string.IsNullOrWhiteSpace(progress.StatusMessageDetail))
        {
            p.Add(("StatusMessageDetail", Ps.Quote(progress.StatusMessageDetail)));
        }

        if (plan.UsesPercentage)
        {
            p.Add(("StatusBarPercentage", "0"));
        }

        if (!string.IsNullOrWhiteSpace(progress.WindowLocation))
        {
            p.Add(("WindowLocation", Ps.SingleQuote(progress.WindowLocation)));
        }

        if (progress.NotTopMost)
        {
            p.Add(("NotTopMost", string.Empty));
        }

        if (progress.AllowMove)
        {
            p.Add(("AllowMove", string.Empty));
        }

        w.Line(p.Count == 0 ? "    ## Show Progress Message (with the default message)." : "    ## Show Progress Message.");
        foreach (var line in StepEmitter.FormatCall("Show-ADTInstallationProgress", p, "progressParams"))
        {
            w.Line("    " + line);
        }

        w.Line();
        return true;
    }

    private static bool WriteCompletion(ScriptWriter w, UserExperience ux, string toolkitVersion)
    {
        var wrote = false;
        if (ux.CompletionPrompt.Enabled && !string.IsNullOrWhiteSpace(ux.CompletionPrompt.Message))
        {
            var p = new List<(string, string)>
            {
                ("Message", Ps.QuoteMessage(ux.CompletionPrompt.Message.Replace("\r\n", "\n"))),
                ("ButtonRightText", Ps.Literal(string.IsNullOrWhiteSpace(ux.CompletionPrompt.ButtonText) ? "OK" : ux.CompletionPrompt.ButtonText)),
            };
            if (ux.CompletionPrompt.NoWait)
            {
                p.Add(("NoWait", string.Empty));
            }

            w.Line("    ## Display a message at the end of the install.");
            foreach (var line in StepEmitter.FormatCall("Show-ADTInstallationPrompt", p, "promptParams"))
            {
                w.Line("    " + line);
            }

            w.Line();
            wrote = true;
        }

        if (ux.RestartPrompt.Enabled)
        {
            w.Line("    ## Prompt the user to restart the device.");
            foreach (var line in RestartPromptLines(ux.RestartPrompt, toolkitVersion))
            {
                w.Line("    " + line);
            }

            w.Line();
            wrote = true;
        }

        return wrote;
    }

    /// <summary>
    /// The parameters of the restart prompt call. On PSADT 4.1, a silent restart is a parameter set of its own, without the
    /// dialog's countdown, so it gets a second list. From 4.2 one call takes both, and it restarts by itself whenever the
    /// deployment can't show the dialog: in silent and non-interactive mode, and when nobody is signed in.
    /// </summary>
    public static (List<(string Name, string Value)> Dialog, List<(string Name, string Value)>? Silent) RestartPromptParameters(RestartPromptOptions r, string toolkitVersion)
    {
        var inv = CultureInfo.InvariantCulture;
        var dialog = new List<(string, string)>();
        if (r.NoCountdown)
        {
            dialog.Add(("NoCountdown", string.Empty));
        }
        else
        {
            if (r.CountdownSeconds is > 0)
            {
                dialog.Add(("CountdownSeconds", r.CountdownSeconds.Value.ToString(inv)));
            }

            if (r.CountdownNoHideSeconds is > 0)
            {
                dialog.Add(("CountdownNoHideSeconds", r.CountdownNoHideSeconds.Value.ToString(inv)));
            }
        }

        if (r.AllowCancel)
        {
            dialog.Add(("AllowCancel", string.Empty));
        }

        if (r.NoForceCloseApps)
        {
            dialog.Add(("NoForceCloseApps", string.Empty));
        }

        if (r.PersistPrompt)
        {
            dialog.Add(("PersistPrompt", string.Empty));
        }

        if (!string.IsNullOrWhiteSpace(r.ShutdownReasonText))
        {
            dialog.Add(("ShutdownReasonText", Ps.Quote(r.ShutdownReasonText.Trim())));
        }

        if (!r.SilentRestart)
        {
            return (dialog, null);
        }

        var silent = new List<(string, string)> { ("SilentRestart", string.Empty) };
        if (r.SilentCountdownSeconds is > 0)
        {
            silent.Add(("SilentCountdownSeconds", r.SilentCountdownSeconds.Value.ToString(inv)));
        }

        if (IsV42OrLater(toolkitVersion))
        {
            return ([.. dialog, .. silent], null);
        }

        if (r.NoForceCloseApps)
        {
            silent.Add(("NoForceCloseApps", string.Empty));
        }

        if (!string.IsNullOrWhiteSpace(r.ShutdownReasonText))
        {
            silent.Add(("ShutdownReasonText", Ps.Quote(r.ShutdownReasonText.Trim())));
        }

        return (dialog, silent);
    }

    /// <summary>
    /// The restart prompt call. On PSADT 4.1, a package that restarts silently and shows a countdown otherwise needs one
    /// call for each case.
    /// </summary>
    public static IReadOnlyList<string> RestartPromptLines(RestartPromptOptions r, string toolkitVersion)
    {
        var (dialog, silent) = RestartPromptParameters(r, toolkitVersion);
        var shownLines = StepEmitter.FormatCall("Show-ADTInstallationRestartPrompt", dialog, "restartParams");
        if (silent is null)
        {
            return shownLines;
        }

        var silentLines = StepEmitter.FormatCall("Show-ADTInstallationRestartPrompt", silent, "restartParams");
        if (dialog.Count == 0)
        {
            return silentLines;
        }

        return
        [
            "if ($adtSession.IsSilent())",
            "{",
            .. Ps.Indent(silentLines),
            "}",
            "else",
            "{",
            .. Ps.Indent(shownLines),
            "}",
        ];
    }

    private static void WriteInitialization(ScriptWriter w, ScriptGeneratorOptions options)
    {
        var version = ToolkitLibrary.CoreVersionText(options.ToolkitVersion);
        w.Line();
        w.Mark("Initialization", 0);
        w.Line();
        w.Line("# Set strict error handling across entire operation.");
        w.Line("$ErrorActionPreference = [System.Management.Automation.ActionPreference]::Stop");
        w.Line("$ProgressPreference = [System.Management.Automation.ActionPreference]::SilentlyContinue");
        w.Line("Set-StrictMode -Version 1");
        w.Line();
        w.Line("# Import the module and instantiate a new session.");
        w.Line("try");
        w.Line("{");
        w.Line("    # Import the module locally if available, otherwise try to find it from PSModulePath.");
        w.Line("    if (Test-Path -LiteralPath \"$PSScriptRoot\\PSAppDeployToolkit\\PSAppDeployToolkit.psd1\" -PathType Leaf)");
        w.Line("    {");
        w.Line("        Get-ChildItem -LiteralPath \"$PSScriptRoot\\PSAppDeployToolkit\" -Recurse -File | Unblock-File -ErrorAction Ignore");
        w.Line($"        Import-Module -FullyQualifiedName @{{ ModuleName = [System.Management.Automation.WildcardPattern]::Escape(\"$PSScriptRoot\\PSAppDeployToolkit\\PSAppDeployToolkit.psd1\"); Guid = '{ScriptGeneratorOptions.ModuleGuid}'; ModuleVersion = '{version}' }} -Force");
        w.Line("    }");
        w.Line("    else");
        w.Line("    {");
        w.Line($"        Import-Module -FullyQualifiedName @{{ ModuleName = 'PSAppDeployToolkit'; Guid = '{ScriptGeneratorOptions.ModuleGuid}'; ModuleVersion = '{version}' }} -Force");
        w.Line("    }");
        w.Line();
        w.Line("    # Open a new deployment session, replacing $adtSession with a DeploymentSession.");
        w.Line("    $iadtParams = Get-ADTBoundParametersAndDefaultValues -Invocation $MyInvocation");
        w.Line("    $adtSession = Remove-ADTHashtableNullOrEmptyValues -Hashtable $adtSession");
        w.Line("    $adtSession = Open-ADTSession @adtSession @iadtParams -PassThru");
        w.Line("}");
        w.Line("catch");
        w.Line("{");
        w.Line("    $Host.UI.WriteErrorLine((Out-String -InputObject $_ -Width ([System.Int32]::MaxValue)))");
        w.Line("    exit 60008");
        w.Line("}");
        w.Line();
        w.Line();
    }

    private static void WriteInvocation(ScriptWriter w)
    {
        w.Mark("Invocation", 0);
        w.Line();
        w.Line("# Commence the actual deployment operation.");
        w.Line("try");
        w.Line("{");
        w.Line("    # Import any found extensions before proceeding with the deployment.");
        w.Line("    Get-ChildItem -LiteralPath $PSScriptRoot -Directory | & {");
        w.Line("        process");
        w.Line("        {");
        w.Line("            if ($_.Name -match 'PSAppDeployToolkit\\..+$')");
        w.Line("            {");
        w.Line("                Get-ChildItem -LiteralPath $_.FullName -Recurse -File | Unblock-File -ErrorAction Ignore");
        w.Line("                $extManifest = Join-Path -Path $_.FullName -ChildPath \"$($_.Name).psd1\"");
        w.Line("                $extModule = if (Test-Path -LiteralPath $extManifest -PathType Leaf) { $extManifest } else { Join-Path -Path $_.FullName -ChildPath \"$($_.Name).psm1\" }");
        w.Line("                Import-Module -Name ([System.Management.Automation.WildcardPattern]::Escape($(if (Test-Path -LiteralPath $extModule -PathType Leaf) { $extModule } else { $_.FullName }))) -Force");
        w.Line("            }");
        w.Line("        }");
        w.Line("    }");
        w.Line();
        w.Line("    # Invoke the deployment and close out the session.");
        w.Line("    & \"$($adtSession.DeploymentType)-ADTDeployment\"");
        w.Line("    Close-ADTSession");
        w.Line("}");
        w.Line("catch");
        w.Line("{");
        w.Line("    # An unhandled error has been caught.");
        w.Line("    $mainErrorMessage = \"An unhandled error within [$($MyInvocation.MyCommand.Name)] has occurred.`n$(Resolve-ADTErrorRecord -ErrorRecord $_)\"");
        w.Line("    Write-ADTLogEntry -Message $mainErrorMessage -Severity 3");
        w.Line();
        w.Line("    ## Error details hidden from the user by default. Show a simple dialog with full stack trace:");
        w.Line("    # Show-ADTDialogBox -Text $mainErrorMessage -Icon Stop -NoWait");
        w.Line();
        w.Line("    ## Or, a themed dialog with basic error message:");
        w.Line("    # Show-ADTInstallationPrompt -Message \"$($adtSession.DeploymentType) failed at line $($_.InvocationInfo.ScriptLineNumber), char $($_.InvocationInfo.OffsetInLine):`n$($_.InvocationInfo.Line.Trim())`n`nMessage:`n$($_.Exception.Message)\" -ButtonRightText OK -NoWait");
        w.Line();
        w.Line("    Close-ADTSession -ExitCode 60001");
        w.Line("}");
    }

    private sealed class ScriptWriter
    {
        private readonly StringBuilder _sb = new();

        /// <summary>Text with a string over several lines holds line breaks of its own.</summary>
        public void Line(string text = "") => _sb.Append(text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Replace("\n", "\r\n")).Append("\r\n");

        public void Mark(string name, int indent)
        {
            var pad = new string(' ', indent * 4);
            Line($"{pad}##================================================");
            Line($"{pad}## MARK: {name}");
            Line($"{pad}##================================================");
        }

        public void TrimTrailingBlankLines()
        {
            while (_sb.Length >= 4 && _sb[^1] == '\n' && _sb[^2] == '\r' && _sb[^3] == '\n' && _sb[^4] == '\r')
            {
                _sb.Length -= 2;
            }
        }

        public override string ToString() => _sb.ToString();
    }
}
