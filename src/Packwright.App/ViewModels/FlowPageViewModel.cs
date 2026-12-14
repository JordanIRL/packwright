using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Models;

namespace Packwright.App.ViewModels;

/// <summary>Install, uninstall or repair: three phases of steps and the editor for the selected one.</summary>
public sealed partial class FlowPageViewModel : PageViewModel
{
    private readonly MainWindowViewModel _main;
    private readonly ProjectSession _session;

    public FlowPageViewModel(MainWindowViewModel main, ProjectSession session, DeploymentType type)
    {
        _main = main;
        _session = session;
        Type = type;
        var flow = session.Project.GetFlow(type);
        Phases =
        [
            new PhaseViewModel(this, Phase.Pre, flow.Pre),
            new PhaseViewModel(this, Phase.Main, flow.Main),
            new PhaseViewModel(this, Phase.Post, flow.Post),
        ];
        Palette = new StepPaletteViewModel(this);
        RefreshToolkitActions();
        SelectedStep = Phases.SelectMany(p => p.Steps).FirstOrDefault();
    }

    public DeploymentType Type { get; }

    public override string Title => Type.ToString();

    public override string Subtitle => Type switch
    {
        DeploymentType.Install => "What happens when the package installs, in order.",
        DeploymentType.Uninstall => "What happens when the package is removed, in order.",
        _ => "What happens when the package is repaired, in order.",
    };

    public override string Icon => Type switch
    {
        DeploymentType.Install => "download",
        DeploymentType.Uninstall => "trash",
        _ => "wrench",
    };

    public ProjectSession Session => _session;

    public ObservableCollection<PhaseViewModel> Phases { get; }

    public StepPaletteViewModel Palette { get; }

    [ObservableProperty] public partial StepViewModel? SelectedStep { get; set; }

    [ObservableProperty] public partial ImportSummaryViewModel? ImportSummary { get; set; }

    public bool HasSelection => SelectedStep is not null;

    public bool IsEmpty => Phases.All(p => p.Steps.Count == 0);

    public string Verb => Type switch
    {
        DeploymentType.Install => "install",
        DeploymentType.Uninstall => "uninstall",
        _ => "repair",
    };

    partial void OnSelectedStepChanged(StepViewModel? oldValue, StepViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.IsSelected = false;
        }

        if (newValue is not null)
        {
            newValue.IsSelected = true;
        }

        foreach (var phase in Phases)
        {
            if (newValue is null || !phase.Steps.Contains(newValue))
            {
                phase.SelectedStep = null;
            }
            else
            {
                phase.SelectedStep = newValue;
            }
        }

        OnPropertyChanged(nameof(HasSelection));
    }

    public override void OnShown()
    {
        RefreshToolkitActions();
        RefreshProblems();

        // Other pages (such as the installer's switches) can change step values while this page is hidden.
        foreach (var step in Phases.SelectMany(p => p.Steps))
        {
            step.OnValuesChanged();
        }

        OnPropertyChanged(nameof(Flowchart));
    }

    public override void OnProjectChanged()
    {
        RefreshToolkitActions();
        RefreshProblems();
        if (ShowFlowchart)
        {
            OnPropertyChanged(nameof(Flowchart));
        }
    }

    /// <summary>Shows what the deployment does on a device as a flowchart instead of the list of steps.</summary>
    [ObservableProperty] public partial bool ShowFlowchart { get; set; }

    public bool ShowSteps
    {
        get => !ShowFlowchart;
        set
        {
            if (value)
            {
                ShowFlowchart = false;
            }
        }
    }

    partial void OnShowFlowchartChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSteps));
        OnPropertyChanged(nameof(Flowchart));
    }

    public IReadOnlyList<FlowchartNodeViewModel> Flowchart => ShowFlowchart
        ? FlowchartNodeViewModel.From(Core.Workflow.DeploymentFlowchart.Build(_session.Project, Type))
        : [];

    public string FlowchartHint => Type switch
    {
        DeploymentType.Install => "What happens on a device when Intune installs the package, including what people see and every way it can end.",
        DeploymentType.Uninstall => "What happens on a device when the package is removed, including what people see and every way it can end.",
        _ => "What happens on a device when the package is repaired, including what people see and every way it can end.",
    };

    public void Select(Step step)
    {
        SelectedStep = Phases.SelectMany(p => p.Steps).FirstOrDefault(s => s.Step == step);
    }

    private void RefreshProblems()
    {
        foreach (var vm in Phases.SelectMany(p => p.Steps))
        {
            vm.Problems = _session.Issues.Where(i => i.Step == vm.Step).ToList();
        }
    }

    /// <summary>Lists actions configured on User experience and Detection around the package steps.</summary>
    private void RefreshToolkitActions()
    {
        var project = _session.Project;
        var ux = project.Experience;
        var welcome = ux.GetWelcome(Type);
        var hasProcesses = ux.ProcessesToClose.Any(p => !string.IsNullOrWhiteSpace(p.Name));
        var before = new List<ToolkitAction>();
        if (welcome.Mode == WelcomeMode.Always || (welcome.Mode == WelcomeMode.WhenAppsToClose && hasProcesses))
        {
            var parts = new List<string>();
            if (hasProcesses)
            {
                parts.Add($"closes {string.Join(", ", ux.ProcessesToClose.Where(p => p.Name.Length > 0).Select(p => string.IsNullOrWhiteSpace(p.Description) ? p.Name : p.Description))}");
            }

            if (!welcome.Silent && (welcome.AllowDefer || welcome.AllowDeferOnlyWhenAppsOpen))
            {
                parts.Add(welcome.DeferTimes is > 0 ? $"allows {welcome.DeferTimes} deferrals" : "allows deferral");
            }

            if (welcome.CheckDiskSpace)
            {
                parts.Add("checks disk space");
            }

            before.Add(new ToolkitAction(welcome.Silent ? "Close apps without asking" : "Welcome dialog", parts.Count == 0 ? "Tells the user what's about to happen." : Capitalise(string.Join(", ", parts)) + ".", "app-window"));
        }

        var progress = ux.GetProgress(Type);
        if (progress.Enabled)
        {
            before.Add(new ToolkitAction("Progress window", string.IsNullOrWhiteSpace(progress.StatusMessage) ? "Shows the toolkit's standard message while the steps run." : progress.StatusMessage, "loader-circle"));
        }

        var after = new List<ToolkitAction>();
        foreach (var marker in RegistryTarget.Markers(project, Type))
        {
            var title = Type == DeploymentType.Install ? "Create detection entry" : "Remove detection entry";
            after.Add(new ToolkitAction(title, RegistryTarget.Describe(marker), "list-tree", marker));
        }

        if (Type == DeploymentType.Install && ux.CompletionPrompt.Enabled)
        {
            after.Add(new ToolkitAction("Completion message", ux.CompletionPrompt.Message.Split('\n')[0], "message-square"));
        }

        if (Type == DeploymentType.Install && ux.RestartPrompt.Enabled)
        {
            after.Add(new ToolkitAction("Restart prompt", ux.RestartPrompt.NoCountdown ? "Asks the user to restart when they're ready." : $"Restarts after {ux.RestartPrompt.CountdownSeconds ?? 0} seconds unless the user restarts sooner.", "rotate-ccw"));
        }

        Phases[0].ToolkitBefore = before;
        Phases[2].ToolkitAfter = after;
    }

    private static string Capitalise(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    [RelayCommand]
    private void SelectStep(StepViewModel step) => SelectedStep = step;

    [RelayCommand]
    private void DismissImportSummary() => ImportSummary = null;

    [RelayCommand]
    private void ToggleAdvanced()
    {
        if (SelectedStep is { } step)
        {
            step.ShowAdvanced = !step.ShowAdvanced;
        }
    }

    [RelayCommand]
    private void EditToolkitAction(ToolkitAction action)
    {
        if (action.Marker is { } marker)
        {
            _main.Navigate<DetectionPageViewModel>();
            if (_main.CurrentPage is DetectionPageViewModel detection)
            {
                detection.SelectedRule = detection.Rules.FirstOrDefault(r => r.Rule == marker);
            }
        }
        else
        {
            _main.Navigate<ExperiencePageViewModel>();
        }
    }

    public void OpenPalette(PhaseViewModel phase)
    {
        Palette.TargetPhase = phase;
        Palette.SearchText = string.Empty;
        Palette.IsOpen = true;
    }

    public void AddStep(StepDefinition definition, PhaseViewModel phase)
    {
        var step = StepCatalog.Create(definition.Id);
        var vm = phase.Insert(step, phase.SelectedStep is { } after ? phase.Steps.IndexOf(after) + 1 : phase.Steps.Count);
        SelectedStep = vm;
        Palette.IsOpen = false;
        OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand]
    private void MoveUp(StepViewModel? step) => Move(step ?? SelectedStep, -1);

    [RelayCommand]
    private void MoveDown(StepViewModel? step) => Move(step ?? SelectedStep, 1);

    private void Move(StepViewModel? step, int delta)
    {
        if (step is null)
        {
            return;
        }

        var phaseIndex = Phases.IndexOf(Phases.First(p => p.Steps.Contains(step)));
        var phase = Phases[phaseIndex];
        var index = phase.Steps.IndexOf(step);
        var target = index + delta;
        if (target >= 0 && target < phase.Steps.Count)
        {
            phase.Move(index, target);
        }
        else if (delta < 0 && phaseIndex > 0)
        {
            phase.Remove(step);
            Phases[phaseIndex - 1].Insert(step.Step, Phases[phaseIndex - 1].Steps.Count, step);
        }
        else if (delta > 0 && phaseIndex < Phases.Count - 1)
        {
            phase.Remove(step);
            Phases[phaseIndex + 1].Insert(step.Step, 0, step);
        }

        SelectedStep = step;
    }

    [RelayCommand]
    private void Duplicate(StepViewModel? step)
    {
        step ??= SelectedStep;
        if (step is null)
        {
            return;
        }

        var phase = Phases.First(p => p.Steps.Contains(step));
        var copy = step.Step.Clone();
        SelectedStep = phase.Insert(copy, phase.Steps.IndexOf(step) + 1);
    }

    [RelayCommand]
    private void Delete(StepViewModel? step)
    {
        step ??= SelectedStep;
        if (step is null)
        {
            return;
        }

        var phase = Phases.First(p => p.Steps.Contains(step));
        var index = phase.Steps.IndexOf(step);
        phase.Remove(step);
        SelectedStep = phase.Steps.Count == 0 ? null : phase.Steps[Math.Min(index, phase.Steps.Count - 1)];
        OnPropertyChanged(nameof(IsEmpty));
        _main.ShowToast($"Removed \"{step.Summary}\".");
    }

    [RelayCommand]
    private void ToggleEnabled(StepViewModel? step)
    {
        step ??= SelectedStep;
        if (step is not null)
        {
            step.Enabled = !step.Enabled;
        }
    }

    [RelayCommand]
    private void MarkReviewed()
    {
        if (SelectedStep is { } step)
        {
            _session.StepsToReview.Remove(step.Step.Id);
            step.NeedsReview = false;
        }
    }

    [RelayCommand]
    private async Task CopyPreview()
    {
        if (SelectedStep is { } step)
        {
            await _main.Dialogs.CopyTextAsync(step.Preview);
            _main.ShowToast("Copied the step's PowerShell.");
        }
    }

    [RelayCommand]
    private void ConvertToScript()
    {
        if (SelectedStep is not { } step || step.IsCustom)
        {
            return;
        }

        var phase = Phases.First(p => p.Steps.Contains(step));
        var index = phase.Steps.IndexOf(step);
        var lines = StepEmitter.Emit(step.Step, includeComment: false);
        var custom = StepCatalog.Create("custom", new Dictionary<string, string> { ["Script"] = string.Join("\n", lines) });
        custom.Note = step.Step.Note;
        phase.Remove(step);
        SelectedStep = phase.Insert(custom, index);
    }
}

/// <summary>One phase (before, during, after) and its steps.</summary>
public sealed partial class PhaseViewModel : ObservableObject
{
    private readonly FlowPageViewModel _page;
    private readonly ObservableCollection<Step> _model;

    public PhaseViewModel(FlowPageViewModel page, Phase phase, ObservableCollection<Step> model)
    {
        _page = page;
        _model = model;
        Phase = phase;
        Steps = new ObservableCollection<StepViewModel>(model.Select(s => new StepViewModel(page.Session, s, phase)));
    }

    public Phase Phase { get; }

    public bool IsPre => Phase == Phase.Pre;

    public bool IsMain => Phase == Phase.Main;

    public bool IsPost => Phase == Phase.Post;

    public bool HasToolkitBefore => ToolkitBefore.Count > 0;

    public bool HasToolkitAfter => ToolkitAfter.Count > 0;

    partial void OnToolkitBeforeChanged(IReadOnlyList<ToolkitAction> value)
    {
        OnPropertyChanged(nameof(HasToolkitBefore));
        OnPropertyChanged(nameof(IsEmpty));
    }

    partial void OnToolkitAfterChanged(IReadOnlyList<ToolkitAction> value)
    {
        OnPropertyChanged(nameof(HasToolkitAfter));
        OnPropertyChanged(nameof(IsEmpty));
    }

    public FlowPageViewModel Page => _page;

    public ObservableCollection<StepViewModel> Steps { get; }

    [ObservableProperty] public partial StepViewModel? SelectedStep { get; set; }

    [ObservableProperty] public partial IReadOnlyList<ToolkitAction> ToolkitBefore { get; set; } = [];

    [ObservableProperty] public partial IReadOnlyList<ToolkitAction> ToolkitAfter { get; set; } = [];

    public string Title => (Phase, _page.Type) switch
    {
        (Phase.Pre, _) => $"Before {_page.Verb}",
        (Phase.Main, DeploymentType.Install) => "Install",
        (Phase.Main, DeploymentType.Uninstall) => "Uninstall",
        (Phase.Main, _) => "Repair",
        _ => $"After {_page.Verb}",
    };

    public string Hint => Phase switch
    {
        Phase.Pre => _page.Type == DeploymentType.Install
            ? "Prepare the device: remove old versions, stop services, back up settings."
            : "Prepare the device: stop services, back up settings.",
        Phase.Main => _page.Type == DeploymentType.Install ? "Run the installer." : _page.Type == DeploymentType.Uninstall ? "Remove the application." : "Repair the application.",
        _ => _page.Type switch
        {
            DeploymentType.Install => "Configure and tidy up: settings, shortcuts, registry, cleanup.",
            DeploymentType.Uninstall => "Tidy up: leftover folders, registry keys and shortcuts.",
            _ => "Put settings back and tidy up.",
        },
    };

    public bool IsEmpty => Steps.Count == 0 && !HasToolkitBefore && !HasToolkitAfter;

    partial void OnSelectedStepChanged(StepViewModel? value)
    {
        if (value is not null && _page.SelectedStep != value)
        {
            _page.SelectedStep = value;
        }
    }

    public StepViewModel Insert(Step step, int index, StepViewModel? existing = null)
    {
        index = Math.Clamp(index, 0, Steps.Count);
        _model.Insert(index, step);
        var vm = existing ?? new StepViewModel(_page.Session, step, Phase);
        vm.Phase = Phase;
        Steps.Insert(index, vm);
        OnPropertyChanged(nameof(IsEmpty));
        return vm;
    }

    public void Remove(StepViewModel step)
    {
        _model.Remove(step.Step);
        Steps.Remove(step);
        OnPropertyChanged(nameof(IsEmpty));
    }

    public void Move(int from, int to)
    {
        _model.Move(from, to);
        Steps.Move(from, to);
    }

    [RelayCommand]
    private void Add() => _page.OpenPalette(this);
}

public sealed record ToolkitAction(string Title, string Detail, string Icon, DetectionRule? Marker = null)
{
    public string Origin => Marker is null ? "   toolkit" : "   Detection";
}

/// <summary>The searchable list of step types.</summary>
public sealed partial class StepPaletteViewModel : ObservableObject
{
    private readonly FlowPageViewModel _page;

    public StepPaletteViewModel(FlowPageViewModel page)
    {
        _page = page;
        Filter();
    }

    [ObservableProperty] public partial bool IsOpen { get; set; }

    [ObservableProperty] public partial string SearchText { get; set; } = string.Empty;

    [ObservableProperty] public partial PhaseViewModel? TargetPhase { get; set; }

    public ObservableCollection<PaletteGroup> Groups { get; } = [];

    public string TargetText => TargetPhase is null ? string.Empty : $"Adds to \"{TargetPhase.Title}\"";

    partial void OnSearchTextChanged(string value) => Filter();

    partial void OnTargetPhaseChanged(PhaseViewModel? value) => OnPropertyChanged(nameof(TargetText));

    private void Filter()
    {
        Groups.Clear();
        foreach (var category in StepCategories.Ordered)
        {
            var items = StepCatalog.All.Where(d => d.Category == category && d.Matches(SearchText)).Select(d => new PaletteItem(d)).ToList();
            if (items.Count > 0)
            {
                Groups.Add(new PaletteGroup(category, items));
            }
        }
    }

    [RelayCommand]
    private void Pick(PaletteItem item)
    {
        if (TargetPhase is not null)
        {
            _page.AddStep(item.Definition, TargetPhase);
        }
    }

    [RelayCommand]
    private void Close() => IsOpen = false;
}

public sealed record PaletteGroup(string Name, IReadOnlyList<PaletteItem> Items);

public sealed record PaletteItem(StepDefinition Definition)
{
    public string Title => Definition.Title;

    public string Description => Definition.Description;

    public string Icon => StepIcons.For(Definition);
}
