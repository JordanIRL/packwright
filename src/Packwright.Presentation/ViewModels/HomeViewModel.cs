using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.Core.Import;
using Packwright.Core.Validation;

namespace Packwright.App.ViewModels;

public sealed partial class HomeViewModel : PageViewModel
{
    private readonly MainWindowViewModel _main;
    private int _busyDepth;

    public HomeViewModel(MainWindowViewModel main)
    {
        _main = main;
        _main.PropertyChanged += OnMainPropertyChanged;
        _main.SettingsPage.PropertyChanged += OnSettingsPropertyChanged;
        RefreshRecent();
    }

    public override void Dispose()
    {
        _main.PropertyChanged -= OnMainPropertyChanged;
        _main.SettingsPage.PropertyChanged -= OnSettingsPropertyChanged;
    }

    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.HasProject) or nameof(MainWindowViewModel.Session)
            or nameof(MainWindowViewModel.WindowTitle) or nameof(MainWindowViewModel.IsRemediationOnly))
        {
            OnPropertyChanged(nameof(HasOpenProject));
            OnPropertyChanged(nameof(OpenProjectName));
            OnPropertyChanged(nameof(OpenProjectLabel));
            OnPropertyChanged(nameof(ReturnToProjectLabel));
        }
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SettingsPageViewModel.HasToolkits) or nameof(SettingsPageViewModel.DefaultToolkit) or nameof(SettingsPageViewModel.IsBusy))
        {
            OnPropertyChanged(nameof(HasToolkits));
            OnPropertyChanged(nameof(ToolkitStatusText));
            OnPropertyChanged(nameof(ToolkitStatusTone));
            OnPropertyChanged(nameof(IsDownloadingToolkit));
            DownloadToolkitCommand.NotifyCanExecuteChanged();
        }
    }

    public override string Title => "Start";

    public override string Subtitle => "Create a deployment package for Intune or continue working on a project.";

    public override string Icon => "house";

    public MainWindowViewModel Main => _main;

    public ObservableCollection<RecentProjectViewModel> Recent { get; } = [];

    public bool HasRecent => Recent.Count > 0;

    public bool HasToolkits => _main.SettingsPage.HasToolkits;

    public string ToolkitStatusText => _main.SettingsPage.DefaultToolkit is { } t
        ? $"PSADT {t.Display} ready"
        : "Toolkit needed";

    public string ToolkitStatusTone => HasToolkits ? "Success" : "Warning";

    public bool IsDownloadingToolkit => _main.SettingsPage.IsBusy;

    public bool HasOpenProject => _main.HasProject;

    public string OpenProjectName => _main.Session?.DisplayName ?? string.Empty;

    public string OpenProjectLabel => _main.IsRemediationOnly ? "Open remediation: " : "Open package: ";

    public string ReturnToProjectLabel => _main.IsRemediationOnly ? "Return to remediation" : "Return to package";

    public string AppVersion => _main.SettingsPage.AppVersion;

    [ObservableProperty] public partial bool IsDropTarget { get; set; }

    [ObservableProperty] public partial bool IsRemediationDropTarget { get; set; }

    [ObservableProperty] public partial bool IsBusy { get; set; }

    [ObservableProperty] public partial string ToolkitMessage { get; set; } = string.Empty;

    public bool HasToolkitMessage => ToolkitMessage.Length > 0;

    partial void OnToolkitMessageChanged(string value) => OnPropertyChanged(nameof(HasToolkitMessage));

    internal IDisposable EnterBusy()
    {
        _busyDepth++;
        IsBusy = true;
        return new BusyScope(this);
    }

    private void LeaveBusy()
    {
        if (_busyDepth > 0 && --_busyDepth == 0)
        {
            IsBusy = false;
        }
    }

    private sealed class BusyScope(HomeViewModel owner) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                owner.LeaveBusy();
            }
        }
    }

    [RelayCommand]
    private void Settings() => _main.Navigate<SettingsPageViewModel>();

    [RelayCommand]
    private void ReturnToPackage() => _main.ReturnToProject();

    private bool CanDownloadToolkit() => !HasToolkits && !_main.SettingsPage.IsBusy;

    [RelayCommand(CanExecute = nameof(CanDownloadToolkit))]
    private async Task DownloadToolkit()
    {
        if (!_main.SettingsPage.TryEnterBusy())
        {
            return;
        }

        ToolkitMessage = "Downloading the latest stable PSAppDeployToolkit from GitHub…";
        try
        {
            var info = await _main.SettingsPage.DownloadLatestAsync();
            ToolkitMessage = string.Empty;
            _main.ShowToast($"Added PSAppDeployToolkit {info.Display}.");
        }
        catch (Exception ex)
        {
            ToolkitMessage = $"Couldn't download the toolkit ({ex.Message}). Open Settings to add a local copy.";
        }
        finally
        {
            _main.SettingsPage.ExitBusy();
        }
    }

    public void RefreshRecent()
    {
        Recent.Clear();
        foreach (var path in _main.Settings.RecentProjects.Where(File.Exists).Take(8))
        {
            Recent.Add(new RecentProjectViewModel(path, this));
        }

        OnPropertyChanged(nameof(HasRecent));
    }

    /// <summary>Handles a file or folder dropped on the start page.</summary>
    public async Task OpenDroppedAsync(string path)
    {
        if (IsBusy)
        {
            return;
        }

        using var _ = EnterBusy();
        if (Directory.Exists(path))
        {
            await _main.ImportPackageAsync(path);
            return;
        }

        var ext = Path.GetExtension(path).ToLowerInvariant();
        var name = Path.GetFileName(path);
        if (ext == ".pwproj")
        {
            await _main.OpenProjectAsync(path);
        }
        else if (ext == ".ps1" && (name.Equals(ScriptImporter.V4ScriptName, StringComparison.OrdinalIgnoreCase) || name.Equals(ScriptImporter.V3ScriptName, StringComparison.OrdinalIgnoreCase)))
        {
            await _main.ImportPackageAsync(path);
        }
        else if (ext == ".log")
        {
            _main.ShowToast("Open log files in your preferred log viewer.");
        }
        else
        {
            await _main.CreateFromInstallerAsync(path);
        }
    }

    /// <summary>Handles an installer dropped directly onto the Removal remediation tile.</summary>
    public async Task OpenDroppedForRemediationAsync(string path)
    {
        if (IsBusy)
        {
            return;
        }

        if (Directory.Exists(path))
        {
            _main.ShowToast("Drop an installer file (.msi, .exe, .msix or .msp) to create a removal remediation.");
            return;
        }

        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".pwproj")
        {
            using var _ = EnterBusy();
            await _main.OpenProjectAsync(path);
            return;
        }

        if (ext == ".log")
        {
            _main.ShowToast("Open log files in your preferred log viewer.");
            return;
        }

        await _main.CreateRemediationFromInstallerAsync(path);
    }

    [RelayCommand]
    private async Task OpenRecent(RecentProjectViewModel? item)
    {
        if (IsBusy || item is null)
        {
            return;
        }

        using var _ = EnterBusy();
        await _main.OpenProjectAsync(item.Path);
    }

    [RelayCommand]
    private void ForgetRecent(RecentProjectViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        _main.Settings.RecentProjects.RemoveAll(p => string.Equals(p, item.Path, StringComparison.OrdinalIgnoreCase));
        _main.Settings.Save();
        RefreshRecent();
    }
}

public sealed class RecentProjectViewModel(string path, HomeViewModel home)
{
    public string Path { get; } = path;

    public HomeViewModel Home { get; } = home;

    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);

    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? string.Empty;

    public string Modified => File.Exists(Path) ? File.GetLastWriteTime(Path).ToString("d MMM yyyy, HH:mm") : string.Empty;
}

/// <summary>What happened when a script was imported, shown above the steps until dismissed.</summary>
public sealed class ImportSummaryViewModel
{
    public ImportSummaryViewModel(ImportResult result)
    {
        Result = result;
        Headline = result.Format == ScriptFormat.V3
            ? $"Converted from PSAppDeployToolkit 3: {result.StepCount} steps, {result.CustomStepCount} kept as PowerShell."
            : $"Imported {result.StepCount} steps, {result.CustomStepCount} kept as PowerShell.";
        Messages = result.Messages.Where(m => m.Severity != IssueSeverity.Info || result.Format == ScriptFormat.V3).Select(m => m.Message).ToList();
    }

    public ImportResult Result { get; }

    public string Headline { get; }

    public IReadOnlyList<string> Messages { get; }

    public bool HasMessages => Messages.Count > 0;

    public int ReviewCount => Result.StepsToReview.Count;

    public bool HasReview => ReviewCount > 0;
}
