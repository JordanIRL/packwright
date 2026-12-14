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

    public OverviewPageViewModel(MainWindowViewModel main, ProjectSession session, BuildPageViewModel build)
    {
        _main = main;
        Session = session;
        Build = build;
        Build.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(Build.IsBuilding) or nameof(Build.HasToolkits) or nameof(Build.IsGettingToolkit))
            {
                Refresh();
            }
        };
    }

    public override string Title => "Overview";
    public override string Subtitle => string.Empty;
    public override string Icon => "package";

    public ProjectSession Session { get; }
    public BuildPageViewModel Build { get; }
    public AppInfo App => Session.Project.App;
    public string SaveLabel => Session.FilePath is null ? "Save project" : "Save as…";
    public IAsyncRelayCommand SaveAsCommand => _main.SaveAsCommand;

    [ObservableProperty] public partial IReadOnlyList<PackageRow> Rows { get; set; } = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(NeedsToolkit))]
    public partial OverviewAction Next { get; private set; } = new("build", "", "", "", "hammer");

    public bool NeedsToolkit => Next.Key == "toolkit";

    public override void OnShown() => Refresh();
    public override void OnProjectChanged() => Refresh();

    private void Refresh()
    {
        if (Session.Workflow is not { } state)
        {
            return;
        }

        OnPropertyChanged(nameof(SaveLabel));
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
            new("intune", "cloud-upload", "Intune", Summary("intune")),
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
            return new("progress", "Building package…", "You can keep working while the build runs.", "View progress", "hammer");
        }

        if (state.Next is { } next && next.Key is not ("build" or "test"))
        {
            return new(next.Key, next.Title, next.Summary, next.Action, "triangle-alert", true);
        }

        if (state.Stage is WorkflowStage.Built or WorkflowStage.Tested)
        {
            var tested = state.Stage == WorkflowStage.Tested;
            var test = state.Steps.First(s => s.Key == "test");
            var failed = test.State == GuideState.Attention;
            return new("test", failed ? "Test failed" : tested ? "Package tested" : "Package built",
                test.Summary, failed || tested ? "View results" : "View tests", failed ? "triangle-alert" : "circle-check", failed);
        }

        if (!Build.HasToolkits)
        {
            return new("toolkit", "Add PSAppDeployToolkit", "Download the stable release from GitHub for your first build.",
                Build.IsGettingToolkit ? "Downloading…" : "Download toolkit", "layers");
        }

        if (state.WarningCount > 0)
        {
            return new("warnings", $"Review {PackageWorkflow.Plural(state.WarningCount, "warning")}",
                Session.Issues.First(i => i.Severity == IssueSeverity.Warning).Message, "View warnings", "triangle-alert", true);
        }

        var destination = Build.OutputPath is { } path ? $"Output folder  ·  {path}"
            : "Your package will go in its own folder under Output, beside your project.";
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
        else if (action.Key == "toolkit")
        {
            await Build.GetToolkitCommand.ExecuteAsync(null);
        }
        else if (action.Key == "build")
        {
            _main.Navigate(Build);
            if (Build.BuildCommand.CanExecute(null))
            {
                await Build.BuildCommand.ExecuteAsync(null);
            }
        }
        else
        {
            Open(action.Key);
        }
    }
}

public sealed record PackageRow(string Key, string Icon, string Title, string Summary);

public sealed record OverviewAction(string Key, string Title, string Summary, string Label, string Icon, bool Attention = false);
