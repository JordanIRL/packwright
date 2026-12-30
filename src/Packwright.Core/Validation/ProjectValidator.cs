using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;

namespace Packwright.Core.Validation;

public enum IssueSeverity
{
    Info,
    Warning,
    Error,
}

/// <summary>Where in the app an issue can be fixed.</summary>
public enum IssueArea
{
    Application,
    Files,
    Experience,
    Install,
    Uninstall,
    Repair,
    Upgrade,
    Detection,
    Intune,
    Toolkit,
    Script,
    Signing,
}

public sealed record ValidationIssue(IssueSeverity Severity, IssueArea Area, string Message, Step? Step = null, object? Target = null)
{
    /// <summary>True for a mistake in the PowerShell typed into the step. The editor for it points these out itself.</summary>
    public bool IsInScript { get; init; }

    /// <summary>The change that solves this, when Packwright can make it. It's only made when the person chooses it.</summary>
    public IssueFix? Fix { get; init; }
}

/// <summary>A change that solves an issue.</summary>
/// <param name="Label">What the button for it says.</param>
/// <param name="Done">What to say once it's made.</param>
/// <param name="Apply">Makes the change in the open project, to the step the issue is about when there is one.</param>
public sealed record IssueFix(string Label, string Done, Action<PackageProject, Step?> Apply)
{
    /// <summary>True when the installer has to be read again instead, which the app does in the background.</summary>
    public bool ReadsInstaller { get; init; }
}

/// <summary>Checks a project for problems before it is built.</summary>
public static partial class ProjectValidator
{
    private static readonly RecentResults<(string Detect, string Remediate, string Publish), IReadOnlyList<ValidationIssue>> RecentRemediation = new(capacity: 8, maxLength: 1_000_000);

    /// <summary>Remaps validation issues produced against a snapshot back to the live project's step and target instances.</summary>
    public static List<ValidationIssue> RemapIssues(IReadOnlyList<ValidationIssue> issues, PackageProject source, PackageProject target)
    {
        if (issues.Count == 0)
        {
            return [];
        }

        var sourceSteps = source.AllSteps().Select(s => s.Step).ToList();
        var targetSteps = target.AllSteps().Select(s => s.Step).ToList();
        var targetStepsById = new Dictionary<Guid, Step>(targetSteps.Count);
        var duplicateTargetIds = new HashSet<Guid>();
        foreach (var step in targetSteps)
        {
            if (!targetStepsById.TryAdd(step.Id, step))
            {
                duplicateTargetIds.Add(step.Id);
            }
        }

        var sourceIndexByRef = new Dictionary<Step, int>(sourceSteps.Count, ReferenceEqualityComparer.Instance);
        for (var i = 0; i < sourceSteps.Count; i++)
        {
            sourceIndexByRef.TryAdd(sourceSteps[i], i);
        }

        Step? RemapStep(Step? step)
        {
            if (step is null)
            {
                return null;
            }

            if (targetStepsById.TryGetValue(step.Id, out var byId))
            {
                if (!duplicateTargetIds.Contains(step.Id))
                {
                    return byId;
                }

                if (sourceIndexByRef.TryGetValue(step, out var index))
                {
                    if (index < targetSteps.Count && targetSteps[index].Id == step.Id)
                    {
                        return targetSteps[index];
                    }

                    var occurrence = 0;
                    for (var i = 0; i < index; i++)
                    {
                        if (sourceSteps[i].Id == step.Id)
                        {
                            occurrence++;
                        }
                    }

                    foreach (var candidate in targetSteps)
                    {
                        if (candidate.Id == step.Id && occurrence-- == 0)
                        {
                            return candidate;
                        }
                    }
                }

                return byId;
            }

            if (sourceIndexByRef.TryGetValue(step, out var positionalIndex) && positionalIndex < targetSteps.Count)
            {
                return targetSteps[positionalIndex];
            }

            return step;
        }

        static T MapByIndex<T>(IReadOnlyList<T> sourceItems, IReadOnlyList<T> targetItems, T item) where T : class
        {
            for (var i = 0; i < sourceItems.Count; i++)
            {
                if (ReferenceEquals(sourceItems[i], item))
                {
                    return i < targetItems.Count ? targetItems[i] : item;
                }
            }

            return item;
        }

        object? RemapTarget(object? value) => value switch
        {
            null => null,
            PackageFile file => MapByIndex(source.Files, target.Files, file),
            DetectionRule rule => MapByIndex(source.Detection.Rules, target.Detection.Rules, rule),
            LegacyApp app => MapByIndex(source.Upgrade.LegacyApps, target.Upgrade.LegacyApps, app),
            ProcessToClose process => MapByIndex(source.Experience.ProcessesToClose, target.Experience.ProcessesToClose, process),
            ToolkitOptions => target.Toolkit,
            _ => value,
        };

        var remapped = new List<ValidationIssue>(issues.Count);
        foreach (var issue in issues)
        {
            var mappedStep = RemapStep(issue.Step);
            var mappedTarget = RemapTarget(issue.Target);
            remapped.Add(ReferenceEquals(mappedStep, issue.Step) && ReferenceEquals(mappedTarget, issue.Target)
                ? issue
                : issue with { Step = mappedStep, Target = mappedTarget });
        }

        return remapped;
    }

    public static List<ValidationIssue> Validate(PackageProject project, bool checkFilesOnDisk = true, bool checkGeneratedScript = true, PsadtCommandCatalog? catalog = null, string? toolkitVersion = null, string? extensionLibraryRoot = null, IScriptSigner? signer = null)
    {
        var activeCatalog = catalog ?? PsadtCommandCatalog.Default;
        if (project.RemediationOnly)
        {
            return ValidateRemediation(project, activeCatalog, checkGeneratedScript, signer);
        }

        var version = string.IsNullOrWhiteSpace(toolkitVersion)
            ? (activeCatalog.IsFromToolkit ? activeCatalog.ToolkitVersion : ScriptGeneratorOptions.DefaultToolkitVersion)
            : toolkitVersion;
        var issues = new List<ValidationIssue>();
        ValidateApp(project, issues, checkFilesOnDisk, extensionLibraryRoot);
        ValidateFiles(project, issues, checkFilesOnDisk);
        ValidateExperience(project, issues, activeCatalog);
        ValidateSteps(project, issues, activeCatalog, checkFilesOnDisk, extensionLibraryRoot);
        UpgradeChecks.Validate(project, issues);
        EarlierProjectChecks.Validate(project, issues, checkFilesOnDisk);
        ValidateDetection(project, issues);
        ValidateIntune(project, issues, version);
        ValidateSigning(project, issues, signer);
        ValidateRemediationOutput(project, RemovalPlan.For(project), issues, checkScripts: checkGeneratedScript);

        if (checkGeneratedScript)
        {
            var script = ScriptSyntax.Parse(ScriptGenerator.Generate(project, new ScriptGeneratorOptions { ToolkitVersion = version }));
            foreach (var problem in script.Problems.Where(p => !p.IsWarning))
            {
                issues.Add(new ValidationIssue(IssueSeverity.Error, IssueArea.Script, $"Line {problem.Line}: {problem.Message}"));
            }

            ValidateVariables(project, script, issues);
        }

        return issues
            .OrderByDescending(i => i.Severity)
            .ThenBy(i => i.Area)
            .ToList();
    }

    /// <summary>Points out variables that would be left out of a value without a word.</summary>
    private static void ValidateVariables(PackageProject project, ParsedScript script, List<ValidationIssue> issues)
    {
        // Extensions and scripts that a step loads can set variables of their own.
        if (project.Toolkit.Extensions.Any(e => !string.IsNullOrWhiteSpace(e)))
        {
            return;
        }

        var allSteps = project.AllSteps().ToList();
        var setByType = new Dictionary<DeploymentType, HashSet<string>>();
        var dotSourcedTypes = allSteps
            .Where(s => s.Step is { Enabled: true, Type: "custom" } && ScriptVariables.RunsAnotherScript(s.Step.Get("Script")))
            .Select(s => s.Type)
            .ToHashSet();

        foreach (var (type, phase, step) in allSteps.Where(s => s.Step.Enabled && !dotSourcedTypes.Contains(s.Type) && StepCatalog.Find(s.Step.Type) is not null))
        {
            if (!step.Values.Values.Append(step.Condition.Value).Append(step.Condition.Value2).Any(Ps.ContainsVariable))
            {
                continue;
            }

            if (!setByType.TryGetValue(type, out var set))
            {
                set = ScriptVariables.SetByDeployment(script.Tree, type);
                setByType[type] = set;
            }

            if (ScriptVariables.FirstUnset(step, set) is { } name)
            {
                issues.Add(new(IssueSeverity.Warning, AreaOf(type),
                    $"{type} › {PhaseName(phase)}: nothing sets ${ScriptSyntax.Restore(name)}, so it will be empty. To use it as text, for example in a password, type a backtick before it: `${ScriptSyntax.Restore(name)}.", step));
            }
        }
    }

    internal static IssueArea AreaOf(DeploymentType type) => type switch
    {
        DeploymentType.Install => IssueArea.Install,
        DeploymentType.Uninstall => IssueArea.Uninstall,
        _ => IssueArea.Repair,
    };

    private static void ValidateSigning(PackageProject project, List<ValidationIssue> issues, IScriptSigner? signer)
    {
        if (project.Signing.Enabled && ScriptSigning.Problem(project.Signing, signer, DateTimeOffset.Now) is { } problem)
        {
            // Only a build needs the certificate. A package that's built and signed already can still be tested and published.
            issues.Add(ProjectFingerprint.BuiltWithCurrentSettings(project)
                ? new(IssueSeverity.Warning, IssueArea.Signing, problem + " You can still test and publish the build you have.")
                : new(IssueSeverity.Error, IssueArea.Signing, problem));
        }

        // Intune then refuses to run the script, so the app never counts as installed.
        if (!project.RemediationOnly && !SigningPlan.Includes(project, SigningGroup.DetectionScript)
            && project.Detection.Rules.FirstOrDefault(r => r.IsScriptBased) is { EnforceSignatureCheck: true } rule
            && !ScriptSigning.HasSignature(DetectionScriptGenerator.ForProject(project) ?? string.Empty))
        {
            issues.Add(new(IssueSeverity.Warning, IssueArea.Detection,
                "Intune is set to run only a signed detection script, but this one isn't signed. Sign it under Build & test → Script signing, or clear Require a signed script.", Target: rule));
        }
    }

    private static void ValidateApp(PackageProject project, List<ValidationIssue> issues, bool onDisk, string? extensionLibraryRoot)
    {
        var app = project.App;
        if (string.IsNullOrWhiteSpace(app.Name))
        {
            issues.Add(new(IssueSeverity.Error, IssueArea.Application, "Enter the app name."));
        }

        if (string.IsNullOrWhiteSpace(app.Vendor))
        {
            issues.Add(new(IssueSeverity.Warning, IssueArea.Application, "Enter the publisher for Intune and the toolkit dialogs."));
        }

        if (string.IsNullOrWhiteSpace(app.Version))
        {
            issues.Add(new(IssueSeverity.Warning, IssueArea.Application, "Add the application version."));
        }

        if (!string.IsNullOrWhiteSpace(app.IconPath))
        {
            var iconPath = project.ResolvePath(app.IconPath);
            if (!AppIcon.IsSupportedPath(iconPath))
            {
                issues.Add(new(IssueSeverity.Error, IssueArea.Application, "Choose a PNG or JPG image for the app icon."));
            }
            else if (onDisk && !File.Exists(iconPath))
            {
                issues.Add(new(IssueSeverity.Warning, IssueArea.Application, $"App icon {Path.GetFileName(iconPath)} can't be found at {iconPath}."));
            }
        }

        if (!string.IsNullOrWhiteSpace(app.DarkIconPath))
        {
            var darkPath = project.ResolvePath(app.DarkIconPath);
            if (!AppIcon.IsSupportedPath(darkPath))
            {
                issues.Add(new(IssueSeverity.Error, IssueArea.Experience, "Choose a PNG or JPG image for the dark mode logo."));
            }
            else if (onDisk && !File.Exists(darkPath))
            {
                issues.Add(new(IssueSeverity.Warning, IssueArea.Experience, $"Dark mode logo {Path.GetFileName(darkPath)} can't be found at {darkPath}."));
            }
        }

        if (!string.IsNullOrWhiteSpace(app.TaskbarIconPath))
        {
            var taskbarPath = project.ResolvePath(app.TaskbarIconPath);
            if (!AppIcon.IsSupportedTaskbarIconPath(taskbarPath))
            {
                issues.Add(new(IssueSeverity.Error, IssueArea.Experience, "Choose a PNG, JPG or ICO image for the taskbar icon."));
            }
            else if (onDisk && !File.Exists(taskbarPath))
            {
                issues.Add(new(IssueSeverity.Warning, IssueArea.Experience, $"Taskbar icon {Path.GetFileName(taskbarPath)} can't be found at {taskbarPath}."));
            }
        }

        foreach (var (label, value) in new[] { ("Success exit codes", app.SuccessExitCodes), ("Reboot exit codes", app.RebootExitCodes) })
        {
            if (Ps.SplitCsv(value).Any(v => !int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)))
            {
                issues.Add(new(IssueSeverity.Error, IssueArea.Application, $"Enter {label.ToLowerInvariant()} as whole numbers separated by commas under App details."));
            }
        }

        if (!string.IsNullOrWhiteSpace(project.Toolkit.CustomLogName))
        {
            var logName = project.Toolkit.CustomLogName.Trim();
            if (logName is "." or ".." || logName.IndexOfAny(['\\', '/', ':']) >= 0 || logName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                issues.Add(new(IssueSeverity.Error, IssueArea.Application,
                    $"Custom log name '{logName}' must be a file name such as Contoso.log, not a path.",
                    Target: project.Toolkit));
            }
        }

        if ((project.Toolkit.LogToSubfolder || project.Toolkit.LogToHierarchy)
            && ToolkitOptions.IsIntuneDiagnosticsLogPath(project.Toolkit.EffectiveLogPath))
        {
            issues.Add(new(IssueSeverity.Warning, IssueArea.Application,
                "Intune diagnostics only collects files directly in the log folder, not subfolders. Choose Single folder under Logging & toolkit so deployment logs are collected.",
                Target: project.Toolkit));
        }

        var seenExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in project.Toolkit.Extensions.Where(e => !string.IsNullOrWhiteSpace(e)))
        {
            if (onDisk)
            {
                var resolved = ExtensionLibrary.ResolvePath(entry, project.ProjectDirectory, extensionLibraryRoot);
                if (resolved is null)
                {
                    issues.Add(new(IssueSeverity.Error, IssueArea.Application,
                        $"PSADT extension '{entry}' can't be found. Re-add it in Settings or under Overview → Extensions.",
                        Target: "Extensions"));
                    continue;
                }

                if (ExtensionLibrary.ValidateFolder(resolved) is { } extError)
                {
                    issues.Add(new(IssueSeverity.Error, IssueArea.Application,
                        $"PSADT extension '{entry}': {extError}",
                        Target: "Extensions"));
                    continue;
                }

                var name = Path.GetFileName(resolved);
                if (!seenExtensions.Add(name))
                {
                    issues.Add(new(IssueSeverity.Error, IssueArea.Application,
                        $"PSADT extension '{name}' is added more than once.",
                        Target: "Extensions"));
                }
            }
            else
            {
                var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(entry.Trim()));
                if (!string.IsNullOrWhiteSpace(name) && !seenExtensions.Add(name))
                {
                    issues.Add(new(IssueSeverity.Error, IssueArea.Application,
                        $"PSADT extension '{name}' is added more than once.",
                        Target: "Extensions"));
                }
            }
        }
    }

    private static void ValidateFiles(PackageProject project, List<ValidationIssue> issues, bool onDisk)
    {
        foreach (var file in project.Files.Where(f => !PackageBuilder.IsValidTarget(f)))
        {
            issues.Add(new(IssueSeverity.Error, IssueArea.Files,
                $"Check the destination for {file.FileName}. Use a subfolder inside Files or SupportFiles, or leave it blank.", Target: file));
        }

        var validFiles = project.Files.Where(PackageBuilder.IsValidTarget).ToList();
        var duplicates = validFiles
            .GroupBy(f => (f.Folder, Normalized: PackageBuilder.NormalizeRelativeTarget(f).ToLowerInvariant()))
            .Where(g => g.Count() > 1);
        foreach (var dup in duplicates)
        {
            var last = dup.Last();
            issues.Add(new(IssueSeverity.Error, IssueArea.Files, $"{last.RelativeTarget} is added more than once to {dup.Key.Folder}.", Target: last));
        }

        var validTargets = validFiles
            .Select(f => (f.Folder, Target: PackageBuilder.NormalizeRelativeTarget(f), File: f))
            .ToList();
        foreach (var item in validTargets)
        {
            var blockingFile = validTargets.FirstOrDefault(other => !other.File.IsDirectory
                && other.Folder == item.Folder
                && item.Target.StartsWith(other.Target + "\\", StringComparison.OrdinalIgnoreCase));
            if (blockingFile.File is not null)
            {
                issues.Add(new(IssueSeverity.Error, IssueArea.Files,
                    $"{item.File.RelativeTarget} can't be placed inside {blockingFile.File.RelativeTarget} because {blockingFile.File.FileName} is a file, not a folder.",
                    Target: item.File));
            }
        }

        if (!onDisk)
        {
            return;
        }

        foreach (var file in project.Files)
        {
            var path = project.ResolvePath(file.SourcePath);
            if (!file.ExistsAt(path))
            {
                issues.Add(new(IssueSeverity.Error, IssueArea.Files, $"{file.FileName} can't be found at {path}.", Target: file));
            }
        }
    }

    /// <summary>Check that reconnecting a moved source keeps its package target and installer details.</summary>
    public static string? CheckRelocation(PackageFile file, string path)
    {
        if (!file.ExistsAt(path))
        {
            return $"Packwright can't find {file.FileName} at the selected location.";
        }

        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        if (!string.Equals(file.FileName, name, StringComparison.OrdinalIgnoreCase))
        {
            return $"Choose {file.FileName}. A different name would change the path used by the deployment steps.";
        }

        if (file.Analysis is { } original && !file.IsDirectory)
        {
            var candidate = InstallerAnalyzer.Analyze(path);
            if (!candidate.IsSameFileAs(original))
            {
                return $"This copy of {name} has different installer details. Choose the original file. For a new release of the main installer, choose Update installer on the Installer page.";
            }
        }

        return null;
    }

    private static void ValidateExperience(PackageProject project, List<ValidationIssue> issues, PsadtCommandCatalog catalog)
    {
        var ux = project.Experience;
        if (!string.IsNullOrWhiteSpace(project.Toolkit.FluentAccentColor)
            && !Psd1Patcher.IsValidAccentColor(project.Toolkit.FluentAccentColor))
        {
            issues.Add(new(IssueSeverity.Error, IssueArea.Experience,
                $"Accent colour '{project.Toolkit.FluentAccentColor.Trim()}' must be a hex colour such as #0078D4 or 0xFF0078D4."));
        }

        if (!string.IsNullOrWhiteSpace(project.Toolkit.FluentAccentColorDark)
            && !Psd1Patcher.IsValidAccentColor(project.Toolkit.FluentAccentColorDark))
        {
            issues.Add(new(IssueSeverity.Error, IssueArea.Experience,
                $"Dark mode accent colour '{project.Toolkit.FluentAccentColorDark.Trim()}' must be a hex colour such as #4CC2FF or 0xFF4CC2FF."));
        }

        foreach (var p in ux.ProcessesToClose)
        {
            ValidateProcessToClose(p, IssueArea.Experience, issues);
        }

        var hasProcesses = ux.ProcessesToClose.Any(p => !string.IsNullOrWhiteSpace(p.Name));
        foreach (var type in Enum.GetValues<DeploymentType>())
        {
            var o = ux.GetWelcome(type);
            if (o.Mode == WelcomeMode.Never || (o.Mode == WelcomeMode.WhenAppsToClose && !hasProcesses))
            {
                continue;
            }

            var parameters = ScriptGenerator.WelcomeParameters(project, type).Select(p => p.Name).ToList();
            var check = catalog.Check("Show-ADTInstallationWelcome", parameters);
            if (!check.IsValid)
            {
                var hint = !ToolkitLibrary.MeetsMinimumVersion(catalog.ToolkitVersion, "4.2")
                    && (parameters.Contains("ContinueOnProcessClosure", StringComparer.OrdinalIgnoreCase)
                        || parameters.Contains("AllowMinimize", StringComparer.OrdinalIgnoreCase))
                    ? $" Requires PSAppDeployToolkit 4.2 or later (current toolkit is {catalog.ToolkitVersion})."
                    : string.Empty;
                issues.Add(new(IssueSeverity.Error, IssueArea.Experience, $"{type} welcome dialog: {check.Message}{hint}"));
            }

            var canDefer = !o.Silent && (o.AllowDefer || (o.AllowDeferOnlyWhenAppsOpen && hasProcesses));
            if (canDefer && !(o.DeferTimes is > 0) && !(o.DeferDays is > 0) && o.DeferDeadline is null)
            {
                issues.Add(new(IssueSeverity.Warning, IssueArea.Experience, $"{type} welcome dialog allows deferral without a limit. Set a number of deferrals, days or a deadline."));
            }

            if (!o.Silent && !o.AllowDefer && o.AllowDeferOnlyWhenAppsOpen)
            {
                issues.Add(new(IssueSeverity.Warning, IssueArea.Experience, $"{type} welcome dialog has deferral restricted to open apps while deferral is turned off."));
            }

            if (o.DeferDays is { } deferDays && (!double.IsFinite(deferDays) || deferDays <= 0 || deferDays > 3650))
            {
                issues.Add(new(IssueSeverity.Error, IssueArea.Experience, $"{type} deferral days must be between 0 and 3650."));
            }

            if (o.DeferDeadline is { } deadline && deadline < DateTime.Now)
            {
                issues.Add(new(IssueSeverity.Warning, IssueArea.Experience, $"{type} deferral deadline {deadline:d} is in the past, so users can't defer."));
            }
        }

        if (ux.RestartPrompt.Enabled)
        {
            if (!ux.RestartPrompt.NoCountdown
                && ux.RestartPrompt.CountdownSeconds is > 0
                && ux.RestartPrompt.CountdownNoHideSeconds is > 0
                && ux.RestartPrompt.CountdownNoHideSeconds > ux.RestartPrompt.CountdownSeconds)
            {
                issues.Add(new(IssueSeverity.Error, IssueArea.Experience,
                    "Restart prompt 'keep visible' time can't be longer than the restart countdown."));
            }

            var (dialogParams, silentParams) = ScriptGenerator.RestartPromptParameters(ux.RestartPrompt, catalog.ToolkitVersion);
            var checks = new List<List<(string Name, string Value)>>();
            if (silentParams is null || dialogParams.Count > 0)
            {
                checks.Add(dialogParams);
            }

            if (silentParams is not null)
            {
                checks.Add(silentParams);
            }

            foreach (var callParams in checks)
            {
                var names = callParams.Select(p => p.Name).ToList();
                var check = catalog.Check("Show-ADTInstallationRestartPrompt", names);
                if (!check.IsValid)
                {
                    var uses42 = names.Any(n => n is "AllowCancel" or "NoForceCloseApps" or "PersistPrompt" or "ShutdownReasonText");
                    var message = uses42 && !ToolkitLibrary.MeetsMinimumVersion(catalog.ToolkitVersion, "4.2")
                        ? $"Restart prompt uses options that require PSAppDeployToolkit 4.2 or later (current toolkit is {catalog.ToolkitVersion})."
                        : $"Restart prompt: {check.Message}";
                    issues.Add(new(IssueSeverity.Error, IssueArea.Experience, message));
                    break;
                }
            }
        }
    }

    private static void ValidateProcessToClose(ProcessToClose process, IssueArea area, List<ValidationIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(process.Name))
        {
            issues.Add(new(IssueSeverity.Warning, area, "A process to close has no name and will be ignored.", Target: process));
            return;
        }

        var trimmed = process.Name.Trim();
        if (trimmed.Contains('\\') || trimmed.Contains('/'))
        {
            issues.Add(new(IssueSeverity.Error, area, $"'{process.Name}' must be a process name such as winword, not a path.", Target: process));
            return;
        }

        if (trimmed.Contains('*') || trimmed.Contains('?'))
        {
            issues.Add(new(IssueSeverity.Error, area, $"'{process.Name}' must be a literal process name without wildcards.", Target: process));
            return;
        }

        var bare = trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? trimmed[..^4] : trimmed;
        if (ProcessSuggestions.Protected.Contains(bare, StringComparer.OrdinalIgnoreCase))
        {
            issues.Add(new(IssueSeverity.Error, area, $"'{process.Name}' is a Windows or Intune system process and must not be closed.", Target: process));
        }
    }

    private static List<ValidationIssue> ValidateRemediation(PackageProject project, PsadtCommandCatalog catalog, bool checkGeneratedScript, IScriptSigner? signer)
    {
        var issues = new List<ValidationIssue>();
        if (string.IsNullOrWhiteSpace(project.App.Name))
        {
            issues.Add(new(IssueSeverity.Error, IssueArea.Intune, "Enter the app name."));
        }

        if (string.IsNullOrWhiteSpace(project.App.Vendor))
        {
            issues.Add(new(IssueSeverity.Warning, IssueArea.Intune, "Enter the publisher to help avoid matching unrelated apps."));
        }

        foreach (var p in project.Experience.ProcessesToClose)
        {
            ValidateProcessToClose(p, IssueArea.Intune, issues);
        }

        ValidateStepList(project, project.AllSteps().Where(s => s.Type == DeploymentType.Uninstall), issues, catalog,
            checkFilesOnDisk: false, extensionLibraryRoot: null, validateUninstallProductCodes: false, checkToolkitCompatibility: false);

        foreach (var (_, _, step) in project.AllSteps().Where(s => s.Type == DeploymentType.Uninstall && s.Step.Enabled))
        {
            if (step.Type == "uninstall-app")
            {
                foreach (var code in Ps.SplitCsv(step.Get("ProductCode")).Where(c => !Ps.ContainsVariable(c)))
                {
                    if (!Guid.TryParse(code, out _))
                    {
                        issues.Add(new(IssueSeverity.Error, IssueArea.Intune, $"'{code}' isn't a valid MSI product code.", step));
                    }
                }

                if (step.Has("FilterScript"))
                {
                    issues.Add(new(IssueSeverity.Warning, IssueArea.Intune, "Custom FilterScript rules aren't supported by removal remediation scripts and will be skipped.", step));
                }
            }
            else if (step.Type == "msi" && step.Get("Action") == "Uninstall")
            {
                // Validated by ValidateStepList.
            }
            else if (step.Type is not ("msix-remove" or "remove-leftovers"))
            {
                var summary = StepCatalog.Find(step.Type)?.GetSummary(step) ?? step.Type;
                issues.Add(new(IssueSeverity.Warning, IssueArea.Intune, $"\"{summary}\" isn't used by removal remediation scripts and will be skipped.", step));
            }
        }

        var plan = RemovalPlan.For(project);
        if (!plan.CanFind)
        {
            issues.Add(new(IssueSeverity.Error, IssueArea.Intune, "Add an Installed apps name, MSI product code or MSIX package name so the remediation can find the app."));
        }

        ValidateSigning(project, issues, signer);
        ValidateRemediationOutput(project, plan, issues, checkScripts: checkGeneratedScript);

        return issues
            .OrderByDescending(i => i.Severity)
            .ThenBy(i => i.Area)
            .ToList();
    }

    private static void ValidateRemediationOutput(PackageProject project, RemovalPlan plan, List<ValidationIssue> issues, bool checkScripts)
    {
        foreach (var name in plan.ExcludedProcesses)
        {
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.IndexOfAny(['[', ']']) >= 0)
                issues.Add(new(IssueSeverity.Error, IssueArea.Intune, $"Enter a process name without paths or wildcards for the removal exclusion '{name}'."));
        }

        if (plan.LeftOut.Count > 0)
        {
            var text = plan.LeftOut.Count == 1
                ? "1 cleanup item uses a toolkit variable that removal remediation scripts can't expand and will be left out."
                : $"{plan.LeftOut.Count} cleanup items use toolkit variables that removal remediation scripts can't expand and will be left out.";
            issues.Add(new(IssueSeverity.Warning, IssueArea.Intune, text));
        }

        if (project.Intune.RestartIntuneAfterRemoval && project.Intune.RemovalScope == RemovalScope.Everywhere)
        {
            issues.Add(new(IssueSeverity.Warning, IssueArea.Intune,
                "Triggering an Intune check-in in the removal remediation is intended for 'User profiles only' removals so a Required app reinstalls. With 'Every copy', the remediation removes Intune-managed copies too."));
        }

        if (!checkScripts || !plan.CanFind)
        {
            return;
        }

        var detect = RemovalRemediation.DetectionScript(project, plan);
        var remediate = RemovalRemediation.RemediationScript(project, plan);
        var publish = RemovalRemediation.PublishScript(project, plan);
        var length = detect.Length + remediate.Length + publish.Length;
        issues.AddRange(RecentRemediation.Get((detect, remediate, publish), length, () => CheckRemediationScripts(detect, remediate, publish)));
    }

    private static ValidationIssue[] CheckRemediationScripts(string detect, string remediate, string publish)
    {
        var issues = new List<ValidationIssue>();
        foreach (var (fileName, script, checkSize) in new[]
        {
            (RemovalRemediation.DetectionFile, detect, true),
            (RemovalRemediation.RemediationFile, remediate, true),
            (RemovalRemediation.PublishFile, publish, false),
        })
        {
            foreach (var problem in ScriptAnalyzer.SyntaxErrors(script))
            {
                issues.Add(new(IssueSeverity.Error, IssueArea.Intune, $"Remediation script {fileName} line {problem.Line}: {problem.Message}"));
            }

            if (checkSize)
            {
                var bytes = Encoding.UTF8.GetByteCount(script);
                if (bytes > RemovalRemediation.MaxScriptBytes)
                {
                    issues.Add(new(IssueSeverity.Error, IssueArea.Intune,
                        $"Remediation script {fileName} is {bytes / 1024.0:0.0} KB, which exceeds Intune's 200 KB script size limit. Reduce cleanup items so it fits."));
                }
                else if (bytes >= RemovalRemediation.WarnScriptBytes)
                {
                    issues.Add(new(IssueSeverity.Warning, IssueArea.Intune,
                        $"Remediation script {fileName} is {bytes / 1024.0:0.0} KB, close to Intune's 200 KB script size limit."));
                }
            }
        }

        return [.. issues];
    }

    private static readonly HashSet<string> ValidNameMatchModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Contains", "Exact", "Wildcard", "Regex",
    };

    private static void ValidateSteps(PackageProject project, List<ValidationIssue> issues, PsadtCommandCatalog catalog, bool checkFilesOnDisk, string? extensionLibraryRoot)
    {
        ValidateStepList(project, project.AllSteps(), issues, catalog, checkFilesOnDisk, extensionLibraryRoot);

        // Rules are found again by name, so a second step with the same one changes the first rule instead of adding another.
        foreach (var rule in project.AllSteps()
            .Where(s => s.Step.Enabled && s.Step.Type == "firewall-set" && s.Step.Has("RuleName") && !s.Step.Condition.IsActive)
            .GroupBy(s => (s.Type, Name: s.Step.Get("RuleName").Trim().ToUpperInvariant()))
            .SelectMany(g => g.Skip(1)))
        {
            issues.Add(new(IssueSeverity.Warning, AreaOf(rule.Type), $"{rule.Type} › {PhaseName(rule.Phase)}: the firewall rule \"{rule.Step.Get("RuleName").Trim()}\" is set by an earlier step too, so this one replaces it. Give it another name to keep both.", rule.Step));
        }

        if (!project.Install.Main.Any(s => s.Enabled))
        {
            issues.Add(new(IssueSeverity.Warning, IssueArea.Install, "The Install phase has no steps, so nothing will be installed."));
        }

        if (!project.Uninstall.Main.Any(s => s.Enabled))
        {
            issues.Add(new(IssueSeverity.Warning, IssueArea.Uninstall, "The Uninstall phase has no steps. Intune and Company Portal uninstalls won't remove anything."));
        }
    }

    private static void ValidateStepList(
        PackageProject project,
        IEnumerable<(DeploymentType Type, Phase Phase, Step Step)> steps,
        List<ValidationIssue> issues,
        PsadtCommandCatalog catalog,
        bool checkFilesOnDisk,
        string? extensionLibraryRoot,
        bool validateUninstallProductCodes = true,
        bool checkToolkitCompatibility = true)
    {
        var filesInFilesFolder = project.Files
            .Where(f => f.Folder == PackageFolder.Files && !f.IsDirectory)
            .Select(f => f.RelativeTarget)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dirsInFilesFolder = project.Files
            .Where(f => f.Folder == PackageFolder.Files && f.IsDirectory)
            .Select(f => (Target: f.RelativeTarget.TrimEnd('\\'), Source: project.ResolvePath(f.SourcePath)))
            .ToList();

        var hasExtensions = project.Toolkit.Extensions.Any(e => !string.IsNullOrWhiteSpace(e));
        var extensionCommands = hasExtensions && checkFilesOnDisk
            ? ExtensionLibrary.ReadCommands(project.Toolkit.Extensions, project.ProjectDirectory, extensionLibraryRoot)
            : null;

        bool IsInFilesFolder(string normalized)
        {
            if (filesInFilesFolder.Contains(normalized))
            {
                return true;
            }

            foreach (var (target, source) in dirsInFilesFolder)
            {
                if (normalized.Equals(target, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (normalized.StartsWith(target + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    if (!checkFilesOnDisk || !Directory.Exists(source))
                    {
                        return true;
                    }

                    var subPath = normalized[(target.Length + 1)..];
                    var candidate = Path.Combine(source, subPath);
                    if (FileTree.IsInside(candidate, source) && (File.Exists(candidate) || Directory.Exists(candidate)))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        foreach (var (type, phase, step) in steps)
        {
            var area = AreaOf(type);
            var where = $"{type} › {PhaseName(phase)}";
            var def = StepCatalog.Find(step.Type);
            if (def is null)
            {
                issues.Add(new(IssueSeverity.Error, area, $"{where}: unknown step type '{step.Type}'.", step));
                continue;
            }

            if (!step.Enabled)
            {
                continue;
            }

            var summary = def.GetSummary(step);
            if (step.Type is "firewall-set" or "firewall-remove")
            {
                if (project.Intune.InstallExperience.Equals("user", StringComparison.OrdinalIgnoreCase))
                    issues.Add(new(IssueSeverity.Error, area, $"{where}: Windows Firewall steps require a System installation.", step));
                foreach (var error in FirewallRule.Errors(step))
                    issues.Add(new(IssueSeverity.Error, area, $"{where}: {error}", step));
            }
            if (step.GetBool("LiteralData") && step.Type is ("set-reg" or "set-reg-allusers" or "remove-reg" or "remove-reg-allusers") && !step.Has("Name"))
                issues.Add(new(IssueSeverity.Error, area, $"{where}: imported registry values need a name. Use (Default) for the unnamed value.", step));
            foreach (var field in def.Fields.Where(f => f.Required && f.IsVisible(step.Get) && f.Kind != FieldKind.Switch))
            {
                if (!step.Has(field.Name))
                {
                    issues.Add(new(IssueSeverity.Error, area, $"{where}: \"{def.Title}\" needs {field.Label.ToLowerInvariant()}.", step));
                }
            }

            foreach (var field in def.Fields.Where(f => f.IsVisible(step.Get) && f.Kind == FieldKind.PackageFile && step.Has(f.Name)))
            {
                var value = step.Get(field.Name).Trim();
                var normalized = value.Replace('/', '\\');
                if (!value.Contains('$') && !Path.IsPathRooted(value) && !(value.Length > 1 && value[1] == ':') && !IsInFilesFolder(normalized))
                {
                    issues.Add(new(IssueSeverity.Warning, area, $"{where}: {value} isn't in Package files (Files folder). Add it under Package files or use a full path.", step));
                }
            }

            foreach (var field in def.Fields.Where(f => f.IsVisible(step.Get) && f.Kind == FieldKind.Guid && step.Has(f.Name)))
            {
                if (!Guid.TryParse(step.Get(field.Name).Trim(), out _))
                {
                    issues.Add(new(IssueSeverity.Error, area, $"{where}: {field.Label} '{step.Get(field.Name)}' isn't a valid GUID.", step));
                }
            }

            foreach (var field in def.Fields.Where(f => f.IsVisible(step.Get) && f.Kind is FieldKind.Integer or FieldKind.Seconds && step.Has(f.Name)))
            {
                if (!int.TryParse(step.Get(field.Name).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                {
                    issues.Add(new(IssueSeverity.Error, area, $"{where}: {field.Label} must be a whole number.", step));
                }
            }

            foreach (var field in def.Fields.Where(f => f.IsVisible(step.Get) && f.Kind == FieldKind.Number && step.Has(f.Name)))
            {
                if (!double.TryParse(step.Get(field.Name).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
                {
                    issues.Add(new(IssueSeverity.Error, area, $"{where}: {field.Label} must be a number.", step));
                }
            }

            foreach (var field in def.Fields.Where(f => f.IsVisible(step.Get) && f.Kind == FieldKind.IntList && step.Has(f.Name)))
            {
                if (Ps.SplitCsv(step.Get(field.Name)).Any(v => !int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)))
                {
                    issues.Add(new(IssueSeverity.Error, area, $"{where}: {field.Label} must be whole numbers separated by commas.", step));
                }
            }

            if (step.Type is "msi" or "msi-user" && !step.Has("FilePath") && !step.Has("ProductCode"))
            {
                issues.Add(new(IssueSeverity.Error, area, $"{where}: choose an MSI file or enter a product code.", step));
            }

            if (step.Type == "msi" && step.Get("Action") == "Install"
                && string.Equals(project.Intune.InstallExperience.Trim(), "user", StringComparison.OrdinalIgnoreCase)
                && (step.Get("ArgumentList") + " " + step.Get("AdditionalArgumentList")).Split(' ')
                    .Contains("ALLUSERS=1", StringComparer.OrdinalIgnoreCase))
            {
                issues.Add(new(IssueSeverity.Warning, area,
                    "This MSI step requests installation for all users (ALLUSERS=1). Choose System on Overview or review the MSI arguments.", step));
            }
            else if (step.Type == "msi" && step.Get("Action") == "Install" && !step.Has("Transforms")
                && string.Equals(project.Intune.InstallExperience.Trim(), "user", StringComparison.OrdinalIgnoreCase)
                && !(step.Get("ArgumentList") + " " + step.Get("AdditionalArgumentList")).Contains("ALLUSERS", StringComparison.OrdinalIgnoreCase)
                && project.Files.Any(f => f.Analysis is { Kind: InstallerKind.Msi, AllUsers: "1" } && InstallerSwitches.IsSameFile(step.Get("FilePath"), f)))
            {
                issues.Add(new(IssueSeverity.Warning, area,
                    "This MSI installs for all users, which needs administrator rights. Choose System on Overview.", step));
            }

            if (step.Type == "msix-install" && string.Equals(project.Intune.InstallExperience.Trim(), "user", StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new(IssueSeverity.Warning, area,
                    "This step installs the MSIX package for every user of the device, which needs administrator rights. Choose System on Overview.", step));
            }

            if (step.Type == "uninstall-app" && !step.Has("Name") && !step.Has("ProductCode") && !step.Has("FilterScript"))
            {
                issues.Add(new(IssueSeverity.Error, area, $"{where}: enter the application name, a product code or a filter.", step));
            }

            if (validateUninstallProductCodes && step.Type == "uninstall-app")
            {
                foreach (var code in Ps.SplitCsv(step.Get("ProductCode")).Where(c => !Ps.ContainsVariable(c)))
                {
                    if (!Guid.TryParse(code, out _))
                    {
                        issues.Add(new(IssueSeverity.Error, area, $"{where}: '{code}' isn't a valid MSI product code.", step));
                    }
                }
            }

            if (step.Type == "uninstall-app")
            {
                var matchMode = step.Get("NameMatch").Trim();
                if (matchMode.Length > 0 && !ValidNameMatchModes.Contains(matchMode))
                {
                    issues.Add(new(IssueSeverity.Error, checkToolkitCompatibility ? area : IssueArea.Intune,
                        $"{where}: \"{summary}\" has an unsupported match mode '{matchMode}'. Choose Contains, Exact, Wildcard or Regex.", step));
                }
                else if (string.Equals(matchMode, "Regex", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var pattern in Ps.SplitList(step.Get("Name")))
                    {
                        try
                        {
                            _ = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
                        }
                        catch (ArgumentException ex)
                        {
                            issues.Add(new(IssueSeverity.Error, checkToolkitCompatibility ? area : IssueArea.Intune,
                                $"{where}: '{pattern}' isn't a valid regular expression: {ex.Message}", step));
                        }
                    }
                }
            }

            if (checkToolkitCompatibility)
            {
                var stepRequiresNewerToolkit = def.MinToolkitVersion is not null
                    && !ToolkitLibrary.MeetsMinimumVersion(catalog.ToolkitVersion, def.MinToolkitVersion);
                if (stepRequiresNewerToolkit)
                {
                    issues.Add(new(IssueSeverity.Error, area,
                        $"{where}: \"{summary}\" requires PSAppDeployToolkit {def.MinToolkitVersion} or later (current toolkit is {catalog.ToolkitVersion}).", step));
                }
                else
                {
                    var fieldVersionProblem = false;
                    foreach (var field in def.Fields.Where(f => f.MinToolkitVersion is not null && f.IsVisible(step.Get) && step.Has(f.Name)))
                    {
                        if (field.Kind == FieldKind.Switch && !step.GetBool(field.Name))
                        {
                            continue;
                        }

                        if (!ToolkitLibrary.MeetsMinimumVersion(catalog.ToolkitVersion, field.MinToolkitVersion))
                        {
                            issues.Add(new(IssueSeverity.Error, area,
                                $"{where}: \"{summary}\" uses {field.Label}, which requires PSAppDeployToolkit {field.MinToolkitVersion} or later (current toolkit is {catalog.ToolkitVersion}).", step));
                            fieldVersionProblem = true;
                        }
                    }

                    if (!fieldVersionProblem && StepEmitter.GetInvocation(step) is { } call && (def.Emit is null || def.BuildParameters is not null))
                    {
                        var check = catalog.Check(call.Command, call.Parameters.Select(p => p.Name));
                        if (!check.IsValid)
                        {
                            issues.Add(new(IssueSeverity.Error, area, $"{where}: \"{summary}\": {check.Message}", step));
                        }
                    }
                }
            }

            if (step.Type is "prompt" or "prompt-input" or "prompt-list" && step.Has("DefaultButton"))
            {
                var side = step.Get("DefaultButton").Trim();
                var requiredButtonField = side switch
                {
                    "Left" => "ButtonLeftText",
                    "Middle" => "ButtonMiddleText",
                    "Right" => "ButtonRightText",
                    _ => null,
                };
                if (requiredButtonField is not null && !step.Has(requiredButtonField))
                {
                    issues.Add(new(IssueSeverity.Error, area, $"{where}: \"{summary}\" sets Default button to {side}, but the {side.ToLowerInvariant()} button has no label.", step));
                }
            }

            if (step.Type == "prompt-input" && step.GetBool("SecureInput") && step.Has("DefaultValue"))
            {
                issues.Add(new(IssueSeverity.Warning, area, $"{where}: \"{summary}\" uses masked password input, so Default text will be ignored.", step));
            }

            if (step.Type == "remove-leftovers"
                && new[] { "Folders", "RegistryKeys", "ProfilePaths", "UserKeys" }.SelectMany(f => Ps.SplitList(step.Get(f))).FirstOrDefault(p => LeftoverAnalysis.IsVendorFolder(p, project)) is { } shared)
            {
                issues.Add(new(IssueSeverity.Warning, area,
                    $"{where}: the cleanup deletes everything in {shared}, where other apps from {project.App.Vendor.Trim()} may keep their files or settings. Move it to the lists that are only deleted if they're empty.", step));
            }

            if (step.Type == "remove-leftovers"
                && new[] { "Folders", "ProfilePaths" }.SelectMany(f => Ps.SplitList(step.Get(f))).FirstOrDefault(LeftoverAnalysis.IsSharedByApps) is { } common)
            {
                issues.Add(new(IssueSeverity.Warning, area,
                    $"{where}: the cleanup deletes everything in {common}, where many apps keep their own files. Remove it from the step.", step));
            }

            if (type == DeploymentType.Uninstall && LeftoverAnalysis.MissingPlugIns(step, project) is { Count: > 0 } plugIns)
            {
                var names = InstallerOptions.List(plugIns.Select(p => p.Name));
                var them = plugIns.Count == 1 ? "it" : "them";
                var others = string.Concat(plugIns.Where(p => p.AlsoUsedBy.Length > 0)
                    .Select(p => $" {p.AlsoUsedBy} can use {(plugIns.Count == 1 ? "it" : p.Name)} too, so turn that step off if people need it there."));
                issues.Add(new(IssueSeverity.Warning, area,
                    $"{where}: the cleanup deletes files that {names} {(plugIns.Count == 1 ? "needs" : "need")}. Some installs of {project.App.Name.Trim()} add {them}, so uninstall {them} first.{others}", step)
                {
                    Fix = new($"Uninstall {them} first", $"The uninstall now removes {names} before the cleanup. Build again to use it.", (target, cleanup) =>
                    {
                        if (cleanup is not null)
                        {
                            LeftoverAnalysis.AddMissingPlugIns(cleanup, target);
                        }
                    }),
                });
            }

            foreach (var field in def.Fields.Where(f => f.Kind == FieldKind.Code && step.Has(f.Name)))
            {
                var functions = ScriptAnalyzer.FunctionsBefore(project, step);
                functions.UnionWith(extensionCommands ?? []);
                foreach (var problem in ScriptAnalyzer.AnalyzeStep(step.Get(field.Name), catalog, functions))
                {
                    var severity = problem.IsWarning || (problem.IsUnknownCommand && hasExtensions)
                        ? IssueSeverity.Warning
                        : IssueSeverity.Error;
                    issues.Add(new(severity, area, $"{where}: \"{summary}\" line {problem.Line}: {problem.Message}", step) { IsInScript = true });
                }
            }

            if (step.Condition.IsActive && StepCondition.MinToolkitVersion(step.Condition.Kind) is { } condMin
                && !ToolkitLibrary.MeetsMinimumVersion(catalog.ToolkitVersion, condMin))
            {
                issues.Add(new(IssueSeverity.Error, area,
                    $"{where}: \"{summary}\" uses the condition \"{step.Condition.Describe()}\", which requires PSAppDeployToolkit {condMin} or later (current toolkit is {catalog.ToolkitVersion}).", step));
            }

            if (step.Condition.IsActive && StepCondition.RequiresValue(step.Condition.Kind) && string.IsNullOrWhiteSpace(step.Condition.Value))
            {
                issues.Add(new(IssueSeverity.Error, area, $"{where}: \"{summary}\" has a condition with no value.", step));
            }

            if (step.Condition.Kind == ConditionKind.RegistryValueExists && string.IsNullOrWhiteSpace(step.Condition.Value2))
            {
                issues.Add(new(IssueSeverity.Error, area, $"{where}: \"{summary}\" has a registry value condition with no value name.", step));
            }

            if (step.Condition.Kind == ConditionKind.ApplicationInstalled
                && !string.IsNullOrWhiteSpace(step.Condition.Value2))
            {
                var condMatch = step.Condition.Value2.Trim();
                if (!ValidNameMatchModes.Contains(condMatch))
                {
                    issues.Add(new(IssueSeverity.Error, area,
                        $"{where}: \"{summary}\" has an unsupported match mode '{condMatch}'. Choose Contains, Exact, Wildcard or Regex.", step));
                }
                else if (string.Equals(condMatch, "Regex", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(step.Condition.Value))
                {
                    try
                    {
                        _ = new Regex(step.Condition.Value, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
                    }
                    catch (ArgumentException ex)
                    {
                        issues.Add(new(IssueSeverity.Error, area,
                            $"{where}: condition '{step.Condition.Value}' isn't a valid regular expression: {ex.Message}", step));
                    }
                }
            }

            if (step.Condition.Kind == ConditionKind.Expression && !string.IsNullOrWhiteSpace(step.Condition.Value))
            {
                foreach (var problem in ScriptAnalyzer.SyntaxErrors($"if ({step.Condition.Value}) {{ }}"))
                {
                    issues.Add(new(IssueSeverity.Error, area, $"{where}: condition: {problem.Message}", step));
                }
            }
        }
    }

    public static string PhaseName(Phase phase) => phase switch
    {
        Phase.Pre => "Before",
        Phase.Main => "Main",
        _ => "After",
    };

    private static void ValidateDetection(PackageProject project, List<ValidationIssue> issues)
    {
        var rules = project.Detection.Rules;
        if (rules.Count == 0)
        {
            issues.Add(new(IssueSeverity.Warning, IssueArea.Detection, "Add a detection rule. Intune needs one to know whether the app is installed."));
            return;
        }

        var scriptRules = rules.Count(r => r.IsScriptBased);
        if (scriptRules > 1 || (scriptRules == 1 && rules.Count > 1))
        {
            issues.Add(new(IssueSeverity.Error, IssueArea.Detection, "Intune allows either one detection script or a set of manual rules, not both."));
        }

        foreach (var r in rules)
        {
            if (r.Kind == DetectionKind.Registry && r.RegistryMarkerId.HasValue && RegistryTarget.CheckMarker(project, r) is { } problem)
            {
                issues.Add(new(IssueSeverity.Error, IssueArea.Detection, problem, Target: r));
                continue;
            }

            switch (r.Kind)
            {
                case DetectionKind.Msi when !Guid.TryParse(r.ProductCode.Trim(), out _):
                    issues.Add(new(IssueSeverity.Error, IssueArea.Detection,
                        string.IsNullOrWhiteSpace(r.ProductCode) ? "Enter the app's MSI product code." : $"'{r.ProductCode}' isn't a valid MSI product code.", Target: r));
                    break;
                case DetectionKind.Msi when r.CheckProductVersion && !DetectionRules.IsVersion(r.ProductVersion):
                    issues.Add(new(IssueSeverity.Error, IssueArea.Detection, $"MSI version '{r.ProductVersion}' must look like 1.2.3.", Target: r));
                    break;
                case DetectionKind.File when r.Path.Contains('$') || r.Item.Contains('$'):
                    var variableText = r.Path.Contains('$') ? r.Path : r.Item;
                    issues.Add(new(IssueSeverity.Error, IssueArea.Detection, $"Intune can't read toolkit variables such as $envProgramFiles in '{variableText}'. Use Windows variables such as %ProgramFiles% instead.", Target: r));
                    break;
                case DetectionKind.File when string.IsNullOrWhiteSpace(r.Path) || string.IsNullOrWhiteSpace(r.Item):
                    issues.Add(new(IssueSeverity.Error, IssueArea.Detection, "File rules need both a folder and a file or folder name.", Target: r));
                    break;
                case DetectionKind.File when r.FileType == FileDetectionType.Version && !DetectionRules.IsVersion(r.Value):
                    issues.Add(new(IssueSeverity.Error, IssueArea.Detection, $"File version '{r.Value}' must look like 1.2.3.", Target: r));
                    break;
                case DetectionKind.File when r.FileType == FileDetectionType.Size && !IsNonNegativeInt32(r.Value):
                    issues.Add(new(IssueSeverity.Error, IssueArea.Detection, $"File size '{r.Value}' must be a whole number of MB such as 12.", Target: r));
                    break;
                case DetectionKind.File when r.FileType is FileDetectionType.DateModified or FileDetectionType.DateCreated
                    && !DateTime.TryParse(r.Value.Trim(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _):
                    issues.Add(new(IssueSeverity.Error, IssueArea.Detection, $"Date '{r.Value}' must look like 2026-01-31 00:00.", Target: r));
                    break;
                case DetectionKind.Registry when string.IsNullOrWhiteSpace(r.Path):
                    issues.Add(new(IssueSeverity.Error, IssueArea.Detection, "Registry rules need a key path.", Target: r));
                    break;
                case DetectionKind.Registry when !RegistryTarget.For(r).IsValid:
                    issues.Add(new(IssueSeverity.Error, IssueArea.Detection, @"Enter a key under HKLM, HKCU, HKCR or HKU, such as HKLM\Software\Contoso\Agent.", Target: r));
                    break;
                case DetectionKind.Registry when r.RegistryType is not (RegistryDetectionType.Exists or RegistryDetectionType.DoesNotExist) && string.IsNullOrWhiteSpace(r.Value):
                    issues.Add(new(IssueSeverity.Error, IssueArea.Detection, "Enter the value to compare the registry value with.", Target: r));
                    break;
                case DetectionKind.Registry when DetectionRules.ComparesText(r) && !DetectionRules.IsTextOperator(r.Operator):
                    issues.Add(new(IssueSeverity.Error, IssueArea.Detection, "Intune can only check that a registry string equals, or doesn't equal, a value.", Target: r));
                    break;
                case DetectionKind.Registry when r.RegistryType == RegistryDetectionType.Integer && !IsWholeNumber(r.Value):
                    issues.Add(new(IssueSeverity.Error, IssueArea.Detection, $"Registry value '{r.Value}' must be a whole number such as 1.", Target: r));
                    break;
                case DetectionKind.Registry when r.RegistryType == RegistryDetectionType.Version && !DetectionRules.IsVersion(r.Value):
                    issues.Add(new(IssueSeverity.Error, IssueArea.Detection, $"Registry version '{r.Value}' must look like 1.2.3.", Target: r));
                    break;
                case DetectionKind.UninstallEntry when string.IsNullOrWhiteSpace(r.DisplayName):
                    issues.Add(new(IssueSeverity.Error, IssueArea.Detection, "Enter the name the app shows in Installed apps.", Target: r));
                    break;
                case DetectionKind.UninstallEntry when InstallerSwitches.MainInstaller(project)?.Analysis is { Kind: InstallerKind.Msix }
                    && !project.Install.Main.Any(s => s.Enabled && s.Type is "msi" or "msi-user" or "exe" or "exe-user" or "custom"):
                    issues.Add(new(IssueSeverity.Error, IssueArea.Detection, "Windows doesn't add MSIX apps to the registry's Installed apps entries, so Intune would never find the app. Use a custom script, which Packwright fills in for MSIX.", Target: r));
                    break;
                case DetectionKind.UninstallEntry when !string.IsNullOrWhiteSpace(r.MinimumVersion) && !DetectionRules.IsEntryVersion(r.MinimumVersion):
                    issues.Add(new(IssueSeverity.Error, IssueArea.Detection, $"Installed apps version '{r.MinimumVersion}' must look like 1.2.3.", Target: r));
                    break;
                case DetectionKind.Script when string.IsNullOrWhiteSpace(r.Script):
                    issues.Add(new(IssueSeverity.Error, IssueArea.Detection, "The detection script is empty.", Target: r));
                    break;
                case DetectionKind.Script:
                {
                    var parsedDetection = ScriptSyntax.Parse(r.Script);
                    foreach (var error in parsedDetection.Problems.Where(p => !p.IsWarning))
                    {
                        issues.Add(new(IssueSeverity.Error, IssueArea.Detection, $"Detection script line {error.Line}: {error.Message}", Target: r));
                    }

                    if (parsedDetection.Tree.ScriptRequirements is { } reqs
                        && (reqs.RequiredPSVersion > new Version(5, 1)
                            || (reqs.RequiredPSEditions is { Count: > 0 } eds && !eds.Contains("Desktop", StringComparer.OrdinalIgnoreCase))))
                    {
                        var reqLine = (parsedDetection.Tokens.FirstOrDefault(t => t.Kind == System.Management.Automation.Language.TokenKind.Comment && ScriptAnalyzer.IsNewerRequiresComment(t.Text))
                            ?? parsedDetection.Tokens.FirstOrDefault(t => t.Kind == System.Management.Automation.Language.TokenKind.Comment && t.Text.StartsWith("#requires", StringComparison.OrdinalIgnoreCase)))?.Extent.StartLineNumber ?? 1;
                        issues.Add(new(IssueSeverity.Error, IssueArea.Detection,
                            $"Detection script line {reqLine}: Intune runs detection scripts in Windows PowerShell 5.1, and this #Requires statement asks for a newer PowerShell.", Target: r));
                    }

                    var scriptBytes = Encoding.UTF8.GetByteCount(r.Script);
                    if (scriptBytes > RemovalRemediation.MaxScriptBytes)
                    {
                        issues.Add(new(IssueSeverity.Error, IssueArea.Detection,
                            $"Detection script is {scriptBytes / 1024.0:0.0} KB, which exceeds Intune's 200 KB script size limit.", Target: r));
                    }
                    else if (scriptBytes >= RemovalRemediation.WarnScriptBytes)
                    {
                        issues.Add(new(IssueSeverity.Warning, IssueArea.Detection,
                            $"Detection script is {scriptBytes / 1024.0:0.0} KB, close to Intune's 200 KB script size limit.", Target: r));
                    }

                    break;
                }
            }
        }
    }

    private static bool IsNonNegativeInt32(string value) => int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out _);

    private static bool IsWholeNumber(string value) => long.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out _);


    /// <summary>
    /// A command that starts with Windows PowerShell, by its name or from the 64-bit or 32-bit system folder. Intune runs
    /// commands from a 32-bit process, which gets the 32-bit one each time. Only the Sysnative folder leads to the other.
    /// </summary>
    [GeneratedRegex(@"^""?(?:[^""\s]*\\(?:System32|SysWOW64)\\WindowsPowerShell\\v1\.0\\)?powershell(?:\.exe)?(?=[""\s]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Runs32BitPowerShell();

    private static void ValidateIntune(PackageProject project, List<ValidationIssue> issues, string toolkitVersion)
    {
        var i = project.Intune;
        foreach (var (label, url) in new[] { ("Information URL", i.InformationUrl), ("Privacy URL", i.PrivacyUrl) })
        {
            if (!string.IsNullOrWhiteSpace(url) && (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)))
            {
                issues.Add(new(IssueSeverity.Error, IssueArea.Intune, $"{label} must be a full URL starting with https://."));
            }
        }

        if (!IntuneSettings.InstallExperiences.Contains(i.InstallExperience.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            issues.Add(new(IssueSeverity.Error, IssueArea.Intune, "Install behaviour must be system or user."));
        }

        if (!IntuneSettings.RestartBehaviors.Contains(i.RestartBehavior.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            issues.Add(new(IssueSeverity.Error, IssueArea.Intune, "Restart behaviour must be basedOnReturnCode, allow, suppress or force."));
        }

        if (!IntuneSettings.DeployModes.Contains(i.DeployMode.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            issues.Add(new(IssueSeverity.Error, IssueArea.Intune, "Deploy mode must be Auto, Interactive, NonInteractive or Silent."));
        }

        foreach (var (label, command) in new[] { ("Install command", i.InstallCommandOverride), ("Uninstall command", i.UninstallCommandOverride) })
        {
            // Another script may well be meant for 32-bit PowerShell. The deployment script isn't, unless the command hands it on
            // to the 64-bit one.
            if (command.Contains(IntuneArtifacts.ScriptFile, StringComparison.OrdinalIgnoreCase) && Runs32BitPowerShell().IsMatch(command.Trim())
                && !command.Contains(@"\Sysnative\", StringComparison.OrdinalIgnoreCase))
            {
                var refused = ToolkitLibrary.MeetsMinimumVersion(toolkitVersion, "4.2");
                issues.Add(new(refused ? IssueSeverity.Error : IssueSeverity.Warning, IssueArea.Intune,
                    $"{label}: Intune starts powershell.exe as a 32-bit process, "
                    + (refused ? "which PSAppDeployToolkit 4.2 refuses." : "so the deployment runs in 32-bit PowerShell.")
                    + $" Use {IntuneArtifacts.SetupFile} instead."));
            }
        }

        var req = project.Detection.Requirements;
        if (req.Architecture.Contains("x64", StringComparison.Ordinal)
            && InstallerSwitches.MainInstaller(project) is { Analysis.Architecture: "arm64" }
            && !project.Files.Any(f => f.Analysis is { Architecture: "x64" or "x86" }))
        {
            issues.Add(new(IssueSeverity.Warning, IssueArea.Detection, "The installer is for ARM64 devices only. Choose ARM64 as the architecture, or Intune also offers the app to x64 devices."));
        }

        foreach (var (reqLabel, reqVal) in new (string, int?)[]
        {
            ("Minimum free disk space", req.MinimumFreeDiskSpaceMB),
            ("Minimum memory", req.MinimumMemoryMB),
            ("Minimum number of processors", req.MinimumProcessors),
            ("Minimum CPU speed", req.MinimumCpuSpeedMHz),
        })
        {
            if (reqVal is < 0)
            {
                issues.Add(new(IssueSeverity.Error, IssueArea.Detection, $"{reqLabel} cannot be negative."));
            }
        }

        if (i.MaxRuntimeMinutes is < 1 or > 1440)
        {
            issues.Add(new(IssueSeverity.Error, IssueArea.Intune, "Maximum run time must be between 1 and 1440 minutes."));
        }

        var dupes = i.ReturnCodes.GroupBy(r => r.Code).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (dupes.Count > 0)
        {
            issues.Add(new(IssueSeverity.Error, IssueArea.Intune, $"Return code {string.Join(", ", dupes)} is listed more than once. Remove duplicates under Return codes."));
        }

        if (!i.ReturnCodes.Any(r => r.Code == 0 && string.Equals(r.Type, "success", StringComparison.OrdinalIgnoreCase)))
        {
            issues.Add(new(IssueSeverity.Warning, IssueArea.Intune, "Return code 0 isn't listed as success, so Intune reports successful installs as failed. Select Reset under Return codes."));
        }

        if (string.Equals(i.InstallExperience.Trim(), "user", StringComparison.OrdinalIgnoreCase) && project.App.RequireAdmin)
        {
            issues.Add(new(IssueSeverity.Warning, IssueArea.Application, "The script requires admin rights for a user install. Turn off 'Needs administrator rights' under App details."));
        }
    }
}
