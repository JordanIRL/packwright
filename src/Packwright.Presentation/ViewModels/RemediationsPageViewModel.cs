using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;

namespace Packwright.App.ViewModels;

/// <summary>Every app's removal remediation in the remediations folder, to open, publish or delete.</summary>
public sealed partial class RemediationsPageViewModel(MainWindowViewModel main) : PageViewModel
{
    private readonly MainWindowViewModel _main = main;

    public override string Title => "Remediations";

    public override string Subtitle => "The removal remediation of every app you've built or exported, in one folder.";

    public override string Icon => "shield-check";

    public ObservableCollection<RemediationEntryViewModel> Entries { get; } = [];

    [ObservableProperty] public partial string Filter { get; set; } = string.Empty;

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
        if (entry is null || entry.IsPublishing)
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
        if (entry is null || entry.IsPublishing || Root is not { } root)
        {
            return;
        }

        var answer = await _main.Dialogs.AskAsync("Delete this remediation from the folder?",
            $"Deletes {entry.AppName} and its scripts from the remediations folder. It stays in Intune and in its project, and the next build or export adds it here again.\n\n{entry.Folder}",
            "Delete", "Cancel");
        if (answer != 0 || entry.IsPublishing)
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
