using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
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
        if (e.PropertyName == nameof(AppInfo.IconPath))
        {
            Refresh();
        }
    }

    [ObservableProperty] public partial bool HasIcon { get; private set; }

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
        var raw = _session.Project.App.IconPath.Trim();
        var hasIcon = raw.Length > 0;
        var fullPath = hasIcon ? _session.Project.ResolvePath(raw) : string.Empty;
        var fileName = hasIcon ? Path.GetFileName(raw) : string.Empty;
        var invalidFormat = hasIcon && !AppIcon.IsSupportedPath(fullPath);
        var missing = hasIcon && !invalidFormat && !File.Exists(fullPath);
        var hasProblem = invalidFormat || missing;
        var hasPreview = hasIcon && !hasProblem;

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

        if (_hasRefreshed
            && string.Equals(raw, _lastRaw, StringComparison.Ordinal)
            && string.Equals(fullPath, _lastFullPath, StringComparison.Ordinal)
            && invalidFormat == _lastInvalid
            && missing == _lastMissing
            && stamp == _lastStamp)
        {
            return;
        }

        _hasRefreshed = true;
        _lastRaw = raw;
        _lastFullPath = fullPath;
        _lastInvalid = invalidFormat;
        _lastMissing = missing;
        _lastStamp = stamp;

        HasIcon = hasIcon;
        IsMissing = missing;
        HasProblem = hasProblem;
        HasPreview = hasPreview;
        PreviewPath = hasPreview ? fullPath : string.Empty;
        PreviewStamp = stamp;
        FileName = fileName;
        FullPath = fullPath;
        BrowseLabel = hasIcon ? "Change" : "Choose image";
        StatusText = hasIcon ? fileName : "No icon set";
        GuidanceText = hasIcon
            ? "Used in installer dialogs and Company Portal. Drop a PNG or JPG here to replace it."
            : "Used in installer dialogs and Company Portal. Drop a PNG or JPG here, or choose an image.";
        ProblemText = invalidFormat
            ? "Choose a PNG or JPG image for the app icon."
            : missing
                ? $"{fileName} can't be found at {fullPath}. Choose another image or remove it."
                : string.Empty;
        DialogTitleText = hasIcon ? fileName : "Toolkit logo";
        DialogSummaryText = hasPreview
            ? "Shared with Company Portal"
            : invalidFormat
                ? "Choose a PNG or JPG image"
                : missing
                    ? "Icon file wasn't found"
                    : "Set one on Overview or App details";
        Tooltip = hasProblem
            ? ProblemText
            : hasPreview
                ? $"{fileName}\nUsed in installer dialogs and Company Portal.\nClick to change or drop a PNG or JPG."
                : "Add an app icon (PNG or JPG).\nUsed in installer dialogs and Company Portal.\nClick to browse or drop an image here.";
        SummaryTooltip = hasProblem
            ? ProblemText
            : hasPreview
                ? $"{fileName}\nShared with installer dialogs. Edit on Overview or in App details."
                : "No icon set. Add one on Overview or in App details.";
    }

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
        if (_main.Session != _session || string.IsNullOrEmpty(_session.Project.App.IconPath))
        {
            return;
        }

        _session.Project.App.IconPath = string.Empty;
        _main.RefreshSession();
    }
}
