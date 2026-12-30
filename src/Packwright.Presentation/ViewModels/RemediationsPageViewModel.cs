using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Workflow;

namespace Packwright.App.ViewModels;

/// <summary>Every app's removal remediation in the remediations folder, to open, publish or delete.</summary>
public sealed partial class RemediationsPageViewModel(MainWindowViewModel main) : PageViewModel
{
    private readonly MainWindowViewModel _main = main;
    private readonly BulkRemediationPreferences _bulkPreferences = new();
    private CancellationTokenSource? _bulkCts;
    private int _bulkGeneration;
    private bool _disposed;

    public override string Title => "Remediations";

    public override string Subtitle => "The removal remediation of every app you've built or exported, in one folder.";

    public override string Icon => "shield-check";

    public ObservableCollection<RemediationEntryViewModel> Entries { get; } = [];

    public ObservableCollection<BulkRemediationItemViewModel> BulkResults { get; } = [];

    [ObservableProperty] public partial string Filter { get; set; } = string.Empty;

    [ObservableProperty] public partial bool IsDropTarget { get; set; }

    [ObservableProperty] public partial bool IsGenerating { get; private set; }

    [ObservableProperty] public partial bool IsBulkIndeterminate { get; private set; } = true;

    [ObservableProperty] public partial double BulkProgressValue { get; private set; }

    [ObservableProperty] public partial double BulkProgressMax { get; private set; } = 1;

    [ObservableProperty] public partial string BulkStatusText { get; private set; } = string.Empty;

    [ObservableProperty] public partial string BulkLiveCountsText { get; private set; } = string.Empty;

    [ObservableProperty] public partial bool HasBulkSummary { get; private set; }

    [ObservableProperty] public partial string BulkSummaryTitle { get; private set; } = string.Empty;

    [ObservableProperty] public partial string BulkSummaryTone { get; private set; } = "Success";

    [ObservableProperty] public partial string BulkSummaryDetails { get; private set; } = string.Empty;

    [ObservableProperty] public partial string BulkError { get; private set; } = string.Empty;

    [ObservableProperty] public partial string BulkWarningsText { get; private set; } = string.Empty;

    [ObservableProperty] public partial bool IsBulkResultsExpanded { get; set; } = true;

    /// <summary>A run can replace scripts that are being sent to Intune, so it waits for a publish to finish.</summary>
    public bool CanStartBulk => !IsGenerating && !IsPublishing;

    private bool IsPublishing => _publishing.Count > 0 || _projectPublishes > 0;

    public bool HasBulkLiveCounts => BulkLiveCountsText.Length > 0;

    public bool ShowBulkSummary => !IsGenerating && HasBulkSummary;

    public bool HasBulkSummaryDetails => BulkSummaryDetails.Length > 0;

    public bool HasBulkError => BulkError.Length > 0;

    public bool HasBulkWarnings => BulkWarningsText.Length > 0;

    public bool HasBulkResults => BulkResults.Count > 0;

    public bool ShowBulkResultsList => IsBulkResultsExpanded && HasBulkResults;

    public string BulkResultsToggleLabel => IsBulkResultsExpanded ? "Hide details" : $"Show details ({BulkResults.Count})";

    partial void OnIsGeneratingChanged(bool value)
    {
        NotifyCanStartBulk();
        OnPropertyChanged(nameof(ShowBulkSummary));
        CancelBulkCommand.NotifyCanExecuteChanged();
        foreach (var entry in _all)
        {
            entry.NotifyCanChange();
        }
    }

    private void NotifyCanStartBulk()
    {
        OnPropertyChanged(nameof(CanStartBulk));
        GenerateFromFolderCommand.NotifyCanExecuteChanged();
        GenerateFromFilesCommand.NotifyCanExecuteChanged();
    }

    /// <summary>The remediations being published. They count even when the list no longer shows them.</summary>
    private readonly HashSet<RemediationEntryViewModel> _publishing = [];

    /// <summary>Publishes that a project's own pages started. They go on when that project is closed.</summary>
    private int _projectPublishes;

    internal void OnProjectPublishing(bool started)
    {
        _projectPublishes += started ? 1 : -1;
        NotifyCanStartBulk();
    }

    internal void OnPublishingChanged(RemediationEntryViewModel entry)
    {
        if (entry.IsPublishing ? _publishing.Add(entry) : _publishing.Remove(entry))
        {
            NotifyCanStartBulk();
        }
    }

    /// <summary>Says why a bulk run has to wait when a remediation is being published.</summary>
    private bool WaitsForPublishing()
    {
        if (!IsPublishing)
        {
            return false;
        }

        _main.ShowToast("Wait for publishing to finish, then try again.");
        return true;
    }

    partial void OnBulkLiveCountsTextChanged(string value) => OnPropertyChanged(nameof(HasBulkLiveCounts));

    partial void OnHasBulkSummaryChanged(bool value) => OnPropertyChanged(nameof(ShowBulkSummary));

    partial void OnBulkSummaryDetailsChanged(string value) => OnPropertyChanged(nameof(HasBulkSummaryDetails));

    partial void OnBulkErrorChanged(string value) => OnPropertyChanged(nameof(HasBulkError));

    partial void OnBulkWarningsTextChanged(string value) => OnPropertyChanged(nameof(HasBulkWarnings));

    partial void OnIsBulkResultsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowBulkResultsList));
        OnPropertyChanged(nameof(BulkResultsToggleLabel));
    }

    public override void Dispose()
    {
        _disposed = true;
        try
        {
            _bulkCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public string? Root => _main.Settings.RemediationsRoot;

    public bool HasFolder => Root is not null;

    public bool HasEntries => Entries.Count > 0;

    public bool ShowEmpty => HasFolder && !HasEntries;

    public string FolderText => Root ?? string.Empty;

    public string CountText => Entries.Count switch
    {
        0 when _all.Count > 0 && Filter.Trim().Length > 0 => "No matching remediations",
        0 => "No remediations yet",
        1 => "1 remediation",
        var n => $"{n} remediations",
    };

    public string EmptyText => _all.Count > 0 && Filter.Trim().Length > 0
        ? $"No remediations match \"{Filter.Trim()}\"."
        : "Build a package or export its removal remediation, and the remediation appears here.";

    private IReadOnlyList<RemediationEntryViewModel> _all = [];

    public override void OnShown() => Refresh();

    partial void OnFilterChanged(string value) => ApplyFilter();

    /// <summary>Reads the remediations folder again.</summary>
    [RelayCommand]
    public void Refresh()
    {
        if (Root is not { } root)
        {
            _all = [];
            ApplyFilter();
            return;
        }

        var activeByFolder = _all
            .Where(e => e.IsPublishing)
            .ToDictionary(e => NormalizeFolder(e.Folder), StringComparer.OrdinalIgnoreCase);

        IReadOnlyList<RemediationEntry> listed;
        try
        {
            listed = RemediationLibrary.List(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _all = [];
            ApplyFilter();
            _main.ShowToast($"Couldn't read the remediations folder: {ex.Message}");
            return;
        }

        var next = new List<RemediationEntryViewModel>(listed.Count);
        foreach (var item in listed)
        {
            var key = NormalizeFolder(item.Folder);
            if (activeByFolder.TryGetValue(key, out var active))
            {
                active.Reload();
                next.Add(active);
                continue;
            }

            if (ImportManualResult(item.Folder))
            {
                next.Add(new RemediationEntryViewModel(new RemediationEntry(item.Folder, RemediationLibrary.ReadRecord(item.Folder)), this));
            }
            else
            {
                next.Add(new RemediationEntryViewModel(item, this));
            }
        }

        _all = next;
        ApplyFilter();
    }

    private static string NormalizeFolder(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Path.TrimEndingDirectorySeparator(path);
        }
    }

    private static RemovalScope? FallbackScope(RemediationRecord record) =>
        record.Scope.Contains("user", StringComparison.OrdinalIgnoreCase)
            ? RemovalScope.InstalledByUsers
            : record.Scope.Length > 0 ? RemovalScope.Everywhere : null;

    private bool ImportManualResult(string folder)
    {
        if (IntunePublisher.ReadManualResult(folder) is not { Succeeded: true, ScriptId.Length: > 0 } manual)
        {
            return false;
        }

        try
        {
            var record = RemediationLibrary.ReadRecord(folder);
            var publication = manual.ToPublishedRemediation(string.IsNullOrWhiteSpace(manual.DisplayName) ? FallbackScope(record) : null);
            publication.ScriptsHash = RemediationLibrary.ScriptsHash(folder);
            RemediationLibrary.AddPublication(folder, publication);
            SyncPublicationToOpenSession(folder, publication);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void SyncPublicationToOpenSession(string entryFolder, PublishedRemediation publication)
    {
        if (_main.Session is { } session
            && _main.LibraryFolderFor(session) is { } folder
            && string.Equals(NormalizeFolder(folder), NormalizeFolder(entryFolder), StringComparison.OrdinalIgnoreCase))
        {
            _main.RecordRemediationPublication(session, publication);
        }
    }

    private void ApplyFilter()
    {
        var filter = Filter.Trim();
        Entries.Clear();
        foreach (var entry in _all.Where(e => filter.Length == 0
            || e.AppName.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || e.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || e.Record.Scope.Contains(filter, StringComparison.OrdinalIgnoreCase)))
        {
            Entries.Add(entry);
        }

        OnPropertyChanged(nameof(HasFolder));
        OnPropertyChanged(nameof(HasEntries));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(FolderText));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(EmptyText));
    }

    [RelayCommand]
    private void OpenLibrary()
    {
        if (Root is not { } root)
        {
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
    private void ChooseFolder() => _main.GoToSection("settings-general");

    [RelayCommand]
    private void UseDefaultFolder()
    {
        _main.SettingsPage.RemediationsFolder = AppSettings.DefaultRemediationsFolder;
        Refresh();
    }

    [RelayCommand(CanExecute = nameof(CanStartBulk))]
    private async Task GenerateFromFolder()
    {
        var folder = await _main.Dialogs.PickFolderAsync("Choose a folder of installers");
        if (!string.IsNullOrWhiteSpace(folder))
        {
            await StartBulkFromPathsAsync([folder]);
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartBulk))]
    private async Task GenerateFromFiles()
    {
        var files = await _main.Dialogs.OpenFilesAsync("Choose installers", FileTypes.BulkRemediationInstallers, FileTypes.AllFiles);
        if (files.Count > 0)
        {
            await StartBulkFromPathsAsync(files);
        }
    }

    /// <summary>Opens the bulk options dialog for <paramref name="paths"/> and runs bulk generation if confirmed.</summary>
    public async Task StartBulkFromPathsAsync(IReadOnlyList<string> paths)
    {
        if (IsGenerating || _disposed)
        {
            return;
        }

        var clean = paths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (clean.Count == 0 || WaitsForPublishing())
        {
            return;
        }

        var dialog = new BulkRemediationDialogViewModel(_main, clean, _bulkPreferences);
        while (true)
        {
            var confirmed = await _main.Dialogs.ShowAsync(dialog);
            if (_disposed)
            {
                return;
            }

            if (!confirmed && dialog.TakeWantsOutputFolder())
            {
                var picked = await _main.Dialogs.PickFolderAsync("Choose where to keep the removal remediations");
                if (!string.IsNullOrWhiteSpace(picked))
                {
                    dialog.OutputFolder = picked;
                }

                continue;
            }

            if (!confirmed)
            {
                return;
            }

            break;
        }

        if (WaitsForPublishing())
        {
            return;
        }

        dialog.SavePreferences(_bulkPreferences);
        var outputRoot = dialog.NormalizedOutputFolder;
        if (dialog.NeedsOutputFolder || !string.Equals(Root, outputRoot, StringComparison.OrdinalIgnoreCase))
        {
            _main.SettingsPage.RemediationsFolder = outputRoot;
        }

        await RunBulkAsync(clean, outputRoot, dialog.BuildOptions());
    }

    private async Task RunBulkAsync(IReadOnlyList<string> inputPaths, string outputRoot, BulkRemediationOptions options)
    {
        if (IsGenerating || _disposed)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _bulkCts = cts;
        var generation = ++_bulkGeneration;

        IsGenerating = true;
        IsBulkIndeterminate = true;
        BulkProgressValue = 0;
        BulkProgressMax = 1;
        BulkStatusText = "Scanning for installers…";
        BulkLiveCountsText = string.Empty;
        HasBulkSummary = false;
        BulkSummaryTitle = string.Empty;
        BulkSummaryDetails = string.Empty;
        BulkError = string.Empty;
        BulkWarningsText = string.Empty;
        BulkResults.Clear();
        NotifyBulkResultsChanged();

        var liveCreated = 0;
        var liveUpdated = 0;
        var liveUnchanged = 0;
        var liveSkipped = 0;
        var liveFailed = 0;

        var progress = new UiProgress<BulkRemediationProgress>(update =>
        {
            if (_disposed || generation != _bulkGeneration || !IsGenerating)
            {
                return;
            }

            IsBulkIndeterminate = update.Stage == BulkRemediationStage.Discovering || update.Total <= 0;
            BulkProgressMax = Math.Max(1, update.Total);
            BulkProgressValue = Math.Clamp(update.Completed, 0, Math.Max(1, update.Total));

            if (cts.IsCancellationRequested)
            {
                BulkStatusText = "Stopping…";
            }
            else
            {
                var file = string.IsNullOrWhiteSpace(update.CurrentFile) ? string.Empty : Path.GetFileName(update.CurrentFile);
                var current = update.Total > 0 ? Math.Min(update.Completed + 1, update.Total) : update.Completed;
                BulkStatusText = update.Stage switch
                {
                    BulkRemediationStage.Discovering => "Scanning for installers…",
                    BulkRemediationStage.Analysing when update.Total > 0 && file.Length > 0 => $"Reading installers ({current} of {update.Total}) — {file}",
                    BulkRemediationStage.Analysing => "Reading installers…",
                    BulkRemediationStage.Generating when update.Total > 0 && file.Length > 0 => $"Generating remediations ({current} of {update.Total}) — {file}",
                    _ => "Generating remediations…",
                };
            }

            if (update.LatestResult is { } latest)
            {
                switch (latest.Outcome)
                {
                    case BulkRemediationOutcome.Created:
                        liveCreated++;
                        break;
                    case BulkRemediationOutcome.Updated:
                        liveUpdated++;
                        break;
                    case BulkRemediationOutcome.Unchanged:
                        liveUnchanged++;
                        break;
                    case BulkRemediationOutcome.Skipped:
                        liveSkipped++;
                        break;
                    case BulkRemediationOutcome.Failed:
                        liveFailed++;
                        break;
                }

                BulkLiveCountsText = FormatCounts(liveCreated, liveUpdated, liveUnchanged, liveSkipped, liveFailed);
            }
        });

        BulkRemediationResult? result = null;
        string? fatalError = null;
        var cancelledByException = false;
        try
        {
            result = await Task.Run(() => BulkRemediation.GenerateAsync(inputPaths, outputRoot, options, progress, cts.Token));
        }
        catch (OperationCanceledException)
        {
            cancelledByException = true;
        }
        catch (Exception ex) when (ex is SigningException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            fatalError = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_bulkCts, cts))
            {
                _bulkCts = null;
            }

            cts.Dispose();
            IsGenerating = false;
        }

        if (_disposed || generation != _bulkGeneration)
        {
            return;
        }

        if (fatalError is not null)
        {
            BulkError = fatalError;
            BulkSummaryTitle = "Couldn't generate remediations";
            BulkSummaryTone = "Error";
            BulkSummaryDetails = string.Empty;
            HasBulkSummary = true;
            Refresh();
            return;
        }

        if (cancelledByException && result is null)
        {
            BulkSummaryTitle = "Stopped before generating any remediations";
            BulkSummaryTone = "Warning";
            BulkSummaryDetails = string.Empty;
            HasBulkSummary = true;
            Refresh();
            return;
        }

        if (result is not null)
        {
            ApplyBulkResult(result);
            Refresh();
        }
    }

    private void ApplyBulkResult(BulkRemediationResult result)
    {
        BulkResults.Clear();
        foreach (var item in result.Items)
        {
            BulkResults.Add(new BulkRemediationItemViewModel(item, this));
        }

        NotifyBulkResultsChanged();

        var countsText = FormatCounts(result.CreatedCount, result.UpdatedCount, result.UnchangedCount, result.SkippedCount, result.FailedCount);
        if (result.Items.Count == 0)
        {
            BulkSummaryTitle = result.Cancelled ? "Stopped before generating any remediations" : "No supported installers found";
            BulkSummaryTone = "Warning";
            BulkSummaryDetails = result.IgnoredFileCount > 0
                ? $"Ignored {PackageWorkflow.Plural(result.IgnoredFileCount, "other file")} in the selected folders."
                : "Choose a folder or files with .msi, .exe, .msix or .appx installers.";
        }
        else
        {
            BulkSummaryTitle = result.Cancelled
                ? $"Stopped — {countsText}"
                : result.FailedCount > 0 && result.CreatedCount == 0 && result.UpdatedCount == 0 && result.UnchangedCount == 0
                    ? $"Couldn't generate remediations ({countsText})"
                    : countsText;
            BulkSummaryTone = result.FailedCount > 0 && result.CreatedCount == 0 && result.UpdatedCount == 0 && result.UnchangedCount == 0
                ? "Error"
                : result.Cancelled || result.FailedCount > 0 || result.SkippedCount > 0
                    ? "Warning"
                    : "Success";
            BulkSummaryDetails = result.IgnoredFileCount > 0
                ? $"Ignored {PackageWorkflow.Plural(result.IgnoredFileCount, "other file")} in the selected folders."
                : string.Empty;
        }

        BulkWarningsText = string.Join(Environment.NewLine, result.Warnings.Where(w => !string.IsNullOrWhiteSpace(w)));
        IsBulkResultsExpanded = result.FailedCount > 0 || result.SkippedCount > 0 || result.Items.Count <= 10;
        HasBulkSummary = true;

        var touched = result.CreatedCount + result.UpdatedCount;
        if (result.Cancelled)
        {
            _main.ShowToast(touched > 0 ? $"Stopped after updating {PackageWorkflow.Plural(touched, "remediation")}." : "Stopped bulk remediation generation.");
        }
        else if (touched > 0)
        {
            _main.ShowToast($"Bulk generation finished: {countsText}.");
        }
    }

    private static string FormatCounts(int created, int updated, int unchanged, int skipped, int failed)
    {
        var parts = new List<string>(5);
        if (created > 0)
        {
            parts.Add($"{created} created");
        }

        if (updated > 0)
        {
            parts.Add($"{updated} updated");
        }

        if (unchanged > 0)
        {
            parts.Add($"{unchanged} unchanged");
        }

        if (skipped > 0)
        {
            parts.Add($"{skipped} skipped");
        }

        if (failed > 0)
        {
            parts.Add($"{failed} failed");
        }

        return string.Join(" · ", parts);
    }

    private void NotifyBulkResultsChanged()
    {
        OnPropertyChanged(nameof(HasBulkResults));
        OnPropertyChanged(nameof(ShowBulkResultsList));
        OnPropertyChanged(nameof(BulkResultsToggleLabel));
    }

    [RelayCommand(CanExecute = nameof(IsGenerating))]
    private void CancelBulk()
    {
        if (_bulkCts is { IsCancellationRequested: false } cts)
        {
            BulkStatusText = "Stopping…";
            cts.Cancel();
        }
    }

    [RelayCommand]
    private void ToggleBulkResults() => IsBulkResultsExpanded = !IsBulkResultsExpanded;

    [RelayCommand]
    private void DismissBulkSummary()
    {
        HasBulkSummary = false;
        BulkSummaryTitle = string.Empty;
        BulkSummaryDetails = string.Empty;
        BulkError = string.Empty;
        BulkWarningsText = string.Empty;
        BulkResults.Clear();
        NotifyBulkResultsChanged();
    }

    [RelayCommand]
    private void OpenBulkItemFolder(BulkRemediationItemViewModel? item)
    {
        if (item is { OutputFolder.Length: > 0 } && Directory.Exists(item.OutputFolder))
        {
            Shell.OpenFolder(item.OutputFolder);
        }
    }

    [RelayCommand]
    private async Task OpenBulkItemProject(BulkRemediationItemViewModel? item)
    {
        if (item is { HasProject: true, ProjectPath: { } path })
        {
            await _main.OpenProjectAsync(path);
        }
    }

    [RelayCommand]
    private void OpenFolder(RemediationEntryViewModel? entry)
    {
        if (entry is not null)
        {
            Shell.OpenFolder(entry.Folder);
        }
    }

    [RelayCommand]
    private async Task OpenProject(RemediationEntryViewModel? entry)
    {
        if (entry is { HasProject: true })
        {
            await _main.OpenProjectAsync(entry.ProjectPath);
        }
    }

    [RelayCommand]
    private async Task Copy(RemediationEntryViewModel? entry)
    {
        if (entry is not null)
        {
            await _main.Dialogs.CopyTextAsync(entry.CommandText);
            _main.ShowToast("Copied the remediation publish command.");
        }
    }

    /// <summary>Publishes the remediation from its folder, updating the one published before in each tenant.</summary>
    [RelayCommand]
    private async Task Publish(RemediationEntryViewModel? entry)
    {
        if (entry is null || !entry.CanChange)
        {
            return;
        }

        if (!IntunePublisher.CanReportResult(Path.Combine(entry.Folder, RemovalRemediation.PublishFile)))
        {
            entry.Error = "These scripts were made by an earlier version of Packwright. Build or export the app's remediation again, then publish.";
            return;
        }

        if (ImportManualResult(entry.Folder))
        {
            entry.Reload();
        }

        entry.IsPublishing = true;
        entry.Error = null;
        entry.Warnings = string.Empty;
        try
        {
            var scriptsHash = RemediationLibrary.ScriptsHash(entry.Folder);
            var result = await IntunePublisher.RunRemediationAsync(entry.Folder, entry.Record.Published, _main.PublishRunner);
            if (result.Succeeded && result.ScriptId.Length > 0)
            {
                var publication = result.ToPublishedRemediation(string.IsNullOrWhiteSpace(result.DisplayName) ? FallbackScope(entry.Record) : null);
                publication.ScriptsHash = scriptsHash;
                RemediationLibrary.AddPublication(entry.Folder, publication);

                // The open project for this app keeps the same record.
                SyncPublicationToOpenSession(entry.Folder, publication);

                entry.Warnings = string.Join(Environment.NewLine, result.Warnings);
                entry.Reload();
                _main.ShowToast(publication.Updated ? $"Updated {entry.DisplayName} in Intune." : $"Published {entry.DisplayName} to Intune.");
            }
            else
            {
                entry.Error = result.Error ?? "Publishing finished without saying which remediation it created. Check Intune.";
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            entry.Error = $"Couldn't publish: {ex.Message}";
        }
        finally
        {
            entry.IsPublishing = false;
        }
    }

    [RelayCommand]
    private async Task Delete(RemediationEntryViewModel? entry)
    {
        if (entry is null || !entry.CanChange || Root is not { } root)
        {
            return;
        }

        var answer = await _main.Dialogs.AskAsync("Delete this remediation from the folder?",
            $"Deletes {entry.AppName} and its scripts from the remediations folder. It stays in Intune and in its project, and the next build or export adds it here again.\n\n{entry.Folder}",
            "Delete", "Cancel");
        if (answer != 0 || !entry.CanChange)
        {
            return;
        }

        try
        {
            RemediationLibrary.Delete(root, entry.Folder);
            Refresh();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            entry.Error = $"Couldn't delete it: {ex.Message}";
        }
    }
}

/// <summary>One app's remediation in the remediations folder.</summary>
public sealed partial class RemediationEntryViewModel : ObservableObject
{
    public RemediationEntryViewModel(RemediationEntry entry, RemediationsPageViewModel page)
    {
        Folder = entry.Folder;
        Record = entry.Record;
        Page = page;
    }

    public RemediationsPageViewModel Page { get; }

    public string Folder { get; }

    public RemediationRecord Record { get; private set; }

    public string AppName => Record.AppName;

    public string DisplayName => Record.DisplayName.Length > 0 ? Record.DisplayName : $"Remove {Record.AppName}";

    public string Details
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Record.Publisher))
            {
                parts.Add(Record.Publisher);
            }

            if (Record.Scope.Length > 0)
            {
                parts.Add(Record.Scope);
            }

            if (Record.Saved > DateTimeOffset.MinValue)
            {
                parts.Add($"Updated {Record.Saved.ToLocalTime():d MMM yyyy 'at' HH:mm}");
            }

            return string.Join("  ·  ", parts);
        }
    }

    private PublishedRemediation? LastPublished => Record.Published.OrderBy(p => p.PublishedAt).LastOrDefault();

    public bool IsPublished => LastPublished is not null;

    public string PublishedText => LastPublished is { } last
        ? $"{(last.Updated ? "Updated" : "Published")} in Intune on {last.PublishedAt.ToLocalTime():d MMM yyyy 'at' HH:mm}"
        : "Not published to Intune";

    /// <summary>The scripts changed since the last publish, so Intune still runs the earlier ones.</summary>
    public bool HasUnpublishedChanges => LastPublished is { } last && last.ScriptsHash.Length > 0
        && RemediationLibrary.ScriptsHash(Folder) is { Length: > 0 } hash && hash != last.ScriptsHash;

    public string PublishLabel => IsPublished ? "Update in Intune" : "Publish to Intune";

    public string PublishAutomationName => $"{PublishLabel}: {DisplayName}";

    public string OpenFolderAutomationName => $"Open folder for {DisplayName}";

    public string OpenProjectAutomationName => $"Open project for {DisplayName}";

    public string CopyAutomationName => $"Copy publish command for {DisplayName}";

    public string DeleteAutomationName => $"Delete {DisplayName} from the remediations folder";

    public string CommandText => IntunePublisher.RemediationCommandText(Record.Published);

    public bool HasProject => Record.ProjectPath.Length > 0 && File.Exists(Record.ProjectPath);

    public string ProjectPath => Record.ProjectPath;

    [ObservableProperty] public partial bool IsPublishing { get; set; }

    /// <summary>Publishing and deleting wait for a bulk run, which can be replacing the same scripts.</summary>
    public bool CanChange => !IsPublishing && !Page.IsGenerating;

    internal void NotifyCanChange() => OnPropertyChanged(nameof(CanChange));

    partial void OnIsPublishingChanged(bool value)
    {
        NotifyCanChange();
        Page.OnPublishingChanged(this);
    }

    [ObservableProperty] public partial string? Error { get; set; }

    [ObservableProperty] public partial string Warnings { get; set; } = string.Empty;

    public bool HasError => !string.IsNullOrEmpty(Error);

    public bool HasWarnings => Warnings.Length > 0;

    partial void OnErrorChanged(string? value) => OnPropertyChanged(nameof(HasError));

    partial void OnWarningsChanged(string value) => OnPropertyChanged(nameof(HasWarnings));

    /// <summary>Reads the record again after a publish.</summary>
    public void Reload()
    {
        Record = RemediationLibrary.ReadRecord(Folder);
        OnPropertyChanged(nameof(Record));
        OnPropertyChanged(nameof(AppName));
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(IsPublished));
        OnPropertyChanged(nameof(PublishedText));
        OnPropertyChanged(nameof(HasUnpublishedChanges));
        OnPropertyChanged(nameof(PublishLabel));
        OnPropertyChanged(nameof(PublishAutomationName));
        OnPropertyChanged(nameof(OpenFolderAutomationName));
        OnPropertyChanged(nameof(OpenProjectAutomationName));
        OnPropertyChanged(nameof(CopyAutomationName));
        OnPropertyChanged(nameof(DeleteAutomationName));
        OnPropertyChanged(nameof(CommandText));
        OnPropertyChanged(nameof(HasProject));
        OnPropertyChanged(nameof(ProjectPath));
        OnPropertyChanged(nameof(Details));
    }
}

/// <summary>One installer's outcome from a bulk removal remediation run.</summary>
public sealed class BulkRemediationItemViewModel
{
    public BulkRemediationItemViewModel(BulkRemediationItemResult item, RemediationsPageViewModel page)
    {
        Item = item;
        Page = page;
        var paths = item.SourcePaths.Count > 0 ? item.SourcePaths : [item.SourcePath];
        var primaryName = Path.GetFileName(item.SourcePath);
        if (string.IsNullOrEmpty(primaryName))
        {
            primaryName = item.SourcePath;
        }

        FileName = paths.Count > 1 ? $"{primaryName} (+{paths.Count - 1} more)" : primaryName;
        SourceTooltip = string.Join(Environment.NewLine, paths);
        Title = !string.IsNullOrWhiteSpace(item.DisplayName)
            ? item.DisplayName
            : !string.IsNullOrWhiteSpace(item.AppName)
                ? item.AppName
                : FileName;
        Subtitle = string.Join("  ·  ", new[] { item.Publisher.Trim(), string.Equals(Title, FileName, StringComparison.OrdinalIgnoreCase) ? string.Empty : FileName }
            .Where(p => p.Length > 0));

        var detailParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(item.Message))
        {
            detailParts.Add(item.Message.Trim());
        }

        foreach (var warning in item.Warnings)
        {
            if (!string.IsNullOrWhiteSpace(warning))
            {
                detailParts.Add(warning.Trim());
            }
        }

        DetailText = string.Join(" ", detailParts);
    }

    public BulkRemediationItemResult Item { get; }

    public RemediationsPageViewModel Page { get; }

    public string Title { get; }

    public string FileName { get; }

    /// <summary>The app's publisher, and the file unless it's the title.</summary>
    public string Subtitle { get; }

    public bool HasSubtitle => Subtitle.Length > 0;

    public string SourceTooltip { get; }

    public string DetailText { get; }

    public bool HasDetail => DetailText.Length > 0;

    public string? OutputFolder => Item.OutputFolder;

    public bool HasOutputFolder => !string.IsNullOrEmpty(OutputFolder) && Directory.Exists(OutputFolder);

    /// <summary>The project whose scripts were kept.</summary>
    public string? ProjectPath => Item.ProjectPath;

    public bool HasProject => !string.IsNullOrEmpty(ProjectPath) && File.Exists(ProjectPath);

    public string OpenProjectAutomationName => $"Open project for {Title}";

    public BulkRemediationOutcome Outcome => Item.Outcome;

    public string OutcomeLabel => Outcome switch
    {
        BulkRemediationOutcome.Created => "Created",
        BulkRemediationOutcome.Updated => "Updated",
        BulkRemediationOutcome.Unchanged => "Unchanged",
        BulkRemediationOutcome.Skipped => "Skipped",
        _ => "Failed",
    };

    public string OutcomeTone => Outcome switch
    {
        BulkRemediationOutcome.Created => "Success",
        BulkRemediationOutcome.Updated => "Accent",
        BulkRemediationOutcome.Unchanged => "Default",
        BulkRemediationOutcome.Skipped => "Warning",
        _ => "Error",
    };

    public string OpenFolderAutomationName => $"Open folder for {Title}";
}
