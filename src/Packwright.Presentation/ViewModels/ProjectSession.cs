using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using Packwright.Core;
using Packwright.Core.Catalog;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;
using Packwright.Core.Workflow;

namespace Packwright.App.ViewModels;

/// <summary>The open project, its file, unsaved changes and current problems.</summary>
public sealed partial class ProjectSession : ObservableObject, IDisposable
{
    private readonly Func<ToolkitInfo?>? _getToolkit;
    private readonly Func<string?>? _getDefaultLogo;
    private readonly Func<string?>? _getDefaultDarkLogo;
    private readonly Func<string?>? _getDefaultTaskbarIcon;
    private readonly Func<string?>? _getExtensionLibraryRoot;
    private readonly Func<IScriptSigner>? _getSigner;
    private readonly Dictionary<string, string> _linkedBefore = [];
    private readonly HashSet<INotifyPropertyChanged> _trackedObjects = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<INotifyCollectionChanged> _trackedCollections = new(ReferenceEqualityComparer.Instance);
    private readonly object _issuesLock = new();
    private int _errorCount;
    private int _warningCount;
    private string _savedSnapshot;
    private string _lastSnapshot;
    private string _sourceHash = string.Empty;
    private string? _sourceMetadata;
    private CancellationTokenSource? _sourceCheck;
    private bool _modelDirty = true;
    private int _changes;
    private int _changesSeen;
    private bool _disposed;

    public ProjectSession(
        PackageProject project,
        string? path,
        Func<ToolkitInfo?>? getToolkit = null,
        Func<string?>? getDefaultLogo = null,
        Func<string?>? getDefaultDarkLogo = null,
        Func<string?>? getDefaultTaskbarIcon = null,
        Func<string?>? getExtensionLibraryRoot = null,
        Func<IScriptSigner>? getSigner = null)
    {
        _getToolkit = getToolkit;
        _getDefaultLogo = getDefaultLogo;
        _getDefaultDarkLogo = getDefaultDarkLogo;
        _getDefaultTaskbarIcon = getDefaultTaskbarIcon;
        _getExtensionLibraryRoot = getExtensionLibraryRoot;
        _getSigner = getSigner;
        Project = project;
        Project.FilePath = NormalizeFilePath(path);
        _savedSnapshot = Project.FilePath is null ? string.Empty : ProjectSerializer.Serialize(project);
        _lastSnapshot = string.Empty;

        // Values filled in from the app's details follow them when they change.
        project.App.PropertyChanging += OnAppPropertyChanging;
        project.App.PropertyChanged += OnAppPropertyChanged;
        project.Intune.PropertyChanging += OnAppPropertyChanging;
        project.Intune.PropertyChanged += OnAppPropertyChanged;
        TrackProject(project);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelSourceCheck();
        Project.App.PropertyChanging -= OnAppPropertyChanging;
        Project.App.PropertyChanged -= OnAppPropertyChanged;
        Project.Intune.PropertyChanging -= OnAppPropertyChanging;
        Project.Intune.PropertyChanged -= OnAppPropertyChanged;
        foreach (var obj in _trackedObjects)
        {
            obj.PropertyChanged -= OnModelPropertyChanged;
        }

        foreach (var col in _trackedCollections)
        {
            col.CollectionChanged -= OnModelCollectionChanged;
        }

        _trackedObjects.Clear();
        _trackedCollections.Clear();
    }

    private void OnAppPropertyChanging(object? sender, PropertyChangingEventArgs e)
    {
        if (LinkedValue(e.PropertyName) is { } value)
        {
            _linkedBefore[e.PropertyName!] = value;
        }
    }

    private void OnAppPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is { } name && _linkedBefore.Remove(name, out var old))
        {
            ProjectLinks.Follow(Project, name, old, LinkedValue(name));
        }
    }

    private void TrackProject(PackageProject project)
    {
        TrackObject(project);
        TrackObject(project.App);
        TrackCollection(project.Files);
        TrackObject(project.Experience);
        TrackCollection(project.Experience.ProcessesToClose);
        TrackObject(project.Experience.InstallWelcome);
        TrackObject(project.Experience.UninstallWelcome);
        TrackObject(project.Experience.RepairWelcome);
        TrackObject(project.Experience.InstallProgress);
        TrackObject(project.Experience.UninstallProgress);
        TrackObject(project.Experience.RepairProgress);
        TrackObject(project.Experience.CompletionPrompt);
        TrackObject(project.Experience.RestartPrompt);
        TrackObject(project.Experience.Wording);
        TrackFlow(project.Install);
        TrackFlow(project.Uninstall);
        TrackFlow(project.Repair);
        TrackObject(project.Upgrade);
        TrackCollection(project.Upgrade.LegacyApps);
        TrackObject(project.Detection);
        TrackObject(project.Detection.Requirements);
        TrackCollection(project.Detection.Rules);
        TrackObject(project.Intune);
        TrackCollection(project.Intune.ReturnCodes);
        TrackObject(project.Toolkit);
        TrackObject(project.Signing);
        TrackNotifyCollection(project.Toolkit.Extensions);
        TrackObject(project.Status);
        TrackObject(project.Publishing);
        TrackNotifyCollection(project.Publishing.History);
        TrackNotifyCollection(project.Publishing.Remediations);
    }

    private void TrackFlow(DeploymentFlow flow)
    {
        TrackObject(flow);
        TrackCollection(flow.Pre);
        TrackCollection(flow.Main);
        TrackCollection(flow.Post);
    }

    private void TrackObject(INotifyPropertyChanged? obj)
    {
        if (obj is null || !_trackedObjects.Add(obj))
        {
            return;
        }

        obj.PropertyChanged += OnModelPropertyChanged;
        if (obj is Step step)
        {
            TrackObject(step.Condition);
        }
    }

    private void UntrackObject(INotifyPropertyChanged? obj)
    {
        if (obj is null || !_trackedObjects.Remove(obj))
        {
            return;
        }

        obj.PropertyChanged -= OnModelPropertyChanged;
        if (obj is Step step)
        {
            UntrackObject(step.Condition);
        }
    }

    private void TrackCollection<T>(ObservableCollection<T>? collection)
        where T : INotifyPropertyChanged
    {
        if (collection is null || !_trackedCollections.Add(collection))
        {
            return;
        }

        collection.CollectionChanged += OnModelCollectionChanged;
        foreach (var item in collection)
        {
            TrackObject(item);
        }
    }

    private void TrackNotifyCollection(INotifyCollectionChanged? collection)
    {
        if (collection is null || !_trackedCollections.Add(collection))
        {
            return;
        }

        collection.CollectionChanged += OnModelCollectionChanged;
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        _modelDirty = true;
        _changes++;
        if (sender is Step step && e.PropertyName == nameof(Step.Condition))
        {
            TrackObject(step.Condition);
        }
        else if (sender is PackageProject project)
        {
            TrackProject(project);
        }
    }

    private void OnModelCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _modelDirty = true;
        _changes++;
        if (e.OldItems is not null)
        {
            foreach (var item in e.OldItems.OfType<INotifyPropertyChanged>())
            {
                UntrackObject(item);
            }
        }

        if (e.NewItems is not null)
        {
            foreach (var item in e.NewItems.OfType<INotifyPropertyChanged>())
            {
                TrackObject(item);
            }
        }
    }

    /// <summary>Signals that non-observable project state changed (such as installer analysis).</summary>
    public void MarkDirty() => _modelDirty = true;

    private string? LinkedValue(string? property) => property switch
    {
        nameof(AppInfo.Version) => Project.App.Version,
        nameof(AppInfo.Name) => Project.App.Name,
        nameof(AppInfo.Vendor) => Project.App.Vendor,
        nameof(AppInfo.Architecture) => Project.App.Architecture,
        nameof(IntuneSettings.InstallExperience) => Project.Intune.InstallExperience,
        _ => null,
    };

    public PackageProject Project { get; }

    /// <summary>The active toolkit template currently selected in Settings, if any.</summary>
    public ToolkitInfo? ActiveToolkit => _getToolkit?.Invoke();

    /// <summary>Where the commands come from that a step's PowerShell can use now.</summary>
    internal CommandSource CommandSource => new(ActiveToolkit?.Path, string.Join('\n', Project.Toolkit.Extensions), Project.ProjectDirectory, _getExtensionLibraryRoot?.Invoke());

    public string ActiveToolkitVersion => ActiveToolkit?.Version ?? Core.Generation.ScriptGeneratorOptions.DefaultToolkitVersion;

    /// <summary>True when the active toolkit supports PSAppDeployToolkit 4.2+ features.</summary>
    public bool SupportsToolkit42 => ActiveToolkit?.IsAtLeast(4, 2) ?? false;

    public bool SupportsVersion(string? minToolkitVersion) =>
        ToolkitLibrary.MeetsMinimumVersion(ActiveToolkitVersion, minToolkitVersion);

    /// <summary>Rebind the editors to a reviewed copy, keeping the original on-disk baseline for Save and Discard.</summary>
    public ProjectSession WithChanges(PackageProject updated)
    {
        var session = new ProjectSession(updated, FilePath, _getToolkit, _getDefaultLogo, _getDefaultDarkLogo, _getDefaultTaskbarIcon, _getExtensionLibraryRoot, _getSigner) { _savedSnapshot = this._savedSnapshot };
        session.StepsToReview.UnionWith(StepsToReview);
        return session;
    }

    /// <summary>Checks a project with the toolkit and extensions in use, for example a copy with steps that may be added.</summary>
    internal List<ValidationIssue> Validate(PackageProject project, bool checkGeneratedScript = true)
    {
        var toolkit = _getToolkit?.Invoke();
        return ProjectValidator.Validate(project, checkGeneratedScript: checkGeneratedScript, catalog: PsadtCommandCatalog.ForToolkit(toolkit?.Path),
            toolkitVersion: toolkit?.Version, extensionLibraryRoot: _getExtensionLibraryRoot?.Invoke(), signer: _getSigner?.Invoke());
    }

    public string? FilePath => Project.FilePath;

    public string DisplayName => string.IsNullOrWhiteSpace(Project.App.NameWithVersion)
        ? (FilePath is null ? (Project.RemediationOnly ? "New remediation" : "New package") : Path.GetFileNameWithoutExtension(FilePath))
        : Project.App.NameWithVersion;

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

    public int ErrorCount => Volatile.Read(ref _errorCount);

    public int WarningCount => Volatile.Read(ref _warningCount);

    /// <summary>How long the last check of the whole package took.</summary>
    internal TimeSpan CheckTime { get; private set; }

    /// <summary>
    /// True when the project has changed again since this was last asked and checking it takes long enough to notice, as it
    /// does with a very long script. The check then waits for a pause instead of getting in the way of the typing.
    /// </summary>
    internal bool WaitsForPause()
    {
        var isChanging = _changes != _changesSeen;
        _changesSeen = _changes;
        return isChanging && CheckTime > TimeSpan.FromMilliseconds(100);
    }

    /// <summary>Compares the project with the last check and refreshes problems when it changed. Returns true when it changed.</summary>
    public bool Refresh(bool force = false)
    {
        if (_disposed || (!force && !_modelDirty))
        {
            return false;
        }

        _modelDirty = false;
        var started = Stopwatch.GetTimestamp();
        var snapshot = ProjectSerializer.Serialize(Project);
        if (!force && snapshot == _lastSnapshot)
        {
            return false;
        }

        _lastSnapshot = snapshot;
        IsDirty = snapshot != _savedSnapshot;
        var issues = Validate(Project);
        CheckTime = Stopwatch.GetElapsedTime(started);
        var ordered = issues.OrderByDescending(i => i.Severity).ToList();
        Volatile.Write(ref _errorCount, ordered.Count(i => i.Severity == IssueSeverity.Error));
        Volatile.Write(ref _warningCount, ordered.Count(i => i.Severity == IssueSeverity.Warning));
        lock (_issuesLock)
        {
            if (_disposed)
            {
                return false;
            }

            Issues.Clear();
            foreach (var issue in ordered)
            {
                Issues.Add(issue);
            }
        }

        // A refresh happens on the UI thread, sometimes on every keystroke. Only use
        // a digest computed in the background, never open large installers from here.
        Workflow = PackageWorkflow.Evaluate(Project, ordered, _sourceHash);
        OnPropertyChanged(nameof(ErrorCount));
        OnPropertyChanged(nameof(WarningCount));
        OnPropertyChanged(nameof(DisplayName));
        return true;
    }

    private static string? NormalizeFilePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(path.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.Trim();
        }
    }

    public void CancelSourceCheck()
    {
        var check = _sourceCheck;
        if (check is not null)
        {
            try
            {
                check.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>
    /// Poll names, sizes and write times cheaply. Explicit checks always read the bytes,
    /// including when a replacement installer has the original size and timestamp.
    /// Returns true when the workflow should be refreshed.
    /// </summary>
    public async Task<bool> CheckSourcesAsync(bool full)
    {
        if (_disposed)
        {
            return false;
        }

        var build = Project.Status.LastBuildFingerprint;
        if (!ProjectFingerprint.TracksSources(build) || (!full && _sourceCheck is not null))
        {
            return false;
        }

        CancelSourceCheck();
        using var check = new CancellationTokenSource();
        _sourceCheck = check;
        var sources = CaptureSources();
        var previous = _sourceMetadata;
        IsCheckingSources = full;
        try
        {
            var metadata = await Task.Run(() => PackageSources.TryCompute(sources, metadataOnly: true, ct: check.Token));
            if (_disposed || (!full && metadata == previous && (metadata.Length == 0 || _sourceHash.Length != 0)))
            {
                return false;
            }

            check.Token.ThrowIfCancellationRequested();
            IsCheckingSources = true;
            // If a file is missing, don't keep reading the other installers on every poll.
            var digest = metadata.Length == 0 ? string.Empty
                : await Task.Run(() => PackageSources.TryCompute(sources, ct: check.Token));
            if (_disposed || check.IsCancellationRequested || build != Project.Status.LastBuildFingerprint
                || !sources.SequenceEqual(CaptureSources()))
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

    private PackageSource[] CaptureSources() => PackageSources.Capture(
        Project,
        _getDefaultLogo?.Invoke(),
        _getDefaultDarkLogo?.Invoke(),
        _getDefaultTaskbarIcon?.Invoke(),
        _getExtensionLibraryRoot?.Invoke());

    /// <summary>True when the project file holds every change, so status updates can be saved without asking.</summary>
    public bool IsSavedAndClean => FilePath is not null && ProjectSerializer.Serialize(Project) == _savedSnapshot;

    /// <summary>
    /// True when the only unsaved changes are publishing choices, so a publish can save them with its record.
    /// </summary>
    public bool IsSavedApartFromPublishing => FilePath is not null
        && WithoutPublishing(ProjectSerializer.Serialize(Project)) == WithoutPublishing(_savedSnapshot);

    private static string WithoutPublishing(string json)
    {
        if (json.Length == 0)
        {
            return json;
        }

        var node = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        node.Remove("publishing");
        return node.ToJsonString();
    }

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
        _modelDirty = true;
        OnPropertyChanged(nameof(FilePath));
        Refresh(force: true);
    }
}
