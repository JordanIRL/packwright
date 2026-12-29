using System.Collections.ObjectModel;
using System.Globalization;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core.Models;
using Packwright.Core.Packaging;

namespace Packwright.App.ViewModels;

/// <summary>Sub-tabs inside the Settings page.</summary>
public enum SettingsTab
{
    About,
    General,
    Defaults,
    Branding,
    Templates,
    Toolkits,
    Extensions,
}

/// <summary>What the app is and where to read more, then preferences and the library of toolkit versions used to build packages.</summary>
public sealed partial class SettingsPageViewModel : PageViewModel
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };
    private readonly MainWindowViewModel _main;
    private IReadOnlyList<ToolkitRelease> _allReleases = [];

    public SettingsPageViewModel(MainWindowViewModel main)
    {
        _main = main;
        RefreshToolkits();
        RefreshExtensions();
    }

    /// <summary>Settings opens on About. Links from other pages choose their tab first.</summary>
    [ObservableProperty] public partial SettingsTab SelectedTab { get; set; } = SettingsTab.About;

    public bool IsAboutTab => SelectedTab == SettingsTab.About;

    public bool IsGeneralTab => SelectedTab == SettingsTab.General;

    public bool IsDefaultsTab => SelectedTab == SettingsTab.Defaults;

    public bool IsBrandingTab => SelectedTab == SettingsTab.Branding;

    public bool IsTemplatesTab => SelectedTab == SettingsTab.Templates;

    public bool IsToolkitsTab => SelectedTab == SettingsTab.Toolkits;

    public bool IsExtensionsTab => SelectedTab == SettingsTab.Extensions;

    partial void OnSelectedTabChanged(SettingsTab value)
    {
        OnPropertyChanged(nameof(IsAboutTab));
        OnPropertyChanged(nameof(IsGeneralTab));
        OnPropertyChanged(nameof(IsDefaultsTab));
        OnPropertyChanged(nameof(IsBrandingTab));
        OnPropertyChanged(nameof(IsTemplatesTab));
        OnPropertyChanged(nameof(IsToolkitsTab));
        OnPropertyChanged(nameof(IsExtensionsTab));
    }

    public void SelectGeneral() => SelectedTab = SettingsTab.General;

    public void SelectToolkits() => SelectedTab = SettingsTab.Toolkits;

    public void SelectTemplates() => SelectedTab = SettingsTab.Templates;

    public void SelectExtensions() => SelectedTab = SettingsTab.Extensions;

    public TemplateLibraryViewModel Templates => _main.Templates;

    public override string Title => "Settings";

    public override string Subtitle => "Guides and notices, app preferences and defaults for new packages.";

    public override string Icon => "settings";

    public IReadOnlyList<ChoiceItem> Themes { get; } =
    [
        new("System", "Match the system"),
        new("Light", "Light"),
        new("Dark", "Dark"),
    ];

    public ChoiceItem SelectedTheme
    {
        get => Themes.FirstOrDefault(t => string.Equals(t.Value, _main.Settings.Theme, StringComparison.OrdinalIgnoreCase)) ?? Themes[0];
        set
        {
            if (value is null || string.Equals(_main.Settings.Theme, value.Value, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _main.Settings.Theme = value.Value;
            _main.Settings.Save();
            ApplyTheme(value.Value);
            OnPropertyChanged();
        }
    }

    public string Author
    {
        get => _main.Settings.Author;
        set
        {
            var normalized = value ?? string.Empty;
            if (_main.Settings.Author == normalized)
            {
                return;
            }

            _main.Settings.Author = normalized;
            _main.Settings.Save();
            OnPropertyChanged();
        }
    }

    public string Company
    {
        get => _main.Settings.Company;
        set
        {
            var normalized = value ?? string.Empty;
            if (_main.Settings.Company == normalized)
            {
                return;
            }

            _main.Settings.Company = normalized;
            _main.Settings.Save();
            OnPropertyChanged();
        }
    }

    public string DefaultLogoPath
    {
        get => _main.Settings.DefaultLogoPath;
        set
        {
            var normalized = (value ?? string.Empty).Trim();
            if (_main.Settings.DefaultLogoPath == normalized)
            {
                return;
            }

            _main.Settings.DefaultLogoPath = normalized;
            _main.Settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasDefaultLogo));
            OnPropertyChanged(nameof(HasDefaultLogoPreview));
            OnPropertyChanged(nameof(HasDefaultLogoProblem));
            OnPropertyChanged(nameof(DefaultLogoStamp));
            OnPropertyChanged(nameof(DefaultLogoTitle));
            OnPropertyChanged(nameof(DefaultLogoSubtitle));
            OnPropertyChanged(nameof(DefaultLogoBrowseLabel));
        }
    }

    public bool HasDefaultLogo => !string.IsNullOrWhiteSpace(DefaultLogoPath);

    public bool HasDefaultLogoProblem => HasDefaultLogo && (!AppIcon.IsSupportedPath(DefaultLogoPath) || !File.Exists(DefaultLogoPath));

    public bool HasDefaultLogoPreview => HasDefaultLogo && !HasDefaultLogoProblem;

    public long DefaultLogoStamp
    {
        get
        {
            if (!HasDefaultLogoPreview)
            {
                return 0;
            }

            try
            {
                var info = new FileInfo(DefaultLogoPath);
                return unchecked((info.LastWriteTimeUtc.Ticks * 397L) ^ info.Length);
            }
            catch
            {
                return 0;
            }
        }
    }

    public string DefaultLogoTitle => HasDefaultLogo ? Path.GetFileName(DefaultLogoPath) : "No default logo set";

    public string DefaultLogoSubtitle => HasDefaultLogoProblem
        ? (!AppIcon.IsSupportedPath(DefaultLogoPath) ? "Choose a PNG or JPG image." : $"File wasn't found at {DefaultLogoPath}.")
        : HasDefaultLogo
            ? "Used automatically when a package has no app icon of its own."
            : "Optional PNG or JPG used in dialogs and Company Portal when a package has no app icon.";

    public string DefaultLogoBrowseLabel => HasDefaultLogo ? "Change" : "Choose image";

    [RelayCommand]
    private async Task BrowseDefaultLogoAsync()
    {
        var path = await _main.Dialogs.OpenFileAsync("Choose a default logo", FileTypes.Images);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (!AppIcon.IsSupportedPath(path) || !File.Exists(path))
        {
            _main.ShowToast("Choose an existing PNG or JPG image.");
            return;
        }

        DefaultLogoPath = path;
    }

    [RelayCommand]
    private void ClearDefaultLogo() => DefaultLogoPath = string.Empty;

    public string DefaultDarkLogoPath
    {
        get => _main.Settings.DefaultDarkLogoPath;
        set
        {
            var normalized = (value ?? string.Empty).Trim();
            if (_main.Settings.DefaultDarkLogoPath == normalized)
            {
                return;
            }

            _main.Settings.DefaultDarkLogoPath = normalized;
            _main.Settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasDefaultDarkLogo));
            OnPropertyChanged(nameof(HasDefaultDarkLogoPreview));
            OnPropertyChanged(nameof(HasDefaultDarkLogoProblem));
            OnPropertyChanged(nameof(DefaultDarkLogoStamp));
            OnPropertyChanged(nameof(DefaultDarkLogoTitle));
            OnPropertyChanged(nameof(DefaultDarkLogoSubtitle));
            OnPropertyChanged(nameof(DefaultDarkLogoBrowseLabel));
        }
    }

    public bool HasDefaultDarkLogo => !string.IsNullOrWhiteSpace(DefaultDarkLogoPath);

    public bool HasDefaultDarkLogoProblem => HasDefaultDarkLogo && (!AppIcon.IsSupportedPath(DefaultDarkLogoPath) || !File.Exists(DefaultDarkLogoPath));

    public bool HasDefaultDarkLogoPreview => HasDefaultDarkLogo && !HasDefaultDarkLogoProblem;

    public long DefaultDarkLogoStamp => FileStamp(DefaultDarkLogoPath, HasDefaultDarkLogoPreview);

    public string DefaultDarkLogoTitle => HasDefaultDarkLogo ? Path.GetFileName(DefaultDarkLogoPath) : "Matches light default logo";

    public string DefaultDarkLogoSubtitle => HasDefaultDarkLogoProblem
        ? (!AppIcon.IsSupportedPath(DefaultDarkLogoPath) ? "Choose a PNG or JPG image." : $"File wasn't found at {DefaultDarkLogoPath}.")
        : HasDefaultDarkLogo
            ? "Shown in Dark mode dialogs for packages using the default logo."
            : "Optional alternate PNG or JPG for Dark mode dialogs.";

    public string DefaultDarkLogoBrowseLabel => HasDefaultDarkLogo ? "Change" : "Choose image";

    [RelayCommand]
    private async Task BrowseDefaultDarkLogoAsync()
    {
        var path = await _main.Dialogs.OpenFileAsync("Choose a default dark mode logo", FileTypes.Images);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (!AppIcon.IsSupportedPath(path) || !File.Exists(path))
        {
            _main.ShowToast("Choose an existing PNG or JPG image.");
            return;
        }

        DefaultDarkLogoPath = path;
    }

    [RelayCommand]
    private void ClearDefaultDarkLogo() => DefaultDarkLogoPath = string.Empty;

    public string DefaultTaskbarIconPath
    {
        get => _main.Settings.DefaultTaskbarIconPath;
        set
        {
            var normalized = (value ?? string.Empty).Trim();
            if (_main.Settings.DefaultTaskbarIconPath == normalized)
            {
                return;
            }

            _main.Settings.DefaultTaskbarIconPath = normalized;
            _main.Settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasDefaultTaskbarIcon));
            OnPropertyChanged(nameof(HasDefaultTaskbarIconPreview));
            OnPropertyChanged(nameof(HasDefaultTaskbarIconProblem));
            OnPropertyChanged(nameof(DefaultTaskbarIconStamp));
            OnPropertyChanged(nameof(DefaultTaskbarIconTitle));
            OnPropertyChanged(nameof(DefaultTaskbarIconSubtitle));
            OnPropertyChanged(nameof(DefaultTaskbarIconBrowseLabel));
            OnPropertyChanged(nameof(ShowDefaultTaskbarIcon));
        }
    }

    public bool HasDefaultTaskbarIcon => !string.IsNullOrWhiteSpace(DefaultTaskbarIconPath);

    public bool ShowDefaultTaskbarIcon => (DefaultToolkit?.IsAtLeast(4, 2) ?? false) || HasDefaultTaskbarIcon;

    public bool HasDefaultTaskbarIconProblem => HasDefaultTaskbarIcon && (!AppIcon.IsSupportedTaskbarIconPath(DefaultTaskbarIconPath) || !File.Exists(DefaultTaskbarIconPath));

    public bool HasDefaultTaskbarIconPreview => HasDefaultTaskbarIcon && !HasDefaultTaskbarIconProblem;

    public long DefaultTaskbarIconStamp => FileStamp(DefaultTaskbarIconPath, HasDefaultTaskbarIconPreview);

    public string DefaultTaskbarIconTitle => HasDefaultTaskbarIcon ? Path.GetFileName(DefaultTaskbarIconPath) : "Toolkit default";

    public string DefaultTaskbarIconSubtitle => HasDefaultTaskbarIconProblem
        ? (!AppIcon.IsSupportedTaskbarIconPath(DefaultTaskbarIconPath) ? "Choose a PNG, JPG or ICO image." : $"File wasn't found at {DefaultTaskbarIconPath}.")
        : HasDefaultTaskbarIcon
            ? "Used for the Windows taskbar & tray icon on PSADT 4.2+ packages."
            : "Optional PNG, JPG or ICO for taskbar & system tray icons (PSADT 4.2+).";

    public string DefaultTaskbarIconBrowseLabel => HasDefaultTaskbarIcon ? "Change" : "Choose icon";

    [RelayCommand]
    private async Task BrowseDefaultTaskbarIconAsync()
    {
        var path = await _main.Dialogs.OpenFileAsync("Choose a default taskbar icon", FileTypes.TaskbarIcons);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (!AppIcon.IsSupportedTaskbarIconPath(path) || !File.Exists(path))
        {
            _main.ShowToast("Choose an existing PNG, JPG or ICO image.");
            return;
        }

        DefaultTaskbarIconPath = path;
    }

    [RelayCommand]
    private void ClearDefaultTaskbarIcon() => DefaultTaskbarIconPath = string.Empty;

    private static long FileStamp(string path, bool valid)
    {
        if (!valid)
        {
            return 0;
        }

        try
        {
            var info = new FileInfo(path);
            return unchecked((info.LastWriteTimeUtc.Ticks * 397L) ^ info.Length);
        }
        catch
        {
            return 0;
        }
    }

    public IReadOnlyList<ChoiceItem> DefaultPresets { get; } = ExperiencePresets.All
        .Select(p => new ChoiceItem(p.ToString(), ExperiencePresets.Title(p)))
        .ToList();

    public ChoiceItem SelectedDefaultPreset
    {
        get
        {
            var saved = _main.Settings.DefaultExperiencePreset;
            return DefaultPresets.FirstOrDefault(p => string.Equals(p.Value, saved, StringComparison.OrdinalIgnoreCase))
                ?? DefaultPresets.First(p => p.Value == ExperiencePresets.Default.ToString());
        }
        set
        {
            if (value is null || string.Equals(_main.Settings.DefaultExperiencePreset, value.Value, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _main.Settings.DefaultExperiencePreset = value.Value;
            _main.Settings.Save();
            OnPropertyChanged();
        }
    }

    public IReadOnlyList<ChoiceItem> DefaultLanguages { get; } = ToolkitOptions.Languages
        .Select(l => new ChoiceItem(l, l.Length == 0 ? "Match Windows" : CultureName(l)))
        .ToList();

    public ChoiceItem SelectedDefaultLanguage
    {
        get => DefaultLanguages.FirstOrDefault(l => string.Equals(l.Value, _main.Settings.DefaultLanguage, StringComparison.OrdinalIgnoreCase))
            ?? DefaultLanguages[0];
        set
        {
            if (value is null || string.Equals(_main.Settings.DefaultLanguage, value.Value, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _main.Settings.DefaultLanguage = value.Value;
            _main.Settings.Save();
            OnPropertyChanged();
        }
    }

    public string DefaultAccentColor
    {
        get => ExperiencePageViewModel.ToHex(_main.Settings.DefaultAccentColor);
        set
        {
            var text = (value ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                _main.Settings.DefaultAccentColor = string.Empty;
            }
            else if (ColorText.TryParse(text, out var a, out var r, out var g, out var b))
            {
                _main.Settings.DefaultAccentColor = $"0x{a:X2}{r:X2}{g:X2}{b:X2}";
            }
            else
            {
                _main.ShowToast($"'{text}' isn't a valid colour. Use #RRGGBB, 0xAARRGGBB or a colour name.");
                OnPropertyChanged();
                return;
            }

            _main.Settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(DefaultAccentSwatch));
            OnPropertyChanged(nameof(DefaultDarkAccentSwatch));
        }
    }

    public string DefaultAccentSwatch => ColorText.ToRgbHex(DefaultAccentColor, ExperiencePageViewModel.DefaultAccent);

    public string DefaultDarkAccentColor
    {
        get => ExperiencePageViewModel.ToHex(_main.Settings.DefaultAccentColorDark);
        set
        {
            var text = (value ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                _main.Settings.DefaultAccentColorDark = string.Empty;
            }
            else if (ColorText.TryParse(text, out var a, out var r, out var g, out var b))
            {
                _main.Settings.DefaultAccentColorDark = $"0x{a:X2}{r:X2}{g:X2}{b:X2}";
            }
            else
            {
                _main.ShowToast($"'{text}' isn't a valid colour. Use #RRGGBB, 0xAARRGGBB or a colour name.");
                OnPropertyChanged();
                return;
            }

            _main.Settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(DefaultDarkAccentSwatch));
            OnPropertyChanged(nameof(HasDefaultDarkAccent));
            OnPropertyChanged(nameof(ShowDefaultDarkAccent));
        }
    }

    public string DefaultDarkAccentSwatch => ColorText.ToRgbHex(DefaultDarkAccentColor, DefaultAccentSwatch);

    public bool HasDefaultDarkAccent => !string.IsNullOrWhiteSpace(_main.Settings.DefaultAccentColorDark);

    public bool ShowDefaultDarkAccent => (DefaultToolkit?.IsAtLeast(4, 2) ?? false) || HasDefaultDarkAccent;

    public IReadOnlyList<string> AccentSwatches { get; } = ["#0078D4", "#1E6B5A", "#4A4FB5", "#A4262C", "#CA5010", "#5C2E91", "#038387", "#393939"];

    [RelayCommand]
    private void UseDefaultAccentSwatch(string hex) => DefaultAccentColor = hex;

    [RelayCommand]
    private void ClearDefaultDarkAccent() => DefaultDarkAccentColor = string.Empty;

    public string DefaultLogPath
    {
        get => _main.Settings.DefaultLogPath;
        set
        {
            var normalized = (value ?? string.Empty).Trim();
            if (_main.Settings.DefaultLogPath == normalized)
            {
                return;
            }

            _main.Settings.DefaultLogPath = normalized;
            _main.Settings.Save();
            OnPropertyChanged();
        }
    }

    public IReadOnlyList<ChoiceItem> DefaultLogLayouts { get; } =
    [
        new("Flat", "Single folder (default)"),
        new("Subfolder", "Subfolder per app"),
        new("Hierarchy", "Publisher\\App\\Version folders"),
    ];

    public ChoiceItem SelectedDefaultLogLayout
    {
        get => DefaultLogLayouts.FirstOrDefault(l => string.Equals(l.Value, _main.Settings.DefaultLogLayout, StringComparison.OrdinalIgnoreCase))
            ?? DefaultLogLayouts[0];
        set
        {
            if (value is null || string.Equals(_main.Settings.DefaultLogLayout, value.Value, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _main.Settings.DefaultLogLayout = value.Value;
            _main.Settings.Save();
            OnPropertyChanged();
        }
    }

    public IReadOnlyList<ChoiceItem> DefaultLogStyles { get; } =
    [
        new(string.Empty, "CMTrace (toolkit default)"),
        new("Legacy", "Legacy plain text"),
    ];

    public ChoiceItem SelectedDefaultLogStyle
    {
        get => string.Equals(_main.Settings.DefaultLogStyle, "Legacy", StringComparison.OrdinalIgnoreCase)
            ? DefaultLogStyles[1]
            : DefaultLogStyles[0];
        set
        {
            if (value is null || string.Equals(_main.Settings.DefaultLogStyle, value.Value, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _main.Settings.DefaultLogStyle = value.Value;
            _main.Settings.Save();
            OnPropertyChanged();
        }
    }

    public IReadOnlyList<ChoiceItem> DefaultFileCopyModes { get; } =
    [
        new(string.Empty, "Native (toolkit default)"),
        new("Robocopy", "Robocopy"),
    ];

    public ChoiceItem SelectedDefaultFileCopyMode
    {
        get => string.Equals(_main.Settings.DefaultFileCopyMode, "Robocopy", StringComparison.OrdinalIgnoreCase)
            ? DefaultFileCopyModes[1]
            : DefaultFileCopyModes[0];
        set
        {
            if (value is null || string.Equals(_main.Settings.DefaultFileCopyMode, value.Value, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _main.Settings.DefaultFileCopyMode = value.Value;
            _main.Settings.Save();
            OnPropertyChanged();
        }
    }

    public bool DefaultCompressLogs
    {
        get => _main.Settings.DefaultCompressLogs;
        set
        {
            if (_main.Settings.DefaultCompressLogs == value)
            {
                return;
            }

            _main.Settings.DefaultCompressLogs = value;
            _main.Settings.Save();
            OnPropertyChanged();
        }
    }

    public bool DefaultLogDebugMessage
    {
        get => _main.Settings.DefaultLogDebugMessage;
        set
        {
            if (_main.Settings.DefaultLogDebugMessage == value)
            {
                return;
            }

            _main.Settings.DefaultLogDebugMessage = value;
            _main.Settings.Save();
            OnPropertyChanged();
        }
    }

    public bool DefaultBalloonNotifications
    {
        get => _main.Settings.DefaultBalloonNotifications;
        set
        {
            if (_main.Settings.DefaultBalloonNotifications == value)
            {
                return;
            }

            _main.Settings.DefaultBalloonNotifications = value;
            _main.Settings.Save();
            OnPropertyChanged();
        }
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

    public ObservableCollection<ToolkitRowViewModel> Toolkits { get; } = [];

    public bool HasToolkits => Toolkits.Count > 0;

    public ToolkitInfo? DefaultToolkit => Toolkits.FirstOrDefault(t => t.IsDefault)?.Toolkit;

    public string LibraryFolder => _main.Toolkits.Root;

    public ObservableCollection<ToolkitRelease> Releases { get; } = [];

    public bool HasReleases => Releases.Count > 0;

    public bool IncludePrereleases
    {
        get => _main.Settings.IncludePrereleaseToolkits;
        set
        {
            if (_main.Settings.IncludePrereleaseToolkits == value)
            {
                return;
            }

            _main.Settings.IncludePrereleaseToolkits = value;
            _main.Settings.Save();
            OnPropertyChanged();
            ApplyReleaseFilter();
        }
    }

    public string IncludePrereleasesLabel
    {
        get
        {
            var preCount = _allReleases.Count(r => r.IsPrerelease);
            if (preCount > 0 && !IncludePrereleases)
            {
                return $"Include release candidates and pre-releases ({preCount} available)";
            }

            return "Include release candidates and pre-releases";
        }
    }

    [ObservableProperty] public partial bool IsBusy { get; set; }

    [ObservableProperty] public partial double DownloadProgress { get; set; }

    [ObservableProperty] public partial string LibraryMessage { get; set; } = string.Empty;

    public bool HasLibraryMessage => LibraryMessage.Length > 0;

    public bool IsDownloadDeterminate => IsBusy && DownloadProgress > 0;

    public bool IsDownloadIndeterminate => IsBusy && DownloadProgress <= 0;

    // ------------------------------------------------------------------ about

    public IReadOnlyList<AboutLink> Guides { get; } = AboutLink.Guides;

    public IReadOnlyList<AboutLink> ProjectLinks { get; } = AboutLink.Project;

    public IReadOnlyList<AboutLink> Notices { get; } = AboutLink.Notices;

    public string AppVersion => typeof(SettingsPageViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "1.0";

    /// <summary>Claims the shared toolkit library busy lock so Settings and Build/Start downloads cannot race.</summary>
    public bool TryEnterBusy()
    {
        if (IsBusy)
        {
            return false;
        }

        IsBusy = true;
        return true;
    }

    /// <summary>Releases the shared toolkit library busy lock.</summary>
    public void ExitBusy() => IsBusy = false;

    partial void OnIsBusyChanged(bool value)
    {
        ImportZipCommand.NotifyCanExecuteChanged();
        ImportFolderCommand.NotifyCanExecuteChanged();
        CheckReleasesCommand.NotifyCanExecuteChanged();
        DownloadCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(IsDownloadDeterminate));
        OnPropertyChanged(nameof(IsDownloadIndeterminate));
    }

    partial void OnDownloadProgressChanged(double value)
    {
        OnPropertyChanged(nameof(IsDownloadDeterminate));
        OnPropertyChanged(nameof(IsDownloadIndeterminate));
    }

    partial void OnLibraryMessageChanged(string value) => OnPropertyChanged(nameof(HasLibraryMessage));

    private bool CanManageToolkits() => !IsBusy;

    public static void ApplyTheme(string theme) => UiPlatform.Current.ApplyTheme(theme);

    public override void OnShown()
    {
        RefreshToolkits();
        RefreshExtensions();
        RefreshDefaultLogos();
        Templates.Refresh();
    }

    public override void OnHidden() => SelectedTab = SettingsTab.About;

    public void RefreshDefaultLogos()
    {
        OnPropertyChanged(nameof(HasDefaultLogo));
        OnPropertyChanged(nameof(HasDefaultLogoPreview));
        OnPropertyChanged(nameof(HasDefaultLogoProblem));
        OnPropertyChanged(nameof(DefaultLogoStamp));
        OnPropertyChanged(nameof(DefaultLogoTitle));
        OnPropertyChanged(nameof(DefaultLogoSubtitle));
        OnPropertyChanged(nameof(DefaultLogoBrowseLabel));
        OnPropertyChanged(nameof(HasDefaultDarkLogo));
        OnPropertyChanged(nameof(HasDefaultDarkLogoPreview));
        OnPropertyChanged(nameof(HasDefaultDarkLogoProblem));
        OnPropertyChanged(nameof(DefaultDarkLogoStamp));
        OnPropertyChanged(nameof(DefaultDarkLogoTitle));
        OnPropertyChanged(nameof(DefaultDarkLogoSubtitle));
        OnPropertyChanged(nameof(DefaultDarkLogoBrowseLabel));
        OnPropertyChanged(nameof(HasDefaultTaskbarIcon));
        OnPropertyChanged(nameof(HasDefaultTaskbarIconPreview));
        OnPropertyChanged(nameof(HasDefaultTaskbarIconProblem));
        OnPropertyChanged(nameof(DefaultTaskbarIconStamp));
        OnPropertyChanged(nameof(DefaultTaskbarIconTitle));
        OnPropertyChanged(nameof(DefaultTaskbarIconSubtitle));
        OnPropertyChanged(nameof(DefaultTaskbarIconBrowseLabel));
        OnPropertyChanged(nameof(ShowDefaultTaskbarIcon));
    }

    // ------------------------------------------------------------------ PSADT Extensions library

    public ObservableCollection<ExtensionRowViewModel> Extensions { get; } = [];

    public bool HasExtensions => Extensions.Count > 0;

    public string ExtensionsFolder => _main.Extensions.Root;

    [ObservableProperty] public partial string ExtensionMessage { get; set; } = string.Empty;

    public bool HasExtensionMessage => ExtensionMessage.Length > 0;

    partial void OnExtensionMessageChanged(string value) => OnPropertyChanged(nameof(HasExtensionMessage));

    public void RefreshExtensions()
    {
        Extensions.Clear();
        IReadOnlyList<ExtensionInfo> listed;
        try
        {
            listed = _main.Extensions.List();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            listed = [];
        }

        var defaults = _main.Settings.DefaultExtensions;
        foreach (var ext in listed)
        {
            var include = defaults.Any(d => string.Equals(d, ext.Name, StringComparison.OrdinalIgnoreCase));
            Extensions.Add(new ExtensionRowViewModel(ext, this, include));
        }

        OnPropertyChanged(nameof(HasExtensions));
    }

    internal void SetExtensionDefault(ExtensionRowViewModel row, bool includeByDefault)
    {
        var defaults = _main.Settings.DefaultExtensions;
        defaults.RemoveAll(d => string.Equals(d, row.Name, StringComparison.OrdinalIgnoreCase));
        if (includeByDefault)
        {
            defaults.Add(row.Name);
        }

        _main.Settings.Save();
    }

    internal async Task RemoveExtensionAsync(ExtensionRowViewModel row)
    {
        var answer = await _main.Dialogs.AskAsync($"Remove {row.Name}?", "Packages that already reference this extension will need it re-added or removed under Overview → Extensions.", "Remove", "Cancel");
        if (answer != 0)
        {
            return;
        }

        try
        {
            _main.Extensions.Remove(row.Name);
            _main.Settings.DefaultExtensions.RemoveAll(d => string.Equals(d, row.Name, StringComparison.OrdinalIgnoreCase));
            _main.Settings.Save();
            ExtensionMessage = string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ExtensionMessage = $"Couldn't remove {row.Name}: {ex.Message}";
        }

        RefreshExtensions();
    }

    [RelayCommand]
    private async Task ImportExtensionFolder()
    {
        var path = await _main.Dialogs.PickFolderAsync("Choose a PSAppDeployToolkit.<Name> extension folder");
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        ExtensionMessage = string.Empty;
        try
        {
            var info = await Task.Run(() => _main.Extensions.ImportFolder(path));
            RefreshExtensions();
            _main.ShowToast($"Added extension {info.Name}.");
        }
        catch (Exception ex)
        {
            ExtensionMessage = ex.Message;
        }
    }

    // ------------------------------------------------------------------ automatic Intune updates

    /// <summary>Builds and exports may update a published removal remediation in Intune. Off unless someone turns it on.</summary>
    public bool UpdateIntuneAutomatically => _main.Settings.UpdateIntuneAutomatically;

    /// <summary>Turns automatic updates off at once, or on after a warning about what they do.</summary>
    public async Task SetUpdateIntuneAutomaticallyAsync(bool on)
    {
        if (UpdateIntuneAutomatically == on)
        {
            return;
        }

        if (on)
        {
            var answer = await _main.Dialogs.AskAsync("Update Intune automatically?",
                "Once it's on, every build or export that changes the scripts of a removal remediation you've published updates it in Intune without asking. "
                + "It keeps its assignments, so assigned devices run the new scripts at their next check. A mistake in the scripts can remove apps from those devices.\n\n"
                + "This applies to every project.",
                "Turn on", "Cancel");
            if (answer != 0)
            {
                return;
            }
        }

        _main.Settings.UpdateIntuneAutomatically = on;
        _main.Settings.Save();
        OnPropertyChanged(nameof(UpdateIntuneAutomatically));
    }

    // ------------------------------------------------------------------ central folders

    /// <summary>Saves new projects here automatically without asking. Empty asks where to save each time.</summary>
    public string ProjectsFolder
    {
        get => _main.Settings.ProjectsFolder ?? string.Empty;
        set
        {
            var normalized = (value ?? string.Empty).Trim();
            if ((_main.Settings.ProjectsFolder ?? string.Empty) == normalized)
            {
                return;
            }

            _main.Settings.ProjectsFolder = normalized;
            _main.Settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasProjectsFolder));
            OpenProjectsFolderCommand.NotifyCanExecuteChanged();
        }
    }

    public bool HasProjectsFolder => _main.Settings.ProjectsRoot is not null;

    [RelayCommand]
    private async Task BrowseProjectsFolder()
    {
        var folder = await _main.Dialogs.PickFolderAsync("Choose where to save Packwright projects");
        if (!string.IsNullOrWhiteSpace(folder))
        {
            ProjectsFolder = folder;
        }
    }

    [RelayCommand]
    private void UseDefaultProjectsFolder() => ProjectsFolder = AppSettings.DefaultProjectsFolder;

    [RelayCommand(CanExecute = nameof(HasProjectsFolder))]
    private void OpenProjectsFolder()
    {
        if (_main.Settings.ProjectsRoot is not { } root)
        {
            return;
        }

        if (!Path.IsPathFullyQualified(root))
        {
            _main.ShowToast("Enter a full path for the projects folder.");
            return;
        }

        try
        {
            Directory.CreateDirectory(root);
            Shell.OpenFolder(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _main.ShowToast($"Couldn't open the projects folder: {ex.Message}");
        }
    }

    /// <summary>Default folder for package build outputs, one subfolder per project. Empty keeps outputs beside each project.</summary>
    public string OutputsFolder
    {
        get => _main.Settings.OutputsFolder ?? string.Empty;
        set
        {
            var normalized = (value ?? string.Empty).Trim();
            if ((_main.Settings.OutputsFolder ?? string.Empty) == normalized)
            {
                return;
            }

            _main.Settings.OutputsFolder = normalized;
            _main.Settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasOutputsFolder));
            OpenOutputsFolderCommand.NotifyCanExecuteChanged();
        }
    }

    public bool HasOutputsFolder => _main.Settings.OutputsRoot is not null;

    [RelayCommand]
    private async Task BrowseOutputsFolder()
    {
        var folder = await _main.Dialogs.PickFolderAsync("Choose where to put package build outputs");
        if (!string.IsNullOrWhiteSpace(folder))
        {
            OutputsFolder = folder;
        }
    }

    [RelayCommand]
    private void UseDefaultOutputsFolder() => OutputsFolder = AppSettings.DefaultOutputsFolder;

    [RelayCommand(CanExecute = nameof(HasOutputsFolder))]
    private void OpenOutputsFolder()
    {
        if (_main.Settings.OutputsRoot is not { } root)
        {
            return;
        }

        if (!Path.IsPathFullyQualified(root))
        {
            _main.ShowToast("Enter a full path for the outputs folder.");
            return;
        }

        try
        {
            Directory.CreateDirectory(root);
            Shell.OpenFolder(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _main.ShowToast($"Couldn't open the outputs folder: {ex.Message}");
        }
    }

    /// <summary>Keeps the latest removal remediation of every app here, one folder per app. Empty keeps none.</summary>
    public string RemediationsFolder
    {
        get => _main.Settings.RemediationsFolder ?? string.Empty;
        set
        {
            var normalized = (value ?? string.Empty).Trim();
            if ((_main.Settings.RemediationsFolder ?? string.Empty) == normalized)
            {
                return;
            }

            _main.Settings.RemediationsFolder = normalized;
            _main.Settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(KeepsRemediationCopies));
            OpenRemediationsFolderCommand.NotifyCanExecuteChanged();
        }
    }

    public bool KeepsRemediationCopies => _main.Settings.RemediationsRoot is not null;

    [RelayCommand]
    private async Task BrowseRemediationsFolder()
    {
        var folder = await _main.Dialogs.PickFolderAsync("Choose where to keep the removal remediations");
        if (!string.IsNullOrWhiteSpace(folder))
        {
            RemediationsFolder = folder;
        }
    }

    [RelayCommand]
    private void UseDefaultRemediationsFolder() => RemediationsFolder = AppSettings.DefaultRemediationsFolder;

    [RelayCommand(CanExecute = nameof(KeepsRemediationCopies))]
    private void OpenRemediationsFolder()
    {
        if (_main.Settings.RemediationsRoot is not { } root)
        {
            return;
        }

        if (!Path.IsPathFullyQualified(root))
        {
            _main.ShowToast("Enter a full path for the remediations folder.");
            return;
        }

        try
        {
            Directory.CreateDirectory(root);
            Shell.OpenFolder(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _main.ShowToast($"Couldn't open the remediations folder: {ex.Message}");
        }
    }

    [RelayCommand]
    private void OpenExtensionsFolder()
    {
        try
        {
            Directory.CreateDirectory(ExtensionsFolder);
            Shell.OpenFolder(ExtensionsFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ExtensionMessage = $"Couldn't open the extensions folder: {ex.Message}";
        }
    }

    /// <summary>Downloads the newest stable toolkit release and adds it to the library.</summary>
    public async Task<ToolkitInfo> DownloadLatestAsync(IProgress<double>? progress = null)
    {
        var releases = await ToolkitLibrary.GetReleasesAsync(Http);
        var release = releases.FirstOrDefault(r => !r.IsPrerelease)
            ?? throw new InvalidOperationException("GitHub lists no stable toolkit release with a v4 template.");
        var info = await _main.Toolkits.DownloadAsync(Http, release, progress);
        RefreshToolkits();
        return info;
    }

    internal void RefreshToolkits()
    {
        Toolkits.Clear();
        IReadOnlyList<ToolkitInfo> listed;
        try
        {
            listed = _main.Toolkits.List();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            listed = [];
        }

        foreach (var toolkit in listed)
        {
            Toolkits.Add(new ToolkitRowViewModel(toolkit, this, toolkit.Version == _main.Settings.DefaultToolkitVersion));
        }

        if (HasToolkits && DefaultToolkit is null)
        {
            (Toolkits.FirstOrDefault(t => !t.Toolkit.IsPrerelease) ?? Toolkits[0]).IsDefault = true;
        }

        OnPropertyChanged(nameof(HasToolkits));
        OnPropertyChanged(nameof(DefaultToolkit));
        OnPropertyChanged(nameof(ShowDefaultDarkAccent));
        OnPropertyChanged(nameof(ShowDefaultTaskbarIcon));
    }

    internal void MakeDefault(ToolkitRowViewModel row)
    {
        _main.Settings.DefaultToolkitVersion = row.Toolkit.Version;
        _main.Settings.Save();
        foreach (var t in Toolkits)
        {
            t.IsDefault = t == row;
        }

        OnPropertyChanged(nameof(DefaultToolkit));
        OnPropertyChanged(nameof(ShowDefaultDarkAccent));
        OnPropertyChanged(nameof(ShowDefaultTaskbarIcon));
    }

    internal async Task RemoveAsync(ToolkitRowViewModel row)
    {
        if (!TryEnterBusy())
        {
            return;
        }

        try
        {
            var answer = await _main.Dialogs.AskAsync($"Remove PSAppDeployToolkit {row.Toolkit.Display}?", "Future builds will use the default version from the remaining toolkits.", "Remove", "Cancel");
            if (answer != 0)
            {
                return;
            }

            try
            {
                _main.Toolkits.Remove(row.Toolkit);
                LibraryMessage = string.Empty;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LibraryMessage = $"Couldn't remove PSAppDeployToolkit {row.Toolkit.Display}: {ex.Message}";
            }

            RefreshToolkits();
        }
        finally
        {
            ExitBusy();
        }
    }

    [RelayCommand(CanExecute = nameof(CanManageToolkits))]
    private async Task ImportZip()
    {
        var path = await _main.Dialogs.OpenFileAsync("Choose a PSAppDeployToolkit v4 template archive", FileTypes.ToolkitArchives);
        if (path is not null)
        {
            await ImportAsync(path);
        }
    }

    [RelayCommand(CanExecute = nameof(CanManageToolkits))]
    private async Task ImportFolder()
    {
        var path = await _main.Dialogs.PickFolderAsync("Choose a folder made with New-ADTTemplate");
        if (path is not null)
        {
            await ImportAsync(path);
        }
    }

    private async Task ImportAsync(string path)
    {
        if (!TryEnterBusy())
        {
            return;
        }

        LibraryMessage = string.Empty;
        try
        {
            var info = await Task.Run(() => _main.Toolkits.Import(path));
            RefreshToolkits();
            _main.ShowToast($"Added PSAppDeployToolkit {info.Display}.");
        }
        catch (Exception ex)
        {
            LibraryMessage = ex.Message;
        }
        finally
        {
            ExitBusy();
        }
    }

    [RelayCommand(CanExecute = nameof(CanManageToolkits))]
    private async Task CheckReleases()
    {
        if (!TryEnterBusy())
        {
            return;
        }

        LibraryMessage = string.Empty;
        try
        {
            var releases = await ToolkitLibrary.GetReleasesAsync(Http);
            SetAvailableReleases(releases);
            if (_allReleases.Count == 0)
            {
                LibraryMessage = "No releases with a v4 template were found.";
            }
            else if (Releases.Count == 0)
            {
                LibraryMessage = "Only pre-release versions were found. Turn on pre-releases to show them.";
            }
        }
        catch (Exception ex)
        {
            LibraryMessage = $"GitHub couldn't be reached ({ex.Message}). Download a PSAppDeployToolkit v4 template archive (.zip or .7z) from the toolkit's releases page and add it from a file.";
        }
        finally
        {
            ExitBusy();
        }
    }

    internal void SetAvailableReleases(IReadOnlyList<ToolkitRelease> releases)
    {
        _allReleases = releases;
        ApplyReleaseFilter();
    }

    private void ApplyReleaseFilter()
    {
        Releases.Clear();
        foreach (var release in _allReleases.Where(r => IncludePrereleases || !r.IsPrerelease).Take(8))
        {
            Releases.Add(release);
        }

        OnPropertyChanged(nameof(HasReleases));
        OnPropertyChanged(nameof(IncludePrereleasesLabel));
    }

    [RelayCommand(CanExecute = nameof(CanManageToolkits))]
    private async Task Download(ToolkitRelease? release)
    {
        if (release is null || !TryEnterBusy())
        {
            return;
        }

        LibraryMessage = string.Empty;
        DownloadProgress = 0;
        var active = true;
        try
        {
            var progress = new UiProgress<double>(p =>
            {
                if (active && IsBusy)
                {
                    DownloadProgress = Math.Clamp(p * 100, 0, 100);
                }
            });
            var info = await _main.Toolkits.DownloadAsync(Http, release, progress);
            active = false;
            RefreshToolkits();
            _main.ShowToast($"Added PSAppDeployToolkit {info.Display}.");
        }
        catch (Exception ex)
        {
            active = false;
            LibraryMessage = $"The download failed: {ex.Message}";
        }
        finally
        {
            active = false;
            DownloadProgress = 0;
            ExitBusy();
        }
    }

    [RelayCommand]
    private void OpenLibrary()
    {
        try
        {
            Directory.CreateDirectory(LibraryFolder);
            Shell.OpenFolder(LibraryFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            LibraryMessage = $"Couldn't open the library folder: {ex.Message}";
        }
    }
}

public sealed partial class ToolkitRowViewModel(ToolkitInfo toolkit, SettingsPageViewModel owner, bool isDefault) : ObservableObject
{
    public ToolkitInfo Toolkit { get; } = toolkit;

    [ObservableProperty] public partial bool IsDefault { get; set; } = isDefault;

    public string Version => Toolkit.Version;

    public string MakeDefaultLabel => $"Make {Version} the default";

    public bool IsPrerelease => Toolkit.IsPrerelease;

    public string Folder => Toolkit.Path;

    [RelayCommand]
    private void MakeDefault() => owner.MakeDefault(this);

    [RelayCommand]
    private async Task Remove() => await owner.RemoveAsync(this);

    [RelayCommand]
    private void Open() => Shell.OpenFolder(Toolkit.Path);
}

public sealed partial class ExtensionRowViewModel(ExtensionInfo extension, SettingsPageViewModel owner, bool includeByDefault) : ObservableObject
{
    private bool _includeByDefault = includeByDefault;

    public ExtensionInfo Extension { get; } = extension;

    public string Name => Extension.Name;

    public string Description => string.IsNullOrWhiteSpace(Extension.Description) ? Extension.Path : Extension.Description;

    public bool IncludeByDefault
    {
        get => _includeByDefault;
        set
        {
            if (_includeByDefault == value)
            {
                return;
            }

            _includeByDefault = value;
            OnPropertyChanged();
            owner.SetExtensionDefault(this, value);
        }
    }

    [RelayCommand]
    private void Open() => Shell.OpenFolder(Extension.Path);

    [RelayCommand]
    private async Task Remove() => await owner.RemoveExtensionAsync(this);
}
