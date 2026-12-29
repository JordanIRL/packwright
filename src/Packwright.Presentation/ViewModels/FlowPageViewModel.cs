using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Library;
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

    public override string Title => _session.Project.RemediationOnly ? "Uninstall & cleanup" : Type.ToString();

    public override string Subtitle => _session.Project.RemediationOnly
        ? "Apps to match, silent uninstall switches and leftovers to delete after removal."
        : Type switch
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

    internal MainWindowViewModel Main => _main;

    public ObservableCollection<PhaseViewModel> Phases { get; }

    public StepPaletteViewModel Palette { get; }

    [ObservableProperty] public partial StepViewModel? SelectedStep { get; set; }

    [ObservableProperty] public partial ImportSummaryViewModel? ImportSummary { get; set; }

    /// <summary>True while the generated PowerShell of the selected step is shown.</summary>
    [ObservableProperty] public partial bool IsPreviewOpen { get; set; }

    partial void OnIsPreviewOpenChanged(bool value) => SelectedStep?.RaisePreview();

    public bool HasSelection => SelectedStep is not null;

    public int StepCount => Phases.Sum(p => p.Steps.Count);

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
        SyncFromModel();
        RefreshToolkitActions();
        RefreshProblems();

        // Other pages (such as the installer's switches or the remediation page) can change step values while this page is hidden.
        foreach (var step in Phases.SelectMany(p => p.Steps))
        {
            step.OnValuesChanged();
            step.Editor?.Refresh();
        }
    }

    public void SyncFromModel()
    {
        var changed = false;
        foreach (var phase in Phases)
        {
            if (phase.SyncFromModel())
            {
                changed = true;
            }
        }

        if (changed)
        {
            if (SelectedStep is not null && !Phases.SelectMany(p => p.Steps).Contains(SelectedStep))
            {
                SelectedStep = Phases.SelectMany(p => p.Steps).FirstOrDefault();
            }
            else if (SelectedStep is null)
            {
                SelectedStep = Phases.SelectMany(p => p.Steps).FirstOrDefault();
            }

            OnPropertyChanged(nameof(StepCount));
        }
    }

    public override void OnProjectChanged()
    {
        SyncFromModel();
        RefreshToolkitActions();
        RefreshProblems();
        Palette.Refresh();
        foreach (var step in Phases.SelectMany(p => p.Steps))
        {
            step.OnValuesChanged();
            step.Editor?.Refresh();
        }
    }

    public override void Dispose()
    {
        foreach (var step in Phases.SelectMany(p => p.Steps))
        {
            step.Detach();
        }
    }

    public void Select(Step step)
    {
        SelectedStep = Phases.SelectMany(p => p.Steps).FirstOrDefault(s => s.Step == step);
    }

    internal void RefreshEditors(ScriptEditorViewModel? except = null)
    {
        foreach (var step in Phases.SelectMany(p => p.Steps))
        {
            if (step.Editor is { } editor && !ReferenceEquals(editor, except))
            {
                editor.Refresh();
            }
        }
    }

    private void RefreshProblems()
    {
        foreach (var vm in Phases.SelectMany(p => p.Steps))
        {
            vm.Problems = _session.Issues.Where(i => i.Step == vm.Step).ToList();
        }
    }

    /// <summary>Lists actions configured on User experience and Detection around the package steps.</summary>
    internal void RefreshToolkitActions()
    {
        var project = _session.Project;
        if (project.RemediationOnly)
        {
            if (Phases[0].ToolkitBefore.Count > 0)
            {
                Phases[0].ToolkitBefore = [];
            }

            if (Phases[2].ToolkitAfter.Count > 0)
            {
                Phases[2].ToolkitAfter = [];
            }

            return;
        }

        var ux = project.Experience;
        var welcome = ux.GetWelcome(Type);
        var hasProcesses = ux.ProcessesToClose.Any(p => !string.IsNullOrWhiteSpace(p.Name));
        var before = new List<ToolkitAction>();
        var upgrade = Type == DeploymentType.Install && project.Upgrade.IsActive ? UpgradePlan.For(project) : null;
        if (upgrade is not null)
        {
            before.Add(new ToolkitAction("Check installed versions", Capitalise(string.Join(" and ", UpgradeSummary(upgrade))) + ".", "scan-search", Upgrade: true));
        }

        if (welcome.Mode == WelcomeMode.Always || (welcome.Mode == WelcomeMode.WhenAppsToClose && hasProcesses))
        {
            var parts = new List<string>();
            if (hasProcesses)
            {
                parts.Add($"closes {string.Join(", ", ux.ProcessesToClose.Where(p => !string.IsNullOrWhiteSpace(p.Name)).Select(p => string.IsNullOrWhiteSpace(p.Description) ? p.Name : p.Description))}");
            }

            if (!welcome.Silent && (welcome.AllowDefer || welcome.AllowDeferOnlyWhenAppsOpen))
            {
                parts.Add(welcome.DeferTimes is > 0 ? $"allows {welcome.DeferTimes} deferrals" : "allows deferral");
            }

            if (welcome.CheckDiskSpace)
            {
                parts.Add("checks disk space");
            }

            before.Add(new ToolkitAction(welcome.Silent ? "Close apps without asking" : "Welcome dialog", parts.Count == 0 ? "Tells the user what's about to happen." : Capitalise(string.Join(", ", parts)) + ".", "app-window", ExperienceTab: ExperienceTab.Welcome));
        }

        var progress = ux.GetProgress(Type);
        if (progress.Enabled)
        {
            var plan = LiveProgress.PlanFor(project, Type);
            var summary = !string.IsNullOrWhiteSpace(progress.StatusMessage)
                ? progress.StatusMessage
                : plan.UsesPercentage ? "Shows the Windows Installer percentage while the steps run."
                : plan.UsesProcessTimer ? "Shows elapsed time while the installer runs."
                : "Shows the toolkit's standard message while the steps run.";
            before.Add(new ToolkitAction("Progress window", summary, "loader-circle", ExperienceTab: ExperienceTab.Progress));
        }

        if (upgrade is { RemovesApps: true })
        {
            var apps = upgrade.LegacyApps.Select(a => a.Label).ToList();
            if (upgrade.Older == OlderVersionAction.Remove)
            {
                apps.Insert(0, $"{upgrade.App.Label} before {upgrade.App.Below}");
            }

            before.Add(new ToolkitAction("Uninstall what it replaces", $"{string.Join(", ", apps)}, when installed.", "trash", Upgrade: true));
        }

        var after = new List<ToolkitAction>();
        foreach (var marker in RegistryTarget.Markers(project, Type))
        {
            var title = Type == DeploymentType.Install ? "Create detection entry" : "Remove detection entry";
            after.Add(new ToolkitAction(title, RegistryTarget.Describe(marker), "list-tree", marker));
        }

        if (Type == DeploymentType.Install && ux.CompletionPrompt.Enabled)
        {
            var firstLine = ux.CompletionPrompt.Message.Split(['\r', '\n'])[0];
            after.Add(new ToolkitAction("Completion message", firstLine, "message-square", ExperienceTab: ExperienceTab.Progress));
        }

        if (Type == DeploymentType.Install && ux.RestartPrompt.Enabled)
        {
            var seconds = ux.RestartPrompt.CountdownSeconds is > 0 ? ux.RestartPrompt.CountdownSeconds.Value : 60;
            after.Add(new ToolkitAction("Restart prompt", ux.RestartPrompt.NoCountdown ? "Asks the user to restart when they're ready." : $"Restarts after {seconds} seconds unless the user restarts sooner.", "rotate-ccw", ExperienceTab: ExperienceTab.Progress));
        }

        if (!before.SequenceEqual(Phases[0].ToolkitBefore))
        {
            Phases[0].ToolkitBefore = before;
        }

        if (!after.SequenceEqual(Phases[2].ToolkitAfter))
        {
            Phases[2].ToolkitAfter = after;
        }
    }

    private static IEnumerable<string> UpgradeSummary(UpgradePlan plan)
    {
        if (plan.Newer == NewerVersionAction.Skip)
        {
            yield return "finishes when a newer version is installed";
        }
        else if (plan.Newer == NewerVersionAction.Stop)
        {
            yield return "stops when a newer version is installed";
        }

        if (plan.RemovesApps)
        {
            yield return "finds what to uninstall first";
        }
    }

    private static string Capitalise(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    [RelayCommand]
    private void SelectStep(StepViewModel step) => SelectedStep = step;

    [RelayCommand]
    private void FixProblem()
    {
        if (SelectedStep?.Fixable is { } issue)
        {
            _main.Fix(issue);
        }
    }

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
        if (action.Upgrade)
        {
            _main.GoToSection("upgrade");
        }
        else if (action.Marker is { } marker)
        {
            _main.Navigate<DetectionPageViewModel>();
            var detection = (_main.CurrentPage as IntuneHubViewModel)?.Detection;
            if (detection is not null)
            {
                detection.SelectedRule = detection.Rules.FirstOrDefault(r => r.Rule == marker);
            }
        }
        else
        {
            _main.Navigate<ExperiencePageViewModel>();
            if (_main.CurrentPage is ExperiencePageViewModel experience)
            {
                experience.SelectedType = Type;
                if (action.ExperienceTab is { } tab)
                {
                    experience.SelectedTab = tab;
                }
            }
        }
    }

    public void OpenPalette(PhaseViewModel phase)
    {
        _main.StepGroups.Refresh();
        Palette.TargetPhase = phase;
        Palette.SelectedCategory = string.Empty;
        Palette.SearchText = string.Empty;
        Palette.Refresh();
        Palette.IsOpen = true;
    }

    public Task<string?> PickRegistryFileAsync() =>
        _main.Dialogs.OpenFileAsync("Import registry values", new Services.FileType("Registry export", "*.reg"));

    public void ImportRegistry(IReadOnlyList<Packwright.Core.Import.RegistryEntry> entries, bool allUsers, bool cleanup)
    {
        if (Palette.TargetPhase is not { } phase || entries.Count == 0 || Session.Project.RemediationOnly)
            return;
        var index = phase.InsertIndex;
        StepViewModel? first = null;
        var addedCleanup = false;
        foreach (var entry in entries)
        {
            var row = phase.Insert(entry.ToStep(allUsers), index++);
            first ??= row;
            if (cleanup && Type == DeploymentType.Install)
            {
                Session.Project.Uninstall.Post.Add(entry.ToStep(allUsers, cleanup: true));
                addedCleanup = true;
            }
        }
        SelectedStep = first;
        Palette.IsOpen = false;
        OnPropertyChanged(nameof(StepCount));
        RefreshToolkitActions();
        RefreshEditors();
        if (addedCleanup)
        {
            _main.ReloadFlowPage(DeploymentType.Uninstall);
            RefreshProblems();
        }
        else
        {
            _main.RefreshSession(force: true);
        }
    }

    /// <summary>
    /// Lets someone choose a snippet for the script they're editing. Returns the change to make at the caret or selection,
    /// or null when cancelled. The script itself is changed by the editor, so Undo works.
    /// </summary>
    public async Task<SnippetEdit?> PickSnippetAsync(string script, int start, int length)
    {
        script ??= string.Empty;
        start = Math.Clamp(start, 0, script.Length);
        length = Math.Clamp(length, 0, script.Length - start);

        // A prefix typed before the caret starts the search, and whatever is chosen then takes its place.
        var typed = length == 0 ? SnippetText.WordBefore(script, start) : string.Empty;
        if (!_main.Snippets.IsPrefix(typed))
        {
            typed = string.Empty;
        }

        return await _main.Snippets.PickAsync("Insert", typed) is { } snippet
            ? SnippetText.Insert(script, start - typed.Length, length + typed.Length, snippet, newLine: "\r")
            : null;
    }

    /// <summary>Saves the selected PowerShell, or all of it, as a snippet.</summary>
    public Task SaveSnippetAsync(string script, int start, int length)
    {
        script ??= string.Empty;
        start = Math.Clamp(start, 0, script.Length);
        length = Math.Clamp(length, 0, script.Length - start);
        return _main.Snippets.CreateAsync(SnippetText.FromSelection(script, start, length));
    }

    /// <summary>
    /// Adds steps in order at the current position, with the files they need. When one can't be added, none of them are.
    /// </summary>
    internal void InsertSteps(PhaseViewModel phase, IReadOnlyList<Step> steps, IReadOnlyList<PackageFile> files)
    {
        if (steps.Count == 0)
        {
            return;
        }

        var project = _session.Project;
        var index = phase.InsertIndex;
        var rows = new List<StepViewModel>();
        try
        {
            foreach (var file in files)
            {
                project.Files.Add(file);
            }

            foreach (var step in steps)
            {
                rows.Add(phase.Insert(step, index + rows.Count));
            }
        }
        catch
        {
            foreach (var step in steps)
            {
                project.GetFlow(Type).Get(phase.Phase).Remove(step);
            }

            foreach (var row in rows)
            {
                row.Detach();
            }

            foreach (var file in files)
            {
                project.Files.Remove(file);
            }

            phase.SyncFromModel();
            throw;
        }

        // The next step or group goes after these, not between them.
        SelectedStep = rows[^1];
        Palette.IsOpen = false;
        OnPropertyChanged(nameof(StepCount));
        RefreshToolkitActions();
        RefreshEditors();
        _main.RefreshSession(force: true);
        if (files.Count > 0)
        {
            _main.CheckSourcesInBackground(_session);
        }
    }

    public void AddStep(StepDefinition definition, PhaseViewModel phase)
    {
        var step = StepCatalog.Create(definition.Id);
        if (definition.Id == "msi" && _session.Project.RemediationOnly)
        {
            step.Set("Action", "Uninstall");
        }

        if (definition.Id == "uninstall-app")
        {
            // Not a default of the step itself, as an imported script says whether it waits.
            step.Set("WaitUntilRemoved", "true");
        }

        var vm = phase.Insert(step, phase.InsertIndex);
        SelectedStep = vm;
        Palette.IsOpen = false;
        OnPropertyChanged(nameof(StepCount));
        RefreshToolkitActions();
        RefreshEditors();
    }

    [RelayCommand]
    private void MoveUp(StepViewModel? step) => Move(step ?? SelectedStep, -1);

    [RelayCommand]
    private void MoveDown(StepViewModel? step) => Move(step ?? SelectedStep, 1);

    private void Move(StepViewModel? step, int delta)
    {
        if (step is null || Phases.FirstOrDefault(p => p.Steps.Contains(step)) is not { } phase)
        {
            return;
        }

        var phaseIndex = Phases.IndexOf(phase);
        var index = phase.Steps.IndexOf(step);
        var target = index + delta;
        if (target >= 0 && target < phase.Steps.Count)
        {
            phase.Move(index, target);
        }
        else if (delta < 0 && phaseIndex > 0)
        {
            phase.Remove(step);
            var destination = Phases[phaseIndex - 1];
            destination.Insert(step.Step, destination.Steps.Count, step);
            destination.SelectedStep = step;
        }
        else if (delta > 0 && phaseIndex < Phases.Count - 1)
        {
            phase.Remove(step);
            var destination = Phases[phaseIndex + 1];
            destination.Insert(step.Step, 0, step);
            destination.SelectedStep = step;
        }

        SelectedStep = step;
        RefreshToolkitActions();
        RefreshEditors();
    }

    [RelayCommand]
    private void Duplicate(StepViewModel? step)
    {
        step ??= SelectedStep;
        if (step is null || Phases.FirstOrDefault(p => p.Steps.Contains(step)) is not { } phase)
        {
            return;
        }

        var copy = step.Step.Clone();
        SelectedStep = phase.Insert(copy, phase.Steps.IndexOf(step) + 1);
        OnPropertyChanged(nameof(StepCount));
        RefreshToolkitActions();
        RefreshEditors();
    }

    [RelayCommand]
    private void Delete(StepViewModel? step)
    {
        step ??= SelectedStep;
        if (step is null || Phases.FirstOrDefault(p => p.Steps.Contains(step)) is not { } phase)
        {
            return;
        }

        var wasSelected = step == SelectedStep;
        var index = phase.Steps.IndexOf(step);
        phase.Remove(step);
        step.Detach();
        _session.StepsToReview.Remove(step.Step.Id);
        if (wasSelected)
        {
            SelectedStep = phase.Steps.Count == 0 ? null : phase.Steps[Math.Min(index, phase.Steps.Count - 1)];
        }

        OnPropertyChanged(nameof(StepCount));
        RefreshToolkitActions();
        RefreshEditors();
        _main.ShowToast($"Removed \"{step.Summary}\".");
    }

    [RelayCommand]
    private void ToggleEnabled(StepViewModel? step)
    {
        step ??= SelectedStep;
        if (step is not null)
        {
            step.Enabled = !step.Enabled;
            RefreshToolkitActions();
            RefreshEditors();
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
        if (SelectedStep is not { } step || step.IsCustom || Phases.FirstOrDefault(p => p.Steps.Contains(step)) is not { } phase)
        {
            return;
        }

        var index = phase.Steps.IndexOf(step);
        var lines = StepEmitter.Emit(step.Step, includeComment: false);
        var custom = StepCatalog.Create("custom", new Dictionary<string, string> { ["Script"] = string.Join("\n", lines) });
        custom.Note = step.Step.Note;
        custom.Enabled = step.Step.Enabled;
        phase.Remove(step);
        step.Detach();
        _session.StepsToReview.Remove(step.Step.Id);
        SelectedStep = phase.Insert(custom, index);
        RefreshToolkitActions();
        RefreshEditors();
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
        Steps = new ObservableCollection<StepViewModel>(model.Select(s => new StepViewModel(page.Session, s, phase, page)));
    }

    public Phase Phase { get; }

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

    public bool HasSteps => Steps.Count > 0;

    /// <summary>Where new steps go: after the selected step, or at the end.</summary>
    internal int InsertIndex => SelectedStep is { } after ? Steps.IndexOf(after) + 1 : Steps.Count;

    public string AddLabel => $"Add step to {Title}";

    public string SaveGroupLabel => $"Save steps from {Title} to reuse";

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
        var vm = existing ?? new StepViewModel(_page.Session, step, Phase, _page);
        vm.Phase = Phase;
        Steps.Insert(index, vm);
        RaiseStepsChanged();
        return vm;
    }

    public void Remove(StepViewModel step)
    {
        _model.Remove(step.Step);
        Steps.Remove(step);
        if (SelectedStep == step)
        {
            SelectedStep = null;
        }

        RaiseStepsChanged();
    }

    public void Move(int from, int to)
    {
        _model.Move(from, to);
        Steps.Move(from, to);
    }

    /// <summary>Reconciles view-model rows when another page added or removed steps directly in the model.</summary>
    public bool SyncFromModel()
    {
        if (Steps.Count == _model.Count && Steps.Select(s => s.Step).SequenceEqual(_model))
        {
            return false;
        }

        var existing = Steps.ToDictionary(s => s.Step);
        var kept = new HashSet<Step>(_model);
        foreach (var stale in Steps.Where(s => !kept.Contains(s.Step)).ToList())
        {
            stale.Detach();
        }

        Steps.Clear();
        foreach (var step in _model)
        {
            if (existing.TryGetValue(step, out var vm))
            {
                vm.Phase = Phase;
                Steps.Add(vm);
            }
            else
            {
                Steps.Add(new StepViewModel(_page.Session, step, Phase, _page));
            }
        }

        if (SelectedStep is not null && !Steps.Contains(SelectedStep))
        {
            SelectedStep = null;
        }

        RaiseStepsChanged();
        return true;
    }

    private void RaiseStepsChanged()
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasSteps));
        SaveGroupCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void Add() => _page.OpenPalette(this);

    [RelayCommand(CanExecute = nameof(HasSteps))]
    private Task SaveGroup() => _page.Main.StepGroups.SaveFromAsync(_page.Session.Project, this);
}

public sealed record ToolkitAction(string Title, string Detail, string Icon, DetectionRule? Marker = null, ExperienceTab? ExperienceTab = null, bool Upgrade = false)
{
    public string Origin => Upgrade ? "   Upgrade" : Marker is null ? "   toolkit" : "   Detection";

    public string ChangeActionLabel => $"Change {Title}";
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

    [ObservableProperty] public partial string SelectedCategory { get; set; } = string.Empty;

    [ObservableProperty] public partial PhaseViewModel? TargetPhase { get; set; }

    public ObservableCollection<PaletteGroup> Groups { get; } = [];

    public ObservableCollection<PaletteCategoryChip> Categories { get; } = [];

    /// <summary>The key of the category that lists only saved groups.</summary>
    private const string SavedCategory = "saved";

    /// <summary>Saved groups that match the search.</summary>
    public ObservableCollection<StepGroupRowViewModel> SavedGroups { get; } = [];

    public bool HasSavedGroups => SavedGroups.Count > 0;

    public string SavedMessage => _page.Main.StepGroups.Message;

    public bool HasSavedMessage => SavedMessage.Length > 0;

    internal FlowPageViewModel Page => _page;

    public bool ShowCategories => !_page.Session.Project.RemediationOnly;

    public string TargetText => TargetPhase is null ? string.Empty : $"Adds to \"{TargetPhase.Title}\"";

    partial void OnSearchTextChanged(string value) => Filter();

    partial void OnSelectedCategoryChanged(string value) => Filter();

    partial void OnTargetPhaseChanged(PhaseViewModel? value) => OnPropertyChanged(nameof(TargetText));

    private static readonly HashSet<string> RemediationSteps = new(StringComparer.OrdinalIgnoreCase)
    {
        "uninstall-app",
        "msi",
        "remove-leftovers",
    };

    public void Refresh() => Filter();

    private void Filter()
    {
        Groups.Clear();
        var remediationOnly = _page.Session.Project.RemediationOnly;
        var allEligible = StepCatalog.All
            .Where(d => (!remediationOnly || RemediationSteps.Contains(d.Id))
                && _page.Session.SupportsVersion(d.MinToolkitVersion)
                && d.Matches(SearchText))
            .ToList();

        var saved = _page.Main.StepGroups.Items.Where(g => g.Matches(SearchText)).ToList();
        SavedGroups.Clear();
        foreach (var group in saved.Where(_ => remediationOnly || SelectedCategory is "" or SavedCategory))
        {
            SavedGroups.Add(new StepGroupRowViewModel(group, this));
        }

        OnPropertyChanged(nameof(HasSavedGroups));
        OnPropertyChanged(nameof(SavedMessage));
        OnPropertyChanged(nameof(HasSavedMessage));

        Categories.Clear();
        if (!remediationOnly)
        {
            Categories.Add(new PaletteCategoryChip(string.Empty, $"All ({allEligible.Count})", string.IsNullOrEmpty(SelectedCategory)));
            if (saved.Count > 0 || SelectedCategory == SavedCategory)
            {
                Categories.Add(new PaletteCategoryChip(SavedCategory, $"Saved groups ({saved.Count})", SelectedCategory == SavedCategory));
            }

            foreach (var category in StepCategories.Ordered)
            {
                var count = allEligible.Count(d => d.Category == category);
                if (count > 0 || string.Equals(SelectedCategory, category, StringComparison.Ordinal))
                {
                    Categories.Add(new PaletteCategoryChip(category, $"{category} ({count})", string.Equals(SelectedCategory, category, StringComparison.Ordinal)));
                }
            }
        }

        foreach (var category in StepCategories.Ordered)
        {
            if (!remediationOnly && !string.IsNullOrEmpty(SelectedCategory)
                && !string.Equals(SelectedCategory, category, StringComparison.Ordinal))
            {
                continue;
            }

            var items = allEligible
                .Where(d => d.Category == category)
                .Select(d => new PaletteItem(d))
                .ToList();
            if (items.Count > 0)
            {
                Groups.Add(new PaletteGroup(category, items));
            }
        }
    }

    [RelayCommand]
    private void SelectCategory(PaletteCategoryChip chip) => SelectedCategory = chip.Key;

    [RelayCommand]
    private void Pick(PaletteItem item)
    {
        if (TargetPhase is not null)
        {
            _page.AddStep(item.Definition, TargetPhase);
        }
    }

    /// <summary>Adds a Custom PowerShell step that starts as a copy of a snippet.</summary>
    [RelayCommand]
    private async Task AddSnippet()
    {
        if (TargetPhase is not { } phase || await _page.Main.Snippets.PickAsync("Add step") is not { } snippet || _page.Main.Session != _page.Session)
        {
            return;
        }

        var step = StepCatalog.Create("custom", new Dictionary<string, string> { ["Script"] = snippet.Script });
        step.Note = snippet.Name;
        _page.InsertSteps(phase, [step], []);
    }

    [RelayCommand]
    private void OpenGroupsFolder() => _page.Main.StepGroups.OpenFolderCommand.Execute(null);

    [RelayCommand]
    private async Task ImportGroup()
    {
        await _page.Main.StepGroups.ImportCommand.ExecuteAsync(null);
        Refresh();
    }

    [RelayCommand]
    private void Close() => IsOpen = false;
}

public sealed record PaletteGroup(string Name, IReadOnlyList<PaletteItem> Items);

public sealed record PaletteCategoryChip(string Key, string Label, bool IsSelected);

public sealed record PaletteItem(StepDefinition Definition)
{
    public string Title => Definition.Title;

    public string Description => Definition.Description;

    public string Icon => StepIcons.For(Definition);

    public string VersionBadge => Definition.MinToolkitVersion is { Length: > 0 } v ? $"{v}+" : string.Empty;

    public bool HasVersionBadge => VersionBadge.Length > 0;
}
