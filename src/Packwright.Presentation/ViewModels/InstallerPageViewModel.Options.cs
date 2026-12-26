using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core;
using Packwright.Core.Analysis;
using Packwright.Core.Models;

namespace Packwright.App.ViewModels;

/// <summary>Which subset of installer options is shown when not searching.</summary>
public enum OptionScope
{
    Installer,
    Msi,
    Changed,
}

/// <summary>A filter tab in the Installer options card.</summary>
public sealed class OptionTabViewModel(OptionScope scope, string label, int count)
{
    public OptionScope Scope { get; } = scope;

    public string Label { get; } = label;

    public int Count { get; } = count;

    public string Text => Count > 0 || Scope != OptionScope.Changed ? $"{Label} ({Count})" : Label;
}

/// <summary>A titled group of installer options, such as documented options, code options or one MSI package.</summary>
public sealed class InstallerOptionGroupViewModel(string title, string subtitle, IReadOnlyList<InstallerOptionRowViewModel> items, bool showHeader = true)
{
    public string Title { get; } = title;

    public string Subtitle { get; } = subtitle;

    public IReadOnlyList<InstallerOptionRowViewModel> Items { get; } = items;

    public int Count => Items.Count;

    public string CountText => $"· {Items.Count}";

    public bool ShowHeader { get; } = showHeader;

    public bool HasSubtitle => Subtitle.Length > 0;
}

/// <summary>The options the installer accepts besides its silent switches, read from the files packed inside it.</summary>
public sealed partial class InstallerPageViewModel
{
    private const int SearchThreshold = 6;
    private CancellationTokenSource? _optionScan;
    private readonly HashSet<string> _autoScanned = new(StringComparer.OrdinalIgnoreCase);
    private bool _syncingOptionScope;
    private bool _userPickedOptionScope;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsCheckingInstaller))]
    public partial bool IsScanningOptions { get; set; }

    [ObservableProperty] public partial string OptionScanText { get; set; } = string.Empty;

    [ObservableProperty] public partial double OptionScanPercent { get; set; }

    [ObservableProperty] public partial string OptionSearch { get; set; } = string.Empty;

    [ObservableProperty] public partial OptionScope SelectedOptionScope { get; set; } = OptionScope.Installer;

    [ObservableProperty] public partial IReadOnlyList<InstallerOptionRowViewModel> MainOptions { get; set; } = [];

    [ObservableProperty] public partial IReadOnlyList<InstallerOptionRowViewModel> MsiOptions { get; set; } = [];

    [ObservableProperty] public partial IReadOnlyList<InstallerOptionRowViewModel> ActiveOptions { get; set; } = [];

    [ObservableProperty] public partial IReadOnlyList<OptionTabViewModel> OptionTabs { get; set; } = [];

    [ObservableProperty] public partial IReadOnlyList<InstallerOptionGroupViewModel> VisibleOptionGroups { get; set; } = [];

    partial void OnIsScanningOptionsChanged(bool value)
    {
        RaiseOptionProperties();
        OnPropertyChanged(nameof(Sources));
    }

    partial void OnOptionSearchChanged(string value)
    {
        RebuildVisibleOptionGroups();
        RaiseOptionFilterProperties();
    }

    partial void OnSelectedOptionScopeChanged(OptionScope value)
    {
        if (!_syncingOptionScope)
        {
            _userPickedOptionScope = true;
        }

        RebuildVisibleOptionGroups();
        RaiseOptionFilterProperties();
    }

    /// <summary>The options card, shown when the installer has configurable options or is being scanned.</summary>
    public bool ShowsOptionsCard => NeedsSwitches && !OptionsFoundNothing;

    public bool HasOptionFinding => Analysis?.Options is not null && !IsScanningOptions;

    public bool ShowsLookInside => Analysis?.Options is null && !IsScanningOptions;

    public bool HasMainOptions => MainOptions.Count > 0 && !IsScanningOptions;

    public bool HasMsiOptions => MsiOptions.Count > 0 && !IsScanningOptions;

    public int TotalOptionCount => MainOptions.Count + MsiOptions.Count;

    public bool HasAnyOptions => TotalOptionCount > 0 && !IsScanningOptions;

    public bool ShowsEmptyOptionsSummary => !IsScanningOptions && !HasAnyOptions;

    public bool HasActiveOptions => ActiveOptions.Count > 0 && !IsScanningOptions;

    public bool OptionsFoundNothing => Analysis?.Options is { Options.Count: 0 } && !IsScanningOptions;

    public bool CanScanOptions => InstallerFileExists && !IsScanningOptions;

    public bool IsSearchingOptions => !string.IsNullOrWhiteSpace(OptionSearch);

    public bool ShowsOptionSearch => HasAnyOptions && TotalOptionCount >= SearchThreshold;

    public bool ShowsOptionTabs => HasAnyOptions && !IsSearchingOptions && OptionTabs.Count > 1;

    public bool HasVisibleOptions => HasAnyOptions && VisibleOptionGroups.Count > 0;

    public bool ShowsOptionEmptyState => HasAnyOptions && VisibleOptionGroups.Count == 0;

    public bool ShowsMsiNotice => HasAnyOptions && !IsSearchingOptions && SelectedOptionScope == OptionScope.Msi && HasMsiOptions;

    public bool IsMsiPassThroughUncertain => Analysis?.Options?.PassesMsiProperties != true;

    public int FilteredOptionCount => VisibleOptionGroups.Sum(g => g.Items.Count);

    public string OptionsHeaderCount => TotalOptionCount switch
    {
        0 => string.Empty,
        1 => "1 option",
        var n => $"{n} options",
    };

    public string OptionsIntro => "Pick options to add them to the install switches above.";

    public string OptionSearchSummary
    {
        get
        {
            if (!IsSearchingOptions)
            {
                return string.Empty;
            }

            var term = OptionSearch.Trim();
            return FilteredOptionCount switch
            {
                0 => $"No options match \"{term}\".",
                1 => $"1 of {TotalOptionCount} options matches \"{term}\".",
                var n => $"{n} of {TotalOptionCount} options match \"{term}\".",
            };
        }
    }

    public string OptionEmptyStateText => IsSearchingOptions
        ? $"No options match \"{OptionSearch.Trim()}\"."
        : SelectedOptionScope == OptionScope.Changed
            ? "No options changed yet. Everything currently uses the installer's defaults."
            : string.Empty;

    /// <summary>Where the options came from, in a sentence.</summary>
    public string OptionsSummary
    {
        get
        {
            if (Analysis?.Options is not { } finding)
            {
                return InstallerFileExists
                    ? "Not read yet."
                    : "The installer file isn't where the project expects it, so Packwright can't look inside it. Check the Package files tab.";
            }

            if (finding.Options.Count == 0)
            {
                return finding.Problem.Length > 0 ? finding.Problem : "The installer lists no options besides its silent switches.";
            }

            var files = finding.FilesRead.Count switch
            {
                0 => "the installer",
                <= 3 => InstallerOptions.List(finding.FilesRead),
                _ => $"{InstallerOptions.List(finding.FilesRead.Take(2))} and {finding.FilesRead.Count - 2} more",
            };
            var inside = finding.FilesInside > 0 ? $", out of the {finding.FilesInside} files packed inside it" : string.Empty;
            return $"Read from {files}{inside}.";
        }
    }

    public string MsiOptionsIntro => Analysis?.Options?.PassesMsiProperties == true
        ? "The installer's help says it passes these on to the MSI packages it carries. Leave one on Default to keep its built-in value."
        : "The installer doesn't say it passes these on to the MSI packages it carries, so test the package after changing one.";

    private void RaiseOptionProperties()
    {
        foreach (var name in new[]
        {
            nameof(ShowsOptionsCard), nameof(HasOptionFinding), nameof(ShowsLookInside), nameof(HasMainOptions), nameof(HasMsiOptions),
            nameof(TotalOptionCount), nameof(HasAnyOptions), nameof(ShowsEmptyOptionsSummary), nameof(HasActiveOptions), nameof(OptionsFoundNothing), nameof(CanScanOptions),
            nameof(OptionsHeaderCount), nameof(OptionsSummary), nameof(MsiOptionsIntro), nameof(IsMsiPassThroughUncertain),
        })
        {
            OnPropertyChanged(name);
        }

        ScanOptionsCommand.NotifyCanExecuteChanged();
        RaiseOptionFilterProperties();
    }

    private void RaiseOptionFilterProperties()
    {
        foreach (var name in new[]
        {
            nameof(IsSearchingOptions), nameof(ShowsOptionSearch), nameof(ShowsOptionTabs), nameof(HasVisibleOptions),
            nameof(ShowsOptionEmptyState), nameof(ShowsMsiNotice), nameof(FilteredOptionCount),
            nameof(OptionSearchSummary), nameof(OptionEmptyStateText),
        })
        {
            OnPropertyChanged(name);
        }
    }

    private void RefreshOptions()
    {
        var hadMain = MainOptions.Count > 0;
        var options = Analysis?.Options?.Options ?? [];
        var current = new HashSet<InstallerOption>(MainOptions.Concat(MsiOptions).Select(r => r.Option));
        var changedSet = !current.SetEquals(options);
        if (changedSet)
        {
            var msiNames = MsiProductNames();
            MainOptions = options.Where(o => o.Origin != OptionOrigin.Msi)
                .Select(o => new InstallerOptionRowViewModel(this, o)).ToList();
            MsiOptions = options.Where(o => o.Origin == OptionOrigin.Msi)
                .Select(o => new InstallerOptionRowViewModel(this, o, MsiNameFor(o, msiNames))).ToList();
        }
        else
        {
            foreach (var row in MainOptions.Concat(MsiOptions))
            {
                row.Refresh();
            }
        }

        UpdateActiveAndTabs();
        if (!hadMain && MainOptions.Count > 0 && !_userPickedOptionScope)
        {
            SetOptionScopeInternal(OptionScope.Installer);
        }

        EnsureValidOptionScope();
        if (changedSet || SelectedOptionScope == OptionScope.Changed)
        {
            RebuildVisibleOptionGroups();
        }

        RaiseOptionProperties();
    }

    /// <summary>Updates row values and active summaries in place without disrupting the visible list while editing.</summary>
    private void SyncOptionStates()
    {
        foreach (var row in MainOptions.Concat(MsiOptions))
        {
            row.Refresh();
        }

        var previousActive = ActiveOptions;
        UpdateActiveAndTabs();
        EnsureValidOptionScope();
        if (SelectedOptionScope == OptionScope.Changed && !previousActive.SequenceEqual(ActiveOptions))
        {
            RebuildVisibleOptionGroups();
        }

        OnPropertyChanged(nameof(HasActiveOptions));
        RaiseOptionFilterProperties();
    }

    private void SetOptionScopeInternal(OptionScope scope)
    {
        _syncingOptionScope = true;
        try
        {
            SelectedOptionScope = scope;
        }
        finally
        {
            _syncingOptionScope = false;
        }
    }

    private void EnsureValidOptionScope()
    {
        if (OptionTabs.Count == 0)
        {
            SetOptionScopeInternal(MainOptions.Count == 0 && MsiOptions.Count > 0 ? OptionScope.Msi : OptionScope.Installer);
            return;
        }

        if (OptionTabs.All(t => t.Scope != SelectedOptionScope))
        {
            SetOptionScopeInternal(MainOptions.Count > 0 ? OptionScope.Installer : OptionScope.Msi);
        }
    }

    private void UpdateActiveAndTabs()
    {
        var nextActive = MainOptions.Concat(MsiOptions).Where(r => r.IsSet).ToList();
        if (!ActiveOptions.SequenceEqual(nextActive))
        {
            ActiveOptions = nextActive;
        }

        var tabs = new List<OptionTabViewModel>();
        if (MainOptions.Count > 0 && MsiOptions.Count > 0)
        {
            tabs.Add(new OptionTabViewModel(OptionScope.Installer, "Installer", MainOptions.Count));
            tabs.Add(new OptionTabViewModel(OptionScope.Msi, "MSI packages", MsiOptions.Count));
            tabs.Add(new OptionTabViewModel(OptionScope.Changed, "Changed", ActiveOptions.Count));
        }
        else if (MainOptions.Count >= SearchThreshold)
        {
            tabs.Add(new OptionTabViewModel(OptionScope.Installer, "All", MainOptions.Count));
            tabs.Add(new OptionTabViewModel(OptionScope.Changed, "Changed", ActiveOptions.Count));
        }
        else if (MsiOptions.Count >= SearchThreshold)
        {
            tabs.Add(new OptionTabViewModel(OptionScope.Msi, "MSI packages", MsiOptions.Count));
            tabs.Add(new OptionTabViewModel(OptionScope.Changed, "Changed", ActiveOptions.Count));
        }

        OptionTabs = tabs;
    }

    private void RebuildVisibleOptionGroups()
    {
        if (TotalOptionCount == 0)
        {
            VisibleOptionGroups = [];
            return;
        }

        if (IsSearchingOptions)
        {
            VisibleOptionGroups = BuildSearchGroups(OptionSearch.Trim());
            return;
        }

        VisibleOptionGroups = SelectedOptionScope switch
        {
            OptionScope.Msi => BuildMsiGroups(MsiOptions),
            OptionScope.Changed => ActiveOptions.Count > 0
                ? [new InstallerOptionGroupViewModel("Changed", string.Empty, ActiveOptions, showHeader: false)]
                : [],
            _ => BuildInstallerGroups(MainOptions),
        };
    }

    private List<InstallerOptionGroupViewModel> BuildInstallerGroups(IReadOnlyList<InstallerOptionRowViewModel> rows)
    {
        var help = rows.Where(r => r.Option.Origin == OptionOrigin.Help).ToList();
        var code = rows.Where(r => r.Option.Origin != OptionOrigin.Help).ToList();
        var groups = new List<InstallerOptionGroupViewModel>();
        if (help.Count > 0)
        {
            var showHeader = code.Count > 0;
            var subtitle = showHeader ? SourceFilesText(help) : string.Empty;
            groups.Add(new InstallerOptionGroupViewModel("From the installer's help", subtitle, help, showHeader));
        }

        if (code.Count > 0)
        {
            var files = SourceFilesText(code);
            var subtitle = files.Length > 0
                ? $"Read from {files} — not in the installer's help, so test after changing."
                : "Not in the installer's help, so test after changing.";
            groups.Add(new InstallerOptionGroupViewModel("Found in setup code", subtitle, code, showHeader: true));
        }

        return groups;
    }

    private List<InstallerOptionGroupViewModel> BuildMsiGroups(IReadOnlyList<InstallerOptionRowViewModel> rows)
    {
        var msiNames = MsiProductNames();
        return rows
            .GroupBy(r => r.Option.FoundIn.FirstOrDefault() ?? "MSI", StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var file = g.Key;
                var product = msiNames.GetValueOrDefault(file);
                var stem = Path.GetFileNameWithoutExtension(file);
                var hasProduct = !string.IsNullOrWhiteSpace(product) && !string.Equals(product, stem, StringComparison.OrdinalIgnoreCase);
                return new InstallerOptionGroupViewModel(
                    hasProduct ? product! : file,
                    hasProduct ? file : string.Empty,
                    g.ToList(),
                    showHeader: true);
            })
            .OrderBy(g => g.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private List<InstallerOptionGroupViewModel> BuildSearchGroups(string query)
    {
        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var help = MainOptions.Where(r => r.Option.Origin == OptionOrigin.Help && r.Matches(terms)).ToList();
        var code = MainOptions.Where(r => r.Option.Origin != OptionOrigin.Help && r.Matches(terms)).ToList();
        var msi = MsiOptions.Where(r => r.Matches(terms)).ToList();

        var groups = new List<InstallerOptionGroupViewModel>();
        if (help.Count > 0)
        {
            groups.Add(new InstallerOptionGroupViewModel("From the installer's help", SourceFilesText(help), help, showHeader: true));
        }

        if (code.Count > 0)
        {
            groups.Add(new InstallerOptionGroupViewModel("Found in setup code", SourceFilesText(code), code, showHeader: true));
        }

        if (msi.Count > 0)
        {
            groups.AddRange(BuildMsiGroups(msi));
        }

        return groups;
    }

    private Dictionary<string, string> MsiProductNames()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var msi in Analysis?.Options?.Msis ?? [])
        {
            if (msi.File.Length > 0 && msi.ProductName.Length > 0)
            {
                map[msi.File] = msi.ProductName;
            }
        }

        return map;
    }

    private static string? MsiNameFor(InstallerOption option, Dictionary<string, string> msiNames) =>
        option.FoundIn.Select(f => msiNames.GetValueOrDefault(f)).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));

    private static string SourceFilesText(IEnumerable<InstallerOptionRowViewModel> rows)
    {
        var files = rows.SelectMany(r => r.Option.FoundIn)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return files.Count switch
        {
            0 => string.Empty,
            <= 3 => InstallerOptions.List(files),
            _ => $"{InstallerOptions.List(files.Take(2))} and {files.Count - 2} more",
        };
    }

    /// <summary>Adds the installer options <paramref name="previous"/> set to <paramref name="arguments"/>, so picking other silent switches keeps them.</summary>
    private string WithOptionsFrom(string arguments, string previous) =>
        (Analysis?.Options?.Options ?? []).Aggregate(arguments, (args, option) => InstallerOptions.CurrentValue(previous, option) is { } value ? InstallerOptions.Apply(args, option, value) : args);

    /// <summary>Sets an option in the install switches, or takes it out when <paramref name="value"/> is null.</summary>
    internal void SetOption(InstallerOption option, string? value)
    {
        if (Installer is not { } f)
        {
            return;
        }

        var createdStep = InstallerSwitches.InstallStep(Project, f) is null;
        if (createdStep)
        {
            InstallerSwitches.EnsureInstallStep(Project, f);
            OnPropertyChanged(nameof(HasInstallStep));
            OnPropertyChanged(nameof(LacksInstallStep));
            RaiseHowFound();
        }

        InstallArguments = InstallerOptions.Apply(InstallArguments, option, value);
    }

    [RelayCommand]
    private void ClearOptionSearch() => OptionSearch = string.Empty;

    [RelayCommand]
    private void ShowAllOptions()
    {
        OptionSearch = string.Empty;
        SelectedOptionScope = MainOptions.Count > 0 ? OptionScope.Installer : OptionScope.Msi;
    }

    [RelayCommand]
    private void ResetOption(InstallerOptionRowViewModel? row)
    {
        if (row is not null)
        {
            SetOption(row.Option, null);
        }
    }

    [RelayCommand]
    private void ClearAllOptions()
    {
        if (Installer is null || ActiveOptions.Count == 0)
        {
            return;
        }

        InstallArguments = ActiveOptions.Aggregate(InstallArguments, (args, row) => InstallerOptions.Apply(args, row.Option, null));
    }

    [RelayCommand]
    private void CancelOptionScan() => _optionScan?.Cancel();

    /// <summary>Unpacks the installer in the background and reads the options inside it.</summary>
    [RelayCommand(CanExecute = nameof(CanScanOptions))]
    private async Task ScanOptions()
    {
        if (Installer is not { } f || f.Analysis is not { } a || IsScanningOptions)
        {
            return;
        }

        var path = Project.ResolvePath(f.SourcePath);
        if (!File.Exists(path))
        {
            return;
        }

        using var scan = CancellationTokenSource.CreateLinkedTokenSource(CheckToken);
        _optionScan = scan;
        var token = scan.Token;
        OptionScanText = "Looking for files packed inside the installer...";
        OptionScanPercent = 0;
        var progress = new UiProgress<OptionScanProgress>(p =>
        {
            if (_optionScan != scan || token.IsCancellationRequested)
            {
                return;
            }

            OptionScanPercent = p.Fraction * 100;
            OptionScanText = p.Stage switch
            {
                "Unpacking" => $"Unpacking {p.Done / 1048576:N0} of {p.Total / 1048576:N0} MB. Packed files have to be unpacked in order to reach the ones that list options.",
                "Reading" => "Reading the files it unpacked...",
                _ => "Looking for files packed inside the installer...",
            };
        });

        void Apply(OptionFinding finding)
        {
            if (token.IsCancellationRequested)
            {
                return;
            }

            var before = a.SwitchCandidates.FirstOrDefault();

            InstallerContents.Apply(a, finding);
            if (a.WantsIcon)
            {
                a.WantsIcon = false;
                if (finding.Icon is not null && string.IsNullOrWhiteSpace(Project.App.IconPath))
                {
                    Project.App.InstallerIcon = finding.Icon;
                }
            }

            AdoptBetterSuggestion(f, before, "the usage text packed inside the installer");
        }

        void Failed(string error)
        {
            if (!token.IsCancellationRequested)
            {
                a.Options = new OptionFinding { CheckedUtc = DateTime.UtcNow, Problem = $"Packwright couldn't look inside the installer: {error}" };
            }
        }

        await RunCheckAsync(f, busy => IsScanningOptions = busy,
            _ => Task.Run(() => InstallerContents.FindOptions(path, a, progress, token), token), Apply, Failed);
        if (_optionScan == scan)
        {
            _optionScan = null;
            if (token.IsCancellationRequested)
            {
                _main.ShowToast("Stopped looking inside the installer.");
            }
        }
    }

    /// <summary>Looks inside the installer once on its own the first time it's shown.</summary>
    private void ScanOptionsOnce()
    {
        if (Analysis is { Options: null } && NeedsSwitches && InstallerFileExists && Installer is { } f && _autoScanned.Add(Project.ResolvePath(f.SourcePath)))
        {
            _ = ScanOptions();
        }
    }

    private SwitchSourceRowViewModel PackedFilesRow(InstallerAnalysis a)
    {
        const string title = "Files packed inside the installer";
        if (IsScanningOptions)
        {
            return new SwitchSourceRowViewModel(title, OptionScanText, SourceState.Busy);
        }

        if (a.Options is not { } finding)
        {
            return new SwitchSourceRowViewModel(title, "Not read yet. Packwright can unpack the installer and read the options its files list.", SourceState.NotChecked, "Look inside", ScanOptionsCommand);
        }

        if (finding.Options.Count == 0 && finding.Switches.Count == 0)
        {
            return new SwitchSourceRowViewModel(title, finding.Problem.Length > 0 ? finding.Problem : "List no options.", finding.Problem.StartsWith("Packwright couldn't", StringComparison.Ordinal) ? SourceState.Problem : SourceState.Nothing);
        }

        var silent = SwitchText.Suggest(new SwitchMentions(finding.Switches, []), SwitchSource.PackedHelp, string.Empty)?.Install;
        var parts = new List<string>();
        if (silent is not null)
        {
            parts.Add($"Its usage text ({finding.SwitchesFrom}) lists {silent} for installing silently.");
        }

        parts.Add(finding.Options.Count switch
        {
            0 => "It lists no other options.",
            1 => "One more option is listed under Installer options below.",
            var n => $"{n} more options are listed under Installer options below.",
        });
        return new SwitchSourceRowViewModel(title, string.Join(' ', parts), SourceState.Found);
    }
}

/// <summary>One choice in an option's list, including "Default", which leaves the option out.</summary>
public sealed class OptionChoiceItem(string? value, string label)
{
    public string? Value { get; } = value;

    public string Label { get; } = label;

    public override string ToString() => Label;
}

/// <summary>An option the installer accepts, with the control to set it.</summary>
public sealed partial class InstallerOptionRowViewModel : ObservableObject
{
    private const string BurnBoilerplate = "A setting the bundle lets the command line change.";

    private readonly InstallerPageViewModel _owner;
    private readonly ObservableCollection<OptionChoiceItem> _items;
    private readonly string _searchText;
    private OptionChoiceItem? _customItem;

    public InstallerOptionRowViewModel(InstallerPageViewModel owner, InstallerOption option, string? msiProductName = null)
    {
        _owner = owner;
        Option = option;
        var decides = option.Default.Length > 0 ? $"Default ({option.Default})" : "Default";
        _items = [new OptionChoiceItem(null, decides), .. option.Choices.Select(c => new OptionChoiceItem(c.Value, c.Label))];
        SourceTooltip = BuildTooltip(option, msiProductName);
        _searchText = BuildSearchText(option, msiProductName);
        EnsureChoice(Current);
    }

    public InstallerOption Option { get; }

    public string Label => Option.Label;

    public string Name => Option.Prefix + Option.Name;

    public string Description => Option.Description;

    /// <summary>Only real help descriptions are shown inline; generated provenance notes stay in the section header and tooltip.</summary>
    public string DisplayDescription => Option.Origin == OptionOrigin.Help && !string.Equals(Option.Description, BurnBoilerplate, StringComparison.Ordinal)
        ? Option.Description
        : string.Empty;

    public bool HasDisplayDescription => DisplayDescription.Length > 0;

    public string SourceTooltip { get; }

    public string SourceText => Option.Origin switch
    {
        OptionOrigin.Help => "From its help",
        OptionOrigin.Msi => Option.FoundIn.FirstOrDefault() ?? "MSI",
        _ => "From its code",
    };

    public bool IsChoice => Option.Kind == OptionKind.Value && Option.Choices.Count > 0;

    public bool IsFlag => Option.Kind == OptionKind.Flag;

    public bool IsText => Option.Kind == OptionKind.Value && Option.Choices.Count == 0;

    public IReadOnlyList<OptionChoiceItem> Items => _items;

    private string? Current => InstallerOptions.CurrentValue(_owner.InstallArguments, Option);

    /// <summary>The choice the install switches make, or "Default" when they leave the option out.</summary>
    public OptionChoiceItem? Selected
    {
        get
        {
            if (!IsChoice)
            {
                return null;
            }

            var value = Current;
            if (value is null)
            {
                return Items[0];
            }

            if (Items.FirstOrDefault(i => i.Value is not null && string.Equals(i.Value, value, StringComparison.OrdinalIgnoreCase)) is { } match)
            {
                return match;
            }

            if (_customItem is null || !string.Equals(_customItem.Value, value, StringComparison.Ordinal))
            {
                _customItem = new OptionChoiceItem(value, value);
            }

            return _customItem;
        }
        set
        {
            if (!IsChoice || value is null || string.Equals(value.Value, Current, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _owner.SetOption(Option, value.Value);
        }
    }

    public bool IsOn
    {
        get => IsFlag && Current is not null;
        set
        {
            if (IsFlag && value != IsOn)
            {
                _owner.SetOption(Option, value ? "on" : null);
            }
        }
    }

    public string Text
    {
        get => IsText ? Current ?? string.Empty : string.Empty;
        set
        {
            if (IsText && !string.Equals(value ?? string.Empty, Text, StringComparison.Ordinal))
            {
                _owner.SetOption(Option, string.IsNullOrWhiteSpace(value) ? null : value);
            }
        }
    }

    public string Placeholder => Option.Default.Length > 0 ? $"Default: {Option.Default}"
        : Option.Example.Length > 0 ? $"e.g. {Option.Example}"
        : "Default";

    /// <summary>The exact command-line token currently added, or the bare option name when unset.</summary>
    public string ActiveToken => Current is { } value
        ? InstallerOptions.Token(Option, value == "on" && IsFlag ? string.Empty : value)
        : Name;

    public bool IsSet => Current is not null;

    public bool CanReset => IsSet && !IsFlag;

    public string ResetAutomationName => $"Reset {Label} to default";

    public string RemoveChipTooltip => $"Remove {ActiveToken}";

    internal bool Matches(string[] terms) =>
        terms.All(term => _searchText.Contains(term, StringComparison.OrdinalIgnoreCase));

    private static string BuildTooltip(InstallerOption option, string? msiProductName)
    {
        if (option.Origin == OptionOrigin.Help)
        {
            var places = option.FoundIn.Count > 0 ? $"From {InstallerOptions.List(option.FoundIn)}" : "From the installer's help";
            return option.Default.Length > 0 ? $"{places} · Default: {option.Default}" : places;
        }

        if (option.Origin == OptionOrigin.Msi && !string.IsNullOrWhiteSpace(msiProductName))
        {
            return option.Description.Length > 0 ? $"{msiProductName} — {option.Description}" : msiProductName;
        }

        return option.Description.Length > 0 ? option.Description : option.Prefix + option.Name;
    }

    private static string BuildSearchText(InstallerOption option, string? msiProductName)
    {
        var parts = new List<string>
        {
            option.Label,
            option.Prefix + option.Name,
            option.Name,
            option.Description,
            option.Default,
            option.Example,
        };
        if (!string.IsNullOrWhiteSpace(msiProductName))
        {
            parts.Add(msiProductName);
        }

        parts.AddRange(option.FoundIn);
        foreach (var choice in option.Choices)
        {
            parts.Add(choice.Label);
            parts.Add(choice.Value);
        }

        return string.Join(' ', parts.Where(p => !string.IsNullOrWhiteSpace(p)));
    }

    private void EnsureChoice(string? value)
    {
        if (!IsChoice)
        {
            return;
        }

        if (value is null || _items.Any(i => !ReferenceEquals(i, _customItem) && i.Value is not null && string.Equals(i.Value, value, StringComparison.OrdinalIgnoreCase)))
        {
            if (_customItem is not null)
            {
                _items.Remove(_customItem);
                _customItem = null;
            }

            return;
        }

        if (_customItem is not null && string.Equals(_customItem.Value, value, StringComparison.Ordinal))
        {
            return;
        }

        if (_customItem is not null)
        {
            _items.Remove(_customItem);
        }

        _customItem = new OptionChoiceItem(value, value);
        _items.Add(_customItem);
    }

    public void Refresh()
    {
        EnsureChoice(Current);
        foreach (var name in new[] { nameof(Selected), nameof(IsOn), nameof(Text), nameof(ActiveToken), nameof(IsSet), nameof(CanReset), nameof(RemoveChipTooltip) })
        {
            OnPropertyChanged(new PropertyChangedEventArgs(name));
        }
    }
}
