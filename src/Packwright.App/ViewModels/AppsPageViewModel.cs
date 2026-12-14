using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.Core.Serialization;
using Packwright.Core.Workflow;

namespace Packwright.App.ViewModels;

/// <summary>Every package in the folders you keep them in, sorted by how far along it is.</summary>
public sealed partial class AppsPageViewModel : PageViewModel
{
    private readonly MainWindowViewModel _main;
    private CancellationTokenSource? _load;

    public AppsPageViewModel(MainWindowViewModel main)
    {
        _main = main;
        Columns = PackageWorkflow.Stages.Select(s => new AppsColumnViewModel(s)).ToList();
        RefreshFolders();
    }

    public override string Title => "Apps";

    public override string Subtitle => "Every package you're working on, by how far along it is. Open one to see what's left to do.";

    public override string Icon => "square-kanban";

    public IReadOnlyList<AppsColumnViewModel> Columns { get; }

    public ObservableCollection<PackageFolderViewModel> Folders { get; } = [];

    [ObservableProperty] public partial bool IsLoading { get; set; }

    [ObservableProperty] public partial int AppCount { get; set; }

    public bool HasApps => AppCount > 0;

    public bool IsEmpty => !IsLoading && AppCount == 0;

    public bool HasFolders => Folders.Count > 0;

    public string FoldersHint => Folders.Count == 0
        ? "Showing packages you opened recently. Add the folder you keep packages in to see all of them."
        : "Packages in these folders, and any you opened recently.";

    public string CountText => AppCount == 1 ? "1 package" : $"{AppCount} packages";

    partial void OnAppCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasApps));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(CountText));
    }

    partial void OnIsLoadingChanged(bool value) => OnPropertyChanged(nameof(IsEmpty));

    public override void OnShown()
    {
        RefreshFolders();
        _ = RefreshAsync();
    }

    public override void OnHidden() => _load?.Cancel();

    [RelayCommand]
    public async Task RefreshAsync()
    {
        _load?.Cancel();
        using var load = new CancellationTokenSource();
        _load = load;
        IsLoading = true;
        var folders = _main.Settings.PackageFolders.ToList();
        var recent = _main.Settings.RecentProjects.ToList();

        // The open project may have unsaved changes; show it as it is now, not as it was saved.
        var openPath = _main.Session?.FilePath;
        var open = openPath is null ? null : ProjectSerializer.Snapshot(_main.Session!.Project);
        bool IsOpen(string path) => string.Equals(path, openPath, StringComparison.OrdinalIgnoreCase);
        List<WorkspaceApp> apps;
        try
        {
            apps = await Task.Run(() =>
            {
                var paths = Workspace.FindProjects(folders, recent);
                return paths.Select(path => Workspace.Load(path, load.Token, IsOpen(path) ? open : null)).ToList();
            }, load.Token);
            load.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            if (_load == load)
            {
                _load = null;
                IsLoading = false;
            }
        }

        foreach (var column in Columns)
        {
            column.Apps.Clear();
        }

        foreach (var app in apps.OrderByDescending(a => a.Modified))
        {
            var card = new AppCardViewModel(this, app, app.State, app.Vendor, app.Title, app.Version, IsOpen(app.Path));
            Columns.First(c => c.Stage == card.Stage).Apps.Add(card);
        }

        foreach (var column in Columns)
        {
            column.Refresh();
        }

        AppCount = apps.Count;
    }

    private void RefreshFolders()
    {
        Folders.Clear();
        foreach (var folder in _main.Settings.PackageFolders)
        {
            Folders.Add(new PackageFolderViewModel(folder, Directory.Exists(folder)));
        }

        OnPropertyChanged(nameof(HasFolders));
        OnPropertyChanged(nameof(FoldersHint));
    }

    [RelayCommand]
    private async Task AddFolder()
    {
        var folder = await _main.Dialogs.PickFolderAsync("Choose the folder you keep packages in");
        if (folder is null || _main.Settings.PackageFolders.Any(f => string.Equals(f, folder, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        _main.Settings.PackageFolders.Add(folder);
        _main.Settings.Save();
        RefreshFolders();
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task RemoveFolder(PackageFolderViewModel folder)
    {
        _main.Settings.PackageFolders.RemoveAll(f => string.Equals(f, folder.Path, StringComparison.OrdinalIgnoreCase));
        _main.Settings.Save();
        RefreshFolders();
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task Open(AppCardViewModel card)
    {
        if (card.IsOpen)
        {
            _main.Navigate<OverviewPageViewModel>();
            return;
        }

        await _main.OpenProjectAsync(card.Path);
    }

    [RelayCommand]
    private async Task NewFromInstaller() => await _main.NewFromInstallerCommand.ExecuteAsync(null);
}

/// <summary>A stage on the Apps board and the packages in it.</summary>
public sealed partial class AppsColumnViewModel(WorkflowStage stage) : ObservableObject
{
    public WorkflowStage Stage { get; } = stage;

    public string Title => PackageWorkflow.StageTitle(Stage);

    public string Description => PackageWorkflow.StageDescription(Stage);

    public string Icon => Stage switch
    {
        WorkflowStage.SettingUp => "pencil",
        WorkflowStage.ReadyToBuild => "hammer",
        WorkflowStage.Built => "package",
        WorkflowStage.Tested => "shield-check",
        _ => "cloud-upload",
    };

    public ObservableCollection<AppCardViewModel> Apps { get; } = [];

    public string Count => Apps.Count.ToString(System.Globalization.CultureInfo.CurrentCulture);

    public bool IsEmpty => Apps.Count == 0;

    public void Refresh()
    {
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(IsEmpty));
    }
}

/// <summary>A package on the Apps board.</summary>
public sealed class AppCardViewModel
{
    public AppCardViewModel(AppsPageViewModel board, WorkspaceApp app, WorkflowState? state, string vendor, string name, string version, bool isOpen)
    {
        Board = board;
        App = app;
        State = state;
        IsOpen = isOpen;
        Version = version;
        name = string.IsNullOrWhiteSpace(name) ? System.IO.Path.GetFileNameWithoutExtension(app.Path) : name.Trim();
        Title = string.IsNullOrWhiteSpace(vendor) || name.StartsWith(vendor.Trim(), StringComparison.OrdinalIgnoreCase) ? name : $"{vendor.Trim()} {name}";
    }

    public string Version { get; }

    public AppsPageViewModel Board { get; }

    public WorkspaceApp App { get; }

    public WorkflowState? State { get; }

    public bool IsOpen { get; }

    public string Path => App.Path;

    public string Title { get; }

    public WorkflowStage Stage => State?.Stage ?? WorkflowStage.SettingUp;

    public string Initials
    {
        get
        {
            var words = Title.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => char.IsLetterOrDigit(w[0])).ToList();
            return words.Count switch
            {
                0 => "?",
                1 => words[0][..Math.Min(2, words[0].Length)].ToUpperInvariant(),
                _ => string.Concat(char.ToUpperInvariant(words[0][0]), char.ToUpperInvariant(words[1][0])),
            };
        }
    }

    public string Vendor => App.Vendor;

    public bool HasError => App.Error.Length > 0;

    /// <summary>What to do next, or why the project couldn't be read.</summary>
    public string Next => HasError
        ? $"Couldn't be read: {App.Error}"
        : State?.Next is { } next ? $"{next.Title}: {next.Summary}" : "Nothing left to do.";

    public bool NeedsAttention => HasError || State?.Next?.State == GuideState.Attention;

    public bool ChangedSinceBuild => State?.ChangedSinceBuild == true && Stage != WorkflowStage.SettingUp;

    public string Problems => State is { ErrorCount: > 0 } s ? PackageWorkflow.Plural(s.ErrorCount, "problem") : string.Empty;

    public bool HasProblems => State is { ErrorCount: > 0 };

    public string Modified => IsOpen ? "Open now" : App.Modified == DateTime.MinValue ? string.Empty : $"Changed {PackageWorkflow.When(new DateTimeOffset(App.Modified))}";

    public int DoneCount => State?.Steps.Count(s => s.State == GuideState.Done) ?? 0;

    public int StepCount => State?.Steps.Count ?? 0;

    public string Progress
    {
        get
        {
            var done = StepCount == 0 ? string.Empty : $"{DoneCount} of {StepCount} done";
            return string.IsNullOrWhiteSpace(Version) ? done : done.Length == 0 ? $"Version {Version}" : $"Version {Version}, {done.ToLowerInvariant()}";
        }
    }
}

public sealed class PackageFolderViewModel(string path, bool exists)
{
    public string Path { get; } = path;

    public bool Exists { get; } = exists;

    public string Name => System.IO.Path.GetFileName(Path.TrimEnd('/', '\\')) is { Length: > 0 } n ? n : Path;
}
