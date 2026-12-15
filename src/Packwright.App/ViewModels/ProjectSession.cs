using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Packwright.Core;
using Packwright.Core.Models;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;
using Packwright.Core.Workflow;

namespace Packwright.App.ViewModels;

/// <summary>The open project, its file, unsaved changes and current problems.</summary>
public sealed partial class ProjectSession : ObservableObject
{
    private string _savedSnapshot;
    private string _lastSnapshot;
    private string _sourceHash = string.Empty;
    private string? _sourceMetadata;
    private CancellationTokenSource? _sourceCheck;

    public ProjectSession(PackageProject project, string? path)
    {
        Project = project;
        Project.FilePath = path;
        _savedSnapshot = path is null ? string.Empty : ProjectSerializer.Serialize(project);
        _lastSnapshot = string.Empty;

        // Values filled in from the app's details follow them when they change.
        var before = new Dictionary<string, string>();
        project.App.PropertyChanging += (_, e) =>
        {
            if (LinkedValue(e.PropertyName) is { } value)
            {
                before[e.PropertyName!] = value;
            }
        };
        project.App.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is { } name && before.Remove(name, out var old))
            {
                ProjectLinks.Follow(project, name, old, LinkedValue(name));
            }
        };
    }

    private string? LinkedValue(string? property) => property switch
    {
        nameof(AppInfo.Version) => Project.App.Version,
        nameof(AppInfo.Name) => Project.App.Name,
        nameof(AppInfo.Vendor) => Project.App.Vendor,
        nameof(AppInfo.Architecture) => Project.App.Architecture,
        _ => null,
    };

    public PackageProject Project { get; }

    /// <summary>Rebind the editors to a reviewed copy, keeping the original on-disk baseline for Save and Discard.</summary>
    public ProjectSession WithChanges(PackageProject updated)
    {
        var session = new ProjectSession(updated, FilePath) { _savedSnapshot = this._savedSnapshot };
        session.StepsToReview.UnionWith(StepsToReview);
        return session;
    }

    public string? FilePath => Project.FilePath;

    public string DisplayName => string.IsNullOrWhiteSpace(Project.App.DisplayTitle)
        ? (FilePath is null ? "New package" : Path.GetFileNameWithoutExtension(FilePath))
        : Project.App.DisplayTitle;

    [ObservableProperty] public partial bool IsDirty { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowRebuildNotice))]
    public partial bool IsCheckingSources { get; private set; }

    public bool ShowRebuildNotice => !IsCheckingSources && Workflow?.ChangedSinceBuild == true;

    public ObservableCollection<ValidationIssue> Issues { get; } = [];

    /// <summary>Imported steps carried over as PowerShell that haven't been checked yet.</summary>
    public HashSet<Guid> StepsToReview { get; } = [];

    /// <summary>Where the package is in the workflow, and what to do next.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowRebuildNotice))]
    public partial WorkflowState? Workflow { get; set; }

    public int ErrorCount => Issues.Count(i => i.Severity == IssueSeverity.Error);

    public int WarningCount => Issues.Count(i => i.Severity == IssueSeverity.Warning);

    public event EventHandler? Changed;

    /// <summary>Compares the project with the last check and refreshes problems when it changed. Returns true when it changed.</summary>
    public bool Refresh(bool force = false)
    {
        var snapshot = ProjectSerializer.Serialize(Project);
        if (!force && snapshot == _lastSnapshot)
        {
            return false;
        }

        _lastSnapshot = snapshot;
        IsDirty = snapshot != _savedSnapshot;
        var issues = ProjectValidator.Validate(Project);
        Issues.Clear();
        foreach (var issue in issues.OrderByDescending(i => i.Severity))
        {
            Issues.Add(issue);
        }

        // A refresh happens on the UI thread, sometimes on every keystroke. Only use
        // a digest computed in the background, never open large installers from here.
        Workflow = PackageWorkflow.Evaluate(Project, issues, _sourceHash);
        OnPropertyChanged(nameof(ErrorCount));
        OnPropertyChanged(nameof(WarningCount));
        OnPropertyChanged(nameof(DisplayName));
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void CancelSourceCheck() => _sourceCheck?.Cancel();

    /// <summary>
    /// Poll names, sizes and write times cheaply. Explicit checks always read the bytes,
    /// including when a replacement installer has the original size and timestamp.
    /// Returns true when the workflow should be refreshed.
    /// </summary>
    public async Task<bool> CheckSourcesAsync(bool full)
    {
        var build = Project.Status.LastBuildFingerprint;
        if (!ProjectFingerprint.TracksSources(build) || (!full && _sourceCheck is not null))
        {
            return false;
        }

        CancelSourceCheck();
        using var check = new CancellationTokenSource();
        _sourceCheck = check;
        var sources = PackageSources.Capture(Project);
        var previous = _sourceMetadata;
        IsCheckingSources = full;
        try
        {
            var metadata = await Task.Run(() => PackageSources.TryCompute(sources, metadataOnly: true, ct: check.Token));
            if (!full && metadata == previous && (metadata.Length == 0 || _sourceHash.Length != 0))
            {
                return false;
            }

            check.Token.ThrowIfCancellationRequested();
            IsCheckingSources = true;
            // If a file is missing, don't keep reading the other installers on every poll.
            var digest = metadata.Length == 0 ? string.Empty
                : await Task.Run(() => PackageSources.TryCompute(sources, ct: check.Token));
            if (check.IsCancellationRequested || build != Project.Status.LastBuildFingerprint
                || !sources.SequenceEqual(PackageSources.Capture(Project)))
            {
                return false;
            }

            _sourceMetadata = metadata;
            var changed = digest != _sourceHash || metadata != previous;
            _sourceHash = digest;
            return full || changed;
        }
        catch (OperationCanceledException) when (check.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            if (_sourceCheck == check)
            {
                _sourceCheck = null;
                IsCheckingSources = false;
            }
        }
    }

    /// <summary>True when the project file holds every change, so status updates can be saved without asking.</summary>
    public bool IsSavedAndClean => FilePath is not null && ProjectSerializer.Serialize(Project) == _savedSnapshot;

    // Two projects saved side by side must not replace each other's Package folders.
    // Keep a legacy "Output" destination on ordinary saves. A copy gets its own folder.
    public static string DefaultOutput(string projectPath)
    {
        var name = Path.GetFileNameWithoutExtension(projectPath).TrimEnd(' ', '.');
        return Path.Combine("Output", name.Length == 0 ? "Package" : name);
    }

    public void Save(string path)
    {
        var folder = Project.Intune.OutputFolder;
        var newFile = FilePath is null || !string.Equals(FilePath, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);
        if (newFile && (folder == "Output" || (FilePath is not null && folder == DefaultOutput(FilePath))))
        {
            Project.Intune.OutputFolder = DefaultOutput(path);
        }

        try
        {
            ProjectSerializer.Save(Project, path);
        }
        catch
        {
            Project.Intune.OutputFolder = folder;
            throw;
        }

        _savedSnapshot = ProjectSerializer.Serialize(Project);
        _lastSnapshot = string.Empty;
        OnPropertyChanged(nameof(FilePath));
        Refresh(force: true);
    }
}
