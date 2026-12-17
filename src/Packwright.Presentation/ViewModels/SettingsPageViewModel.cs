using System.Collections.ObjectModel;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core.Packaging;

namespace Packwright.App.ViewModels;

/// <summary>Preferences and the library of toolkit versions used to build packages.</summary>
public sealed partial class SettingsPageViewModel : PageViewModel
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };
    private readonly MainWindowViewModel _main;
    private IReadOnlyList<ToolkitRelease> _allReleases = [];

    public SettingsPageViewModel(MainWindowViewModel main)
    {
        _main = main;
        RefreshToolkits();
    }

    public override string Title => "Settings";

    public override string Subtitle => "Defaults for new packages, appearance and toolkit versions.";

    public override string Icon => "settings";

    public IReadOnlyList<ChoiceItem> Themes { get; } =
    [
        new("System", "Match the system"),
        new("Light", "Light"),
        new("Dark", "Dark"),
    ];

    public ChoiceItem SelectedTheme
    {
        get => Themes.FirstOrDefault(t => t.Value == _main.Settings.Theme) ?? Themes[0];
        set
        {
            if (value is null || _main.Settings.Theme == value.Value)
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

    public override void OnShown() => RefreshToolkits();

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
        foreach (var toolkit in _main.Toolkits.List())
        {
            Toolkits.Add(new ToolkitRowViewModel(toolkit, this, toolkit.Version == _main.Settings.DefaultToolkitVersion));
        }

        if (HasToolkits && DefaultToolkit is null)
        {
            (Toolkits.FirstOrDefault(t => !t.Toolkit.IsPrerelease) ?? Toolkits[0]).IsDefault = true;
        }

        OnPropertyChanged(nameof(HasToolkits));
        OnPropertyChanged(nameof(DefaultToolkit));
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
        try
        {
            var progress = new Progress<double>(p => DownloadProgress = Math.Clamp(p * 100, 0, 100));
            var info = await _main.Toolkits.DownloadAsync(Http, release, progress);
            RefreshToolkits();
            _main.ShowToast($"Added PSAppDeployToolkit {info.Display}.");
        }
        catch (Exception ex)
        {
            LibraryMessage = $"The download failed: {ex.Message}";
        }
        finally
        {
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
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

    public bool IsPrerelease => Toolkit.IsPrerelease;

    public string Folder => Toolkit.Path;

    [RelayCommand]
    private void MakeDefault() => owner.MakeDefault(this);

    [RelayCommand]
    private async Task Remove() => await owner.RemoveAsync(this);

    [RelayCommand]
    private void Open() => Shell.OpenFolder(Toolkit.Path);
}
