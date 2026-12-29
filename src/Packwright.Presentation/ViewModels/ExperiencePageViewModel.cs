using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;

namespace Packwright.App.ViewModels;

/// <summary>Sub-tabs inside the User experience page.</summary>
public enum ExperienceTab
{
    Welcome,
    Progress,
    Branding,
    Messages,
}

/// <summary>Closing apps, welcome and deferral, progress, completion and restart, and dialog branding.</summary>
public sealed partial class ExperiencePageViewModel : PageViewModel
{
    private readonly MainWindowViewModel _main;
    private readonly ProjectSession _session;
    private readonly HashSet<ProcessToClose> _watchedProcesses = [];
    private CancellationTokenSource? _previewCts;
    private int _previewGeneration;
    private bool _isShown;
    private bool _disposed;

    public ExperiencePageViewModel(MainWindowViewModel main, ProjectSession session, AppIconViewModel appIcon)
    {
        _main = main;
        _session = session;
        AppIcon = appIcon;
        Welcome = new WelcomeEditorViewModel(Experience.InstallWelcome);
        Preview = new WelcomePreviewViewModel();
        Processes.CollectionChanged += OnProcessesChanged;
        WatchProcesses();
        Experience.PropertyChanged += OnExperiencePropertyChanged;
        Experience.Wording.PropertyChanged += OnWordingPropertyChanged;
        Experience.InstallWelcome.PropertyChanged += OnWelcomeModelPropertyChanged;
        Experience.UninstallWelcome.PropertyChanged += OnWelcomeModelPropertyChanged;
        Experience.RepairWelcome.PropertyChanged += OnWelcomeModelPropertyChanged;
        Toolkit.PropertyChanged += OnToolkitPropertyChanged;
        Project.App.PropertyChanged += OnAppPropertyChanged;
        AppIcon.PropertyChanged += OnAppIconViewModelChanged;
        Experience.InstallProgress.PropertyChanged += OnProgressPropertyChanged;
        Experience.UninstallProgress.PropertyChanged += OnProgressPropertyChanged;
        Experience.RepairProgress.PropertyChanged += OnProgressPropertyChanged;
        Experience.CompletionPrompt.PropertyChanged += OnCompletionPropertyChanged;
        Experience.RestartPrompt.PropertyChanged += OnRestartPropertyChanged;
        Presets = ExperiencePresets.All.Select(p => new PresetOptionViewModel(p)).ToList();
        ExpandWelcomeDetails = SelectedType != DeploymentType.Install || IsCustomPreset;
        RefreshPreview();
    }

    public override void Dispose()
    {
        _disposed = true;
        _isShown = false;
        CancelPendingPreview();
        Processes.CollectionChanged -= OnProcessesChanged;
        UnwatchProcesses();
        Experience.PropertyChanged -= OnExperiencePropertyChanged;
        Experience.Wording.PropertyChanged -= OnWordingPropertyChanged;
        Experience.InstallWelcome.PropertyChanged -= OnWelcomeModelPropertyChanged;
        Experience.UninstallWelcome.PropertyChanged -= OnWelcomeModelPropertyChanged;
        Experience.RepairWelcome.PropertyChanged -= OnWelcomeModelPropertyChanged;
        Toolkit.PropertyChanged -= OnToolkitPropertyChanged;
        Project.App.PropertyChanged -= OnAppPropertyChanged;
        AppIcon.PropertyChanged -= OnAppIconViewModelChanged;
        Experience.InstallProgress.PropertyChanged -= OnProgressPropertyChanged;
        Experience.UninstallProgress.PropertyChanged -= OnProgressPropertyChanged;
        Experience.RepairProgress.PropertyChanged -= OnProgressPropertyChanged;
        Experience.CompletionPrompt.PropertyChanged -= OnCompletionPropertyChanged;
        Experience.RestartPrompt.PropertyChanged -= OnRestartPropertyChanged;
        Welcome.Detach();
    }

    private void WatchProcesses()
    {
        foreach (var p in Processes)
        {
            if (_watchedProcesses.Add(p))
            {
                p.PropertyChanged += OnProcessItemPropertyChanged;
            }
        }
    }

    private void UnwatchProcesses()
    {
        foreach (var p in _watchedProcesses)
        {
            p.PropertyChanged -= OnProcessItemPropertyChanged;
        }

        _watchedProcesses.Clear();
    }

    private void OnProcessesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            UnwatchProcesses();
            WatchProcesses();
        }
        else
        {
            if (e.OldItems is not null)
            {
                foreach (ProcessToClose p in e.OldItems)
                {
                    if (_watchedProcesses.Remove(p))
                    {
                        p.PropertyChanged -= OnProcessItemPropertyChanged;
                    }
                }
            }

            if (e.NewItems is not null)
            {
                foreach (ProcessToClose p in e.NewItems)
                {
                    if (_watchedProcesses.Add(p))
                    {
                        p.PropertyChanged += OnProcessItemPropertyChanged;
                    }
                }
            }
        }

        RefreshPreview();
    }

    private void OnProcessItemPropertyChanged(object? sender, PropertyChangedEventArgs e) => RefreshPreview();

    private void OnExperiencePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UserExperience.WelcomeCustomMessage))
        {
            OnPropertyChanged(nameof(HasCustomWording));
            RefreshPreview();
        }
    }

    private void OnWordingPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasCustomWording));
        RefreshPreview();
    }

    private void OnAppIconViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppIconViewModel.PreviewPath) or nameof(AppIconViewModel.PreviewStamp) or nameof(AppIconViewModel.HasPreview))
        {
            RefreshBrandingAssets();
            ScheduleRealPreview(30);
        }
    }

    private void OnWelcomeModelPropertyChanged(object? sender, PropertyChangedEventArgs e) => RefreshPreview();

    private void OnAppPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppInfo.Name) or nameof(AppInfo.Vendor) or nameof(AppInfo.Version) or nameof(AppInfo.InstallTitle))
        {
            RefreshPreview();
        }
        else if (e.PropertyName is nameof(AppInfo.IconPath) or nameof(AppInfo.InstallerIcon) or nameof(AppInfo.DarkIconPath) or nameof(AppInfo.TaskbarIconPath))
        {
            RefreshBrandingAssets();
            ScheduleRealPreview(30);
        }
    }

    private void OnProgressPropertyChanged(object? sender, PropertyChangedEventArgs e) => RefreshPreview();

    private void OnCompletionPropertyChanged(object? sender, PropertyChangedEventArgs e) => RefreshPreview();

    private void OnRestartPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(ShowToolkit42RestartOptions));
        RefreshPreview();
    }

    private void OnToolkitPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ToolkitOptions.CompanyName) or nameof(ToolkitOptions.FluentAccentColor) or nameof(ToolkitOptions.FluentAccentColorDark))
        {
            OnPropertyChanged(nameof(AccentColor));
            OnPropertyChanged(nameof(AccentSwatch));
            OnPropertyChanged(nameof(DarkAccentColor));
            OnPropertyChanged(nameof(DarkAccentSwatch));
            OnPropertyChanged(nameof(HasDarkAccentColor));
            OnPropertyChanged(nameof(ShowDarkAccentColor));
            RefreshPreview();
        }
        else if (e.PropertyName == nameof(ToolkitOptions.LanguageOverride))
        {
            OnPropertyChanged(nameof(SelectedLanguage));
            RefreshPreview(immediate: true);
        }
    }

    /// <summary>Ready-made choices for the install's welcome dialog.</summary>
    public IReadOnlyList<PresetOptionViewModel> Presets { get; }

    /// <summary>The preset the install's welcome settings match, or null for settings made some other way.</summary>
    public PresetOptionViewModel? SelectedPreset
    {
        get => ExperiencePresets.Match(Experience.InstallWelcome) is { } match ? Presets.First(p => p.Preset == match) : null;
        set
        {
            if (value is null || value == SelectedPreset)
            {
                return;
            }

            ExperiencePresets.Apply(Experience.InstallWelcome, value.Preset);
            if (SelectedType == DeploymentType.Install)
            {
                Welcome = new WelcomeEditorViewModel(Experience.InstallWelcome);
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(IsCustomPreset));
            RefreshPreview(immediate: true);
        }
    }

    public bool IsCustomPreset => SelectedPreset is null;

    [ObservableProperty] public partial bool ExpandWelcomeDetails { get; set; }

    [ObservableProperty] public partial ExperienceTab SelectedTab { get; set; } = ExperienceTab.Welcome;

    partial void OnSelectedTabChanged(ExperienceTab value)
    {
        OnPropertyChanged(nameof(IsWelcomeTab));
        OnPropertyChanged(nameof(IsProgressTab));
        OnPropertyChanged(nameof(IsBrandingTab));
        OnPropertyChanged(nameof(IsMessagesTab));
    }

    public bool IsWelcomeTab => SelectedTab == ExperienceTab.Welcome;

    public bool IsProgressTab => SelectedTab == ExperienceTab.Progress;

    public bool IsBrandingTab => SelectedTab == ExperienceTab.Branding;

    public bool IsMessagesTab => SelectedTab == ExperienceTab.Messages;

    public void SelectWelcome() => SelectedTab = ExperienceTab.Welcome;

    public void SelectProgress() => SelectedTab = ExperienceTab.Progress;

    public void SelectBranding() => SelectedTab = ExperienceTab.Branding;

    public DialogWordingOptions Wording => Experience.Wording;

    public bool HasCustomWording => Wording.HasAnyOverride || !string.IsNullOrWhiteSpace(Experience.WelcomeCustomMessage);

    public string DefaultWelcomeClosePlaceholder => Psd1Patcher.DefaultWelcomeCloseMessage;

    public string DefaultWelcomeNoProcessesPlaceholder => Psd1Patcher.DefaultWelcomeNoProcessesMessage(DeploymentType.Install);

    public string DefaultRestartPlaceholder => Psd1Patcher.DefaultRestartMessage(DeploymentType.Install);

    public string DefaultBlockExecutionPlaceholder => Psd1Patcher.DefaultBlockExecutionMessage(DeploymentType.Install);

    public string PreviewStyleSubtitle => !Preview.ShowsAnything
        ? "No dialogs to preview"
        : UsingRealPreview
            ? (RealPreviewToolkitVersion.Length > 0
                ? $"PSAppDeployToolkit {RealPreviewToolkitVersion} · Select a dialog to enlarge"
                : "Real PSAppDeployToolkit preview · Select a dialog to enlarge")
            : IsRenderingRealPreview
                ? "Rendering real PSAppDeployToolkit preview…"
                : !CanRenderRealPreview
                    ? "Mockup preview · Download a toolkit for real dialogs"
                    : "Mockup preview · Real preview unavailable";

    public bool CanRenderRealPreview => PsadtDialogPreviewRenderer.CanRenderToolkit(_session.ActiveToolkit?.Path);

    public bool IsRenderingRealPreview { get; private set; }

    public bool UsingRealPreview { get; private set; }

    public bool RealPreviewDarkMode { get; private set; }

    public string RealPreviewToolkitVersion { get; private set; } = string.Empty;

    public string? RealPreviewError { get; private set; }

    public byte[]? RealWelcomePng { get; private set; }

    public byte[]? RealProgressPng { get; private set; }

    public byte[]? RealCompletionPng { get; private set; }

    public byte[]? RealRestartPng { get; private set; }

    public bool HasRealWelcome => Preview.IsVisible && RealWelcomePng is { Length: > 0 };

    public bool ShowMockupWelcome => Preview.IsVisible && !HasRealWelcome;

    public bool HasRealProgress => Preview.ShowProgress && RealProgressPng is { Length: > 0 };

    public bool ShowMockupProgress => Preview.ShowProgress && !HasRealProgress;

    public bool HasRealCompletion => Preview.ShowCompletion && RealCompletionPng is { Length: > 0 };

    public bool ShowMockupCompletion => Preview.ShowCompletion && !HasRealCompletion;

    public bool HasRealRestart => Preview.ShowRestart && RealRestartPng is { Length: > 0 };

    public bool ShowMockupRestart => Preview.ShowRestart && !HasRealRestart;

    /// <summary>Concise one-line summary shown in the prompt customisation expander header.</summary>
    public string WelcomeDetailsSummary
    {
        get
        {
            var o = Welcome.Options;
            var parts = new List<string>();
            if (o.Mode == WelcomeMode.Never)
            {
                return "Welcome dialog turned off";
            }

            if (o.Silent)
            {
                parts.Add("Silent close");
            }
            else
            {
                parts.Add(o.Mode == WelcomeMode.Always ? "Always shown" : "Shown when listed apps run");
                if (o.AllowDefer || o.AllowDeferOnlyWhenAppsOpen)
                {
                    parts.Add(o.DeferTimes is > 0 ? $"Up to {o.DeferTimes} deferrals" : "Deferrals on");
                }

                if (ScriptGenerator.WelcomeCountdown(o, HasProcesses) is { } cd)
                {
                    parts.Add($"{cd.Seconds}s countdown");
                }

                if (o.PromptToSave)
                {
                    parts.Add("Ask to save");
                }

                if (o.ContinueOnProcessClosure)
                {
                    parts.Add("Auto-continue");
                }

                if (o.BlockExecution)
                {
                    parts.Add("Block relaunch");
                }
            }

            if (o.CheckDiskSpace)
            {
                parts.Add("Disk space check");
            }

            return string.Join(" · ", parts);
        }
    }

    public string AppsToCloseHint => HasProcesses
        ? "Choose what happens before installation."
        : "With no apps listed, only “Always ask first” shows a welcome dialog.";

    public override string Title => "User experience";

    public override string Subtitle => "Choose when to interrupt people during a deployment.";

    public override string Icon => "app-window";

    public PackageProject Project => _session.Project;

    public UserExperience Experience => _session.Project.Experience;

    public ToolkitOptions Toolkit => _session.Project.Toolkit;

    public AppIconViewModel AppIcon { get; }

    public ObservableCollection<ProcessToClose> Processes => Experience.ProcessesToClose;

    public string SuggestionLabel => $"Review suggestions ({Packwright.Core.Analysis.ProcessSuggestions.For(Project).Count})";

    public bool HasProcesses => Processes.Count > 0;

    [ObservableProperty] public partial string NewProcessName { get; set; } = string.Empty;

    [ObservableProperty] public partial DeploymentType SelectedType { get; set; } = DeploymentType.Install;

    [ObservableProperty] public partial WelcomeEditorViewModel Welcome { get; set; }

    [ObservableProperty] public partial bool PreviewDarkMode { get; set; }

    partial void OnPreviewDarkModeChanged(bool value) => RefreshPreview(immediate: true);

    partial void OnWelcomeChanged(WelcomeEditorViewModel oldValue, WelcomeEditorViewModel newValue) => oldValue?.Detach();

    public bool ShowToolkit42WelcomeOptions =>
        _session.SupportsToolkit42 || Welcome.Options.ContinueOnProcessClosure || Welcome.Options.AllowMinimize;

    public bool ShowContinueOnProcessClosure =>
        ShowToolkit42WelcomeOptions && !(Welcome.Options.AllowDeferOnlyWhenAppsOpen && HasProcesses);

    public bool ShowToolkit42RestartOptions =>
        _session.SupportsToolkit42
        || Restart.AllowCancel
        || Restart.NoForceCloseApps
        || Restart.PersistPrompt
        || !string.IsNullOrWhiteSpace(Restart.ShutdownReasonText);

    public bool ShowDarkAccentColor =>
        _session.SupportsToolkit42 || !string.IsNullOrWhiteSpace(Toolkit.FluentAccentColorDark);

    public bool ShowTaskbarIcon =>
        _session.SupportsToolkit42
        || !string.IsNullOrWhiteSpace(Project.App.TaskbarIconPath)
        || !string.IsNullOrWhiteSpace(_main.Settings.DefaultTaskbarIconPath);

    // Separate Dark mode logo & Taskbar icon state (with central Settings fallbacks)
    public bool HasOwnDarkLogo => !string.IsNullOrWhiteSpace(Project.App.DarkIconPath);

    public bool HasOwnTaskbarIcon => !string.IsNullOrWhiteSpace(Project.App.TaskbarIconPath);

    public string DarkLogoTitle { get; private set; } = "Matches light mode";

    public string DarkLogoSummary { get; private set; } = "Optional alternate logo shown when Windows uses Dark mode.";

    public string DarkLogoPreviewPath { get; private set; } = string.Empty;

    public long DarkLogoPreviewStamp { get; private set; }

    public bool HasDarkLogoPreview => DarkLogoPreviewPath.Length > 0;

    public string TaskbarIconTitle { get; private set; } = "Toolkit default";

    public string TaskbarIconSummary { get; private set; } = "Optional taskbar & notification area icon (PSADT 4.2+).";

    public string TaskbarIconPreviewPath { get; private set; } = string.Empty;

    public long TaskbarIconPreviewStamp { get; private set; }

    public bool HasTaskbarIconPreview => TaskbarIconPreviewPath.Length > 0;

    public string PreviewIconPath { get; private set; } = string.Empty;

    public long PreviewIconStamp { get; private set; }

    public bool HasPreviewIcon => PreviewIconPath.Length > 0;

    public ProgressOptions Progress => Experience.GetProgress(SelectedType);

    public string LiveProgressHint
    {
        get
        {
            var flow = Project.GetFlow(SelectedType);
            var steps = flow.Pre.Concat(flow.Main).Concat(flow.Post).Where(s => s.Enabled && !LiveProgress.IsManualProgressStep(s)).ToList();
            var hasMsi = steps.Any(LiveProgress.IsLiveMsiStep);
            var hasExe = steps.Any(LiveProgress.IsLiveProcessStep);
            if (hasMsi && hasExe)
            {
                return "Shows the Windows Installer percentage for MSI steps, and elapsed time while other installers run.";
            }

            if (hasMsi)
            {
                return "Shows the real Windows Installer percentage and current task as it runs.";
            }

            if (hasExe)
            {
                return "Shows the stage and elapsed time while the installer runs. Silent EXEs don't report a percentage.";
            }

            return steps.Count > 0
                ? "Updates the progress window as each stage runs."
                : "Shows the Windows Installer percentage for MSI steps, and elapsed time for EXE installers.";
        }
    }

    public string DefaultProgressMessage => Psd1Patcher.DefaultProgressMessage(SelectedType);

    public string DefaultProgressDetail => Psd1Patcher.DefaultProgressDetail;

    public IReadOnlyList<ChoiceItem> ProgressLocations { get; } =
    [
        new(string.Empty, "Centre (toolkit default)"),
        new("BottomRight", "Bottom right"),
        new("TopRight", "Top right"),
        new("BottomLeft", "Bottom left"),
        new("TopLeft", "Top left"),
        new("TopCenter", "Top centre"),
        new("BottomCenter", "Bottom centre"),
        new("Center", "Centre"),
    ];

    public ChoiceItem SelectedWelcomeLocation
    {
        get
        {
            var loc = Welcome.Options.WindowLocation;
            if (string.IsNullOrWhiteSpace(loc) || string.Equals(loc, "Default", StringComparison.OrdinalIgnoreCase))
            {
                return ProgressLocations[0];
            }

            return ProgressLocations.FirstOrDefault(l => string.Equals(l.Value, loc, StringComparison.OrdinalIgnoreCase))
                ?? ProgressLocations[0];
        }
        set
        {
            if (value is not null && !string.Equals(Welcome.Options.WindowLocation, value.Value, StringComparison.OrdinalIgnoreCase))
            {
                Welcome.Options.WindowLocation = value.Value;
                OnPropertyChanged();
                RefreshPreview();
            }
        }
    }

    public ChoiceItem SelectedProgressLocation
    {
        get
        {
            var loc = Progress.WindowLocation;
            if (string.IsNullOrWhiteSpace(loc) || string.Equals(loc, "Default", StringComparison.OrdinalIgnoreCase))
            {
                return ProgressLocations[0];
            }

            return ProgressLocations.FirstOrDefault(l => string.Equals(l.Value, loc, StringComparison.OrdinalIgnoreCase))
                ?? ProgressLocations[0];
        }
        set
        {
            if (value is not null && !string.Equals(Progress.WindowLocation, value.Value, StringComparison.OrdinalIgnoreCase))
            {
                Progress.WindowLocation = value.Value;
                OnPropertyChanged();
                RefreshPreview();
            }
        }
    }

    public bool IsInstall => SelectedType == DeploymentType.Install;

    public CompletionPromptOptions Completion => Experience.CompletionPrompt;

    public RestartPromptOptions Restart => Experience.RestartPrompt;

    public WelcomePreviewViewModel Preview { get; }

    public IReadOnlyList<ChoiceItem> Languages { get; } = ToolkitOptions.Languages
        .Select(l => new ChoiceItem(l, l.Length == 0 ? "Match Windows" : CultureName(l)))
        .ToList();

    public ChoiceItem? SelectedLanguage
    {
        get => Languages.FirstOrDefault(l => string.Equals(l.Value, Toolkit.LanguageOverride, StringComparison.OrdinalIgnoreCase)) ?? Languages[0];
        set
        {
            if (value is not null && !string.Equals(Toolkit.LanguageOverride, value.Value, StringComparison.OrdinalIgnoreCase))
            {
                Toolkit.LanguageOverride = value.Value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>The accent colour as #RRGGBB, stored by the toolkit as 0xAARRGGBB.</summary>
    public string AccentColor
    {
        get => ToHex(Toolkit.FluentAccentColor);
        set
        {
            var text = (value ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                Toolkit.FluentAccentColor = string.Empty;
            }
            else if (ColorText.TryParse(text, out var a, out var r, out var g, out var b))
            {
                Toolkit.FluentAccentColor = $"0x{a:X2}{r:X2}{g:X2}{b:X2}";
            }
            else
            {
                _main.ShowToast($"'{text}' isn't a valid colour. Use #RRGGBB, 0xAARRGGBB or a colour name.");
                OnPropertyChanged();
                return;
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(AccentSwatch));
            RefreshPreview();
        }
    }

    /// <summary>The accent colour as #RRGGBB for the swatch, with the toolkit blue when none is set.</summary>
    public string AccentSwatch => ColorText.ToRgbHex(ToHex(Toolkit.FluentAccentColor), DefaultAccent);

    /// <summary>Optional dark-mode accent colour (PSADT 4.2+). Empty matches the light-mode accent colour.</summary>
    public string DarkAccentColor
    {
        get => ToHex(Toolkit.FluentAccentColorDark);
        set
        {
            var text = (value ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                Toolkit.FluentAccentColorDark = string.Empty;
            }
            else if (ColorText.TryParse(text, out var a, out var r, out var g, out var b))
            {
                Toolkit.FluentAccentColorDark = $"0x{a:X2}{r:X2}{g:X2}{b:X2}";
            }
            else
            {
                _main.ShowToast($"'{text}' isn't a valid colour. Use #RRGGBB, 0xAARRGGBB or a colour name.");
                OnPropertyChanged();
                return;
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(DarkAccentSwatch));
            OnPropertyChanged(nameof(HasDarkAccentColor));
            OnPropertyChanged(nameof(ShowDarkAccentColor));
            RefreshPreview();
        }
    }

    public string DarkAccentSwatch => ColorText.ToRgbHex(ToHex(Toolkit.FluentAccentColorDark), AccentSwatch);

    public bool HasDarkAccentColor => !string.IsNullOrWhiteSpace(Toolkit.FluentAccentColorDark);

    internal const string DefaultAccent = "#0078D4";

    public IReadOnlyList<string> AccentSwatches { get; } = ["#0078D4", "#1E6B5A", "#4A4FB5", "#A4262C", "#CA5010", "#5C2E91", "#038387", "#393939"];

    public string WelcomeCall
    {
        get
        {
            var parameters = ScriptGenerator.WelcomeParameters(Project, SelectedType);
            var mode = Experience.GetWelcome(SelectedType).Mode;
            if (mode == WelcomeMode.Never || (mode == WelcomeMode.WhenAppsToClose && !Processes.Any(p => !string.IsNullOrWhiteSpace(p.Name))))
            {
                return "# The welcome dialog isn't shown.";
            }

            var parts = parameters.Select(p => p.Value.Length == 0 ? $"-{p.Name}" : $"-{p.Name} {p.Value}");
            return "Show-ADTInstallationWelcome " + string.Join(' ', parts);
        }
    }

    partial void OnSelectedTypeChanged(DeploymentType value)
    {
        Welcome = new WelcomeEditorViewModel(Experience.GetWelcome(value));
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(LiveProgressHint));
        OnPropertyChanged(nameof(DefaultProgressMessage));
        OnPropertyChanged(nameof(SelectedWelcomeLocation));
        OnPropertyChanged(nameof(SelectedProgressLocation));
        OnPropertyChanged(nameof(ShowToolkit42WelcomeOptions));
        OnPropertyChanged(nameof(ShowContinueOnProcessClosure));
        OnPropertyChanged(nameof(IsInstall));
        ExpandWelcomeDetails = value != DeploymentType.Install || IsCustomPreset;
        RefreshPreview(immediate: true);
    }

    public override void OnShown()
    {
        _isShown = true;
        AppIcon.Refresh();
        RefreshPreview(immediate: true);
    }

    public override void OnHidden()
    {
        _isShown = false;
        CancelPendingPreview();
    }

    public override void OnProjectChanged()
    {
        AppIcon.Refresh();
        RefreshPreview(immediate: true);
    }

    private void RefreshPreview(bool immediate = false)
    {
        var selectedPreset = SelectedPreset;
        foreach (var option in Presets)
        {
            option.IsSelected = ReferenceEquals(option, selectedPreset);
        }

        OnPropertyChanged(nameof(SelectedPreset));
        OnPropertyChanged(nameof(IsCustomPreset));
        OnPropertyChanged(nameof(WelcomeDetailsSummary));
        OnPropertyChanged(nameof(AppsToCloseHint));
        OnPropertyChanged(nameof(SelectedWelcomeLocation));
        OnPropertyChanged(nameof(SelectedProgressLocation));
        OnPropertyChanged(nameof(LiveProgressHint));
        OnPropertyChanged(nameof(ShowToolkit42WelcomeOptions));
        OnPropertyChanged(nameof(ShowContinueOnProcessClosure));
        OnPropertyChanged(nameof(ShowToolkit42RestartOptions));
        OnPropertyChanged(nameof(ShowDarkAccentColor));
        OnPropertyChanged(nameof(ShowTaskbarIcon));
        OnPropertyChanged(nameof(HasCustomWording));
        Preview.Update(Project, SelectedType, PreviewDarkMode);
        RefreshBrandingAssets();
        NotifyRealPreviewVisibility();
        OnPropertyChanged(nameof(WelcomeCall));
        OnPropertyChanged(nameof(HasProcesses));
        OnPropertyChanged(nameof(SuggestionLabel));
        OnPropertyChanged(nameof(AccentColor));
        OnPropertyChanged(nameof(AccentSwatch));
        OnPropertyChanged(nameof(DarkAccentColor));
        OnPropertyChanged(nameof(DarkAccentSwatch));
        OnPropertyChanged(nameof(HasDarkAccentColor));
        OnPropertyChanged(nameof(SelectedLanguage));
        ScheduleRealPreview(immediate ? 20 : 220);
    }

    private void ScheduleRealPreview(int delayMs)
    {
        if (_disposed)
        {
            return;
        }

        var toolkitPath = _session.ActiveToolkit?.Path;
        if (!PsadtDialogPreviewRenderer.CanRenderToolkit(toolkitPath))
        {
            CancelPendingPreview();
            ClearRealPreview(error: null);
            return;
        }

        if (!_isShown)
        {
            OnPropertyChanged(nameof(CanRenderRealPreview));
            OnPropertyChanged(nameof(PreviewStyleSubtitle));
            return;
        }

        CancelPendingPreview();
        var cts = new CancellationTokenSource();
        _previewCts = cts;
        var generation = ++_previewGeneration;

        DialogPreviewRequest request;
        try
        {
            request = DialogPreviewRequest.FromProject(
                Project,
                SelectedType,
                PreviewDarkMode,
                toolkitPath!,
                _main.Settings.DefaultLogoPath,
                _main.Settings.DefaultDarkLogoPath,
                _main.Settings.DefaultTaskbarIconPath);
        }
        catch (Exception ex)
        {
            ClearRealPreview(ex.Message);
            return;
        }

        _ = RenderRealPreviewAsync(request, generation, delayMs, cts.Token);
    }

    private async Task RenderRealPreviewAsync(DialogPreviewRequest request, int generation, int delayMs, CancellationToken ct)
    {
        try
        {
            if (delayMs > 0)
            {
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }

            UiPlatform.Current.Post(() =>
            {
                if (_disposed || generation != _previewGeneration)
                {
                    return;
                }

                IsRenderingRealPreview = true;
                OnPropertyChanged(nameof(IsRenderingRealPreview));
                OnPropertyChanged(nameof(PreviewStyleSubtitle));
            });

            var result = await _main.DialogPreviewRenderer.RenderAsync(request, ct).ConfigureAwait(false);
            UiPlatform.Current.Post(() => ApplyRealPreviewResult(generation, request, result));
        }
        catch (OperationCanceledException)
        {
            UiPlatform.Current.Post(() =>
            {
                if (!_disposed && generation == _previewGeneration && IsRenderingRealPreview)
                {
                    IsRenderingRealPreview = false;
                    OnPropertyChanged(nameof(IsRenderingRealPreview));
                    OnPropertyChanged(nameof(PreviewStyleSubtitle));
                }
            });
        }
        catch (ObjectDisposedException)
        {
            // The renderer was disposed during shutdown.
        }
        catch (Exception ex)
        {
            UiPlatform.Current.Post(() =>
            {
                if (!_disposed && generation == _previewGeneration)
                {
                    ClearRealPreview(ex.Message);
                }
            });
        }
    }

    private void ApplyRealPreviewResult(int generation, DialogPreviewRequest request, DialogPreviewResult result)
    {
        if (_disposed || generation != _previewGeneration)
        {
            return;
        }

        IsRenderingRealPreview = false;
        OnPropertyChanged(nameof(IsRenderingRealPreview));

        if (!request.HasAnyDialog && result.Error is null)
        {
            RealWelcomePng = null;
            RealProgressPng = null;
            RealCompletionPng = null;
            RealRestartPng = null;
            UsingRealPreview = true;
            RealPreviewDarkMode = request.DarkMode;
            RealPreviewToolkitVersion = result.ToolkitVersion;
            RealPreviewError = null;
        }
        else if (result.HasAnyImage)
        {
            RealWelcomePng = result.WelcomePng;
            RealProgressPng = result.ProgressPng;
            RealCompletionPng = result.CompletionPng;
            RealRestartPng = result.RestartPng;
            UsingRealPreview = true;
            RealPreviewDarkMode = request.DarkMode;
            RealPreviewToolkitVersion = result.ToolkitVersion;
            RealPreviewError = result.Error;
        }
        else
        {
            ClearRealPreview(result.Error);
            return;
        }

        NotifyRealPreviewState();
    }

    private void ClearRealPreview(string? error)
    {
        IsRenderingRealPreview = false;
        UsingRealPreview = false;
        RealPreviewToolkitVersion = string.Empty;
        RealPreviewError = error;
        RealWelcomePng = null;
        RealProgressPng = null;
        RealCompletionPng = null;
        RealRestartPng = null;
        NotifyRealPreviewState();
    }

    private void NotifyRealPreviewState()
    {
        OnPropertyChanged(nameof(CanRenderRealPreview));
        OnPropertyChanged(nameof(IsRenderingRealPreview));
        OnPropertyChanged(nameof(UsingRealPreview));
        OnPropertyChanged(nameof(RealPreviewDarkMode));
        OnPropertyChanged(nameof(RealPreviewToolkitVersion));
        OnPropertyChanged(nameof(RealPreviewError));
        OnPropertyChanged(nameof(PreviewStyleSubtitle));
        OnPropertyChanged(nameof(RealWelcomePng));
        OnPropertyChanged(nameof(RealProgressPng));
        OnPropertyChanged(nameof(RealCompletionPng));
        OnPropertyChanged(nameof(RealRestartPng));
        NotifyRealPreviewVisibility();
    }

    private void NotifyRealPreviewVisibility()
    {
        OnPropertyChanged(nameof(PreviewStyleSubtitle));
        OnPropertyChanged(nameof(HasRealWelcome));
        OnPropertyChanged(nameof(ShowMockupWelcome));
        OnPropertyChanged(nameof(HasRealProgress));
        OnPropertyChanged(nameof(ShowMockupProgress));
        OnPropertyChanged(nameof(HasRealCompletion));
        OnPropertyChanged(nameof(ShowMockupCompletion));
        OnPropertyChanged(nameof(HasRealRestart));
        OnPropertyChanged(nameof(ShowMockupRestart));
    }

    private void CancelPendingPreview()
    {
        _previewGeneration++;
        var cts = _previewCts;
        _previewCts = null;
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

        if (IsRenderingRealPreview)
        {
            IsRenderingRealPreview = false;
            OnPropertyChanged(nameof(IsRenderingRealPreview));
            OnPropertyChanged(nameof(PreviewStyleSubtitle));
        }
    }

    private void RefreshBrandingAssets()
    {
        // Dark logo: own DarkIconPath > central DefaultDarkLogoPath (when no own Light icon) > fallback to Light logo
        var hasOwnLight = Project.App.HasIcon;
        var ownDark = Project.App.DarkIconPath.Trim();
        var defaultDark = (_main.Settings.DefaultDarkLogoPath ?? string.Empty).Trim();
        var hasOwnDark = ownDark.Length > 0;
        var usingDefaultDark = !hasOwnDark && !hasOwnLight && defaultDark.Length > 0;
        var effectiveDarkRaw = hasOwnDark ? Project.ResolvePath(ownDark) : usingDefaultDark ? defaultDark : string.Empty;
        var (darkPath, darkStamp) = InspectPreviewImage(effectiveDarkRaw, Core.Models.AppIcon.IsSupportedPath);
        DarkLogoPreviewPath = darkPath;
        DarkLogoPreviewStamp = darkStamp;
        DarkLogoTitle = hasOwnDark
            ? Path.GetFileName(ownDark)
            : usingDefaultDark
                ? $"{Path.GetFileName(defaultDark)} (default)"
                : "Matches light mode";
        DarkLogoSummary = hasOwnDark
            ? "Shown in Dark mode dialogs instead of the light app icon."
            : usingDefaultDark
                ? "Using the central dark mode logo from Settings."
                : "Optional alternate PNG or JPG for Dark mode dialogs.";

        // Taskbar icon: own TaskbarIconPath > central DefaultTaskbarIconPath
        var ownTaskbar = Project.App.TaskbarIconPath.Trim();
        var defaultTaskbar = (_main.Settings.DefaultTaskbarIconPath ?? string.Empty).Trim();
        var hasOwnTaskbar = ownTaskbar.Length > 0;
        var usingDefaultTaskbar = !hasOwnTaskbar && defaultTaskbar.Length > 0;
        var effectiveTaskbarRaw = hasOwnTaskbar ? Project.ResolvePath(ownTaskbar) : usingDefaultTaskbar ? defaultTaskbar : string.Empty;
        var (taskbarPath, taskbarStamp) = InspectPreviewImage(effectiveTaskbarRaw, Core.Models.AppIcon.IsSupportedTaskbarIconPath);
        TaskbarIconPreviewPath = taskbarPath;
        TaskbarIconPreviewStamp = taskbarStamp;
        TaskbarIconTitle = hasOwnTaskbar
            ? Path.GetFileName(ownTaskbar)
            : usingDefaultTaskbar
                ? $"{Path.GetFileName(defaultTaskbar)} (default)"
                : "Toolkit default";
        TaskbarIconSummary = hasOwnTaskbar
            ? "Shown on the Windows taskbar and notification area (PSADT 4.2+)."
            : usingDefaultTaskbar
                ? "Using the central taskbar icon from Settings."
                : "Optional PNG, JPG or ICO for the taskbar & tray icon (PSADT 4.2+).";

        // Effective mockup icon for Light vs Dark preview toggle
        if (PreviewDarkMode && DarkLogoPreviewPath.Length > 0)
        {
            PreviewIconPath = DarkLogoPreviewPath;
            PreviewIconStamp = DarkLogoPreviewStamp;
        }
        else if (AppIcon.HasPreview)
        {
            PreviewIconPath = AppIcon.PreviewPath;
            PreviewIconStamp = AppIcon.PreviewStamp;
        }
        else
        {
            PreviewIconPath = string.Empty;
            PreviewIconStamp = 0;
        }

        OnPropertyChanged(nameof(HasOwnDarkLogo));
        OnPropertyChanged(nameof(DarkLogoTitle));
        OnPropertyChanged(nameof(DarkLogoSummary));
        OnPropertyChanged(nameof(DarkLogoPreviewPath));
        OnPropertyChanged(nameof(DarkLogoPreviewStamp));
        OnPropertyChanged(nameof(HasDarkLogoPreview));
        OnPropertyChanged(nameof(HasOwnTaskbarIcon));
        OnPropertyChanged(nameof(TaskbarIconTitle));
        OnPropertyChanged(nameof(TaskbarIconSummary));
        OnPropertyChanged(nameof(TaskbarIconPreviewPath));
        OnPropertyChanged(nameof(TaskbarIconPreviewStamp));
        OnPropertyChanged(nameof(HasTaskbarIconPreview));
        OnPropertyChanged(nameof(ShowTaskbarIcon));
        OnPropertyChanged(nameof(PreviewIconPath));
        OnPropertyChanged(nameof(PreviewIconStamp));
        OnPropertyChanged(nameof(HasPreviewIcon));
    }

    private static (string Path, long Stamp) InspectPreviewImage(string fullPath, Func<string?, bool> isSupported)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || !isSupported(fullPath) || !File.Exists(fullPath))
        {
            return (string.Empty, 0);
        }

        try
        {
            var info = new FileInfo(fullPath);
            var stamp = unchecked((info.LastWriteTimeUtc.Ticks * 397L) ^ info.Length);
            return (fullPath, stamp);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (string.Empty, 0);
        }
    }

    [RelayCommand]
    private void AddProcess()
    {
        var names = (NewProcessName ?? string.Empty).Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var raw in names)
        {
            var name = ScriptGenerator.NormalizeProcessName(raw);
            if (name.Length > 0 && !Processes.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                Processes.Add(new ProcessToClose { Name = name });
            }
        }

        NewProcessName = string.Empty;
    }

    [RelayCommand]
    private void RemoveProcess(ProcessToClose process) => Processes.Remove(process);

    [RelayCommand]
    private void UseSwatch(string hex) => AccentColor = hex;

    [RelayCommand]
    private void ClearDarkAccent() => DarkAccentColor = string.Empty;

    [RelayCommand]
    private async Task BrowseDarkLogo()
    {
        var path = await _main.Dialogs.OpenFileAsync("Choose a dark mode logo", FileTypes.Images);
        if (path is null || _main.Session != _session)
        {
            return;
        }

        if (!Core.Models.AppIcon.IsSupportedPath(path) || !File.Exists(path))
        {
            _main.ShowToast("Choose a PNG or JPG image.");
            return;
        }

        Project.App.DarkIconPath = path;
        RefreshPreview();
    }

    [RelayCommand]
    private void ClearDarkLogo()
    {
        Project.App.DarkIconPath = string.Empty;
        RefreshPreview();
    }

    [RelayCommand]
    private async Task BrowseTaskbarIcon()
    {
        var path = await _main.Dialogs.OpenFileAsync("Choose a taskbar icon", FileTypes.TaskbarIcons);
        if (path is null || _main.Session != _session)
        {
            return;
        }

        if (!Core.Models.AppIcon.IsSupportedTaskbarIconPath(path) || !File.Exists(path))
        {
            _main.ShowToast("Choose a PNG, JPG or ICO image.");
            return;
        }

        Project.App.TaskbarIconPath = path;
        RefreshPreview();
    }

    [RelayCommand]
    private void ClearTaskbarIcon()
    {
        Project.App.TaskbarIconPath = string.Empty;
        RefreshPreview();
    }

    [RelayCommand]
    private void ResetWording()
    {
        Wording.WelcomeCloseMessage = string.Empty;
        Wording.WelcomeNoProcessesMessage = string.Empty;
        Wording.RestartMessage = string.Empty;
        Wording.BlockExecutionMessage = string.Empty;
        Experience.WelcomeCustomMessage = string.Empty;
        RefreshPreview();
        _main.ShowToast("Reset dialog wording to defaults.");
    }

    [RelayCommand]
    private void ApplySettingsDefaults() => _main.ApplySettingsDefaults();

    [RelayCommand]
    private async Task CopyWelcomeCall()
    {
        await _main.Dialogs.CopyTextAsync(WelcomeCall);
        _main.ShowToast("Copied the welcome dialog call.");
    }

    private static string CultureName(string code)
    {
        try
        {
            return $"{CultureInfo.GetCultureInfo(code).EnglishName} ({code})";
        }
        catch (CultureNotFoundException)
        {
            return code;
        }
    }

    internal static string ToHex(string toolkitColor)
    {
        var text = (toolkitColor ?? string.Empty).Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && text.Length == 10)
        {
            return "#" + text[4..].ToUpperInvariant();
        }

        return text;
    }
}

/// <summary>Welcome dialog settings for one deployment type, with the mode as separate choices for radio buttons.</summary>
public sealed partial class WelcomeEditorViewModel : ObservableObject
{
    public WelcomeEditorViewModel(WelcomeOptions options)
    {
        Options = options;
        options.PropertyChanged += OnOptionsPropertyChanged;
    }

    internal void Detach() => Options.PropertyChanged -= OnOptionsPropertyChanged;

    private void OnOptionsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WelcomeOptions.Mode) or nameof(WelcomeOptions.Silent))
        {
            OnPropertyChanged(nameof(IsAlways));
            OnPropertyChanged(nameof(IsWhenAppsToClose));
            OnPropertyChanged(nameof(IsNever));
            OnPropertyChanged(nameof(IsShown));
            OnPropertyChanged(nameof(ChecksDiskSpace));
            OnPropertyChanged(nameof(CanDefer));
        }
        else if (e.PropertyName is nameof(WelcomeOptions.AllowDefer) or nameof(WelcomeOptions.AllowDeferOnlyWhenAppsOpen))
        {
            OnPropertyChanged(nameof(CanDefer));
            OnPropertyChanged(nameof(DeferralsEnabled));
            OnPropertyChanged(nameof(OnlyWhenAppsOpen));
        }
        else if (e.PropertyName == nameof(WelcomeOptions.DeferDeadline))
        {
            OnPropertyChanged(nameof(DeadlineDateOffset));
            OnPropertyChanged(nameof(DeadlineTime));
            OnPropertyChanged(nameof(HasDeadline));
        }
    }

    public WelcomeOptions Options { get; }

    public bool IsAlways
    {
        get => Options.Mode == WelcomeMode.Always && !Options.Silent;
        set
        {
            if (value)
            {
                Options.Mode = WelcomeMode.Always;
                Options.Silent = false;
            }
        }
    }

    public bool IsWhenAppsToClose
    {
        get => Options.Mode == WelcomeMode.WhenAppsToClose && !Options.Silent;
        set
        {
            if (value)
            {
                Options.Mode = WelcomeMode.WhenAppsToClose;
                Options.Silent = false;
            }
        }
    }

    /// <summary>
    /// No dialog appears. Listed apps are still closed, without asking, unless the package came without a welcome
    /// call at all (<see cref="WelcomeMode.Never"/>, as imports without one have).
    /// </summary>
    public bool IsNever
    {
        get => Options.Mode == WelcomeMode.Never || Options.Silent;
        set
        {
            if (value && !IsNever)
            {
                Options.Silent = true;
                Options.Mode = WelcomeMode.WhenAppsToClose;
            }
        }
    }

    public bool IsShown => !IsNever;

    /// <summary>The disk space check runs with the welcome call, which a silent close still makes.</summary>
    public bool ChecksDiskSpace => Options.Mode != WelcomeMode.Never;

    public bool CanDefer => IsShown && DeferralsEnabled;

    public bool DeferralsEnabled
    {
        get => Options.AllowDefer || Options.AllowDeferOnlyWhenAppsOpen;
        set
        {
            Options.AllowDefer = value;
            Options.AllowDeferOnlyWhenAppsOpen = value && Options.Mode == WelcomeMode.WhenAppsToClose;
        }
    }

    public bool OnlyWhenAppsOpen
    {
        get => Options.AllowDeferOnlyWhenAppsOpen;
        set
        {
            if (Options.AllowDeferOnlyWhenAppsOpen == value)
            {
                return;
            }

            if (!value && DeferralsEnabled && !Options.AllowDefer)
            {
                Options.AllowDefer = true;
            }

            Options.AllowDeferOnlyWhenAppsOpen = value;
        }
    }

    public bool HasDeadline
    {
        get => Options.DeferDeadline is not null;
        set
        {
            if (value && Options.DeferDeadline is null)
            {
                Options.DeferDeadline = DateTime.Today.AddDays(14).AddHours(17);
            }
            else if (!value)
            {
                Options.DeferDeadline = null;
            }
        }
    }

    public DateTimeOffset? DeadlineDateOffset
    {
        get => Options.DeferDeadline is { } d ? new DateTimeOffset(d.Date) : null;
        set
        {
            if (value is { } v)
            {
                var time = Options.DeferDeadline?.TimeOfDay ?? TimeSpan.FromHours(17);
                Options.DeferDeadline = v.DateTime.Date + time;
            }
        }
    }

    public TimeSpan? DeadlineTime
    {
        get => Options.DeferDeadline?.TimeOfDay;
        set
        {
            if (value is { } t)
            {
                var date = Options.DeferDeadline?.Date ?? DateTime.Today.AddDays(14);
                Options.DeferDeadline = date + t;
            }
        }
    }
}

/// <summary>An approximation of the toolkit's Fluent welcome dialog, built from the project and the toolkit's English strings.</summary>
public sealed partial class WelcomePreviewViewModel : ObservableObject
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowsAnything))]
    public partial bool IsVisible { get; set; } = true;

    [ObservableProperty] public partial string AppTitle { get; set; } = string.Empty;

    [ObservableProperty] public partial string Subtitle { get; set; } = string.Empty;

    [ObservableProperty] public partial string Message { get; set; } = string.Empty;

    [ObservableProperty] public partial string CustomMessage { get; set; } = string.Empty;

    [ObservableProperty] public partial IReadOnlyList<string> Apps { get; set; } = [];

    [ObservableProperty] public partial string PrimaryButton { get; set; } = string.Empty;

    [ObservableProperty] public partial bool ShowDefer { get; set; }

    [ObservableProperty] public partial string DeferralText { get; set; } = string.Empty;

    [ObservableProperty] public partial string CountdownText { get; set; } = string.Empty;

    /// <summary>The accent colour as #RRGGBB.</summary>
    [ObservableProperty] public partial string Accent { get; set; } = ExperiencePageViewModel.DefaultAccent;

    [ObservableProperty] public partial string NotShownReason { get; set; } = string.Empty;

    [ObservableProperty] public partial string WelcomeHeading { get; set; } = "Welcome dialog";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowsAnything))]
    public partial bool ShowProgress { get; set; } = true;

    [ObservableProperty] public partial string ProgressHeading { get; set; } = string.Empty;

    [ObservableProperty] public partial string ProgressMessage { get; set; } = string.Empty;

    [ObservableProperty] public partial string ProgressDetail { get; set; } = string.Empty;

    [ObservableProperty] public partial bool ProgressIsIndeterminate { get; set; } = true;

    [ObservableProperty] public partial double ProgressPercent { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowsAnything))]
    public partial bool ShowCompletion { get; set; }

    [ObservableProperty] public partial string CompletionMessage { get; set; } = string.Empty;

    [ObservableProperty] public partial string CompletionButton { get; set; } = "OK";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowsAnything))]
    public partial bool ShowRestart { get; set; }

    [ObservableProperty] public partial string RestartHeading { get; set; } = string.Empty;

    [ObservableProperty] public partial string RestartMessage { get; set; } = string.Empty;

    [ObservableProperty] public partial string RestartDetail { get; set; } = string.Empty;

    [ObservableProperty] public partial bool RestartAllowCancel { get; set; }

    /// <summary>False when the package shows none of these dialogs, as a new package does.</summary>
    public bool ShowsAnything => IsVisible || ShowProgress || ShowCompletion || ShowRestart;

    public bool HasApps => Apps.Count > 0;

    public bool HasCustomMessage => CustomMessage.Length > 0;

    public bool HasDeferral => DeferralText.Length > 0;

    public bool HasCountdown => CountdownText.Length > 0;

    partial void OnAppsChanged(IReadOnlyList<string> value) => OnPropertyChanged(nameof(HasApps));

    partial void OnCustomMessageChanged(string value) => OnPropertyChanged(nameof(HasCustomMessage));

    partial void OnDeferralTextChanged(string value) => OnPropertyChanged(nameof(HasDeferral));

    partial void OnCountdownTextChanged(string value) => OnPropertyChanged(nameof(HasCountdown));

    public void Update(PackageProject project, DeploymentType type, bool darkMode = false)
    {
        var ux = project.Experience;
        var welcome = ux.GetWelcome(type);
        var processes = ux.ProcessesToClose.Where(p => !string.IsNullOrWhiteSpace(p.Name)).ToList();
        var verb = type switch
        {
            DeploymentType.Install => "Install",
            DeploymentType.Uninstall => "Uninstall",
            _ => "Repair",
        };

        IsVisible = welcome.Mode == WelcomeMode.Always || (welcome.Mode == WelcomeMode.WhenAppsToClose && processes.Count > 0);
        NotShownReason = welcome.Mode == WelcomeMode.Never
            ? "The welcome dialog is turned off for this deployment type."
            : "The welcome dialog appears only when one of the listed apps is running. Add apps to close to see it here.";
        if (welcome.Silent)
        {
            IsVisible = false;
            NotShownReason = "Apps are closed without asking, so no welcome dialog appears.";
        }

        var title = project.App.EffectiveInstallTitle;
        AppTitle = string.IsNullOrWhiteSpace(title) ? "Application name" : title;
        Subtitle = Psd1Patcher.DialogSubtitle(project.Toolkit.CompanyName, project.App.Version, type, useConfigToken: false);
        Apps = processes.Select(p => string.IsNullOrWhiteSpace(p.Description) ? p.Name : p.Description).ToList();
        var wording = ux.Wording;
        Message = processes.Count > 0
            ? (string.IsNullOrWhiteSpace(wording.WelcomeCloseMessage) ? Psd1Patcher.DefaultWelcomeCloseMessage : wording.WelcomeCloseMessage.Trim())
            : (string.IsNullOrWhiteSpace(wording.WelcomeNoProcessesMessage) ? Psd1Patcher.DefaultWelcomeNoProcessesMessage(type) : wording.WelcomeNoProcessesMessage.Trim());
        CustomMessage = ux.WelcomeCustomMessage.Trim();
        PrimaryButton = processes.Count > 0 ? $"Close Apps & {verb}" : verb;
        var canDefer = welcome.AllowDefer || (welcome.AllowDeferOnlyWhenAppsOpen && processes.Count > 0);
        ShowDefer = canDefer;
        var deferral = new List<string>();
        if (canDefer && welcome.DeferTimes is > 0)
        {
            deferral.Add($"Remaining Deferrals: {welcome.DeferTimes}");
        }

        if (canDefer && welcome.DeferDeadline is { } deadline)
        {
            deferral.Add($"Deferral Deadline: {deadline:g}");
        }
        else if (canDefer && welcome.DeferDays is { } days && double.IsFinite(days) && days > 0)
        {
            try
            {
                deferral.Add($"Deferral Deadline: {DateTime.Now.AddDays(days):g}");
            }
            catch (ArgumentOutOfRangeException)
            {
            }
        }

        DeferralText = string.Join("\n", deferral);
        var countdown = welcome.ForceCloseProcessesCountdown is > 0 && processes.Count > 0 ? welcome.ForceCloseProcessesCountdown
            : welcome.CloseProcessesCountdown is > 0 && processes.Count > 0 ? welcome.CloseProcessesCountdown
            : canDefer && welcome.ForceCountdown is > 0 ? welcome.ForceCountdown
            : null;
        CountdownText = countdown is { } seconds ? $"Automatic Start Countdown  {FormatDuration(seconds)}" : string.Empty;
        var lightAccent = ColorText.ToRgbHex(ExperiencePageViewModel.ToHex(project.Toolkit.FluentAccentColor), ExperiencePageViewModel.DefaultAccent);
        Accent = darkMode
            ? ColorText.ToRgbHex(ExperiencePageViewModel.ToHex(project.Toolkit.FluentAccentColorDark), lightAccent)
            : lightAccent;

        var welcomeLocation = FormatWindowLocation(welcome.WindowLocation);
        WelcomeHeading = $"Welcome dialog · {welcomeLocation}";

        var progress = ux.GetProgress(type);
        var plan = LiveProgress.PlanFor(project, type);
        ShowProgress = progress.Enabled;
        var baseMessage = string.IsNullOrWhiteSpace(progress.StatusMessage)
            ? Psd1Patcher.DefaultProgressMessage(type)
            : progress.StatusMessage.Trim();
        var baseDetail = string.IsNullOrWhiteSpace(progress.StatusMessageDetail)
            ? Psd1Patcher.DefaultProgressDetail
            : progress.StatusMessageDetail.Trim();
        if (plan.UsesPercentage)
        {
            ProgressIsIndeterminate = false;
            ProgressPercent = 64;
            ProgressMessage = LiveProgress.FormatPercentMessage(baseMessage, 64);
            ProgressDetail = type switch
            {
                DeploymentType.Uninstall => "Removing files",
                DeploymentType.Repair => "Updating files",
                _ => "Copying new files",
            };
        }
        else if (plan.UsesProcessTimer)
        {
            ProgressIsIndeterminate = true;
            ProgressPercent = 0;
            ProgressMessage = baseMessage;
            ProgressDetail = string.IsNullOrWhiteSpace(progress.StatusMessageDetail)
                ? "Elapsed time: 0:25"
                : $"{baseDetail} · 0:25";
        }
        else
        {
            ProgressIsIndeterminate = true;
            ProgressPercent = 0;
            ProgressMessage = baseMessage;
            ProgressDetail = baseDetail;
        }
        var location = FormatWindowLocation(progress.WindowLocation);
        ProgressHeading = $"Progress window · {location}";

        var completion = ux.CompletionPrompt;
        ShowCompletion = type == DeploymentType.Install && completion.Enabled && !string.IsNullOrWhiteSpace(completion.Message);
        CompletionMessage = completion.Message.Trim();
        CompletionButton = string.IsNullOrWhiteSpace(completion.ButtonText) ? "OK" : completion.ButtonText.Trim();

        var restart = ux.RestartPrompt;
        ShowRestart = type == DeploymentType.Install && restart.Enabled;
        RestartMessage = string.IsNullOrWhiteSpace(wording.RestartMessage)
            ? Psd1Patcher.DefaultRestartMessage(type)
            : wording.RestartMessage.Trim();
        RestartAllowCancel = restart.AllowCancel;
        var restartNotes = new List<string>();
        if (restart.NoCountdown)
        {
            RestartHeading = "Restart prompt · No countdown";
            restartNotes.Add("Users choose when to restart.");
        }
        else
        {
            var secs = restart.CountdownSeconds is > 0 ? restart.CountdownSeconds.Value : 60;
            RestartHeading = $"Restart prompt · {FormatDuration(secs)} countdown";
            restartNotes.Add($"Restarts automatically after {secs} seconds.");
        }

        if (restart.NoForceCloseApps)
        {
            restartNotes.Add("Closes apps gracefully.");
        }

        if (restart.SilentRestart)
        {
            var delay = restart.SilentCountdownSeconds is > 0 ? $" after {restart.SilentCountdownSeconds}s" : string.Empty;
            restartNotes.Add($"Silent installs restart automatically{delay}.");
        }

        RestartDetail = string.Join(" ", restartNotes);
    }

    private static string FormatDuration(int seconds)
    {
        long total = Math.Max(0, seconds);
        var hours = total / 3600;
        var minutes = (total % 3600) / 60;
        var secs = total % 60;
        return $"{hours:00}:{minutes:00}:{secs:00}";
    }

    private static string FormatWindowLocation(string? location) => (location ?? string.Empty).Trim() switch
    {
        "" or "Default" or "Center" => "Centre",
        "BottomRight" => "Bottom right",
        "TopRight" => "Top right",
        "BottomLeft" => "Bottom left",
        "TopLeft" => "Top left",
        "TopCenter" or "Top" => "Top centre",
        "BottomCenter" or "Bottom" => "Bottom centre",
        var other => other,
    };
}

/// <summary>A ready-made choice for how much people see.</summary>
public sealed partial class PresetOptionViewModel(ExperiencePreset preset) : ObservableObject
{
    public ExperiencePreset Preset { get; } = preset;

    public string Title => ExperiencePresets.Title(Preset);

    public string Description => ExperiencePresets.Description(Preset);

    public bool IsDefault => Preset == ExperiencePresets.Default;

    [ObservableProperty] public partial bool IsSelected { get; set; }
}
