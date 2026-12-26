using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.Core;
using Packwright.Core.Analysis;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.App.ViewModels;

/// <summary>How Intune tells whether the app is installed, and which devices can install it.</summary>
public sealed partial class DetectionPageViewModel : PageViewModel
{
    private readonly MainWindowViewModel _main;
    private readonly ProjectSession _session;

    /// <summary>The rule each method had before another was picked, so switching back keeps what was there.</summary>
    private readonly Dictionary<DetectionKind, DetectionRuleViewModel> _previous = [];

    /// <summary>Above zero while the page changes the selection itself, so the lists' own selection changes are ignored.</summary>
    private int _quiet;
    private CancellationTokenSource? _lookInsideCts;
    private DetectionRuleViewModel? _lookInsideRule;
    private bool _disposed;

    private IReadOnlyList<DetectionMethodViewModel> _visibleMethods = [];

    public DetectionPageViewModel(MainWindowViewModel main, ProjectSession session)
    {
        _main = main;
        _session = session;
        ProjectLinks.AlsoFollow(session.Project, () => _previous.Values.Select(p => p.Rule));
        Rules = new ObservableCollection<DetectionRuleViewModel>(Detection.Rules.Select(Wrap));
        Methods = RuleKindOption.All.Select(o => new DetectionMethodViewModel(o)).ToList();
        SelectedRule = Rules.FirstOrDefault();
        Requirements.PropertyChanged += OnRequirementsPropertyChanged;
        IsHardwareRequirementsExpanded = HasHardwareRequirements;
        RefreshMethods();
        Refresh();
    }

    private void OnRequirementsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RequirementSettings.Architecture))
        {
            OnPropertyChanged(nameof(SelectedArchitecture));
        }

        OnPropertyChanged(nameof(HasHardwareRequirements));
        OnPropertyChanged(nameof(HardwareRequirementsSummary));
    }

    public override string Title => "Detection";

    public override string Subtitle => "How Intune checks that the app is installed, and which devices can install it.";

    public override string Icon => "search";

    public DetectionSettings Detection => _session.Project.Detection;

    public RequirementSettings Requirements => Detection.Requirements;

    public ObservableCollection<DetectionRuleViewModel> Rules { get; }

    [ObservableProperty] public partial DetectionRuleViewModel? SelectedRule { get; set; }

    [ObservableProperty] public partial IReadOnlyList<ValidationIssueView> Issues { get; set; } = [];

    [ObservableProperty] public partial string ScriptPreview { get; set; } = string.Empty;

    /// <summary>The ways Intune can find the app, as choices for the selected rule.</summary>
    public IReadOnlyList<DetectionMethodViewModel> Methods { get; }

    /// <summary>The detection methods offered for the selected rule.</summary>
    public IReadOnlyList<DetectionMethodViewModel> VisibleMethods => _visibleMethods;

    [ObservableProperty] public partial DetectionMethodViewModel? SelectedMethod { get; set; }

    /// <summary>True while Packwright looks inside an EXE for the MSI it carries.</summary>
    [ObservableProperty] public partial bool IsLookingInside { get; set; }

    [ObservableProperty] public partial string LookInsideText { get; set; } = string.Empty;

    /// <summary>Other MSI product codes Packwright found, for when the one it picked isn't the app itself.</summary>
    [ObservableProperty] public partial IReadOnlyList<MsiCandidateViewModel> OtherMsiCandidates { get; set; } = [];

    public bool HasOtherMsiCandidates => OtherMsiCandidates.Count > 0;

    public bool HasRules => Rules.Count > 0;

    /// <summary>Several rules, all of which must match. Shown as a list; with one rule the list is left out.</summary>
    public bool HasSeveralRules => Rules.Count > 1;

    public bool ShowsRuleList => HasRules;

    /// <summary>Intune takes either one script or a set of manual rules, so a script can't be combined with other rules.</summary>
    public bool CanAddAnotherRule => !Rules.Any(r => r.Rule.IsScriptBased);

    public string RulesHelp => CanAddAnotherRule
        ? "Intune finds the app only when every rule matches."
        : "This method works on its own. To combine rules, choose MSI product code, File or folder, or Registry.";

    public bool HasSelection => SelectedRule is not null;

    public bool HasIssues => Issues.Count > 0;

    public bool HasScriptPreview => ScriptPreview.Length > 0;

    /// <summary>The script Packwright writes for an Installed apps entry, shown inside a collapsible section.</summary>
    public bool ShowsScriptPreview => HasScriptPreview;

    public bool HasHardwareRequirements =>
        Requirements.MinimumFreeDiskSpaceMB.HasValue
        || Requirements.MinimumMemoryMB.HasValue
        || Requirements.MinimumProcessors.HasValue
        || Requirements.MinimumCpuSpeedMHz.HasValue;

    [ObservableProperty] public partial bool IsHardwareRequirementsExpanded { get; set; }

    public string HardwareRequirementsSummary
    {
        get
        {
            var parts = new List<string>();
            if (Requirements.MinimumFreeDiskSpaceMB is { } disk)
            {
                parts.Add($"{disk} MB disk");
            }

            if (Requirements.MinimumMemoryMB is { } mem)
            {
                parts.Add($"{mem} MB RAM");
            }

            if (Requirements.MinimumProcessors is { } procs)
            {
                parts.Add($"{procs} CPU");
            }

            if (Requirements.MinimumCpuSpeedMHz is { } mhz)
            {
                parts.Add($"{mhz} MHz");
            }

            return parts.Count == 0 ? "Hardware minimums · None" : $"Hardware minimums · {string.Join(", ", parts)}";
        }
    }

    public string RecommendedTitle => RuleKindOption.For(DetectionSuggestions.Recommended(_session.Project)).Title;

    /// <summary>Shown when the chosen method couldn't be filled in and another one suits the installer better.</summary>
    public bool CanUseRecommended => SelectedRule is { HasProblem: true } r && r.Rule.Kind != DetectionSuggestions.Recommended(_session.Project) && !IsLookingInside;

    public string UseRecommendedText => $"Use {RecommendedTitle.ToLowerInvariant()}";

    public string? InstallerName => InstallerSwitches.MainInstaller(_session.Project)?.FileName;

    public bool CanRefill => SelectedRule is not null && SelectedRule.Rule.Kind != DetectionKind.Script;

    public IReadOnlyList<ChoiceItem> Architectures { get; } =
    [
        new("x64", "x64"),
        new("arm64", "ARM64"),
    ];

    public string MinimumWindows => RequirementSettings.MinimumWindows + " or later";

    public ChoiceItem? SelectedArchitecture
    {
        get => Architectures.FirstOrDefault(a => string.Equals(a.Value, Requirements.Architecture, StringComparison.OrdinalIgnoreCase)) ?? Architectures[0];
        set
        {
            if (value is not null && !string.Equals(Requirements.Architecture, value.Value, StringComparison.OrdinalIgnoreCase))
            {
                Requirements.Architecture = value.Value;
                OnPropertyChanged();
            }
        }
    }

    partial void OnSelectedRuleChanged(DetectionRuleViewModel? value)
    {
        if (IsLookingInside && value != _lookInsideRule)
        {
            CancelLookInside();
        }

        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(CanRefill));
        OnPropertyChanged(nameof(CanUseRecommended));
        if (_quiet == 0)
        {
            ClearPrevious();
            RefreshMethods();
            RefreshMsiCandidates();
        }
    }

    partial void OnSelectedMethodChanged(DetectionMethodViewModel? value)
    {
        if (_quiet > 0 || value is null)
        {
            return;
        }

        if (SelectedRule is null)
        {
            AddRule(value.Option);
        }
        else if (SelectedRule.Rule.Kind != value.Kind)
        {
            SwitchTo(value.Kind);
        }
    }

    partial void OnIssuesChanged(IReadOnlyList<ValidationIssueView> value) => OnPropertyChanged(nameof(HasIssues));

    partial void OnScriptPreviewChanged(string value)
    {
        OnPropertyChanged(nameof(HasScriptPreview));
        OnPropertyChanged(nameof(ShowsScriptPreview));
    }

    partial void OnOtherMsiCandidatesChanged(IReadOnlyList<MsiCandidateViewModel> value) => OnPropertyChanged(nameof(HasOtherMsiCandidates));

    partial void OnIsLookingInsideChanged(bool value) => OnPropertyChanged(nameof(CanUseRecommended));

    public override void OnShown() => OnProjectChanged();

    public override void OnProjectChanged()
    {
        SyncRules();
        var filled = false;
        foreach (var rule in Rules)
        {
            // Another page may have found what was missing. While Packwright looks inside the installer, that check fills it in.
            if (!IsLookingInside && rule.HasProblem && DetectionSuggestions.IsBlank(rule.Rule))
            {
                var fill = DetectionSuggestions.Create(_session.Project, rule.Rule.Kind);
                if (fill.IsFilled)
                {
                    rule.Rule.CopyFrom(fill.Rule);
                    filled = true;
                }

                rule.Problem = fill.Problem;
            }

            rule.RefreshSource();
        }

        if (filled)
        {
            // The problems found before this no longer apply.
            _main.RefreshSession();
        }

        OnPropertyChanged(nameof(InstallerName));
        OnPropertyChanged(nameof(RecommendedTitle));
        OnPropertyChanged(nameof(UseRecommendedText));
        RefreshMethods();
        RefreshMsiCandidates();
        Refresh();
    }

    public override void Dispose()
    {
        _disposed = true;
        CancelLookInside();
        Requirements.PropertyChanged -= OnRequirementsPropertyChanged;
        ClearPrevious();
        foreach (var rule in Rules)
        {
            rule.Detach();
        }
    }

    private void CancelLookInside()
    {
        var cts = _lookInsideCts;
        _lookInsideCts = null;
        _lookInsideRule = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            cts.Dispose();
        }

        if (IsLookingInside)
        {
            IsLookingInside = false;
        }
    }

    private void ClearPrevious()
    {
        foreach (var prev in _previous.Values)
        {
            if (!Rules.Contains(prev))
            {
                prev.Detach();
            }
        }

        _previous.Clear();
    }

    /// <summary>Picks up rules changed on other pages, such as by the winget catalogue.</summary>
    private void SyncRules()
    {
        if (Rules.Select(r => r.Rule).SequenceEqual(Detection.Rules))
        {
            return;
        }

        // A rule that was replaced where it stood is still the one being worked on, so rules set aside for it stay too.
        var selectedModel = SelectedRule?.Rule;
        var replacedAt = Rules.Count == Detection.Rules.Count && SelectedRule is not null ? Rules.IndexOf(SelectedRule) : -1;
        if (replacedAt < 0)
        {
            ClearPrevious();
        }

        foreach (var existing in Rules)
        {
            existing.Detach();
        }

        _quiet++;
        try
        {
            Rules.Clear();
            foreach (var rule in Detection.Rules)
            {
                Rules.Add(Wrap(rule));
            }

            SelectedRule = (selectedModel is null ? null : Rules.FirstOrDefault(r => r.Rule == selectedModel))
                ?? (replacedAt < 0 ? Rules.FirstOrDefault() : Rules[replacedAt]);
        }
        finally
        {
            _quiet--;
        }
    }

    private void Refresh()
    {
        Issues = ValidationIssueView.From(_session.Issues.Where(i => i.Area == IssueArea.Detection && i.Target is null));
        foreach (var rule in Rules)
        {
            rule.Problems = _session.Issues.Where(i => i.Area == IssueArea.Detection && i.Target == rule.Rule).Select(i => i.Message).ToList();
        }

        ScriptPreview = DetectionScriptGenerator.ForProject(_session.Project) is { } script && Rules.Any(r => r.Rule.Kind == DetectionKind.UninstallEntry) ? script : string.Empty;
        OnPropertyChanged(nameof(HasRules));
        OnPropertyChanged(nameof(HasSeveralRules));
        OnPropertyChanged(nameof(ShowsRuleList));
        OnPropertyChanged(nameof(CanAddAnotherRule));
        OnPropertyChanged(nameof(RulesHelp));
        AddAnotherRuleCommand.NotifyCanExecuteChanged();
    }

    private void RefreshMethods()
    {
        var recommended = DetectionSuggestions.Recommended(_session.Project);
        foreach (var method in Methods)
        {
            method.IsRecommended = method.Kind == recommended;
        }

        var visible = Methods.ToList();
        _quiet++;
        try
        {
            if (!visible.SequenceEqual(_visibleMethods))
            {
                _visibleMethods = visible;
                OnPropertyChanged(nameof(VisibleMethods));
            }

            SelectedMethod = Methods.FirstOrDefault(m => m.Kind == SelectedRule?.Rule.Kind);
        }
        finally
        {
            _quiet--;
        }

        OnPropertyChanged(nameof(ShowsRuleList));
    }

    private void RefreshMsiCandidates()
    {
        OtherMsiCandidates = SelectedRule is { IsMsi: true } rule
            ? DetectionSuggestions.MsiCandidates(_session.Project)
                .Where(c => !string.Equals(c.ProductCode, rule.Rule.ProductCode.Trim(), StringComparison.OrdinalIgnoreCase))
                .Select(c => new MsiCandidateViewModel(c))
                .ToList()
            : [];
    }

    /// <summary>Replaces the selected rule with one of another kind, filled in from what Packwright knows.</summary>
    private void SwitchTo(DetectionKind kind)
    {
        if (SelectedRule is not { } current)
        {
            return;
        }

        if (_previous.Remove(current.Rule.Kind, out var stale) && stale != current && !Rules.Contains(stale))
        {
            stale.Detach();
        }

        // Details nobody changed are filled in again next time, as Packwright may know more about the app by then.
        if ((!current.IsFill || current.IsEdited) && !DetectionSuggestions.IsFilledIn(_session.Project, current.Rule))
        {
            _previous[current.Rule.Kind] = current;
        }

        var next = _previous.Remove(kind, out var earlier) ? earlier : Fill(kind);
        Replace(current, next);
        next.RefreshSource();
        if (next.IsMsi && next.HasProblem && DetectionSuggestions.CanLookInside(_session.Project))
        {
            _ = LookInsideAsync();
        }
    }

    private DetectionRuleViewModel Fill(DetectionKind kind) => Show(DetectionSuggestions.Create(_session.Project, kind));

    private DetectionRuleViewModel Show(DetectionFill fill) => new(fill) { Project = _session.Project };

    /// <summary>A rule from the project, saying where its details came from when they're what Packwright would fill in.</summary>
    private DetectionRuleViewModel Wrap(DetectionRule rule)
    {
        var vm = new DetectionRuleViewModel(rule) { Project = _session.Project };
        vm.RefreshSource();
        return vm;
    }

    private void Replace(DetectionRuleViewModel current, DetectionRuleViewModel next)
    {
        var index = Rules.IndexOf(current);
        var ruleIndex = Detection.Rules.IndexOf(current.Rule);
        if (index < 0 || ruleIndex < 0)
        {
            return;
        }

        _quiet++;
        try
        {
            Detection.Rules[ruleIndex] = next.Rule;
            Rules[index] = next;
            if (!_previous.ContainsValue(current))
            {
                current.Detach();
            }

            SelectedRule = next;
        }
        finally
        {
            _quiet--;
        }

        RefreshMethods();
        RefreshMsiCandidates();
        _main.RefreshSession();
        Refresh();
    }

    /// <summary>Looks inside an EXE for the MSI it carries, then fills in the MSI rule from it.</summary>
    private async Task LookInsideAsync()
    {
        var installer = _main.NavItems.Select(n => n.Page).OfType<InstallerPageViewModel>().FirstOrDefault()
            ?? _main.NavItems.Select(n => n.Page).OfType<InstallerHubViewModel>().FirstOrDefault()?.Installer;
        if (_disposed || IsLookingInside || installer is null)
        {
            return;
        }

        var localCts = CancellationTokenSource.CreateLinkedTokenSource(installer.CheckToken);
        _lookInsideCts = localCts;
        var token = localCts.Token;
        var file = installer.Installer;
        var analysis = installer.Analysis;
        var original = SelectedRule;
        _lookInsideRule = original;
        IsLookingInside = true;
        LookInsideText = $"Looking inside {InstallerName} for an MSI it carries…";
        try
        {
            var scan = installer.IsScanningOptions ? Task.CompletedTask : installer.ScanOptionsCommand.ExecuteAsync(null);
            while (!scan.IsCompleted || installer.IsScanningOptions)
            {
                if (_disposed || token.IsCancellationRequested || SelectedRule != original)
                {
                    return;
                }

                if (installer.OptionScanText.Length > 0)
                {
                    LookInsideText = installer.OptionScanText;
                }

                try
                {
                    await Task.Delay(200, token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            await scan;
        }
        catch (Exception)
        {
            return;
        }
        finally
        {
            if (ReferenceEquals(_lookInsideCts, localCts))
            {
                _lookInsideCts = null;
                _lookInsideRule = null;
                IsLookingInside = false;
            }

            localCts.Dispose();
        }

        if (_disposed || token.IsCancellationRequested || _main.Session != _session || SelectedRule != original
            || installer.Installer != file || installer.Analysis != analysis || analysis?.Options is null)
        {
            return;
        }

        if (_previous.Remove(DetectionKind.Msi, out var previousMsi) && !Rules.Contains(previousMsi))
        {
            previousMsi.Detach();
        }

        if (SelectedRule is { IsMsi: true, IsEdited: false } rule)
        {
            Replace(rule, Fill(DetectionKind.Msi));
            _main.RefreshSession();
            if (SelectedRule is { HasProblem: false })
            {
                _main.ShowToast($"Found the product code inside {InstallerName}.");
            }
        }

        OnPropertyChanged(nameof(RecommendedTitle));
        OnPropertyChanged(nameof(UseRecommendedText));
        RefreshMethods();
        RefreshMsiCandidates();
    }

    private void AddRule(RuleKindOption? option) => AddRule(Fill(option?.Kind ?? DetectionSuggestions.Recommended(_session.Project)));

    private void AddRule(DetectionRuleViewModel vm)
    {
        Detection.Rules.Add(vm.Rule);
        Rules.Add(vm);
        SelectedRule = vm;
        _main.RefreshSession();
        Refresh();
    }

    /// <summary>
    /// Adds a rule of a method not used yet, one with known details before a guess: every rule must match, so a wrong
    /// guess would stop Intune from finding the app. Once every method is used, adds an empty file rule.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanAddAnotherRule))]
    private void AddAnotherRule()
    {
        DetectionKind[] manual = [DetectionKind.Msi, DetectionKind.Registry, DetectionKind.File];
        var unused = manual
            .Where(kind => Rules.All(r => r.Rule.Kind != kind))
            .Select(kind => DetectionSuggestions.Create(_session.Project, kind))
            .Where(fill => fill.IsFilled)
            .ToList();
        var next = unused.FirstOrDefault(fill => !fill.IsGuess) ?? unused.LastOrDefault();
        AddRule(next is null ? Wrap(new DetectionRule { Kind = DetectionKind.File }) : Show(next));
    }

    [RelayCommand]
    private void UseRecommended()
    {
        var kind = DetectionSuggestions.Recommended(_session.Project);
        if (SelectedRule is { } current)
        {
            if (_previous.Remove(kind, out var previous) && !Rules.Contains(previous))
            {
                previous.Detach();
            }

            Replace(current, Fill(kind));
        }
        else
        {
            AddRule(RuleKindOption.For(kind));
        }
    }

    /// <summary>Fills the selected rule in again from the installer, replacing what's there.</summary>
    [RelayCommand]
    private void Refill()
    {
        if (SelectedRule is not { } current)
        {
            return;
        }

        var next = Show(DetectionSuggestions.FillAgain(_session.Project, current.Rule));
        Replace(current, next);
        _main.ShowToast(next.HasProblem ? "Packwright has nothing new to fill in." : "Filled in again.");
        if (next.IsMsi && next.HasProblem && DetectionSuggestions.CanLookInside(_session.Project))
        {
            _ = LookInsideAsync();
        }
    }

    [RelayCommand]
    private void UseMsiCandidate(MsiCandidateViewModel? candidate)
    {
        if (candidate is null || SelectedRule is not { IsMsi: true } rule)
        {
            return;
        }

        candidate.Candidate.ApplyTo(rule.Rule, _session.Project.App.Version);
        RefreshMsiCandidates();
        _main.RefreshSession();
        Refresh();
    }

    [RelayCommand]
    private void RemoveRule(DetectionRuleViewModel? rule)
    {
        rule ??= SelectedRule;
        if (rule is null)
        {
            return;
        }

        var index = Rules.IndexOf(rule);
        if (index < 0)
        {
            return;
        }

        var wasSelected = rule == SelectedRule;
        _quiet++;
        try
        {
            Detection.Rules.Remove(rule.Rule);
            Rules.RemoveAt(index);
            if (_previous.TryGetValue(rule.Rule.Kind, out var cached) && cached == rule)
            {
                _previous.Remove(rule.Rule.Kind);
            }

            rule.Detach();
            if (wasSelected)
            {
                SelectedRule = Rules.Count == 0 ? null : Rules[Math.Clamp(index, 0, Rules.Count - 1)];
            }
        }
        finally
        {
            _quiet--;
        }

        if (wasSelected)
        {
            ClearPrevious();
            RefreshMethods();
            RefreshMsiCandidates();
        }

        _main.RefreshSession();
        Refresh();
    }

    [RelayCommand]
    private async Task CopyRegistryPath()
    {
        if (SelectedRule is { IsRegistry: true } rule && rule.HasRegistryLocation)
        {
            await _main.Dialogs.CopyTextAsync(rule.RegistryLocation);
            _main.ShowToast("Copied the Registry Editor path.");
        }
    }

    [RelayCommand]
    private async Task CopyScript()
    {
        var script = SelectedRule?.Rule.Kind == DetectionKind.Script ? SelectedRule.Rule.Script : ScriptPreview;
        if (!string.IsNullOrEmpty(script))
        {
            await _main.Dialogs.CopyTextAsync(script);
            _main.ShowToast("Copied the detection script.");
        }
    }
}

public sealed record RuleKindOption(DetectionKind Kind, string Title, string Description, string Icon)
{
    public static readonly IReadOnlyList<RuleKindOption> All =
    [
        new(DetectionKind.Msi, "MSI product code", "Best for MSI installers. Intune asks Windows Installer whether the product is installed.", "disc"),
        new(DetectionKind.UninstallEntry, "Installed apps entry", "Checks the name and version in the registry entry the app adds for Installed apps. Works for most EXE installers.", "list-checks"),
        new(DetectionKind.File, "File or folder", "Checks that a file or folder exists, or compares a file's version.", "file"),
        new(DetectionKind.Registry, "Registry", "Check an existing key or value, or have the package create one.", "list-tree"),
        new(DetectionKind.Script, "Custom script", "Your own PowerShell. It writes output and exits with 0 when the app is installed.", "code"),
    ];

    public static RuleKindOption For(DetectionKind kind) => All.First(k => k.Kind == kind);
}

/// <summary>One way Intune can find the app, offered as a choice.</summary>
public sealed partial class DetectionMethodViewModel(RuleKindOption option) : ObservableObject
{
    public RuleKindOption Option { get; } = option;

    public DetectionKind Kind => Option.Kind;

    public string Title => Option.Title;

    public string Description => Option.Description;

    public string Icon => Option.Icon;

    [ObservableProperty] public partial bool IsRecommended { get; set; }

    /// <summary>What a screen reader says for the method in its list.</summary>
    public override string ToString() => IsRecommended ? $"{Title}, recommended" : Title;
}

/// <summary>An MSI product code Packwright found, offered in place of the one in use.</summary>
public sealed class MsiCandidateViewModel(MsiProductCandidate candidate)
{
    public MsiProductCandidate Candidate { get; } = candidate;

    public string Title => Candidate.Title;

    public string ProductCode => Candidate.ProductCode;

    public string Source => Candidate.Source;

    public string UseActionLabel => $"Use {Title}";
}

/// <summary>A detection rule with choice lists for its form.</summary>
public sealed partial class DetectionRuleViewModel : ObservableObject
{
    private Guid? _markerId;

    public DetectionRuleViewModel(DetectionFill fill)
        : this(fill.Rule)
    {
        IsFill = true;
        Source = fill.Source;
        Caution = fill.Caution;
        Problem = fill.Problem;
    }

    public DetectionRuleViewModel(DetectionRule rule)
    {
        Rule = rule;
        _markerId = rule.RegistryMarkerId;
        rule.PropertyChanged += OnRulePropertyChanged;
    }

    internal void Detach() => Rule.PropertyChanged -= OnRulePropertyChanged;

    private void OnRulePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(DetectionRule.Summary) or nameof(DetectionRule.IsScriptBased)))
        {
            IsEdited = true;
            if (HasProblem && (Rule.Kind == DetectionKind.Msi ? DetectionSuggestions.IsProductCode(Rule.ProductCode) : !string.IsNullOrWhiteSpace(Rule.DisplayName)))
            {
                Problem = string.Empty;
            }

            RefreshSource();
        }

        if (e.PropertyName == nameof(DetectionRule.Summary))
        {
            OnPropertyChanged(nameof(Detail));
            if (IsRegistry)
            {
                OnPropertyChanged(nameof(RegistryLocation));
                OnPropertyChanged(nameof(HasRegistryLocation));
                OnPropertyChanged(nameof(CreateRegistryEntry));
                OnPropertyChanged(nameof(CanToggleRegistryEntry));
                OnPropertyChanged(nameof(RegistryHelp));
                OnPropertyChanged(nameof(RegistryValuePlaceholder));
            }
        }

        if (e.PropertyName is nameof(DetectionRule.FileType) or nameof(DetectionRule.RegistryType) or nameof(DetectionRule.Kind) or nameof(DetectionRule.CheckProductVersion))
        {
            OnPropertyChanged(nameof(NeedsComparison));
            OnPropertyChanged(nameof(ValueLabel));
            OnPropertyChanged(nameof(ValuePlaceholder));
        }

        if (e.PropertyName == nameof(DetectionRule.Operator))
        {
            OnPropertyChanged(nameof(SelectedOperator));
        }
        else if (e.PropertyName == nameof(DetectionRule.FileType))
        {
            OnPropertyChanged(nameof(SelectedFileType));
        }
        else if (e.PropertyName == nameof(DetectionRule.RegistryType))
        {
            OnPropertyChanged(nameof(SelectedRegistryType));
            OnPropertyChanged(nameof(Operators));
            OnPropertyChanged(nameof(SelectedOperator));
        }
    }

    public DetectionRule Rule { get; }

    /// <summary>The project the rule belongs to, whose details say what to fill in and what to check.</summary>
    public PackageProject? Project { get; init; }

    /// <summary>Describes the rule as it is now, so nothing on the page is about details that have since changed.</summary>
    internal void RefreshSource()
    {
        if (Project is not null)
        {
            var fill = DetectionSuggestions.Explain(Project, Rule);
            Source = fill?.Source ?? string.Empty;
            Caution = fill?.Caution ?? string.Empty;
        }
    }

    /// <summary>After someone chooses another comparison, writes a filled-in version the way that comparison needs it.</summary>
    private void FitVersion()
    {
        if (Project is not null)
        {
            DetectionSuggestions.FitVersion(Project, Rule);
        }
    }

    /// <summary>A rule that starts comparing versions finds the app's version or later, until someone types another.</summary>
    private void StartVersionComparison()
    {
        if (Rule.Value.Trim().Length == 0 && Project?.App.Version.Trim() is { } version && DetectionRules.IsVersion(version))
        {
            // The package writes a marker's value itself, so that one keeps the version exactly.
            Rule.Value = CreateRegistryEntry ? version : DetectionRules.WithoutTrailingZeros(version);
            Rule.Operator = ComparisonOperator.GreaterThanOrEqual;
            OnPropertyChanged(nameof(SelectedOperator));
        }
    }

    /// <summary>Where the rule's details came from, in plain words.</summary>
    [ObservableProperty] public partial string Source { get; set; } = string.Empty;

    /// <summary>Something to check before relying on the rule.</summary>
    [ObservableProperty] public partial string Caution { get; set; } = string.Empty;

    /// <summary>Why the rule couldn't be filled in.</summary>
    [ObservableProperty] public partial string Problem { get; set; } = string.Empty;

    /// <summary>True when Packwright filled the rule in on this page, rather than reading it from the project.</summary>
    public bool IsFill { get; }

    /// <summary>True once someone changed the rule.</summary>
    public bool IsEdited { get; private set; }

    public bool HasSource => Source.Length > 0 && !HasProblem;

    public bool HasCaution => Caution.Length > 0 && !HasProblem;

    public bool HasProblem => Problem.Length > 0;

    partial void OnSourceChanged(string value) => OnPropertyChanged(nameof(HasSource));

    partial void OnCautionChanged(string value) => OnPropertyChanged(nameof(HasCaution));

    partial void OnProblemChanged(string value)
    {
        OnPropertyChanged(nameof(HasProblem));
        OnPropertyChanged(nameof(HasSource));
        OnPropertyChanged(nameof(HasCaution));
    }

    public RuleKindOption KindOption => RuleKindOption.For(Rule.Kind);

    public string Title => KindOption.Title;

    /// <summary>The rule's summary without repeating its kind.</summary>
    public string Detail => Rule.Kind == DetectionKind.Msi && Rule.Summary.StartsWith("MSI product code ", StringComparison.Ordinal)
        ? Rule.Summary["MSI product code ".Length..]
        : Rule.Summary;

    public string Icon => KindOption.Icon;

    public bool IsMsi => Rule.Kind == DetectionKind.Msi;

    public bool IsFile => Rule.Kind == DetectionKind.File;

    public bool IsRegistry => Rule.Kind == DetectionKind.Registry;

    public string RegistryLocation => RegistryTarget.For(Rule).EditorPath;

    public bool HasRegistryLocation => IsRegistry && RegistryTarget.For(Rule).IsValid;

    public string RegistryValuePlaceholder => NeedsComparison ? "Leave empty to compare the default value" : "Leave empty to check the key itself";

    public bool CreateRegistryEntry
    {
        get => Rule.RegistryMarkerId.HasValue;
        set
        {
            if (IsRegistry && value != CreateRegistryEntry && CanToggleRegistryEntry)
            {
                Rule.RegistryMarkerId = value ? (_markerId ??= Guid.NewGuid()) : null;
            }
        }
    }

    public bool CanToggleRegistryEntry => IsRegistry && (CreateRegistryEntry || RegistryTarget.For(Rule).MarkerProblem(Rule) is null);

    public string RegistryHelp
    {
        get
        {
            var target = RegistryTarget.For(Rule);
            if (!CreateRegistryEntry && target.IsUninstallEntry)
            {
                return @"This rule checks the entry the installer adds. To have the package create an entry, enter a key of your own such as HKLM\SOFTWARE\Contoso\Agent.";
            }

            if (target.MarkerProblem(Rule) is { } problem)
            {
                return problem;
            }

            if (!CreateRegistryEntry)
            {
                return "This rule only checks the registry. Turn this on for a custom entry your installer doesn't create.";
            }

            var write = RegistryTarget.KeyOnly(Rule) ? "Creates a dedicated key."
                : Rule.RegistryType == RegistryDetectionType.Exists ? "Writes the named value as the string 1."
                : Rule.RegistryType == RegistryDetectionType.Integer ? "Writes the value as a DWORD."
                : "Writes the comparison value as a string.";
            return $"{write} The package adds a Packwright ownership value and removes its own entry on uninstall. Existing entries are protected.";
        }
    }

    public bool IsUninstallEntry => Rule.Kind == DetectionKind.UninstallEntry;

    public bool IsScript => Rule.Kind == DetectionKind.Script;

    [ObservableProperty] public partial IReadOnlyList<string> Problems { get; set; } = [];

    public bool HasProblems => Problems.Count > 0;

    /// <summary>What a screen reader says for the rule in its list.</summary>
    public override string ToString() =>
        (Detail.StartsWith(Title, StringComparison.Ordinal) ? Detail : $"{Title}, {Detail}") + (HasProblems ? ", needs attention" : string.Empty);

    public string ProblemText => string.Join("\n", Problems);

    partial void OnProblemsChanged(IReadOnlyList<string> value)
    {
        OnPropertyChanged(nameof(HasProblems));
        OnPropertyChanged(nameof(ProblemText));
    }

    private static readonly IReadOnlyList<EnumChoice<ComparisonOperator>> AllOperators =
        Enum.GetValues<ComparisonOperator>().Select(o => new EnumChoice<ComparisonOperator>(o, OperatorName(o))).ToList();

    private static readonly IReadOnlyList<EnumChoice<ComparisonOperator>> TextOperators =
        AllOperators.Where(o => DetectionRules.IsTextOperator(o.Value)).ToList();

    /// <summary>The comparisons Intune offers for the rule: registry strings can only be equal or not equal.</summary>
    public IReadOnlyList<EnumChoice<ComparisonOperator>> Operators =>
        DetectionRules.ComparesText(Rule) ? TextOperators : AllOperators;

    public EnumChoice<ComparisonOperator> SelectedOperator
    {
        get => Operators.FirstOrDefault(o => o.Value == Rule.Operator) ?? Operators[0];
        set
        {
            if (value is not null && Rule.Operator != value.Value)
            {
                Rule.Operator = value.Value;
                FitVersion();
            }
        }
    }

    private static readonly IReadOnlyList<EnumChoice<FileDetectionType>> AllFileTypes =
    [
        new(FileDetectionType.Exists, "Exists"),
        new(FileDetectionType.DoesNotExist, "Does not exist"),
        new(FileDetectionType.Version, "File version"),
        new(FileDetectionType.Size, "Size in MB"),
        new(FileDetectionType.DateModified, "Date modified"),
        new(FileDetectionType.DateCreated, "Date created"),
    ];

    public IReadOnlyList<EnumChoice<FileDetectionType>> FileTypes => AllFileTypes;

    public EnumChoice<FileDetectionType> SelectedFileType
    {
        get => FileTypes.FirstOrDefault(o => o.Value == Rule.FileType) ?? FileTypes[0];
        set
        {
            if (value is not null && Rule.FileType != value.Value)
            {
                // A version such as 5.2 also reads as a date, 2 May, so it can't stay when the check changes.
                if (!FitsFileType(Rule.Value, value.Value) && !(IsDate(Rule.FileType) && IsDate(value.Value)))
                {
                    Rule.Value = string.Empty;
                }

                Rule.FileType = value.Value;
                if (value.Value == FileDetectionType.Version)
                {
                    StartVersionComparison();
                    FitVersion();
                }
            }
        }
    }

    private static bool FitsFileType(string value, FileDetectionType type) => type switch
    {
        FileDetectionType.Version => DetectionRules.IsVersion(value),
        FileDetectionType.Size => value.Trim().Length > 0 && value.Trim().All(char.IsAsciiDigit),
        FileDetectionType.DateModified or FileDetectionType.DateCreated => value.Contains('-') || value.Contains('/'),
        _ => true,
    };

    private static bool IsDate(FileDetectionType type) => type is FileDetectionType.DateModified or FileDetectionType.DateCreated;

    private static readonly IReadOnlyList<EnumChoice<RegistryDetectionType>> AllRegistryTypes =
    [
        new(RegistryDetectionType.Exists, "Key or value exists"),
        new(RegistryDetectionType.DoesNotExist, "Key or value does not exist"),
        new(RegistryDetectionType.String, "String comparison"),
        new(RegistryDetectionType.Integer, "Integer comparison"),
        new(RegistryDetectionType.Version, "Version comparison"),
    ];

    public IReadOnlyList<EnumChoice<RegistryDetectionType>> RegistryTypes => AllRegistryTypes;

    public EnumChoice<RegistryDetectionType> SelectedRegistryType
    {
        get => RegistryTypes.FirstOrDefault(o => o.Value == Rule.RegistryType) ?? RegistryTypes[0];
        set
        {
            if (value is not null && Rule.RegistryType != value.Value)
            {
                Rule.RegistryType = value.Value;
                if (value.Value == RegistryDetectionType.Version)
                {
                    StartVersionComparison();
                }

                DetectionRules.FitOperator(Rule);
                FitVersion();
            }
        }
    }

    public bool NeedsComparison => Rule.Kind switch
    {
        DetectionKind.File => Rule.FileType is not (FileDetectionType.Exists or FileDetectionType.DoesNotExist),
        DetectionKind.Registry => Rule.RegistryType is not (RegistryDetectionType.Exists or RegistryDetectionType.DoesNotExist),
        _ => false,
    };

    public string ValueLabel => Rule.Kind == DetectionKind.File
        ? Rule.FileType switch
        {
            FileDetectionType.Version => "Version",
            FileDetectionType.Size => "Size (MB)",
            _ => "Date (UTC)",
        }
        : "Value";

    public string ValuePlaceholder => Rule.Kind == DetectionKind.File
        ? Rule.FileType switch
        {
            FileDetectionType.Version => "2.4.1.0",
            FileDetectionType.Size => "12",
            _ => "2026-01-31 00:00",
        }
        : Rule.RegistryType == RegistryDetectionType.Version ? "2.4.1" : string.Empty;

    private static string OperatorName(ComparisonOperator op) => op switch
    {
        ComparisonOperator.Equal => "Equals",
        ComparisonOperator.NotEqual => "Not equal to",
        ComparisonOperator.GreaterThanOrEqual => "Greater than or equal to",
        ComparisonOperator.GreaterThan => "Greater than",
        ComparisonOperator.LessThanOrEqual => "Less than or equal to",
        _ => "Less than",
    };
}

public sealed record EnumChoice<T>(T Value, string Display)
    where T : struct, Enum
{
    public override string ToString() => Display;
}
