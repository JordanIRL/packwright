using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Models;
using Packwright.Core.Validation;
using Packwright.Core.Workflow;

namespace Packwright.App.ViewModels;

public enum OverviewTab
{
    Summary,
    Details,
    Toolkit,
    Extensions,
}

/// <summary>Review the package defaults, monitor readiness, and jump to any hub or app detail.</summary>
public sealed partial class OverviewPageViewModel : PageViewModel
{
    private readonly MainWindowViewModel _main;
    private readonly PackageRow _installerRow = new("installer", "scan-search", "Installer & files");
    private readonly PackageRow _deploymentRow = new("install", "list-checks", "Deployment steps");
    private readonly PackageRow _experienceRow = new("experience", "app-window", "User experience");
    private readonly PackageRow _detectionRow = new("detection", "search", "Detection");
    private readonly PackageRow _intuneRow = new("intune", "cloud-upload", "Intune & removal");
    private readonly PackageRow _toolkitRow = new("build", "layers", "Toolkit & output");

    private readonly PipelineStageItem _configureStage = new("Configure", "App details, switches and detection");
    private readonly PipelineStageItem _buildStage = new("Build", "Create PSADT package and .intunewin");
    private readonly PipelineStageItem _testStage = new("Test", "Verify install and uninstall in Sandbox");
    private readonly PipelineStageItem _publishStage = new("Publish", "Upload to Intune and assign");

    public OverviewPageViewModel(
        MainWindowViewModel main,
        ProjectSession session,
        BuildPageViewModel build,
        IntunePageViewModel intune,
        ApplicationPageViewModel application,
        AppIconViewModel appIcon)
    {
        _main = main;
        Session = session;
        Build = build;
        Intune = intune;
        Application = application;
        AppIcon = appIcon;
        Rows = [_installerRow, _deploymentRow, _experienceRow, _detectionRow, _intuneRow, _toolkitRow];
        PipelineSteps = [_configureStage, _buildStage, _testStage, _publishStage];

        Build.PropertyChanged += OnBuildPropertyChanged;
        Build.Installer.PropertyChanged += OnInstallerPropertyChanged;
        Session.PropertyChanged += OnSessionPropertyChanged;
    }

    public override void Dispose()
    {
        Build.PropertyChanged -= OnBuildPropertyChanged;
        Build.Installer.PropertyChanged -= OnInstallerPropertyChanged;
        Session.PropertyChanged -= OnSessionPropertyChanged;
        Application.Dispose();
    }

    private void OnBuildPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Build.IsBuilding) or nameof(Build.HasToolkits) or nameof(Build.IsGettingToolkit)
            or nameof(Build.HasPublishFiles) or nameof(Build.HasSandboxFiles) or nameof(Build.OutputPath))
        {
            Refresh();
        }
    }

    private void OnInstallerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Build.Installer.IsCheckingInstaller))
        {
            Refresh();
        }
    }

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Session.IsCheckingSources))
        {
            Refresh();
        }
    }

    public override string Title => "Overview";
    public override string Subtitle => string.Empty;
    public override string Icon => "package";

    public ProjectSession Session { get; }
    public BuildPageViewModel Build { get; }
    public IntunePageViewModel Intune { get; }
    public ApplicationPageViewModel Application { get; }
    public AppIconViewModel AppIcon { get; }
    public AppInfo App => Session.Project.App;
    public bool HasProjectFile => Session.FilePath is not null;
    public bool NeedsPublisher => string.IsNullOrWhiteSpace(App.Vendor);
    public bool NeedsVersion => string.IsNullOrWhiteSpace(App.Version);
    public IAsyncRelayCommand SaveAsCommand => _main.SaveAsCommand;

    [ObservableProperty] public partial OverviewTab SelectedTab { get; set; } = OverviewTab.Summary;

    public bool IsSummaryTab => SelectedTab == OverviewTab.Summary;

    public bool IsDetailsTab => SelectedTab != OverviewTab.Summary;

    partial void OnSelectedTabChanged(OverviewTab value)
    {
        OnPropertyChanged(nameof(IsSummaryTab));
        OnPropertyChanged(nameof(IsDetailsTab));
        if (value != OverviewTab.Summary)
        {
            Application.ActiveSection = value;
            Application.OnShown();
        }
    }

    public void SelectSummary() => SelectedTab = OverviewTab.Summary;

    public void SelectDetails() => SelectedTab = OverviewTab.Details;

    public void SelectToolkit() => SelectedTab = OverviewTab.Toolkit;

    public void SelectExtensions() => SelectedTab = OverviewTab.Extensions;

    /// <summary>Stable 6-tile readiness grid updated in-place to avoid visual tree churn.</summary>
    public IReadOnlyList<PackageRow> Rows { get; }

    /// <summary>4-stage workflow stepper (Configure → Build → Test → Publish), updated in-place.</summary>
    public IReadOnlyList<PipelineStageItem> PipelineSteps { get; }

    [ObservableProperty] public partial IReadOnlyList<ValidationIssueView> AttentionIssues { get; private set; } = [];

    public bool HasAttentionIssues => AttentionIssues.Count > 0;

    partial void OnAttentionIssuesChanged(IReadOnlyList<ValidationIssueView> value) => OnPropertyChanged(nameof(HasAttentionIssues));

    [ObservableProperty, NotifyPropertyChangedFor(nameof(NeedsToolkit), nameof(ShowArchive), nameof(NeedsName), nameof(ShowContinue),
        nameof(ReviewSwitches), nameof(PrimaryAction))]
    public partial OverviewAction Next { get; private set; } = new("build", "", "", "", "hammer");

    public bool NeedsToolkit => Next.Key == "toolkit";
    public bool NeedsName => Next.Key == "name";
    public bool ShowArchive => Next.Key is "test" or "built-warnings";
    public bool ShowContinue => Next.Key is not ("name" or "progress" or "verifying");
    public bool ReviewSwitches => Next.Key == "switches";
    public bool PrimaryAction => Next.Key is not ("checking" or "switches");
    public bool IsProgressBusy => Build.IsBuilding || Build.Installer.IsCheckingInstaller || Session.IsCheckingSources || Build.IsGettingToolkit;

    private bool CanContinue() => !Session.IsCheckingSources && !Build.IsGettingToolkit;

    private bool CanOpenArchive() => !Session.IsCheckingSources && ShowArchive;

    public override void OnShown()
    {
        AppIcon.Refresh();
        Application.OnShown();
        Build.RefreshOutputs();
        Refresh();
    }

    public override void OnProjectChanged()
    {
        AppIcon.Refresh();
        Application.OnProjectChanged();
        Refresh();
    }

    internal void Refresh()
    {
        if (Session.Workflow is not { } state)
        {
            return;
        }

        OnPropertyChanged(nameof(HasProjectFile));
        OnPropertyChanged(nameof(NeedsPublisher));
        OnPropertyChanged(nameof(NeedsVersion));
        OnPropertyChanged(nameof(IsProgressBusy));
        Next = NextAction(state);
        ContinueCommand.NotifyCanExecuteChanged();
        OpenArchiveCommand.NotifyCanExecuteChanged();

        var project = Session.Project;
        var installer = InstallerSwitches.MainInstaller(project);
        string Summary(string key) => state.Steps.FirstOrDefault(s => s.Key == key)?.Summary ?? string.Empty;
        GuideState StepState(params string[] keys) => state.Steps.FirstOrDefault(s => keys.Contains(s.Key))?.State ?? GuideState.Todo;
        bool HasErrors(params IssueArea[] areas) => Session.Issues.Any(i => i.Severity == IssueSeverity.Error && areas.Contains(i.Area));
        bool HasWarnings(params IssueArea[] areas) => Session.Issues.Any(i => i.Severity == IssueSeverity.Warning && areas.Contains(i.Area));

        string AreaTone(GuideState guide, params IssueArea[] areas) =>
            HasErrors(areas) ? "Error"
            : guide == GuideState.Attention || HasWarnings(areas) ? "Warning"
            : guide == GuideState.Done ? "Success"
            : "Default";

        // 1. Installer & files
        var fileCount = project.Files.Count;
        var installerText = installer is null
            ? (fileCount == 0 ? "Add an installer" : PackageWorkflow.Plural(fileCount, "file"))
            : fileCount <= 1
                ? installer.FileName
                : $"{installer.FileName} · +{fileCount - 1} more";
        var installerTone = AreaTone(StepState("installer"), IssueArea.Files);
        _installerRow.Update(installerText, installerTone, StatusWord(installerTone, installer is null ? "Needed" : "Ready"));

        // 2. Deployment steps
        var deployText = $"{Steps(project.Install)} · {Steps(project.Uninstall)}";
        var deployTone = AreaTone(StepState("install", "uninstall", "repair", "upgrade", "script"), IssueArea.Install, IssueArea.Uninstall, IssueArea.Repair, IssueArea.Upgrade, IssueArea.Script);
        _deploymentRow.Update(deployText, deployTone, StatusWord(deployTone, "Ready"));

        // 3. User experience
        var expTone = AreaTone(StepState("experience"), IssueArea.Experience);
        _experienceRow.Update(Summary("experience"), expTone, StatusWord(expTone, "Ready"));

        // 4. Detection
        var detection = project.Detection.Rules is [{ Kind: DetectionKind.Msi } rule] && DetectionSuggestions.IsProductCode(rule.ProductCode)
            ? "MSI product code" + (rule.CheckProductVersion ? $" · Version {DetectionRule.OperatorText(rule.Operator)} {rule.ProductVersion}" : "")
            : Summary("detection");
        var detTone = AreaTone(StepState("detection"), IssueArea.Detection);
        _detectionRow.Update(detection, detTone, StatusWord(detTone, "Ready"));

        // 5. Intune & remediation
        var intuneSummary = $"{project.Intune.MaxRuntimeMinutes} min · {Intune.SelectedRestartBehavior.Display}"
            + (project.Intune.RemovalScope == RemovalScope.Everywhere ? " · All copies" : " · User profiles");
        var intuneTone = AreaTone(StepState("intune"), IssueArea.Intune);
        _intuneRow.Update(intuneSummary, intuneTone, StatusWord(intuneTone, "Ready"));

        // 6. Toolkit & output
        var toolkitName = Build.DefaultToolkit?.Display;
        var outputLabel = Build.OutputPath is { } outPath
            ? (Path.GetFileName(Path.TrimEndingDirectorySeparator(outPath)) is { Length: > 0 } leaf ? leaf : outPath)
            : "Output beside project";
        var toolkitText = string.IsNullOrEmpty(toolkitName)
            ? "Download PSAppDeployToolkit to build"
            : $"PSADT {toolkitName} · {outputLabel}";
        var toolkitTone = !Build.HasToolkits ? "Warning"
            : HasErrors(IssueArea.Toolkit) ? "Error"
            : "Success";
        _toolkitRow.Update(toolkitText, toolkitTone, !Build.HasToolkits ? "Needed" : "Ready");

        // Pipeline stages
        var built = state.Stage is WorkflowStage.Built or WorkflowStage.Tested && Build.HasPublishFiles && Build.HasSandboxFiles;
        var tested = state.Stage == WorkflowStage.Tested && built;
        var testStep = state.Steps.First(s => s.Key == "test");
        var testFailed = built && testStep.State == GuideState.Attention;
        var configDone = state.ErrorCount == 0 && Build.HasToolkits && installer is not null;

        _configureStage.Update(
            configDone ? "Success" : state.ErrorCount > 0 ? "Error" : "Warning",
            !configDone,
            configDone ? "Ready" : state.ErrorCount > 0 ? $"{PackageWorkflow.Plural(state.ErrorCount, "problem")} to fix" : "Needs attention");

        _buildStage.Update(
            Build.IsBuilding ? "Accent" : built ? "Success" : state.ChangedSinceBuild ? "Warning" : configDone ? "Accent" : "Default",
            configDone && !built,
            Build.IsBuilding ? "Building…" : built ? $"{Build.IntuneWinSize}" : state.ChangedSinceBuild ? "Rebuild needed" : "Not built yet");

        _testStage.Update(
            testFailed ? "Error" : tested ? "Success" : built ? "Accent" : "Default",
            built && !tested,
            testFailed ? "Checks failed" : tested ? "Passed in Sandbox" : built ? "Ready to test" : "Build first");

        _publishStage.Update(
            tested && Build.CanPublish ? "Accent" : built && Build.CanPublish ? "Default" : "Default",
            tested && Build.CanPublish,
            Build.CanPublish ? "Publish-IntuneApp.ps1 ready" : "Build first");

        // Actionable attention list (errors + warnings other than inline-guided Publisher/Version).
        AttentionIssues = ValidationIssueView.From(
            Session.Issues.Where(i => i.Severity == IssueSeverity.Error || (i.Severity == IssueSeverity.Warning && !IsInlineAppDetailWarning(i))).Take(5));
    }

    private static bool IsInlineAppDetailWarning(ValidationIssue issue)
    {
        if (issue.Severity != IssueSeverity.Warning || issue.Area != IssueArea.Application)
        {
            return false;
        }

        if (issue.Target is string target && (target.Equals("Vendor", StringComparison.OrdinalIgnoreCase)
            || target.Equals("Publisher", StringComparison.OrdinalIgnoreCase)
            || target.Equals("Version", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return issue.Target is null
            && (issue.Message.Contains("publisher", StringComparison.OrdinalIgnoreCase)
                || issue.Message.Contains("application version", StringComparison.OrdinalIgnoreCase));
    }

    private static string StatusWord(string tone, string ok) => tone switch
    {
        "Error" => "Fix",
        "Warning" => "Check",
        "Success" => ok,
        _ => "Set up",
    };

    private static string Steps(DeploymentFlow flow)
    {
        var count = flow.EnabledStepCount;
        if (count != 1 || flow.Main.FirstOrDefault(s => s.Enabled) is not { } step)
        {
            return PackageWorkflow.Plural(count, "step");
        }

        return step.Type switch
        {
            "msi" when step.Get("Action") == "Uninstall" && step.Has("ProductCode") => "MSI uninstall",
            "msi" when step.Get("Action") == "Install" && !step.Has("ArgumentList") => "Silent MSI install",
            "uninstall-app" when step.Has("Name") => $"Remove {step.Get("Name")}",
            "uninstall-app" when step.Has("ProductCode") => "MSI uninstall",
            "exe" when step.Has("ArgumentList") && !step.GetBool("SecureArgumentList") => $"Run {step.Get("FilePath")} {step.Get("ArgumentList")}",
            _ => StepCatalog.Find(step.Type)?.Title ?? "1 step",
        };
    }

    private OverviewAction NextAction(WorkflowState state)
    {
        if (Build.IsBuilding)
        {
            return new("progress", "Building package…", "", "", "hammer");
        }

        if (state.Next is { Issue: not null } error)
        {
            return error.Key == "application" && string.IsNullOrWhiteSpace(App.Name)
                ? new("name", "Enter an app name", "This name appears in Company Portal and the package filename.", "Enter name", "triangle-alert", true)
                : new(error.Key, error.Title, error.Summary, error.Action, "triangle-alert", true);
        }

        if (Session.IsCheckingSources)
        {
            return new("verifying", "Checking the package…", "Comparing source files with the last build.", "", "scan-search");
        }

        if (Build.Installer.IsCheckingInstaller && Build.HasToolkits)
        {
            return new("checking", "Checking the installer…", "Looking for silent switches and detection details. Skip to keep the current settings.",
                "Skip checks", "scan-search");
        }

        var built = state.Stage is WorkflowStage.Built or WorkflowStage.Tested;
        if (built && Build.HasPublishFiles && Build.HasSandboxFiles)
        {
            var tested = state.Stage == WorkflowStage.Tested;
            var test = state.Steps.First(s => s.Key == "test");
            var failed = test.State == GuideState.Attention;
            if (failed || tested)
            {
                return new("test", failed ? "Test failed" : "Package tested", test.Summary, "View results",
                    failed ? "triangle-alert" : "circle-check", failed);
            }

            var archive = $"{Build.IntuneWinName}  ·  {Build.IntuneWinSize}";
            return Build.HasResultWarnings
                ? new("built-warnings", "Built with warnings", archive, "View warnings", "triangle-alert", true)
                : new("test", "Package built", archive, "View tests", "circle-check");
        }

        // An unverified EXE can still be packaged for a test. Show any missing steps or rules first.
        var uncertain = state.Next is { Key: "installer", State: GuideState.Attention };
        var pending = uncertain ? state.Steps.FirstOrDefault(s => s.Key != "installer" && s.State != GuideState.Done) : state.Next;
        if (!built && pending is { Key: not ("build" or "test") } next)
        {
            return new(next.Key, next.Title, next.Summary, next.Action, "triangle-alert", true);
        }

        if (!Build.HasToolkits)
        {
            return new("toolkit", "Add PSAppDeployToolkit", "Download the stable release from GitHub for your first build.",
                Build.IsGettingToolkit ? "Downloading…" : "Download toolkit", "layers");
        }

        if (built)
        {
            var missing = !Build.HasPublishFiles ? "Intune files" : "Windows Sandbox test files";
            return new("build", "Rebuild to restore the output", $"The {missing} are missing or belong to a different build.",
                Build.BuildLabel, "triangle-alert", true);
        }

        // The two optional app details already show guidance beside their inputs.
        var warnings = Session.Issues.Where(i => i.Severity == IssueSeverity.Warning && !IsInlineAppDetailWarning(i)).ToList();
        if (warnings.Count > 0)
        {
            return new("warnings", $"Review {PackageWorkflow.Plural(warnings.Count, "warning")}",
                warnings[0].Message, "View warnings", "triangle-alert", true);
        }

        if (uncertain)
        {
            return new("switches", "Check the silent install", "The switches are unverified. Review them before deploying.",
                Build.BuildLabel, "triangle-alert", true);
        }

        var destination = Build.OutputPath is { } path ? $"Output folder  ·  {path}"
            : "Your .intunewin file will be in the Output folder beside your project.";
        return new("build", state.ChangedSinceBuild ? "Rebuild to include changes" : "Ready to build",
            destination, Build.BuildLabel, "hammer");
    }

    [RelayCommand]
    private void Open(string key) => _main.GoToSection(key);

    [RelayCommand]
    private void GoToIssue(ValidationIssueView? item)
    {
        if (item is not null)
        {
            _main.GoTo(item.Issue);
        }
    }

    [RelayCommand(CanExecute = nameof(CanOpenArchive))]
    private void OpenArchive()
    {
        if (Build.OpenOutputCommand.CanExecute("Intune"))
        {
            Build.OpenOutputCommand.Execute("Intune");
        }
    }

    [RelayCommand(CanExecute = nameof(CanContinue))]
    private async Task Continue()
    {
        var action = Next;
        _main.RefreshSession(force: true);
        if (Next.Key != action.Key || _main.Session != Session)
        {
            return;
        }

        if (Session.Workflow?.Next?.Issue is { } issue)
        {
            _main.GoTo(issue);
        }
        else if (action.Key == "checking")
        {
            Build.SkipChecksCommand.Execute(null);
        }
        else if (action.Key == "toolkit")
        {
            if (Build.GetToolkitCommand.CanExecute(null))
            {
                await Build.GetToolkitCommand.ExecuteAsync(null);
            }
        }
        else if (action.Key is "build" or "switches")
        {
            if (Build.BuildCommand.CanExecute(null))
            {
                await Build.BuildCommand.ExecuteAsync(null);
            }
        }
        else if (action.Key == "built-warnings")
        {
            Open("build");
        }
        else
        {
            Open(action.Key);
        }
    }
}

public sealed partial class PackageRow(string key, string icon, string title) : ObservableObject
{
    public string Key { get; } = key;
    public string Icon { get; } = icon;
    public string Title { get; } = title;

    [ObservableProperty] public partial string Summary { get; private set; } = string.Empty;
    [ObservableProperty] public partial string StatusTone { get; private set; } = "Default";
    [ObservableProperty] public partial string StatusText { get; private set; } = string.Empty;

    internal void Update(string summary, string tone, string statusText)
    {
        Summary = summary;
        StatusTone = tone;
        StatusText = statusText;
    }
}

public sealed partial class PipelineStageItem(string title, string subtitle) : ObservableObject
{
    public string Title { get; } = title;
    public string Subtitle { get; } = subtitle;

    [ObservableProperty] public partial string Tone { get; private set; } = "Default";
    [ObservableProperty] public partial bool IsCurrent { get; private set; }
    [ObservableProperty] public partial string Detail { get; private set; } = string.Empty;

    internal void Update(string tone, bool isCurrent, string detail)
    {
        Tone = tone;
        IsCurrent = isCurrent;
        Detail = detail;
    }
}

public sealed record OverviewAction(string Key, string Title, string Summary, string Label, string Icon, bool Attention = false);
