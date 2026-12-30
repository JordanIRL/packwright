using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core.Import;
using Packwright.Core.Library;
using Packwright.Core.Validation;

namespace Packwright.App.ViewModels;

public sealed partial class HomeViewModel : PageViewModel
{
    private readonly MainWindowViewModel _main;
    private int _busyDepth;
    private int _recentVersion;
    private bool _disposed;
    private bool _isPickingRemediation;
    private Task _recentTask = Task.CompletedTask;
    private int _recoveredVersion;
    private Task _recoveredTask = Task.CompletedTask;

    public HomeViewModel(MainWindowViewModel main)
    {
        _main = main;
        _main.PropertyChanged += OnMainPropertyChanged;
        _main.SettingsPage.PropertyChanged += OnSettingsPropertyChanged;
        RefreshRecent();
        RefreshRecovered();
    }

    public override void Dispose()
    {
        _disposed = true;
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

    public TemplateLibraryViewModel Templates => _main.Templates;

    /// <summary>Unsaved work left behind by a window that stopped without closing its project.</summary>
    public ObservableCollection<RecoveredWorkViewModel> Recovered { get; } = [];

    public bool HasRecovered => Recovered.Count > 0;

    public override void OnShown()
    {
        Templates.Refresh();
        RefreshRecovered();
    }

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
    private void Packages() => _main.GoToSection("packages");

    [RelayCommand]
    private void Remediations() => _main.GoToSection("remediations");

    [RelayCommand]
    private async Task NewRemediationFromInstallers()
    {
        if (IsBusy || _isPickingRemediation || _disposed)
        {
            return;
        }

        _isPickingRemediation = true;
        try
        {
            var files = await _main.Dialogs.OpenFilesAsync("Choose installers for the removal remediation", FileTypes.Installers, FileTypes.AllFiles);
            if (_disposed)
            {
                return;
            }

            var clean = files.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
            if (clean.Count == 0)
            {
                return;
            }

            if (clean.Count == 1)
            {
                await _main.CreateRemediationFromInstallerAsync(clean[0]);
                return;
            }

            _main.GoToSection("remediations");
            await _main.RemediationsPage.StartBulkFromPathsAsync(clean);
        }
        finally
        {
            _isPickingRemediation = false;
        }
    }

    [RelayCommand]
    private async Task NewRemediationFromFolder()
    {
        if (IsBusy || _isPickingRemediation || _disposed)
        {
            return;
        }

        _isPickingRemediation = true;
        try
        {
            var folder = await _main.Dialogs.PickFolderAsync("Choose a folder of installers");
            if (_disposed || string.IsNullOrWhiteSpace(folder))
            {
                return;
            }

            _main.GoToSection("remediations");
            await _main.RemediationsPage.StartBulkFromPathsAsync([folder]);
        }
        finally
        {
            _isPickingRemediation = false;
        }
    }

    [RelayCommand]
    private void ToolkitSettings() => _main.GoToSection("toolkit");

    [RelayCommand]
    private void ManageTemplates() => _main.GoToSection("settings-templates");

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

    internal Task WaitForRecoveredRefreshAsync() => _recoveredTask;

    public void RefreshRecovered() => _recoveredTask = RefreshRecoveredAsync();

    private async Task RefreshRecoveredAsync()
    {
        var version = ++_recoveredVersion;
        List<RecoveredWorkViewModel> found;
        try
        {
            found = await Task.Run(() => _main.Recovery.List().Select(c => new RecoveredWorkViewModel(c, this)).ToList());
        }
        catch (Exception)
        {
            return;
        }

        UiPlatform.Current.Post(() =>
        {
            if (_disposed || version != _recoveredVersion
                || Recovered.Select(r => (r.Id, r.Title, r.Detail)).SequenceEqual(found.Select(r => (r.Id, r.Title, r.Detail))))
            {
                return;
            }

            Recovered.Clear();
            foreach (var work in found)
            {
                Recovered.Add(work);
            }

            OnPropertyChanged(nameof(HasRecovered));
        });
    }

    [RelayCommand]
    private async Task RestoreRecovered(RecoveredWorkViewModel? item)
    {
        if (!IsBusy && item is not null)
        {
            await _main.RestoreAsync(item.Id);
        }
    }

    [RelayCommand]
    private async Task DeleteRecovered(RecoveredWorkViewModel? item)
    {
        if (IsBusy || item is null)
        {
            return;
        }

        var answer = await _main.Dialogs.AskAsync("Delete the unsaved changes?", $"{item.Title} can't be restored after this.", "Delete", "Keep");
        if (answer != 0 || _disposed)
        {
            return;
        }

        if (!await Task.Run(() => _main.Recovery.Delete(item.Id)))
        {
            _main.ShowToast("Couldn't delete the changes. Another Packwright window may have them open.");
        }

        RefreshRecovered();
    }

    internal Task WaitForRecentRefreshAsync() => _recentTask;

    public void RefreshRecent() => _recentTask = RefreshRecentAsync();

    internal async Task RefreshRecentAsync()
    {
        var version = ++_recentVersion;
        var candidates = _main.Settings.SnapshotRecentProjects()
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Take(24)
            .ToList();

        var existingByPath = Recent.ToDictionary(r => r.Path, StringComparer.OrdinalIgnoreCase);
        Recent.Clear();
        foreach (var path in candidates.Take(8))
        {
            var cached = existingByPath.TryGetValue(path, out var prev) ? prev.Modified : string.Empty;
            Recent.Add(new RecentProjectViewModel(path, this, cached));
        }

        OnPropertyChanged(nameof(HasRecent));
        if (candidates.Count == 0)
        {
            return;
        }

        List<(string Path, string Modified)> verified;
        try
        {
            verified = await Task.Run(() => ProbeRecent(candidates));
        }
        catch (Exception)
        {
            return;
        }

        UiPlatform.Current.Post(() =>
        {
            if (_disposed || version != _recentVersion)
            {
                return;
            }

            if (Recent.Count == verified.Count
                && Recent.Zip(verified).All(pair => string.Equals(pair.First.Path, pair.Second.Path, StringComparison.OrdinalIgnoreCase)))
            {
                for (var i = 0; i < verified.Count; i++)
                {
                    Recent[i].Modified = verified[i].Modified;
                }

                return;
            }

            Recent.Clear();
            foreach (var (path, modified) in verified)
            {
                Recent.Add(new RecentProjectViewModel(path, this, modified));
            }

            OnPropertyChanged(nameof(HasRecent));
        });
    }

    private static List<(string Path, string Modified)> ProbeRecent(List<string> candidates)
    {
        var results = new List<(string Path, string Modified)>(8);
        foreach (var path in candidates)
        {
            if (results.Count >= 8)
            {
                break;
            }

            try
            {
                if (!File.Exists(path))
                {
                    continue;
                }

                var modified = File.GetLastWriteTime(path).ToString("d MMM yyyy, HH:mm");
                results.Add((path, modified));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // Ignore inaccessible or offline paths so the Start page never fails or stalls.
            }
        }

        return results;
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
        else if (ext == TemplateFormat.FileExtension)
        {
            await Templates.ImportAsync(path);
        }
        else if (ext == StepGroupFormat.FileExtension)
        {
            await _main.StepGroups.ImportAsync(path);
        }
        else if (ext == SnippetFormat.FileExtension)
        {
            await _main.Snippets.ImportAsync(path);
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

    /// <summary>Handles one or more installers or folders dropped onto the Removal remediation tile.</summary>
    public async Task OpenDroppedForRemediationAsync(IReadOnlyList<string> paths)
    {
        if (IsBusy)
        {
            return;
        }

        var clean = paths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (clean.Count == 0)
        {
            return;
        }

        if (clean.Count == 1 && !Directory.Exists(clean[0]))
        {
            await OpenDroppedForRemediationAsync(clean[0]);
            return;
        }

        _main.GoToSection("remediations");
        await _main.RemediationsPage.StartBulkFromPathsAsync(clean);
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

        if (ext is TemplateFormat.FileExtension or StepGroupFormat.FileExtension or SnippetFormat.FileExtension)
        {
            await OpenDroppedAsync(path);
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

        _main.Settings.RemoveRecentProject(item.Path);
        RefreshRecent();
    }
}

public sealed partial class RecentProjectViewModel(string path, HomeViewModel home, string modified = "") : ObservableObject
{
    public string Path { get; } = path;

    public HomeViewModel Home { get; } = home;

    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);

    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? string.Empty;

    [ObservableProperty] public partial string Modified { get; internal set; } = modified;
}

/// <summary>Unsaved work on Start, to restore or delete.</summary>
public sealed class RecoveredWorkViewModel
{
    internal RecoveredWorkViewModel(RecoveryCopy copy, HomeViewModel home)
    {
        Id = copy.Id;
        Home = home;
        var name = copy.Project.App.NameWithVersion;
        if (string.IsNullOrWhiteSpace(name))
        {
            name = copy.ProjectPath is { } file ? Path.GetFileNameWithoutExtension(file)
                : copy.Project.RemediationOnly ? "a new remediation" : "a new package";
        }

        var saved = copy.SavedAt.ToLocalTime();
        Title = $"Unsaved changes to {name} from {(saved.Date == DateTime.Today ? $"{saved:HH:mm}" : $"{saved:d MMM, HH:mm}")}";
        var fileTime = ProjectSession.ReadFileTime(copy.ProjectPath);
        Detail = copy.ProjectPath is not { } path ? "This was never saved as a project."
            : fileTime is null ? $"The project file isn't at {path} any more."
            : fileTime != copy.FileTime ? $"{path} has been saved again since then."
            : path;
    }

    public string Id { get; }

    public HomeViewModel Home { get; }

    /// <summary>Such as "Unsaved changes to Contoso Agent 2.4.1 from 14:05".</summary>
    public string Title { get; }

    /// <summary>Which project file the work belongs to, and whether that has changed.</summary>
    public string Detail { get; }

    public string RestoreLabel => $"Restore: {Title}";

    public string DeleteLabel => $"Delete: {Title}";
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
