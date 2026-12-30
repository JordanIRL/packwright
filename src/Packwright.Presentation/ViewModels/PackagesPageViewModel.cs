using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core.Packaging;
using Packwright.Core.Workflow;

namespace Packwright.App.ViewModels;

/// <summary>Every project in the Projects folder and the ones opened lately from elsewhere, to find and open again.</summary>
public sealed partial class PackagesPageViewModel(MainWindowViewModel main) : PageViewModel
{
    private const string NotTested = "NotTested";
    private const string NotPublished = "NotPublished";
    private const string ByName = "Name";

    private readonly MainWindowViewModel _main = main;
    private Dictionary<string, PackageEntryViewModel> _all = new(StringComparer.OrdinalIgnoreCase);
    private string? _listedRoot;
    private CancellationTokenSource? _reading;
    private Task _refreshTask = Task.CompletedTask;
    private bool _disposed;

    public override string Title => "Packages";

    public override string Subtitle => "The projects in your Projects folder, and others you opened lately.";

    public override string Icon => "archive";

    /// <summary>The projects that match the search and the choices beside it, in order. Replaced as a whole, so long lists stay quick.</summary>
    [ObservableProperty] public partial IReadOnlyList<PackageEntryViewModel> Entries { get; private set; } = [];

    [ObservableProperty] public partial string Filter { get; set; } = string.Empty;

    [ObservableProperty] public partial bool IsReading { get; private set; }

    /// <summary>Why the Projects folder couldn't be read.</summary>
    [ObservableProperty] public partial string Problem { get; private set; } = string.Empty;

    public bool HasProblem => Problem.Length > 0;

    public IReadOnlyList<ChoiceItem> ShowChoices { get; } =
    [
        new("All", "All projects"),
        new(NotTested, "Not tested"),
        new(NotPublished, "Not published"),
    ];

    public IReadOnlyList<ChoiceItem> SortChoices { get; } =
    [
        new("Date", "Last changed first"),
        new(ByName, "By name"),
    ];

    private ChoiceItem? _selectedShow;
    private ChoiceItem? _selectedSort;

    public ChoiceItem SelectedShow
    {
        get => _selectedShow ?? ShowChoices[0];
        set
        {
            if (value is not null && value != SelectedShow)
            {
                _selectedShow = value;
                OnPropertyChanged();
                ApplyFilter();
            }
        }
    }

    public ChoiceItem SelectedSort
    {
        get => _selectedSort ?? SortChoices[0];
        set
        {
            if (value is not null && value != SelectedSort)
            {
                _selectedSort = value;
                OnPropertyChanged();
                ApplyFilter();
            }
        }
    }

    public string? Root => _main.Settings.ProjectsRoot;

    public bool HasFolder => Root is not null;

    public string FolderText => Root ?? "Projects you opened lately";

    public bool ShowEmpty => Entries.Count == 0 && !HasProblem && (!IsReading || _all.Count > 0);

    public string CountText => _all.Count == 0 ? IsReading ? "Reading your projects…" : "No projects yet"
        : Entries.Count == _all.Count ? PackageWorkflow.Plural(_all.Count, "project")
        : $"{Entries.Count} of {PackageWorkflow.Plural(_all.Count, "project")}";

    public string EmptyText => _all.Count == 0 ? "Save a package or a removal remediation, and its project appears here."
        : Filter.Trim() is { Length: > 0 } filter ? $"No projects match \"{filter}\"{(SelectedShow == ShowChoices[0] ? string.Empty : $" and \"{SelectedShow.Display}\"")}."
        : $"No projects match \"{SelectedShow.Display}\".";

    partial void OnFilterChanged(string value) => ApplyFilter();

    partial void OnIsReadingChanged(bool value) => RaiseTexts();

    partial void OnProblemChanged(string value)
    {
        OnPropertyChanged(nameof(HasProblem));
        RaiseTexts();
    }

    private void RaiseTexts()
    {
        OnPropertyChanged(nameof(HasFolder));
        OnPropertyChanged(nameof(FolderText));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(EmptyText));
    }

    public override void OnShown() => Refresh();

    public override void OnHidden() => StopReading();

    public override void Dispose()
    {
        _disposed = true;
        StopReading();
    }

    internal Task WaitForRefreshAsync() => _refreshTask;

    /// <summary>Reads the projects again. Files that haven't changed since last time aren't opened.</summary>
    [RelayCommand]
    public void Refresh() => _refreshTask = RefreshAsync();

    private void StopReading()
    {
        _reading?.Cancel();
        _reading = null;
        IsReading = false;
    }

    private async Task RefreshAsync()
    {
        StopReading();
        if (_disposed)
        {
            return;
        }

        var root = Root;
        if (!string.Equals(root, _listedRoot, StringComparison.OrdinalIgnoreCase))
        {
            _listedRoot = root;
            _all = new(StringComparer.OrdinalIgnoreCase);
            Problem = string.Empty;
        }

        using var stop = new CancellationTokenSource();
        var ct = stop.Token;
        _reading = stop;
        IsReading = true;
        ApplyFilter();

        // The folder and every other drive or share are read apart, so one that doesn't answer only holds up its own projects.
        var known = _all.Values.Select(e => e.Entry).ToList();
        var parts = ProjectLibrary.Outside(root, _main.Settings.SnapshotRecentProjects())
            .GroupBy(p => Path.GetPathRoot(p), StringComparer.OrdinalIgnoreCase)
            .Select(paths => Task.Run(() => (IsFolder: false, Found: new ProjectFolder(ProjectLibrary.Read(paths, known, ct)), Asked: paths.ToList()), ct)).ToList();
        if (root is not null)
        {
            parts.Add(Task.Run(() => (IsFolder: true, Found: ProjectLibrary.List(root, known, ct), Asked: new List<string>()), ct));
        }

        try
        {
            var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await foreach (var part in Task.WhenEach(parts).WithCancellation(ct))
            {
                var (isFolder, found, asked) = await part;
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                foreach (var gone in asked)
                {
                    _all.Remove(gone);
                }

                foreach (var entry in found.Entries)
                {
                    listed.Add(entry.Path);
                    if (!_all.TryGetValue(entry.Path, out var row) || row.Entry != entry)
                    {
                        _all[entry.Path] = new PackageEntryViewModel(entry, this);
                    }
                }

                if (isFolder)
                {
                    Problem = found.Problem;
                }

                ApplyFilter();
            }

            foreach (var gone in _all.Keys.Where(p => !listed.Contains(p)).ToList())
            {
                _all.Remove(gone);
            }

            ApplyFilter();
        }
        catch (OperationCanceledException)
        {
            // Another refresh took over, or the page isn't shown any more.
        }
        finally
        {
            if (ReferenceEquals(_reading, stop))
            {
                _reading = null;
                IsReading = false;
            }
        }
    }

    private void ApplyFilter()
    {
        var filter = Filter.Trim();
        var shown = _all.Values.Where(e => SelectedShow.Value switch
        {
            // A removal remediation has no Sandbox test, and nothing is known about a file that can't be read.
            NotTested => e.Entry is { IsReadable: true, RemediationOnly: false, IsTested: false },
            NotPublished => e.Entry is { IsReadable: true, IsPublished: false },
            _ => true,
        } && e.Matches(filter));
        var byName = StringComparer.CurrentCultureIgnoreCase;
        List<PackageEntryViewModel> next = [.. SelectedSort.Value == ByName
            ? shown.OrderBy(e => e.DisplayName, byName).ThenByDescending(e => e.Entry.Modified).ThenBy(e => e.Entry.Path, byName)
            : shown.OrderByDescending(e => e.Entry.Modified).ThenBy(e => e.DisplayName, byName).ThenBy(e => e.Entry.Path, byName)];

        // The same rows in the same order keep their place on screen.
        if (!next.SequenceEqual(Entries))
        {
            Entries = next;
        }

        RaiseTexts();
    }

    [RelayCommand]
    private async Task OpenProject(PackageEntryViewModel? entry)
    {
        if (entry is { CanOpen: true })
        {
            await _main.OpenProjectAsync(entry.Entry.Path);
        }
    }

    // File Explorer is started from the background, as looking at a slow share first would hold up the window.
    [RelayCommand]
    private Task OpenFolder(PackageEntryViewModel? entry) =>
        entry is null ? Task.CompletedTask : Task.Run(() => Shell.OpenFolder(entry.Entry.Path));

    [RelayCommand]
    private async Task OpenLibrary()
    {
        if (Root is not { } root)
        {
            return;
        }

        try
        {
            await Task.Run(() =>
            {
                Directory.CreateDirectory(root);
                Shell.OpenFolder(root);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _main.ShowToast($"Couldn't open the Projects folder: {ex.Message}");
        }
    }

    [RelayCommand]
    private void ChooseFolder() => _main.GoToSection("settings-general");

    /// <summary>The window reads the list again when the setting changes.</summary>
    [RelayCommand]
    private void UseDefaultFolder() => _main.SettingsPage.ProjectsFolder = AppSettings.DefaultProjectsFolder;
}

/// <summary>One project in the list, with where it is between a first build and Intune.</summary>
public sealed class PackageEntryViewModel(ProjectEntry entry, PackagesPageViewModel page)
{
    public ProjectEntry Entry { get; } = entry;

    public PackagesPageViewModel Page { get; } = page;

    public string FilePath => Entry.Path;

    /// <summary>The name and version, such as "Contoso Agent 2.4.1".</summary>
    public string DisplayName { get; } = $"{(entry.RemediationOnly ? "Remove " : string.Empty)}{entry.Name} {(entry.RemediationOnly ? string.Empty : entry.Version)}".Trim();

    public string Details { get; } = string.Join("  ·  ", new[]
    {
        entry.Publisher, Path.GetFileName(entry.Path), entry.Modified > DateTime.MinValue ? $"Changed {When(entry.Modified.ToLocalTime())}" : string.Empty,
    }.Where(p => p.Length > 0));

    public string IconKey => Entry.RemediationOnly ? "shield-check" : "package";

    public string StatusText => Entry switch
    {
        { IsReadable: false } => "Can't be read",
        { RemediationOnly: true } => "Removal remediation",
        { IsPublished: true } => "Published",
        { TestFailed: true } => "Test failed",
        { IsTested: true } => "Tested",
        { LastBuilt: not null } => "Built",
        _ => "Not built",
    };

    public string StatusTone => Entry switch
    {
        { IsReadable: false } => "Error",
        { RemediationOnly: true } => "Default",
        { IsPublished: true } => "Success",
        { TestFailed: true } => "Error",
        { IsTested: true } => "Success",
        { LastBuilt: not null } => "Accent",
        _ => "Default",
    };

    /// <summary>What the project's record says about its latest build, test and publish.</summary>
    public string History { get; } = !entry.IsReadable ? string.Empty : string.Join("  ·  ", new[]
    {
        entry.RemediationOnly ? string.Empty : entry.LastBuilt is { } built ? $"Built {When(built.ToLocalTime().DateTime)}" : "Not built yet",
        entry.RemediationOnly || entry.LastBuilt is null ? string.Empty
            : entry.LastTested is { } tested ? $"{(entry.TestFailed ? "Failed its test" : "Tested")} {When(tested.ToLocalTime().DateTime)}" : "Not tested",
        entry.LastPublished is not { } published ? entry.RemediationOnly || entry.LastBuilt is not null ? "Not published to Intune" : string.Empty
            : entry.IsPublished ? $"Published to Intune {When(published.ToLocalTime().DateTime)}"
            : $"{(entry.RemediationOnly ? "Published for another scope" : "An earlier build was published")} {When(published.ToLocalTime().DateTime)}",
    }.Where(p => p.Length > 0));

    public bool HasHistory => History.Length > 0;

    public bool HasProblem => !Entry.IsReadable;

    public string ProblemText => $"Couldn't read this project. {Entry.Problem}";

    public bool CanOpen => Entry.IsReadable;

    public string OpenAutomationName => $"Open {DisplayName}";

    public string OpenFolderAutomationName => $"Open folder for {DisplayName}";

    internal bool Matches(string filter) => filter.Length == 0
        || DisplayName.Contains(filter, StringComparison.CurrentCultureIgnoreCase)
        || Entry.Publisher.Contains(filter, StringComparison.CurrentCultureIgnoreCase)
        || Path.GetFileName(Entry.Path).Contains(filter, StringComparison.CurrentCultureIgnoreCase);

    private static string When(DateTime local) => $"{local:d MMM yyyy 'at' HH:mm}";
}
