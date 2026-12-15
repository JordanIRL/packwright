using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.Core.Analysis;
using Packwright.Core.Models;

namespace Packwright.App.ViewModels;

/// <summary>The options the installer accepts besides its silent switches, read from the files packed inside it.</summary>
public sealed partial class InstallerPageViewModel
{
    private CancellationTokenSource? _optionScan;
    private readonly HashSet<string> _autoScanned = new(StringComparer.OrdinalIgnoreCase);

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsCheckingInstaller))]
    public partial bool IsScanningOptions { get; set; }

    [ObservableProperty] public partial string OptionScanText { get; set; } = string.Empty;

    [ObservableProperty] public partial double OptionScanPercent { get; set; }

    [ObservableProperty] public partial bool ShowsMsiOptions { get; set; }

    [ObservableProperty] public partial IReadOnlyList<InstallerOptionRowViewModel> MainOptions { get; set; } = [];

    [ObservableProperty] public partial IReadOnlyList<InstallerOptionRowViewModel> MsiOptions { get; set; } = [];

    partial void OnIsScanningOptionsChanged(bool value)
    {
        RaiseOptionProperties();
        OnPropertyChanged(nameof(Sources));
    }

    partial void OnShowsMsiOptionsChanged(bool value) => OnPropertyChanged(nameof(MsiOptionsToggleText));

    /// <summary>The options card. Simple settings leave it out when the installer turned out to take no options.</summary>
    public bool ShowsOptionsCard => NeedsSwitches && (UiPreferences.Current.ShowAdvanced || !OptionsFoundNothing);

    public bool HasOptionFinding => Analysis?.Options is not null && !IsScanningOptions;

    public bool ShowsLookInside => Analysis?.Options is null && !IsScanningOptions;

    public bool HasMainOptions => MainOptions.Count > 0 && !IsScanningOptions;

    public bool HasMsiOptions => MsiOptions.Count > 0 && !IsScanningOptions;

    public bool OptionsFoundNothing => Analysis?.Options is { Options.Count: 0 } && !IsScanningOptions;

    public bool CanScanOptions => InstallerFileExists && !IsScanningOptions;

    public string MsiOptionsToggleText => ShowsMsiOptions ? "Hide" : $"Show {MsiOptions.Count}";

    public string OptionsIntro => "Choices this installer takes on its command line, read from the files packed inside it without running it. Anything you pick is added to the install switches.";

    /// <summary>Where the options came from, in a sentence.</summary>
    public string OptionsSummary
    {
        get
        {
            if (Analysis?.Options is not { } finding)
            {
                return InstallerFileExists
                    ? "Not read yet."
                    : "The installer file isn't where the project expects it, so Packwright can't look inside it. Check the Files page.";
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
        ? "The installer's help says it passes these on to the MSI packages it carries. Leave one as it is to keep its default."
        : "The installer doesn't say it passes these on to the MSI packages it carries, so test the package after changing one.";

    private void RaiseOptionProperties()
    {
        foreach (var name in new[]
        {
            nameof(ShowsOptionsCard), nameof(HasOptionFinding), nameof(ShowsLookInside), nameof(HasMainOptions), nameof(HasMsiOptions),
            nameof(OptionsFoundNothing), nameof(CanScanOptions), nameof(MsiOptionsToggleText),
            nameof(OptionsSummary), nameof(MsiOptionsIntro),
        })
        {
            OnPropertyChanged(name);
        }
    }

    private void RefreshOptions()
    {
        var options = Analysis?.Options?.Options ?? [];
        var current = new HashSet<InstallerOption>(MainOptions.Concat(MsiOptions).Select(r => r.Option));
        if (!current.SetEquals(options))
        {
            MainOptions = options.Where(o => o.Origin != OptionOrigin.Msi)
                .Select(o => new InstallerOptionRowViewModel(this, o)).ToList();
            MsiOptions = options.Where(o => o.Origin == OptionOrigin.Msi)
                .Select(o => new InstallerOptionRowViewModel(this, o)).ToList();
        }
        else
        {
            foreach (var row in MainOptions.Concat(MsiOptions))
            {
                row.Refresh();
            }
        }

        RaiseOptionProperties();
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

        if (InstallerSwitches.InstallStep(Project, f) is null)
        {
            InstallerSwitches.EnsureInstallStep(Project, f);
        }

        InstallArguments = InstallerOptions.Apply(InstallArguments, option, value);
        foreach (var row in MainOptions.Concat(MsiOptions))
        {
            row.Refresh();
        }
    }

    [RelayCommand]
    private void ToggleMsiOptions() => ShowsMsiOptions = !ShowsMsiOptions;

    [RelayCommand]
    private void CancelOptionScan() => _optionScan?.Cancel();

    /// <summary>Unpacks the installer in the background and reads the options inside it.</summary>
    [RelayCommand]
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
        var progress = new Progress<OptionScanProgress>(p =>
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

/// <summary>One choice in an option's list, including "Installer decides", which leaves the option out.</summary>
public sealed class OptionChoiceItem(string? value, string label)
{
    public string? Value { get; } = value;

    public string Label { get; } = label;

    public override string ToString() => Label;
}

/// <summary>An option the installer accepts, with the control to set it.</summary>
public sealed partial class InstallerOptionRowViewModel : ObservableObject
{
    private readonly InstallerPageViewModel _owner;
    private readonly ObservableCollection<OptionChoiceItem> _items;
    private OptionChoiceItem? _customItem;

    public InstallerOptionRowViewModel(InstallerPageViewModel owner, InstallerOption option)
    {
        _owner = owner;
        Option = option;
        var decides = option.Default.Length > 0 ? $"Installer decides ({option.Default})" : "Installer decides";
        _items = [new OptionChoiceItem(null, decides), .. option.Choices.Select(c => new OptionChoiceItem(c.Value, c.Label))];
        EnsureChoice(Current);
    }

    public InstallerOption Option { get; }

    public string Label => Option.Label;

    public string Name => Option.Prefix + Option.Name;

    public string Description => Option.Description;

    public bool HasDescription => Option.Description.Length > 0;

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

    /// <summary>The choice the install switches make, or "Installer decides" when they leave the option out.</summary>
    public OptionChoiceItem? Selected
    {
        get
        {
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
            if (value is null || string.Equals(value.Value, Current, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _owner.SetOption(Option, value.Value);
        }
    }

    public bool IsOn
    {
        get => Current is not null;
        set
        {
            if (value != IsOn)
            {
                _owner.SetOption(Option, value ? "on" : null);
            }
        }
    }

    public string FlagText => $"Add {InstallerOptions.Token(Option, string.Empty)}";

    public string Text
    {
        get => Current ?? string.Empty;
        set
        {
            if (!string.Equals(value ?? string.Empty, Text, StringComparison.Ordinal))
            {
                _owner.SetOption(Option, string.IsNullOrWhiteSpace(value) ? null : value);
            }
        }
    }

    public string Placeholder => Option.Default.Length > 0 ? $"Leave empty to keep {Option.Default}"
        : Option.Example.Length > 0 ? $"For example {Option.Example}"
        : "Leave empty for the installer's default";

    /// <summary>What the option adds to the install switches, once set.</summary>
    public string AddsText => Current is { } value ? $"Adds {InstallerOptions.Token(Option, value == "on" && IsFlag ? string.Empty : value)}" : Name;

    public bool IsSet => Current is not null;

    private void EnsureChoice(string? value)
    {
        if (IsChoice && value is not null && !_items.Any(i => i.Value is not null && string.Equals(i.Value, value, StringComparison.OrdinalIgnoreCase)))
        {
            _items.Add(new OptionChoiceItem(value, value));
        }
    }

    public void Refresh()
    {
        EnsureChoice(Current);
        foreach (var name in new[] { nameof(Selected), nameof(IsOn), nameof(Text), nameof(AddsText), nameof(IsSet) })
        {
            OnPropertyChanged(new PropertyChangedEventArgs(name));
        }
    }
}
