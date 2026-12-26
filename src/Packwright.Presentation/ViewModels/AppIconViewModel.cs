using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core.Analysis;
using Packwright.Core.Models;

namespace Packwright.App.ViewModels;

/// <summary>The single app icon for a project, shared by toolkit dialogs and Company Portal.</summary>
public sealed partial class AppIconViewModel : ObservableObject, IDisposable
{
    private readonly MainWindowViewModel _main;
    private readonly ProjectSession _session;
    private bool _hasRefreshed;
    private string _lastRaw = string.Empty;
    private string _lastFullPath = string.Empty;
    private bool _lastInvalid;
    private bool _lastMissing;
    private long _lastStamp;

    public AppIconViewModel(MainWindowViewModel main, ProjectSession session)
    {
        _main = main;
        _session = session;
        _session.Project.App.PropertyChanged += OnAppPropertyChanged;
        Refresh();
    }

    public void Dispose() => _session.Project.App.PropertyChanged -= OnAppPropertyChanged;

    private void OnAppPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppInfo.IconPath) or nameof(AppInfo.InstallerIcon))
        {
            Refresh();
        }
    }

    [ObservableProperty] public partial bool HasIcon { get; private set; }

    [ObservableProperty] public partial bool HasEffectiveIcon { get; private set; }

    [ObservableProperty] public partial bool IsUsingDefaultLogo { get; private set; }

    /// <summary>True when the icon in use is the one Packwright found in the installer.</summary>
    [ObservableProperty] public partial bool IsFromInstaller { get; private set; }

    /// <summary>True when the package has an installer to take the icon from, and doesn't use that icon now.</summary>
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(UseInstallerIconCommand))]
    public partial bool CanUseInstallerIcon { get; private set; }

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(UseInstallerIconCommand)), NotifyPropertyChangedFor(nameof(InstallerIconLabel))]
    public partial bool IsReadingInstaller { get; private set; }

    public string InstallerIconLabel => IsReadingInstaller ? "Reading the installer…" : "Use installer's icon";

    [ObservableProperty] public partial bool IsMissing { get; private set; }

    [ObservableProperty] public partial bool HasProblem { get; private set; }

    [ObservableProperty] public partial bool HasPreview { get; private set; }

    [ObservableProperty] public partial string PreviewPath { get; private set; } = string.Empty;

    [ObservableProperty] public partial long PreviewStamp { get; private set; }

    [ObservableProperty] public partial string FileName { get; private set; } = string.Empty;

    [ObservableProperty] public partial string FullPath { get; private set; } = string.Empty;

    [ObservableProperty] public partial string BrowseLabel { get; private set; } = "Choose image";

    [ObservableProperty] public partial string StatusText { get; private set; } = "No icon set";

    [ObservableProperty] public partial string GuidanceText { get; private set; } = string.Empty;

    [ObservableProperty] public partial string DialogSummaryText { get; private set; } = string.Empty;

    [ObservableProperty] public partial string DialogTitleText { get; private set; } = string.Empty;

    [ObservableProperty] public partial string ProblemText { get; private set; } = string.Empty;

    [ObservableProperty] public partial string Tooltip { get; private set; } = string.Empty;

    [ObservableProperty] public partial string SummaryTooltip { get; private set; } = string.Empty;

    public void Refresh()
    {
        var fromInstaller = _session.Project.App.UsesInstallerIcon;
        var canUseInstaller = !fromInstaller && InstallerFile is not null;
        CanUseInstallerIcon = canUseInstaller;

        var ownRaw = fromInstaller ? AppIcon.FileFor(_session.Project.App.InstallerIcon!) : _session.Project.App.IconPath.Trim();
        var defaultRaw = (_main.Settings.DefaultLogoPath ?? string.Empty).Trim();
        var hasOwnIcon = fromInstaller || ownRaw.Length > 0;
        var usingDefault = !hasOwnIcon && defaultRaw.Length > 0;
        var raw = hasOwnIcon ? ownRaw : defaultRaw;
        var hasEffective = hasOwnIcon || usingDefault;
        var fullPath = hasOwnIcon ? _session.Project.ResolvePath(ownRaw) : defaultRaw;
        var fileName = fromInstaller ? InstallerIconText : hasEffective ? Path.GetFileName(raw) : string.Empty;

        // The project holds the installer's icon, so that one can't go missing. Only its preview can.
        var invalidFormat = hasEffective && !fromInstaller && !AppIcon.IsSupportedPath(fullPath);
        var missing = hasEffective && !fromInstaller && !invalidFormat && !File.Exists(fullPath);
        var hasProblem = invalidFormat || missing;
        var hasPreview = hasEffective && !hasProblem && fullPath.Length > 0;

        long stamp = 0;
        if (hasPreview)
        {
            try
            {
                var info = new FileInfo(fullPath);
                stamp = unchecked((info.LastWriteTimeUtc.Ticks * 397L) ^ info.Length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                missing = true;
                hasProblem = true;
                hasPreview = false;
            }
        }

        var cacheKey = (fromInstaller ? "installer:" : hasOwnIcon ? "own:" : canUseInstaller ? "def, or installer:" : "def:") + raw;
        if (_hasRefreshed
            && string.Equals(cacheKey, _lastRaw, StringComparison.Ordinal)
            && string.Equals(fullPath, _lastFullPath, StringComparison.Ordinal)
            && invalidFormat == _lastInvalid
            && missing == _lastMissing
            && stamp == _lastStamp)
        {
            return;
        }

        _hasRefreshed = true;
        _lastRaw = cacheKey;
        _lastFullPath = fullPath;
        _lastInvalid = invalidFormat;
        _lastMissing = missing;
        _lastStamp = stamp;

        HasIcon = hasOwnIcon;
        IsFromInstaller = fromInstaller;
        HasEffectiveIcon = hasEffective;
        IsUsingDefaultLogo = usingDefault && !hasProblem;
        IsMissing = missing;
        HasProblem = hasProblem;
        HasPreview = hasPreview;
        PreviewPath = hasPreview ? fullPath : string.Empty;
        PreviewStamp = stamp;
        FileName = fileName;
        FullPath = fromInstaller ? string.Empty : fullPath;
        BrowseLabel = hasOwnIcon ? "Change" : "Choose image";
        StatusText = hasOwnIcon
            ? fileName
            : usingDefault
                ? $"{fileName} (default logo)"
                : "No icon set";
        GuidanceText = hasOwnIcon
            ? "Used in installer dialogs and Company Portal. Drop a PNG or JPG here to replace it."
            : usingDefault
                ? "Using the central default logo from Settings. Drop or choose a PNG or JPG to override for this app."
                : canUseInstaller
                    ? "Used in installer dialogs and Company Portal. Drop a PNG or JPG here, or use the installer's icon."
                    : "Used in installer dialogs and Company Portal. Drop a PNG or JPG here, or set a central default logo in Settings.";
        ProblemText = invalidFormat
            ? (usingDefault ? "The default logo in Settings must be a PNG or JPG image." : "Choose a PNG or JPG image for the app icon.")
            : missing
                ? (usingDefault
                    ? $"Default logo {fileName} from Settings can't be found at {fullPath}. Update it in Settings or choose an icon for this app."
                    : $"{fileName} can't be found at {fullPath}. Choose another image or remove it.")
                : string.Empty;
        DialogTitleText = hasOwnIcon ? fileName : usingDefault ? $"{fileName} (default)" : "Toolkit logo";
        DialogSummaryText = hasPreview
            ? (usingDefault ? "Central default logo from Settings · Shared with Company Portal" : "Shared with Company Portal")
            : invalidFormat
                ? "Choose a PNG or JPG image"
                : missing
                    ? "Icon file wasn't found"
                    : "Set an icon here, on Overview, or a default logo in Settings";
        Tooltip = hasProblem
            ? ProblemText
            : hasPreview
                ? (usingDefault
                    ? $"{fileName} (default logo from Settings)\nUsed in installer dialogs and Company Portal.\nClick or drop a PNG or JPG to override for this app."
                    : $"{fileName}\nUsed in installer dialogs and Company Portal.\nClick to change or drop a PNG or JPG.")
                : "Add an app icon (PNG or JPG).\nUsed in installer dialogs and Company Portal.\nClick to browse or drop an image here.";
        SummaryTooltip = hasProblem
            ? ProblemText
            : hasPreview
                ? (usingDefault
                    ? $"{fileName} (default logo from Settings)\nShared with installer dialogs. Choose an icon on Overview to override."
                    : $"{fileName}\nShared with installer dialogs. Edit on Overview or in App details.")
                : "No icon set. Add one on Overview, App details, or set a default logo in Settings.";
    }

    private const string InstallerIconText = "Icon from the installer";

    /// <summary>The installer the icon can come from. A patch, script or archive has none.</summary>
    private PackageFile? InstallerFile =>
        InstallerSwitches.MainInstaller(_session.Project) is { Analysis.Kind: InstallerKind.Msi or InstallerKind.Exe or InstallerKind.Msix } file ? file : null;

    public bool TrySetPath(string? path)
    {
        if (_main.Session != _session)
        {
            return false;
        }

        var trimmed = (path ?? string.Empty).Trim();
        if (trimmed.Length == 0 || Directory.Exists(trimmed) || !AppIcon.IsSupportedPath(trimmed))
        {
            _main.ShowToast("Choose a PNG or JPG image.");
            return false;
        }

        if (!File.Exists(trimmed))
        {
            _main.ShowToast("That image file couldn't be found.");
            return false;
        }

        var unchanged = string.Equals(_session.Project.App.IconPath, trimmed, StringComparison.Ordinal);
        _session.Project.App.IconPath = trimmed;
        if (unchanged)
        {
            Refresh();
        }

        _main.RefreshSession();
        return true;
    }

    [RelayCommand]
    private async Task BrowseAsync()
    {
        var path = await _main.Dialogs.OpenFileAsync("Choose an app icon", FileTypes.Images);
        if (path is not null && _main.Session == _session)
        {
            TrySetPath(path);
        }
    }

    [RelayCommand]
    private void Clear()
    {
        if (_main.Session != _session || !_session.Project.App.HasIcon)
        {
            return;
        }

        _session.Project.App.IconPath = string.Empty;
        _session.Project.App.InstallerIcon = null;

        // A look inside the installer that's still going on doesn't bring one back.
        if (InstallerFile?.Analysis is { } analysis)
        {
            analysis.WantsIcon = false;
        }

        _main.RefreshSession();
    }

    private bool CanReadInstaller() => CanUseInstallerIcon && !IsReadingInstaller;

    /// <summary>Takes the icon from the installer again, in place of another image or none.</summary>
    [RelayCommand(CanExecute = nameof(CanReadInstaller))]
    private async Task UseInstallerIconAsync()
    {
        if (_main.Session != _session || _main.InstallerPage is not { } page)
        {
            return;
        }

        IsReadingInstaller = true;
        try
        {
            await page.ReadIconAsync();
        }
        finally
        {
            IsReadingInstaller = false;
        }
    }
}
