using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.Core;
using Packwright.Core.Analysis;
using Packwright.Core.Models;
using Packwright.Core.Packaging;

namespace Packwright.App.ViewModels;

public sealed partial class ApplicationPageViewModel : PageViewModel
{
    private readonly MainWindowViewModel? _main;

    public ApplicationPageViewModel(ProjectSession session, AppIconViewModel appIcon, MainWindowViewModel? main = null)
    {
        _main = main;
        Session = session;
        AppIcon = appIcon;
        App.PropertyChanged += OnAppPropertyChanged;
        Project.Intune.PropertyChanged += OnIntunePropertyChanged;
        Toolkit.PropertyChanged += OnToolkitPropertyChanged;
        Toolkit.Extensions.CollectionChanged += OnExtensionsCollectionChanged;
        RefreshExtensions();
    }

    public override void Dispose()
    {
        App.PropertyChanged -= OnAppPropertyChanged;
        Project.Intune.PropertyChanged -= OnIntunePropertyChanged;
        Toolkit.PropertyChanged -= OnToolkitPropertyChanged;
        Toolkit.Extensions.CollectionChanged -= OnExtensionsCollectionChanged;
    }

    private void OnAppPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppInfo.Name) or nameof(AppInfo.Vendor) or nameof(AppInfo.DefaultInstallTitle))
        {
            OnPropertyChanged(nameof(DefaultTitle));
        }
        else if (e.PropertyName == nameof(AppInfo.Architecture))
        {
            OnPropertyChanged(nameof(ArchitectureDisplay));
        }
        else if (e.PropertyName is nameof(AppInfo.InstallTitle) or nameof(AppInfo.InstallName) or nameof(AppInfo.Language) or nameof(AppInfo.Revision) or nameof(AppInfo.ScriptAuthor) or nameof(AppInfo.ScriptVersion))
        {
            OnPropertyChanged(nameof(NamingMetadataSummary));
        }
        else if (e.PropertyName == nameof(AppInfo.Description))
        {
            RefreshDetails();
        }
    }

    private void OnIntunePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IntuneSettings.InformationUrl))
        {
            RefreshDetails();
        }
    }

    /// <summary>Shows whether there's something to look up, and whether that's going on already.</summary>
    internal void RefreshDetails()
    {
        OnPropertyChanged(nameof(LacksDetails));
        OnPropertyChanged(nameof(IsFindingDetails));
        OnPropertyChanged(nameof(FindDetailsLabel));
        FindDetailsCommand.NotifyCanExecuteChanged();
    }

    private void OnToolkitPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var all = string.IsNullOrEmpty(e.PropertyName);
        if (all || e.PropertyName is nameof(ToolkitOptions.LogToSubfolder) or nameof(ToolkitOptions.LogToHierarchy))
        {
            OnPropertyChanged(nameof(SelectedLogLayout));
        }

        if (all || e.PropertyName == nameof(ToolkitOptions.LogStyle))
        {
            OnPropertyChanged(nameof(SelectedLogStyle));
        }

        if (all || e.PropertyName == nameof(ToolkitOptions.LogAppend))
        {
            OnPropertyChanged(nameof(LogAppendEnabled));
        }

        if (all || e.PropertyName == nameof(ToolkitOptions.FileCopyMode))
        {
            OnPropertyChanged(nameof(SelectedFileCopyMode));
        }

        if (all || e.PropertyName is nameof(ToolkitOptions.LogPath) or nameof(ToolkitOptions.LogPathNoAdminRights)
            or nameof(ToolkitOptions.LogToSubfolder) or nameof(ToolkitOptions.LogToHierarchy) or nameof(ToolkitOptions.LogStyle)
            or nameof(ToolkitOptions.CompressLogs) or nameof(ToolkitOptions.LogDebugMessage) or nameof(ToolkitOptions.LogAppend)
            or nameof(ToolkitOptions.LogMaxHistory) or nameof(ToolkitOptions.LogMaxSizeMB) or nameof(ToolkitOptions.LogMaxHierarchy)
            or nameof(ToolkitOptions.FileCopyMode) or nameof(ToolkitOptions.PathsBasedOnSystemContext))
        {
            OnPropertyChanged(nameof(ShowToolkit42LoggingOptions));
            OnPropertyChanged(nameof(LoggingSummary));
            OnPropertyChanged(nameof(HasCustomLogging));
        }

        if (all || e.PropertyName == nameof(ToolkitOptions.CachePathNoAdminRights))
        {
            OnPropertyChanged(nameof(ShowToolkit42PathOptions));
        }

        if (all || e.PropertyName == nameof(ToolkitOptions.PathsBasedOnSystemContext))
        {
            OnPropertyChanged(nameof(ShowSystemContextOption));
        }
    }

    private void OnExtensionsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => RefreshExtensions();

    public override string Title => "Application";

    public override string Subtitle => "Name, version and the details the toolkit shows and logs.";

    public override string Icon => "sliders-horizontal";

    public ProjectSession Session { get; }

    public AppIconViewModel AppIcon { get; }

    public AppInfo App => Session.Project.App;

    public ToolkitOptions Toolkit => Session.Project.Toolkit;

    public PackageProject Project => Session.Project;

    public bool CanApplySettingsDefaults => _main is not null;

    [ObservableProperty] public partial OverviewTab ActiveSection { get; set; } = OverviewTab.Details;

    public bool IsDetailsSection => ActiveSection == OverviewTab.Details;

    public bool IsToolkitSection => ActiveSection == OverviewTab.Toolkit;

    public bool IsExtensionsSection => ActiveSection == OverviewTab.Extensions;

    partial void OnActiveSectionChanged(OverviewTab value)
    {
        OnPropertyChanged(nameof(IsDetailsSection));
        OnPropertyChanged(nameof(IsToolkitSection));
        OnPropertyChanged(nameof(IsExtensionsSection));
    }

    public string ArchitectureDisplay => App.Architecture switch
    {
        "arm64" => "64-bit (ARM64)",
        "Neutral" => "64-bit (Neutral)",
        _ => "64-bit (x64)",
    };

    public string DefaultTitle => string.IsNullOrWhiteSpace(App.DefaultInstallTitle) ? "App name" : App.DefaultInstallTitle;

    public string NamingMetadataSummary
    {
        get
        {
            var custom = new[] { App.InstallTitle, App.InstallName, App.ScriptAuthor }.Count(v => !string.IsNullOrWhiteSpace(v));
            return custom == 0 ? "Dialog naming & script metadata · Defaults" : $"Dialog naming & script metadata · {custom} set";
        }
    }

    public string ExitCodesSummary => $"Installer exit codes · Success: {App.SuccessExitCodes} · Restart: {App.RebootExitCodes}";

    public IReadOnlyList<ChoiceItem> LogLayouts { get; } =
    [
        new("Flat", "Single folder (default)"),
        new("Subfolder", "Subfolder per app"),
        new("Hierarchy", "Publisher\\App\\Version folders"),
    ];

    public ChoiceItem SelectedLogLayout
    {
        get => Toolkit.LogToHierarchy ? LogLayouts[2] : Toolkit.LogToSubfolder ? LogLayouts[1] : LogLayouts[0];
        set
        {
            if (value is null)
            {
                return;
            }

            var hierarchy = value.Value == "Hierarchy";
            var subfolder = value.Value == "Subfolder";
            if (Toolkit.LogToHierarchy != hierarchy || Toolkit.LogToSubfolder != subfolder)
            {
                Toolkit.LogToHierarchy = hierarchy;
                Toolkit.LogToSubfolder = subfolder;
                OnPropertyChanged();
            }
        }
    }

    public IReadOnlyList<ChoiceItem> LogStyles { get; } =
    [
        new(string.Empty, "CMTrace (toolkit default)"),
        new("Legacy", "Legacy plain text"),
    ];

    public ChoiceItem SelectedLogStyle
    {
        get => string.Equals(Toolkit.LogStyle, "Legacy", StringComparison.OrdinalIgnoreCase) ? LogStyles[1] : LogStyles[0];
        set
        {
            if (value is not null && !string.Equals(Toolkit.LogStyle, value.Value, StringComparison.OrdinalIgnoreCase))
            {
                Toolkit.LogStyle = value.Value;
                OnPropertyChanged();
            }
        }
    }

    public bool LogAppendEnabled
    {
        get => Toolkit.LogAppend ?? true;
        set
        {
            var next = value ? (bool?)null : false;
            if (Toolkit.LogAppend != next)
            {
                Toolkit.LogAppend = next;
                OnPropertyChanged();
            }
        }
    }

    public IReadOnlyList<ChoiceItem> FileCopyModes { get; } =
    [
        new(string.Empty, "Native (toolkit default)"),
        new("Robocopy", "Robocopy"),
    ];

    public ChoiceItem SelectedFileCopyMode
    {
        get => string.Equals(Toolkit.FileCopyMode, "Robocopy", StringComparison.OrdinalIgnoreCase) ? FileCopyModes[1] : FileCopyModes[0];
        set
        {
            if (value is not null && !string.Equals(Toolkit.FileCopyMode, value.Value, StringComparison.OrdinalIgnoreCase))
            {
                Toolkit.FileCopyMode = value.Value;
                OnPropertyChanged();
            }
        }
    }

    public bool ShowSystemContextOption => Session.SupportsToolkit42 || Toolkit.PathsBasedOnSystemContext;

    public bool ShowToolkit42LoggingOptions => Session.SupportsToolkit42 || Toolkit.LogMaxHierarchy.HasValue;

    public bool ShowToolkit42PathOptions => Session.SupportsToolkit42 || !string.IsNullOrWhiteSpace(Toolkit.CachePathNoAdminRights);

    // ------------------------------------------------------------------ Live section header summaries

    public bool HasCustomLogging =>
        !ToolkitOptions.IsDefaultLogPath(Toolkit.LogPath)
        || !string.IsNullOrWhiteSpace(Toolkit.LogPathNoAdminRights)
        || Toolkit.LogToSubfolder
        || Toolkit.LogToHierarchy
        || Toolkit.CompressLogs
        || Toolkit.LogDebugMessage
        || string.Equals(Toolkit.LogStyle, "Legacy", StringComparison.OrdinalIgnoreCase)
        || Toolkit.LogAppend == false
        || Toolkit.LogMaxHistory.HasValue
        || Toolkit.LogMaxSizeMB.HasValue
        || Toolkit.LogMaxHierarchy.HasValue
        || string.Equals(Toolkit.FileCopyMode, "Robocopy", StringComparison.OrdinalIgnoreCase)
        || Toolkit.PathsBasedOnSystemContext;

    public string LoggingSummary
    {
        get
        {
            var parts = new List<string>();
            if (!ToolkitOptions.IsDefaultLogPath(Toolkit.LogPath))
            {
                parts.Add("Custom folder");
            }

            if (Toolkit.LogToHierarchy)
            {
                parts.Add("Hierarchy");
            }
            else if (Toolkit.LogToSubfolder)
            {
                parts.Add("Subfolder");
            }

            if (string.Equals(Toolkit.LogStyle, "Legacy", StringComparison.OrdinalIgnoreCase))
            {
                parts.Add("Legacy format");
            }

            if (Toolkit.CompressLogs)
            {
                parts.Add("Compressed");
            }

            if (Toolkit.LogDebugMessage)
            {
                parts.Add("Debug");
            }

            if (string.Equals(Toolkit.FileCopyMode, "Robocopy", StringComparison.OrdinalIgnoreCase))
            {
                parts.Add("Robocopy");
            }

            var extras = (Toolkit.LogAppend == false ? 1 : 0)
                + (Toolkit.LogMaxHistory.HasValue ? 1 : 0)
                + (Toolkit.LogMaxSizeMB.HasValue ? 1 : 0)
                + (Toolkit.LogMaxHierarchy.HasValue ? 1 : 0)
                + (!string.IsNullOrWhiteSpace(Toolkit.LogPathNoAdminRights) ? 1 : 0)
                + (Toolkit.PathsBasedOnSystemContext ? 1 : 0);
            if (extras > 0)
            {
                parts.Add($"+{extras} more");
            }

            return parts.Count == 0 ? "Intune diagnostics folder" : string.Join(" · ", parts);
        }
    }

    public bool HasCustomMsi =>
        !string.IsNullOrWhiteSpace(Toolkit.MsiInstallParams)
        || !string.IsNullOrWhiteSpace(Toolkit.MsiSilentParams)
        || !string.IsNullOrWhiteSpace(Toolkit.MsiUninstallParams)
        || !string.IsNullOrWhiteSpace(Toolkit.MsiLoggingOptions)
        || !string.IsNullOrWhiteSpace(Toolkit.MsiLogPath)
        || !string.IsNullOrWhiteSpace(Toolkit.MsiLogPathNoAdminRights)
        || Toolkit.MsiMutexWaitTimeSeconds.HasValue;

    public string MsiSummary
    {
        get
        {
            var count = new[] { Toolkit.MsiInstallParams, Toolkit.MsiSilentParams, Toolkit.MsiUninstallParams, Toolkit.MsiLoggingOptions, Toolkit.MsiLogPath, Toolkit.MsiLogPathNoAdminRights }
                .Count(v => !string.IsNullOrWhiteSpace(v)) + (Toolkit.MsiMutexWaitTimeSeconds.HasValue ? 1 : 0);
            return count == 0 ? "Using toolkit defaults" : count == 1 ? "1 customised" : $"{count} customised";
        }
    }

    public bool HasCustomUiTimings =>
        Toolkit.DialogTimeoutSeconds.HasValue
        || Toolkit.DefaultExitCode.HasValue
        || Toolkit.DeferExitCode.HasValue
        || Toolkit.PromptToSaveTimeoutSeconds.HasValue
        || Toolkit.PromptPersistIntervalSeconds.HasValue
        || Toolkit.RestartPromptPersistIntervalSeconds.HasValue
        || !Toolkit.BalloonNotifications;

    public string UiTimingsSummary
    {
        get
        {
            var parts = new List<string>();
            if (Toolkit.DialogTimeoutSeconds is { } t)
            {
                parts.Add($"{t}s timeout");
            }

            if (Toolkit.DefaultExitCode is { } defExit)
            {
                parts.Add($"Default exit {defExit}");
            }

            if (Toolkit.DeferExitCode is { } deferExit)
            {
                parts.Add($"Defer exit {deferExit}");
            }

            if (!Toolkit.BalloonNotifications)
            {
                parts.Add("No tray balloons");
            }

            var extras = (Toolkit.PromptToSaveTimeoutSeconds.HasValue ? 1 : 0)
                + (Toolkit.PromptPersistIntervalSeconds.HasValue ? 1 : 0)
                + (Toolkit.RestartPromptPersistIntervalSeconds.HasValue ? 1 : 0);
            if (extras > 0)
            {
                parts.Add($"+{extras} timings");
            }

            return parts.Count == 0 ? "Using toolkit defaults" : string.Join(" · ", parts);
        }
    }

    public bool HasCustomPaths =>
        !string.IsNullOrWhiteSpace(Toolkit.CachePath)
        || !string.IsNullOrWhiteSpace(Toolkit.CachePathNoAdminRights)
        || !string.IsNullOrWhiteSpace(Toolkit.TempPath)
        || !string.IsNullOrWhiteSpace(Toolkit.TempPathNoAdminRights)
        || !string.IsNullOrWhiteSpace(Toolkit.RegPath)
        || !string.IsNullOrWhiteSpace(Toolkit.RegPathNoAdminRights);

    public string PathsSummary
    {
        get
        {
            var count = new[] { Toolkit.CachePath, Toolkit.CachePathNoAdminRights, Toolkit.TempPath, Toolkit.TempPathNoAdminRights, Toolkit.RegPath, Toolkit.RegPathNoAdminRights }
                .Count(v => !string.IsNullOrWhiteSpace(v));
            return count == 0 ? "Using toolkit defaults" : count == 1 ? "1 path overridden" : $"{count} paths overridden";
        }
    }

    public bool HasSessionOverrides =>
        Toolkit.NoSessionDetection
        || Toolkit.NoOobeDetection
        || Toolkit.NoProcessDetection
        || Toolkit.TerminalServerMode
        || !string.IsNullOrWhiteSpace(Toolkit.CustomLogName);

    public string SessionOverridesSummary
    {
        get
        {
            var parts = new List<string>();
            if (Toolkit.NoSessionDetection)
            {
                parts.Add("NoSessionDetection");
            }

            if (Toolkit.NoOobeDetection)
            {
                parts.Add("NoOobeDetection");
            }

            if (Toolkit.NoProcessDetection)
            {
                parts.Add("NoProcessDetection");
            }

            if (Toolkit.TerminalServerMode)
            {
                parts.Add("TerminalServerMode");
            }

            if (!string.IsNullOrWhiteSpace(Toolkit.CustomLogName))
            {
                parts.Add("Custom log name");
            }

            return parts.Count == 0 ? "Standard session detection" : string.Join(" · ", parts);
        }
    }

    // ------------------------------------------------------------------ PSADT Extensions

    public ObservableCollection<PackageExtensionOptionViewModel> CentralExtensions { get; } = [];

    public ObservableCollection<PackageCustomExtensionViewModel> CustomExtensions { get; } = [];

    public bool HasCentralExtensions => CentralExtensions.Count > 0;

    public bool HasCustomExtensions => CustomExtensions.Count > 0;

    public bool HasPackageExtensions => Toolkit.Extensions.Count > 0;

    public string ExtensionsSummary => Toolkit.Extensions.Count switch
    {
        0 => "None",
        1 => "1 extension bundled",
        var n => $"{n} extensions bundled",
    };

    private bool _syncingExtensions;

    public void RefreshExtensions()
    {
        if (_syncingExtensions)
        {
            return;
        }

        _syncingExtensions = true;
        try
        {
            CentralExtensions.Clear();
            CustomExtensions.Clear();
            var central = _main?.Extensions.List() ?? [];
            var centralNames = new HashSet<string>(central.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);

            foreach (var info in central)
            {
                var enabled = Toolkit.Extensions.Any(e => string.Equals(e.Trim(), info.Name, StringComparison.OrdinalIgnoreCase));
                CentralExtensions.Add(new PackageExtensionOptionViewModel(info, enabled, ToggleCentralExtension));
            }

            foreach (var entry in Toolkit.Extensions.Where(e => !string.IsNullOrWhiteSpace(e)))
            {
                var trimmed = entry.Trim();
                if (!trimmed.Contains('\\') && !trimmed.Contains('/') && centralNames.Contains(trimmed))
                {
                    continue;
                }

                var resolved = ExtensionLibrary.ResolvePath(trimmed, Project.ProjectDirectory, _main?.Extensions.Root);
                var name = Path.GetFileName(trimmed.TrimEnd('\\', '/'));
                var missing = resolved is null || ExtensionLibrary.ValidateFolder(resolved) is not null;
                CustomExtensions.Add(new PackageCustomExtensionViewModel(entry, name.Length > 0 ? name : trimmed, resolved ?? trimmed, missing));
            }
        }
        finally
        {
            _syncingExtensions = false;
        }

        OnPropertyChanged(nameof(HasCentralExtensions));
        OnPropertyChanged(nameof(HasCustomExtensions));
        OnPropertyChanged(nameof(HasPackageExtensions));
    }

    private void ToggleCentralExtension(string name, bool include)
    {
        if (_syncingExtensions)
        {
            return;
        }

        var existing = Toolkit.Extensions.FirstOrDefault(e => string.Equals(e.Trim(), name, StringComparison.OrdinalIgnoreCase));
        if (include && existing is null)
        {
            Toolkit.Extensions.Add(name);
        }
        else if (!include && existing is not null)
        {
            Toolkit.Extensions.Remove(existing);
        }
    }

    [RelayCommand]
    private async Task AddExtensionFolder()
    {
        if (_main is null)
        {
            return;
        }

        var folder = await _main.Dialogs.PickFolderAsync("Choose a PSAppDeployToolkit.<Name> extension folder");
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        if (ExtensionLibrary.ValidateFolder(folder) is { } error)
        {
            await _main.Dialogs.AskAsync("Not a valid PSADT extension", error, "OK");
            return;
        }

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var name = Path.GetFileName(full);
        if (Toolkit.Extensions.Any(e => string.Equals(Path.GetFileName(e.TrimEnd('\\', '/')), name, StringComparison.OrdinalIgnoreCase)))
        {
            _main.ShowToast($"{name} is already included in this package.");
            return;
        }

        Toolkit.Extensions.Add(full);
        _main.ShowToast($"Attached extension {name}.");
    }

    [RelayCommand]
    private void RemoveCustomExtension(PackageCustomExtensionViewModel? item)
    {
        if (item is not null)
        {
            Toolkit.Extensions.Remove(item.Entry);
        }
    }

    /// <summary>True when the description or information link is empty and there's an installer to look them up for.</summary>
    public bool LacksDetails => ProjectFactory.LacksDetails(Project) && InstallerSwitches.AppInstaller(Project) is not null;

    /// <summary>True while the catalogue is asked, also when a new package or the check of an EXE's switches does that by itself.</summary>
    public bool IsFindingDetails => _main?.InstallerPage is { IsFindingDetails: true } or { IsCheckingWinget: true };

    public string FindDetailsLabel => IsFindingDetails ? "Looking in the winget catalogue…" : "Find description and links";

    private bool CanFindDetails() => LacksDetails && !IsFindingDetails;

    /// <summary>Fills in the description and links that are still empty from the winget catalogue.</summary>
    [RelayCommand(CanExecute = nameof(CanFindDetails))]
    private async Task FindDetailsAsync()
    {
        if (_main?.InstallerPage is not { } page || _main.Session != Session)
        {
            return;
        }

        await page.FindDetailsAsync();
    }

    [RelayCommand]
    private void ApplySettingsDefaults() => _main?.ApplySettingsDefaults();

    [RelayCommand]
    private void OpenSettingsExtensions() => _main?.GoToSection("settings-extensions");

    public override void OnShown()
    {
        AppIcon.Refresh();
        RefreshExtensions();
        OnToolkitPropertyChanged(null, new PropertyChangedEventArgs(string.Empty));
    }

    public override void OnProjectChanged()
    {
        AppIcon.Refresh();
        RefreshExtensions();
        RefreshDetails();
        OnPropertyChanged(nameof(DefaultTitle));
        OnPropertyChanged(nameof(ArchitectureDisplay));
        OnPropertyChanged(nameof(NamingMetadataSummary));
        OnToolkitPropertyChanged(null, new PropertyChangedEventArgs(string.Empty));
    }
}

public sealed partial class PackageExtensionOptionViewModel(ExtensionInfo info, bool isIncluded, Action<string, bool> onToggle) : ObservableObject
{
    private bool _isIncluded = isIncluded;

    public string Name => info.Name;

    public string Description => string.IsNullOrWhiteSpace(info.Description) ? "Shared extension from Settings" : info.Description;

    public bool IsIncluded
    {
        get => _isIncluded;
        set
        {
            if (_isIncluded == value)
            {
                return;
            }

            _isIncluded = value;
            OnPropertyChanged();
            onToggle(Name, value);
        }
    }
}

public sealed record PackageCustomExtensionViewModel(string Entry, string Name, string PathText, bool IsMissing);
