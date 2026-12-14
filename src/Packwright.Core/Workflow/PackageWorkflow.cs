using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.Core.Workflow;

/// <summary>The stages a package moves through, from first setup to published in Intune.</summary>
public enum WorkflowStage
{
    SettingUp,
    ReadyToBuild,
    Built,
    Tested,
    Published,
}

public enum GuideState
{
    Done,
    Attention,
    Todo,
}

/// <summary>One step of the packaging guide for an app.</summary>
public sealed record GuideStep(string Key, string Title, string Summary, GuideState State, string Action, ValidationIssue? Issue = null);

/// <summary>Where a package stands: its stage, and each step of the guide with what to do next.</summary>
public sealed class WorkflowState
{
    public WorkflowStage Stage { get; init; }
    public bool ChangedSinceBuild { get; init; }
    public string RebuildReason { get; init; } = string.Empty;
    public int ErrorCount { get; init; }
    public int WarningCount { get; init; }
    public IReadOnlyList<GuideStep> Steps { get; init; } = [];

    /// <summary>Resolve build errors before recommendations and unfinished steps.</summary>
    public GuideStep? Next => Steps.FirstOrDefault(s => s.Issue is not null)
        ?? Steps.FirstOrDefault(s => s.State == GuideState.Attention)
        ?? Steps.FirstOrDefault(s => s.State != GuideState.Done);

    public string StageTitle => PackageWorkflow.StageTitle(Stage);
}

public static class PackageWorkflow
{
    public static readonly IReadOnlyList<WorkflowStage> Stages = Enum.GetValues<WorkflowStage>();

    public static string StageTitle(WorkflowStage stage) => stage switch
    {
        WorkflowStage.SettingUp => "Setting up",
        WorkflowStage.ReadyToBuild => "Ready to build",
        WorkflowStage.Built => "Built",
        WorkflowStage.Tested => "Tested",
        _ => "Published",
    };

    public static string StageDescription(WorkflowStage stage) => stage switch
    {
        WorkflowStage.SettingUp => "Resolve the remaining problems before building.",
        WorkflowStage.ReadyToBuild => "The package passed its build checks.",
        WorkflowStage.Built => "Built, waiting for a test in Windows Sandbox.",
        WorkflowStage.Tested => "Passed its tests, ready to publish.",
        _ => "Uploaded to Intune.",
    };

    public static WorkflowState Evaluate(PackageProject project, IReadOnlyList<ValidationIssue> issues, string? sourceHash = null,
        CancellationToken ct = default)
    {
        var status = project.Status;
        var tracked = ProjectFingerprint.TracksSources(status.LastBuildFingerprint);
        if (tracked)
        {
            sourceHash ??= PackageSources.TryCompute(PackageSources.Capture(project), ct: ct);
        }

        var matches = ProjectFingerprint.Matcher(project, sourceHash);
        var errors = issues.Where(i => i.Severity == IssueSeverity.Error).ToList();
        var built = status.LastBuilt is not null && matches(status.LastBuildFingerprint);
        var changedSinceBuild = status.LastBuilt is not null && !built;
        var reason = !changedSinceBuild ? string.Empty
            : tracked && sourceHash == string.Empty ? "Packwright couldn't read all the source files. Check their locations and permissions before building again."
            : tracked && !status.LastBuildFingerprint.EndsWith(":" + sourceHash, StringComparison.Ordinal)
                ? "Source files have changed since the last build. Review the installer and package files, then rebuild before testing or publishing."
                : "The package settings have changed since the last build. Rebuild before testing or publishing.";
        var test = built && status.LastTest is { } t && t.Fingerprint == status.LastBuildFingerprint
            && t.BuildId == status.LastBuildId && (t.Passed > 0 || t.Failed > 0) ? t : null;
        var published = built && status.Published is not null && matches(status.PublishedFingerprint)
            && (!tracked || ProjectFingerprint.TracksSources(status.PublishedFingerprint));

        List<GuideStep> steps =
        [
            InstallerStep(project),
            AreaStep("files", "Package files", errors, [IssueArea.Files],
                project.Files.Count == 0 ? "No files added." : $"{Plural(project.Files.Count, "item")} ready to copy into the package.", null),
            AreaStep("application", "Name and version", errors, [IssueArea.Application],
                string.IsNullOrWhiteSpace(project.App.Name) ? null : project.App.DisplayTitle,
                "Give the app a name and version."),
            StepsStep(project, errors),
            AreaStep("experience", "What people see", errors, [IssueArea.Experience], ExperienceSummary(project), null),
            DetectionStep(project, errors),
            AreaStep("intune", "Intune settings", errors, [IssueArea.Intune, IssueArea.Toolkit], IntuneSummary(project), null),
            BuildStep(project, errors.Count, built, changedSinceBuild),
            TestStep(built, test),
            PublishStep(project, built, published),
        ];

        var stage = errors.Count > 0 ? WorkflowStage.SettingUp
            : published ? WorkflowStage.Published
            : test is { Failed: 0 } ? WorkflowStage.Tested
            : built ? WorkflowStage.Built
            : WorkflowStage.ReadyToBuild;

        return new WorkflowState
        {
            Stage = stage,
            ChangedSinceBuild = changedSinceBuild,
            RebuildReason = reason,
            ErrorCount = errors.Count,
            WarningCount = issues.Count(i => i.Severity == IssueSeverity.Warning),
            Steps = steps,
        };
    }

    private static GuideStep InstallerStep(PackageProject project)
    {
        var installer = project.Files.FirstOrDefault(f => f.Analysis is { Kind: not InstallerKind.Unknown and not InstallerKind.Archive });
        if (installer?.Analysis is not { } a)
        {
            return new("installer", "Installer", "Add the installer you want to deploy.", GuideState.Todo, "Add an installer");
        }

        if (a.IsAlwaysSilent)
        {
            return new("installer", "Installer", $"{installer.FileName}. {a.FrameworkDisplayName}, which installs silently without switches.", GuideState.Done, "Review");
        }

        var source = a.SwitchCandidates.FirstOrDefault()?.Source;
        var switches = string.IsNullOrWhiteSpace(a.SilentInstallArgs) ? "no switches" : a.SilentInstallArgs;
        var from = source switch
        {
            SwitchSource.Tested => ", confirmed in Windows Sandbox",
            SwitchSource.KnownApp => ", from Packwright's list of known apps",
            SwitchSource.Winget => ", from the winget catalogue",
            SwitchSource.InstallerHelp => ", from the installer's own help",
            SwitchSource.InstallerText => ", which the installer's own text mentions",
            _ => string.Empty,
        };

        if (a.Confidence == Confidence.Low)
        {
            return new("installer", "Installer", $"{installer.FileName}. The installer type wasn't recognised, so {switches} is a guess. Check the winget catalogue or the installer's own help.", GuideState.Attention, "Find switches");
        }

        return a.Framework is InstallerFramework.Generic or InstallerFramework.None
            ? new("installer", "Installer", $"{installer.FileName}. Silent with {switches}{from}.", GuideState.Done, "Review")
            : new("installer", "Installer", $"{installer.FileName}. {a.FrameworkDisplayName}, silent with {switches}{from}.", GuideState.Done, "Review");
    }

    private static GuideStep AreaStep(string key, string title, List<ValidationIssue> errors, IssueArea[] areas, string? summary, string? todo)
    {
        var problem = errors.FirstOrDefault(e => areas.Contains(e.Area));
        if (problem is not null)
        {
            var count = errors.Count(e => areas.Contains(e.Area));
            return new(key, title, count == 1 ? problem.Message : $"{problem.Message} And {count - 1} more.",
                GuideState.Attention, key == "files" ? "Open Files" : "Fix", problem);
        }

        return summary is null
            ? new(key, title, todo ?? string.Empty, GuideState.Todo, "Open")
            : new(key, title, summary, GuideState.Done, "Review");
    }

    private static GuideStep StepsStep(PackageProject project, List<ValidationIssue> errors)
    {
        var areas = new[] { IssueArea.Install, IssueArea.Uninstall, IssueArea.Repair, IssueArea.Script };
        var problem = errors.FirstOrDefault(e => areas.Contains(e.Area));
        if (problem is not null)
        {
            var (key, title) = problem.Area switch
            {
                IssueArea.Uninstall => ("uninstall", "Uninstall steps"),
                IssueArea.Repair => ("repair", "Repair steps"),
                IssueArea.Script => ("script", "Deployment script"),
                _ => ("install", "Install steps"),
            };
            return new(key, title, problem.Message, GuideState.Attention, "Fix", problem);
        }

        var install = Count(project.Install);
        var uninstall = Count(project.Uninstall);
        if (project.Install.Main.Count == 0)
        {
            return new("install", "Install and uninstall steps", "Add the step that runs the installer.", GuideState.Todo, "Add steps");
        }

        if (uninstall == 0)
        {
            return new("uninstall", "Install and uninstall steps", $"{Plural(install, "install step")}, but nothing removes the app. Add uninstall steps so it can be removed.", GuideState.Attention, "Add uninstall steps");
        }

        return new("install", "Install and uninstall steps", $"{Plural(install, "install step")} and {Plural(uninstall, "uninstall step")}.", GuideState.Done, "Review");
    }

    private static GuideStep DetectionStep(PackageProject project, List<ValidationIssue> errors)
    {
        var problem = errors.FirstOrDefault(e => e.Area == IssueArea.Detection);
        if (problem is not null)
        {
            return new("detection", "How Intune finds the app", problem.Message, GuideState.Attention, "Fix", problem);
        }

        return project.Detection.Rules.Count == 0
            ? new("detection", "How Intune finds the app", "Add a rule so Intune knows when the app is installed.", GuideState.Attention, "Add a rule")
            : new("detection", "How Intune finds the app", project.Detection.Rules.Count == 1 ? project.Detection.Rules[0].Summary + "." : $"{project.Detection.Rules.Count} rules, all of which must match.", GuideState.Done, "Review");
    }

    private static GuideStep BuildStep(PackageProject project, int errorCount, bool built, bool changed)
    {
        if (errorCount > 0)
        {
            return new("build", "Build", $"Fix {Plural(errorCount, "problem")} first.", GuideState.Todo, "Show problems");
        }

        if (built)
        {
            return new("build", "Build", $"Built {When(project.Status.LastBuilt)}.", GuideState.Done, "Build again");
        }

        return changed
            ? new("build", "Rebuild the package", $"Last built {When(project.Status.LastBuilt)}. Build again to include your changes.", GuideState.Todo, "Build")
            : new("build", "Build the package", "Choose an output folder and create the .intunewin file for Intune.", GuideState.Todo, "Open Build & test");
    }

    private static GuideStep TestStep(bool built, TestSummary? test)
    {
        if (!built)
        {
            return new("test", "Test", "Build first, then test the package in Windows Sandbox.", GuideState.Todo, "Test");
        }

        if (test is null)
        {
            return new("test", "Test", "Install and uninstall the package in Windows Sandbox to check it works.", GuideState.Todo, "Test");
        }

        if (test.Failed > 0)
        {
            return new("test", "Test", $"{Plural(test.Failed, "check")} failed {When(test.Finished)}. Read the results, fix the package and test again.", GuideState.Attention, "See results");
        }

        return new("test", "Test", test.Warnings > 0 ? $"Passed with {Plural(test.Warnings, "warning")} {When(test.Finished)}." : $"Every check passed {When(test.Finished)}.", GuideState.Done, "See results");
    }

    private static GuideStep PublishStep(PackageProject project, bool built, bool published)
    {
        if (published)
        {
            return new("publish", "Publish to Intune", $"Published {When(project.Status.Published)}.", GuideState.Done, "Review");
        }

        if (project.Status.Published is not null)
        {
            return new("publish", "Publish to Intune", $"Changed since it was published {When(project.Status.Published)}. Build, test and publish the new version.", GuideState.Todo, "Publish");
        }

        return new("publish", "Publish to Intune", built ? "Upload the package with the publish script, then mark it as published." : "Build and test first, then upload the package to Intune.", GuideState.Todo, "Publish");
    }

    private static string ExperienceSummary(PackageProject project)
    {
        var ux = project.Experience;
        var welcome = ux.InstallWelcome;
        var apps = ux.ProcessesToClose.Count;
        if (apps == 0)
        {
            return welcome.Mode == WelcomeMode.Always ? "Asks people before installing. No apps need closing." : "Installs without asking anything. No apps need closing.";
        }

        var closing = $"Closes {Plural(apps, "app")}";
        if (welcome.Silent || welcome.Mode == WelcomeMode.Never)
        {
            return closing + " without asking.";
        }

        return welcome.AllowDefer && welcome.DeferTimes is > 0
            ? $"{closing}, and people can put it off {Plural(welcome.DeferTimes.Value, "time")}."
            : $"{closing} after asking people to save their work.";
    }

    private static string IntuneSummary(PackageProject project)
    {
        var who = string.Equals(project.Intune.InstallExperience, "user", StringComparison.OrdinalIgnoreCase) ? "the signed-in user" : "System";
        return $"Installs as {who}, with up to {project.Intune.MaxRuntimeMinutes} minutes to finish.";
    }

    private static int Count(DeploymentFlow flow) => flow.Pre.Count + flow.Main.Count + flow.Post.Count;

    public static string Plural(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    /// <summary>"today at 14:05", "yesterday" or "on 3 Dec".</summary>
    public static string When(DateTimeOffset? time)
    {
        if (time is null)
        {
            return string.Empty;
        }

        var local = time.Value.ToLocalTime();
        var days = (DateTime.Today - local.Date).Days;
        return days switch
        {
            0 => $"today at {local:HH:mm}",
            1 => "yesterday",
            < 7 => $"on {local:dddd}",
            _ => $"on {local:d MMM}",
        };
    }
}
