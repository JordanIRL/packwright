using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Models;
using Packwright.Core.Validation;
using Packwright.Core.Workflow;

namespace Packwright.App.ViewModels;

/// <summary>Review the defaults and perform the next action without visiting every editor.</summary>
public sealed partial class OverviewPageViewModel : PageViewModel
{
    private readonly MainWindowViewModel _main;

    public OverviewPageViewModel(MainWindowViewModel main, ProjectSession session, BuildPageViewModel build, IntunePageViewModel intune)
    {
        _main = main;
        Session = session;
        Build = build;
        Intune = intune;
        Build.PropertyChanged += OnBuildPropertyChanged;
        Build.Installer.PropertyChanged += OnInstallerPropertyChanged;
        Session.PropertyChanged += OnSessionPropertyChanged;
    }

    public override void Dispose()
    {
        Build.PropertyChanged -= OnBuildPropertyChanged;
        Build.Installer.PropertyChanged -= OnInstallerPropertyChanged;
        Session.PropertyChanged -= OnSessionPropertyChanged;
    }

    private void OnBuildPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Build.IsBuilding) or nameof(Build.HasToolkits) or nameof(Build.IsGettingToolkit)
            or nameof(Build.HasPublishFiles) or nameof(Build.HasSandboxFiles))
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
    public AppInfo App => Session.Project.App;
    public bool HasProjectFile => Session.FilePath is not null;
    public bool NeedsPublisher => string.IsNullOrWhiteSpace(App.Vendor);
    public bool NeedsVersion => string.IsNullOrWhiteSpace(App.Version);
    public IAsyncRelayCommand SaveAsCommand => _main.SaveAsCommand;

    [ObservableProperty] public partial IReadOnlyList<PackageRow> Rows { get; set; } = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(NeedsToolkit), nameof(ShowArchive), nameof(NeedsName), nameof(ShowContinue),
        nameof(ReviewSwitches), nameof(PrimaryAction))]
    public partial OverviewAction Next { get; private set; } = new("build", "", "", "", "hammer");

    public bool NeedsToolkit => Next.Key == "toolkit";
    public bool NeedsName => Next.Key == "name";
    public bool ShowArchive => Next.Key is "test" or "built-warnings";
    public bool ShowContinue => Next.Key is not ("name" or "progress" or "verifying");
    public bool ReviewSwitches => Next.Key == "switches";
    public bool PrimaryAction => Next.Key is not ("checking" or "switches");

    public override void OnShown() => Build.RefreshOutputs();
    public override void OnProjectChanged() => Refresh();

    private void Refresh()
    {
        if (Session.Workflow is not { } state)
        {
            return;
        }

        OnPropertyChanged(nameof(HasProjectFile));
        OnPropertyChanged(nameof(NeedsPublisher));
        OnPropertyChanged(nameof(NeedsVersion));
        Next = NextAction(state);
        var project = Session.Project;
        var installer = InstallerSwitches.MainInstaller(project);
        string Summary(string key) => state.Steps.First(s => s.Key == key).Summary;
        var detection = project.Detection.Rules is [{ Kind: DetectionKind.Msi } rule] && DetectionSuggestions.IsProductCode(rule.ProductCode)
            ? "MSI product code" + (rule.CheckProductVersion ? $"  ·  Version {DetectionRule.OperatorText(rule.Operator)} {rule.ProductVersion}" : "")
            : Summary("detection");

        Rows =
        [
            new("installer", "scan-search", "Installer", installer?.FileName ?? "Add an installer"),
            new("install", "download", "Install", Steps(project.Install)),
            new("uninstall", "trash", "Uninstall", Steps(project.Uninstall)),
            new("experience", "app-window", "User experience", Summary("experience")),
            new("detection", "search", "Detection", detection),
            new("intune", "cloud-upload", "Intune", $"{project.Intune.MaxRuntimeMinutes} min limit  ·  {Intune.SelectedRestartBehavior.Display}"
                + (project.Intune.RemovalScope == RemovalScope.Everywhere ? "  ·  Remediation for all copies" : "  ·  Remediation for user profiles")),
        ];
    }

    private static string Steps(DeploymentFlow flow)
    {
        var count = flow.EnabledStepCount;
        if (count != 1 || flow.Main.FirstOrDefault(s => s.Enabled) is not { } step)
        {
            return PackageWorkflow.Plural(count, "step");
        }

        return step.Type switch
        {
            "msi" when step.Get("Action") == "Uninstall" && step.Has("ProductCode") => "Remove by MSI product code",
            "msi" when step.Get("Action") == "Install" && !step.Has("ArgumentList") => "Silent MSI install",
            "uninstall-app" when step.Has("Name") => $"Remove {step.Get("Name")} from Installed apps",
            "exe" when step.Has("ArgumentList") && !step.GetBool("SecureArgumentList") => $"Run {step.Get("FilePath")}  {step.Get("ArgumentList")}",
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
        var warnings = Session.Issues.Where(i => i.Severity == IssueSeverity.Warning && i.Area != IssueArea.Application).ToList();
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

public sealed record PackageRow(string Key, string Icon, string Title, string Summary);

public sealed record OverviewAction(string Key, string Title, string Summary, string Label, string Icon, bool Attention = false);
