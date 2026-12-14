using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.Core.Workflow;

namespace Packwright.App.ViewModels;

/// <summary>Where the open package is in the workflow and what's left to do, step by step.</summary>
public sealed partial class OverviewPageViewModel : PageViewModel
{
    private readonly MainWindowViewModel _main;
    private readonly ProjectSession _session;

    public OverviewPageViewModel(MainWindowViewModel main, ProjectSession session)
    {
        _main = main;
        _session = session;
        _session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ProjectSession.Workflow))
            {
                Refresh();
            }
        };
        Refresh();
    }

    public override string Title => "Overview";

    public override string Subtitle => "Follow the next step or open any part of the package to review it.";

    public override string Icon => "route";

    public ProjectSession Session => _session;

    [ObservableProperty] public partial IReadOnlyList<StageViewModel> Stages { get; set; } = [];

    [ObservableProperty] public partial IReadOnlyList<GuideStepViewModel> Steps { get; set; } = [];

    [ObservableProperty] public partial GuideStepViewModel? Next { get; set; }

    [ObservableProperty] public partial string StageTitle { get; set; } = string.Empty;

    [ObservableProperty] public partial string StageDescription { get; set; } = string.Empty;

    [ObservableProperty] public partial bool ChangedSinceBuild { get; set; }

    [ObservableProperty] public partial string ProgressText { get; set; } = string.Empty;

    public bool HasNext => Next is not null;

    public bool IsComplete => Next is null;

    public string AppTitle => _session.DisplayName;

    public string SaveLabel => _session.FilePath is null ? "Save project" : "Save as…";

    public IAsyncRelayCommand SaveAsCommand => _main.SaveAsCommand;

    public string AppDetail
    {
        get
        {
            var app = _session.Project.App;
            var parts = new[] { app.Vendor, app.Architecture }.Where(p => !string.IsNullOrWhiteSpace(p));
            return string.Join(", ", parts);
        }
    }

    partial void OnNextChanged(GuideStepViewModel? value)
    {
        OnPropertyChanged(nameof(HasNext));
        OnPropertyChanged(nameof(IsComplete));
    }

    public override void OnShown() => Refresh();

    private void Refresh()
    {
        if (_session.Workflow is not { } state)
        {
            return;
        }

        var needsToolkit = state.Stage == WorkflowStage.ReadyToBuild && !_main.SettingsPage.HasToolkits;
        var stage = needsToolkit ? WorkflowStage.SettingUp : state.Stage;
        var current = (int)stage;
        Stages = PackageWorkflow.Stages.Select(s => new StageViewModel(s, (int)s < current, (int)s == current, (int)s == PackageWorkflow.Stages.Count - 1)).ToList();
        var next = state.Next;
        var setup = new GuideStep("toolkit", "Add PSAppDeployToolkit", "Choose a toolkit version in Settings before your first build.", GuideState.Todo, "Open Settings");
        Steps = state.Steps.Select((s, i) => new GuideStepViewModel(this, needsToolkit && s.Key == "build" ? setup : s, i + 1, s == next)).ToList();
        Next = Steps.FirstOrDefault(s => s.IsNext);
        ProgressText = $"{Steps.Count(s => s.IsDone)} of {Steps.Count} complete";
        StageTitle = PackageWorkflow.StageTitle(stage);
        StageDescription = needsToolkit ? "Add a toolkit on this computer to build the package." : PackageWorkflow.StageDescription(stage);
        ChangedSinceBuild = state.ChangedSinceBuild;
        OnPropertyChanged(nameof(AppTitle));
        OnPropertyChanged(nameof(SaveLabel));
        OnPropertyChanged(nameof(AppDetail));
    }

    [RelayCommand]
    private void Go(GuideStepViewModel step) => _main.GoToGuideStep(step.Step);

    [RelayCommand]
    private void ShowApps() => _main.Navigate<AppsPageViewModel>();
}

/// <summary>A stage on the track at the top of the overview.</summary>
public sealed class StageViewModel(WorkflowStage stage, bool isDone, bool isCurrent, bool isLast)
{
    public WorkflowStage Stage { get; } = stage;

    public string Title => PackageWorkflow.StageTitle(Stage);

    public bool IsDone { get; } = isDone;

    public bool IsCurrent { get; } = isCurrent;

    public bool IsAhead => !IsDone && !IsCurrent;

    public bool HasConnector => !isLast;
}

/// <summary>A step of the packaging guide.</summary>
public sealed class GuideStepViewModel(OverviewPageViewModel owner, GuideStep step, int number, bool isNext)
{
    public OverviewPageViewModel Owner { get; } = owner;

    public GuideStep Step { get; } = step;

    public string Key => Step.Key;

    public string Number { get; } = number.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public string Title => Step.Title;

    public string Summary => Step.Summary;

    public string Action => Step.Action;

    public string ActionLabel => $"{Action} — {Title}";

    public string NextLabel => Step.Issue is not null ? "Fix before building" : NeedsAttention ? "Needs attention" : "Next step";

    public bool IsNext { get; } = isNext;

    public bool IsDone => Step.State == GuideState.Done;

    public bool NeedsAttention => Step.State == GuideState.Attention;

    public bool IsTodo => Step.State == GuideState.Todo;

    public string StateText => Step.State switch
    {
        GuideState.Done => "Done",
        GuideState.Attention => "Needs attention",
        _ => "To do",
    };
}
