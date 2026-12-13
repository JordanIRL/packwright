using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.Core;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.App.ViewModels;

/// <summary>How Intune tells whether the app is installed, and which devices can install it.</summary>
public sealed partial class DetectionPageViewModel : PageViewModel
{
    private readonly MainWindowViewModel _main;
    private readonly ProjectSession _session;

    public DetectionPageViewModel(MainWindowViewModel main, ProjectSession session)
    {
        _main = main;
        _session = session;
        Rules = new ObservableCollection<DetectionRuleViewModel>(Detection.Rules.Select(r => new DetectionRuleViewModel(r)));
        SelectedRule = Rules.FirstOrDefault();
        Refresh();
    }

    public override string Title => "Detection";

    public override string Subtitle => "How Intune checks that the app is installed, and which devices can install it.";

    public override string Icon => "scan-search";

    public DetectionSettings Detection => _session.Project.Detection;

    public RequirementSettings Requirements => Detection.Requirements;

    public ObservableCollection<DetectionRuleViewModel> Rules { get; }

    [ObservableProperty] public partial DetectionRuleViewModel? SelectedRule { get; set; }

    [ObservableProperty] public partial IReadOnlyList<ValidationIssueView> Issues { get; set; } = [];

    [ObservableProperty] public partial string ScriptPreview { get; set; } = string.Empty;

    public bool HasRules => Rules.Count > 0;

    public bool HasSelection => SelectedRule is not null;

    public bool HasIssues => Issues.Count > 0;

    public bool HasErrorIssues => Issues.Any(i => i.IsError);

    public bool HasWarningIssuesOnly => HasIssues && !HasErrorIssues;

    public bool HasScriptPreview => ScriptPreview.Length > 0;

    public bool UsesScript => Rules.Any(r => r.Rule.IsScriptBased);

    public IReadOnlyList<RuleKindOption> RuleKinds { get; } = RuleKindOption.All;

    public IReadOnlyList<ChoiceItem> Architectures { get; } =
    [
        new("x64", "64-bit (x64)"),
        new("x86", "32-bit (x86)"),
        new("arm64", "ARM64"),
        new("x64x86", "x64 and x86"),
        new("AllWithARM64", "x64, x86 and ARM64"),
    ];

    public ChoiceItem? SelectedArchitecture
    {
        get => Architectures.FirstOrDefault(a => a.Value == Requirements.Architecture) ?? Architectures[0];
        set
        {
            if (value is not null)
            {
                Requirements.Architecture = value.Value;
                OnPropertyChanged();
            }
        }
    }

    public IReadOnlyList<ChoiceItem> WindowsReleases { get; } = RequirementSettings.WindowsReleases
        .Select(r => new ChoiceItem(r, r.Replace("W10_", "Windows 10 ").Replace("W11_", "Windows 11 ")))
        .ToList();

    public ChoiceItem? SelectedWindowsRelease
    {
        get => WindowsReleases.FirstOrDefault(a => a.Value == Requirements.MinimumWindowsRelease) ?? WindowsReleases[^1];
        set
        {
            if (value is not null)
            {
                Requirements.MinimumWindowsRelease = value.Value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>Installers in the package that a rule can be read from.</summary>
    public IReadOnlyList<PackageFile> Installers => _session.Project.Files.Where(f => f.Analysis is not null).ToList();

    public bool CanDetectFromInstaller => Installers.Count > 0;

    partial void OnSelectedRuleChanged(DetectionRuleViewModel? value) => OnPropertyChanged(nameof(HasSelection));

    partial void OnIssuesChanged(IReadOnlyList<ValidationIssueView> value)
    {
        OnPropertyChanged(nameof(HasIssues));
        OnPropertyChanged(nameof(HasErrorIssues));
        OnPropertyChanged(nameof(HasWarningIssuesOnly));
    }

    partial void OnScriptPreviewChanged(string value) => OnPropertyChanged(nameof(HasScriptPreview));

    public override void OnShown()
    {
        OnPropertyChanged(nameof(Installers));
        OnPropertyChanged(nameof(CanDetectFromInstaller));
        Refresh();
    }

    public override void OnProjectChanged() => Refresh();

    private void Refresh()
    {
        Issues = ValidationIssueView.From(_session.Issues.Where(i => i.Area == IssueArea.Detection && i.Target is null));
        foreach (var rule in Rules)
        {
            rule.Problems = _session.Issues.Where(i => i.Area == IssueArea.Detection && i.Target == rule.Rule).Select(i => i.Message).ToList();
        }

        ScriptPreview = DetectionScriptGenerator.ForProject(_session.Project) is { } script && Rules.Any(r => r.Rule.Kind == DetectionKind.UninstallEntry) ? script : string.Empty;
        OnPropertyChanged(nameof(UsesScript));
        OnPropertyChanged(nameof(HasRules));
    }

    [RelayCommand]
    private void AddRule(RuleKindOption option)
    {
        var rule = new DetectionRule { Kind = option.Kind };
        switch (option.Kind)
        {
            case DetectionKind.File:
                rule.Path = "$envProgramFiles\\" + (string.IsNullOrWhiteSpace(_session.Project.App.Vendor) ? "Vendor" : _session.Project.App.Vendor);
                break;
            case DetectionKind.Registry:
                rule.Path = "HKEY_LOCAL_MACHINE\\SOFTWARE\\";
                break;
            case DetectionKind.UninstallEntry:
                rule.DisplayName = string.IsNullOrWhiteSpace(_session.Project.App.Name) ? string.Empty : $"{_session.Project.App.Vendor} {_session.Project.App.Name}*".Trim();
                rule.MinimumVersion = _session.Project.App.Version;
                break;
            case DetectionKind.Script:
                rule.Script = "# Write to STDOUT and exit 0 when the app is installed.\r\nif (Test-Path -LiteralPath \"$env:ProgramFiles\\Vendor\\App\\app.exe\") {\r\n    Write-Output 'Installed'\r\n}\r\n";
                break;
        }

        Detection.Rules.Add(rule);
        var vm = new DetectionRuleViewModel(rule);
        Rules.Add(vm);
        SelectedRule = vm;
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
        Detection.Rules.Remove(rule.Rule);
        Rules.Remove(rule);
        SelectedRule = Rules.Count == 0 ? null : Rules[Math.Clamp(index, 0, Rules.Count - 1)];
        Refresh();
    }

    [RelayCommand]
    private void DetectFromInstaller(PackageFile file)
    {
        if (file.Analysis is not { } analysis)
        {
            return;
        }

        var existing = Detection.Rules.ToList();
        Detection.Rules.Clear();
        ProjectFactory.AddDefaultDetection(_session.Project, analysis);
        if (Detection.Rules.Count == 0)
        {
            foreach (var r in existing)
            {
                Detection.Rules.Add(r);
            }

            _main.ShowToast($"{file.FileName} doesn't say how to find the installed app. Add a rule yourself.");
            return;
        }

        Rules.Clear();
        foreach (var r in Detection.Rules)
        {
            Rules.Add(new DetectionRuleViewModel(r));
        }

        SelectedRule = Rules.FirstOrDefault();
        Refresh();
        _main.ShowToast($"Detection now comes from {file.FileName}.");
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
        new(DetectionKind.Msi, "MSI product code", "Best for MSI installers. Intune checks Windows Installer directly.", "disc"),
        new(DetectionKind.UninstallEntry, "Installed apps entry", "Finds the app by name in Installed apps. Works for most EXE installers.", "list-checks"),
        new(DetectionKind.File, "File or folder", "Checks that a file exists, or compares its version, size or date.", "file"),
        new(DetectionKind.Registry, "Registry", "Checks that a key or value exists, or compares a value.", "list-tree"),
        new(DetectionKind.Script, "Custom script", "Your own PowerShell. It must write output and exit 0 when installed.", "code"),
    ];
}

/// <summary>A detection rule with choice lists for its form.</summary>
public sealed partial class DetectionRuleViewModel : ObservableObject
{
    public DetectionRuleViewModel(DetectionRule rule)
    {
        Rule = rule;
        rule.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DetectionRule.Summary))
            {
                OnPropertyChanged(nameof(Detail));
            }

            if (e.PropertyName is nameof(DetectionRule.FileType) or nameof(DetectionRule.RegistryType) or nameof(DetectionRule.Kind) or nameof(DetectionRule.CheckProductVersion))
            {
                OnPropertyChanged(nameof(NeedsComparison));
                OnPropertyChanged(nameof(ValueLabel));
                OnPropertyChanged(nameof(ValuePlaceholder));
            }
        };
    }

    public DetectionRule Rule { get; }

    public RuleKindOption KindOption => RuleKindOption.All.First(k => k.Kind == Rule.Kind);

    public string Title => KindOption.Title;

    /// <summary>The rule's summary without repeating its kind.</summary>
    public string Detail => Rule.Kind == DetectionKind.Msi && Rule.Summary.StartsWith("MSI product code ", StringComparison.Ordinal)
        ? Rule.Summary["MSI product code ".Length..]
        : Rule.Summary;

    public string Icon => KindOption.Icon;

    public bool IsMsi => Rule.Kind == DetectionKind.Msi;

    public bool IsFile => Rule.Kind == DetectionKind.File;

    public bool IsRegistry => Rule.Kind == DetectionKind.Registry;

    public bool IsUninstallEntry => Rule.Kind == DetectionKind.UninstallEntry;

    public bool IsScript => Rule.Kind == DetectionKind.Script;

    [ObservableProperty] public partial IReadOnlyList<string> Problems { get; set; } = [];

    public bool HasProblems => Problems.Count > 0;

    public string ProblemText => string.Join("\n", Problems);

    partial void OnProblemsChanged(IReadOnlyList<string> value)
    {
        OnPropertyChanged(nameof(HasProblems));
        OnPropertyChanged(nameof(ProblemText));
    }

    public IReadOnlyList<EnumChoice<ComparisonOperator>> Operators { get; } =
        Enum.GetValues<ComparisonOperator>().Select(o => new EnumChoice<ComparisonOperator>(o, OperatorName(o))).ToList();

    public EnumChoice<ComparisonOperator> SelectedOperator
    {
        get => Operators.First(o => o.Value == Rule.Operator);
        set
        {
            if (value is not null)
            {
                Rule.Operator = value.Value;
                OnPropertyChanged();
            }
        }
    }

    public IReadOnlyList<EnumChoice<FileDetectionType>> FileTypes { get; } =
    [
        new(FileDetectionType.Exists, "Exists"),
        new(FileDetectionType.DoesNotExist, "Does not exist"),
        new(FileDetectionType.Version, "File version"),
        new(FileDetectionType.Size, "Size in MB"),
        new(FileDetectionType.DateModified, "Date modified"),
        new(FileDetectionType.DateCreated, "Date created"),
    ];

    public EnumChoice<FileDetectionType> SelectedFileType
    {
        get => FileTypes.First(o => o.Value == Rule.FileType);
        set
        {
            if (value is not null)
            {
                Rule.FileType = value.Value;
                OnPropertyChanged();
            }
        }
    }

    public IReadOnlyList<EnumChoice<RegistryDetectionType>> RegistryTypes { get; } =
    [
        new(RegistryDetectionType.Exists, "Key or value exists"),
        new(RegistryDetectionType.DoesNotExist, "Key or value does not exist"),
        new(RegistryDetectionType.String, "String comparison"),
        new(RegistryDetectionType.Integer, "Integer comparison"),
        new(RegistryDetectionType.Version, "Version comparison"),
    ];

    public EnumChoice<RegistryDetectionType> SelectedRegistryType
    {
        get => RegistryTypes.First(o => o.Value == Rule.RegistryType);
        set
        {
            if (value is not null)
            {
                Rule.RegistryType = value.Value;
                OnPropertyChanged();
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
