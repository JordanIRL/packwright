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

    public override string Subtitle => "Where this package is up to, and what to do next. Each step opens the page where it's done.";

    public override string Icon => "route";

    public ProjectSession Session => _session;

    [ObservableProperty] public partial IReadOnlyList<StageViewModel> Stages { get; set; } = [];

    [ObservableProperty] public partial IReadOnlyList<GuideStepViewModel> Steps { get; set; } = [];

    [ObservableProperty] public partial GuideStepViewModel? Next { get; set; }

    [ObservableProperty] public partial string StageTitle { get; set; } = string.Empty;

    [ObservableProperty] public partial string StageDescription { get; set; } = string.Empty;

    [ObservableProperty] public partial bool ChangedSinceBuild { get; set; }

    public bool HasNext => Next is not null;

    public bool IsComplete => Next is null;

    public string AppTitle => _session.DisplayName;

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

        var current = (int)state.Stage;
        Stages = PackageWorkflow.Stages.Select(s => new StageViewModel(s, (int)s < current, (int)s == current, (int)s == PackageWorkflow.Stages.Count - 1)).ToList();
        var next = state.Next;
        Steps = state.Steps.Select((s, i) => new GuideStepViewModel(this, s, i + 1, next is not null && s.Key == next.Key && s.Title == next.Title)).ToList();
        Next = Steps.FirstOrDefault(s => s.IsNext);
        StageTitle = state.StageTitle;
        StageDescription = PackageWorkflow.StageDescription(state.Stage);
        ChangedSinceBuild = state.ChangedSinceBuild;
        OnPropertyChanged(nameof(AppTitle));
        OnPropertyChanged(nameof(AppDetail));
    }

    [RelayCommand]
    private void Go(GuideStepViewModel step) => _main.GoToGuideStep(step.Key);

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
