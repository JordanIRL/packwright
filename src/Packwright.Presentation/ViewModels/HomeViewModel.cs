using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.Core.Import;
using Packwright.Core.Validation;

namespace Packwright.App.ViewModels;

public sealed partial class HomeViewModel : PageViewModel
{
    private readonly MainWindowViewModel _main;

    public HomeViewModel(MainWindowViewModel main)
    {
        _main = main;
        RefreshRecent();
    }

    public override string Title => "Start";

    public override string Subtitle => "Create a deployment package for Intune or continue working on a project.";

    public override string Icon => "house";

    public MainWindowViewModel Main => _main;

    public ObservableCollection<RecentProjectViewModel> Recent { get; } = [];

    public bool HasRecent => Recent.Count > 0;

    [ObservableProperty] public partial bool IsDropTarget { get; set; }

    [ObservableProperty] public partial bool IsBusy { get; set; }

    [RelayCommand]
    private void Settings() => _main.Navigate<SettingsPageViewModel>();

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

        IsBusy = true;
        try
        {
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
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task OpenRecent(RecentProjectViewModel? item)
    {
        if (IsBusy || item is null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await _main.OpenProjectAsync(item.Path);
        }
        finally
        {
            IsBusy = false;
        }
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
