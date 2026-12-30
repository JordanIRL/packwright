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
    private (string Raw, string Normalized)? _cachedSavedNormalized;
    private string _lastSnapshot;
    private string _sourceHash = string.Empty;
    private string? _sourceMetadata;
    private CancellationTokenSource? _sourceCheck;
    private CancellationTokenSource? _backgroundRefreshCts;
    private (string Snapshot, string? ToolkitPath, string? ToolkitVersion, string? ExtensionRoot, IScriptSigner? Signer, string SourceHash)? _inFlightRefreshKey;
    private bool _modelDirty = true;
    private int _changes;
    private int _changesSeen;
    private bool _disposed;
    private bool _isRestored;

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
        FileTime = ReadFileTime();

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
        CancelBackgroundRefresh();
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

    private void ResyncTrackedGraph()
    {
        if (_disposed)
        {
            return;
        }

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
        TrackProject(Project);
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _modelDirty = true;
        _changes++;
        if ((sender is Step && e.PropertyName == nameof(Step.Condition)) || sender is PackageProject)
        {
            ResyncTrackedGraph();
        }
    }

    private void OnModelCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _modelDirty = true;
        _changes++;
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            ResyncTrackedGraph();
            return;
        }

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
    public void MarkDirty()
    {
        _modelDirty = true;
        _changes++;
    }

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
    internal CommandSource CommandSource => new(ActiveToolkit?.Path, string.Join('\n', Project.Toolkit.Extensions), Project.ProjectDirectory, _getExtensionLibraryRoot?.Invoke())
    {
        ResolvedExtensions = ResolvedExtensionsSignature(_getExtensionLibraryRoot?.Invoke()),
    };

    private string ResolvedExtensionsSignature(string? libraryRoot)
    {
        if (Project.Toolkit.Extensions.Count == 0)
        {
            return string.Empty;
        }

        var parts = new List<string>(Project.Toolkit.Extensions.Count);
        foreach (var entry in Project.Toolkit.Extensions)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            var resolved = ExtensionLibrary.ResolvePath(entry, Project.ProjectDirectory, libraryRoot);
            if (resolved is null)
            {
                parts.Add(entry.Trim() + "=<missing>");
                continue;
            }

            long ticks = 0;
            try
            {
                ticks = Directory.GetLastWriteTimeUtc(resolved).Ticks;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            parts.Add($"{resolved}|{ticks}");
        }

        return string.Join('\n', parts);
    }

    public string ActiveToolkitVersion => ActiveToolkit?.Version ?? Core.Generation.ScriptGeneratorOptions.DefaultToolkitVersion;

    /// <summary>True when the active toolkit supports PSAppDeployToolkit 4.2+ features.</summary>
    public bool SupportsToolkit42 => ActiveToolkit?.IsAtLeast(4, 2) ?? false;

    public bool SupportsVersion(string? minToolkitVersion) =>
        ToolkitLibrary.MeetsMinimumVersion(ActiveToolkitVersion, minToolkitVersion);

    /// <summary>Rebind the editors to a reviewed copy, keeping the original on-disk baseline for Save and Discard.</summary>
    public ProjectSession WithChanges(PackageProject updated)
    {
        var session = new ProjectSession(updated, FilePath, _getToolkit, _getDefaultLogo, _getDefaultDarkLogo, _getDefaultTaskbarIcon, _getExtensionLibraryRoot, _getSigner)
        {
            _savedSnapshot = this._savedSnapshot,
            _isRestored = this._isRestored,
            FileTime = FileTime,
        };
        updated.FileHash = Project.FileHash;
        session.StepsToReview.UnionWith(StepsToReview);
        return session;
    }

    /// <summary>When the project file was written, as far as this session knows. Null when there was no file.</summary>
    internal DateTime? FileTime { get; private set; }

    /// <summary>The project as it was last checked, the way <see cref="ProjectSerializer.Serialize"/> writes it.</summary>
    internal string LastSnapshot => _lastSnapshot;

    /// <summary>
    /// Compares restored work with what the project file holds now, so all that isn't in the file counts as unsaved.
    /// </summary>
    /// <param name="onDisk">The project file as a snapshot, or empty when there's none to compare with.</param>
    /// <param name="fileTime">When the project file was written that the restored work started from.</param>
    internal void StartFromRecovery(string onDisk, DateTime? fileTime)
    {
        _savedSnapshot = onDisk;
        _isRestored = true;
        FileTime = fileTime;
    }

    /// <summary>True when saving restored work would replace a project file that was written after that work began.</summary>
    internal bool WouldReplaceNewerFile => _isRestored && ReadFileTime() is { } now && now != FileTime;

    private DateTime? ReadFileTime() => ReadFileTime(FilePath);

    internal static DateTime? ReadFileTime(string? path)
    {
        try
        {
            return path is not null && new FileInfo(path) is { Exists: true } file ? file.LastWriteTimeUtc : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Optional test hook to intercept validation in unit tests.</summary>
    internal Func<PackageProject, List<ValidationIssue>>? ValidateOverride { get; set; }

    /// <summary>Checks a project with the toolkit and extensions in use, for example a copy with steps that may be added.</summary>
    internal List<ValidationIssue> Validate(PackageProject project, bool checkGeneratedScript = true) =>
        Validate(project, _getToolkit?.Invoke(), _getExtensionLibraryRoot?.Invoke(), _getSigner?.Invoke(), checkGeneratedScript);

    internal List<ValidationIssue> Validate(
        PackageProject project,
        ToolkitInfo? toolkit,
        string? extensionLibraryRoot,
        IScriptSigner? signer,
        bool checkGeneratedScript = true)
    {
        if (ValidateOverride is { } validateOverride)
        {
            return validateOverride(project);
        }

        return ProjectValidator.Validate(
            project,
            checkGeneratedScript: checkGeneratedScript,
            catalog: PsadtCommandCatalog.ForToolkit(toolkit?.Path),
            toolkitVersion: toolkit?.Version,
            extensionLibraryRoot: extensionLibraryRoot,
            signer: signer);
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
        var hadInFlight = _backgroundRefreshCts is not null;
        CancelBackgroundRefresh();
        if (_disposed || (!force && !_modelDirty && !hadInFlight))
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
        IsDirty = !MatchesSavedSnapshot(snapshot);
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

    internal async Task<bool> RefreshInBackgroundAsync(CancellationToken ct = default)
    {
        if (_disposed || !_modelDirty)
        {
            return false;
        }

        var changeToken = _changes;
        var snapshot = ProjectSerializer.Serialize(Project);
        if (snapshot == _lastSnapshot)
        {
            _modelDirty = false;
            return false;
        }

        var toolkit = _getToolkit?.Invoke();
        var extensionRoot = _getExtensionLibraryRoot?.Invoke();
        var signer = _getSigner?.Invoke();
        var sourceHash = _sourceHash;
        var filePath = Project.FilePath;
        var key = (snapshot, toolkit?.Path, toolkit?.Version, extensionRoot, signer, sourceHash);
        if (_backgroundRefreshCts is not null && _inFlightRefreshKey == key)
        {
            return false;
        }

        CancelBackgroundRefresh();
        var cts = ct.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(ct) : new CancellationTokenSource();
        _backgroundRefreshCts = cts;
        _inFlightRefreshKey = key;
        var token = cts.Token;

        try
        {
            var (copy, ordered, elapsed) = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var started = Stopwatch.GetTimestamp();
                var deserialized = ProjectSerializer.Deserialize(snapshot);
                deserialized.FilePath = filePath;
                var issues = Validate(deserialized, toolkit, extensionRoot, signer);
                token.ThrowIfCancellationRequested();
                return (deserialized, issues.OrderByDescending(i => i.Severity).ToList(), Stopwatch.GetElapsedTime(started));
            }, token);

            if (_disposed || token.IsCancellationRequested || _changes != changeToken)
            {
                return false;
            }

            var remapped = ProjectValidator.RemapIssues(ordered, copy, Project);
            var workflow = PackageWorkflow.Evaluate(Project, remapped, sourceHash);

            _modelDirty = false;
            _lastSnapshot = snapshot;
            IsDirty = !MatchesSavedSnapshot(snapshot);
            CheckTime = elapsed;
            Volatile.Write(ref _errorCount, remapped.Count(i => i.Severity == IssueSeverity.Error));
            Volatile.Write(ref _warningCount, remapped.Count(i => i.Severity == IssueSeverity.Warning));
            lock (_issuesLock)
            {
                if (_disposed)
                {
                    return false;
                }

                Issues.Clear();
                foreach (var issue in remapped)
                {
                    Issues.Add(issue);
                }
            }

            Workflow = workflow;
            OnPropertyChanged(nameof(ErrorCount));
            OnPropertyChanged(nameof(WarningCount));
            OnPropertyChanged(nameof(DisplayName));
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            if (_backgroundRefreshCts == cts)
            {
                _backgroundRefreshCts = null;
                _inFlightRefreshKey = null;
            }

            cts.Dispose();
        }
    }

    private void CancelBackgroundRefresh()
    {
        var cts = _backgroundRefreshCts;
        _backgroundRefreshCts = null;
        _inFlightRefreshKey = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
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
    public bool IsSavedAndClean => FilePath is not null && !WouldReplaceNewerFile && MatchesSavedSnapshot(ProjectSerializer.Serialize(Project));

    /// <summary>
    /// True when the only unsaved changes are publishing choices, so a publish can save them with its record.
    /// </summary>
    public bool IsSavedApartFromPublishing => FilePath is not null && !WouldReplaceNewerFile
        && SnapshotsMatch(WithoutPublishing(ProjectSerializer.Serialize(Project)), WithoutPublishing(_savedSnapshot));

    private bool MatchesSavedSnapshot(string snapshot) =>
        snapshot == _savedSnapshot
        || (snapshot.Length > 0 && _savedSnapshot.Length > 0
            && (snapshot.Contains("\\r", StringComparison.Ordinal) || _savedSnapshot.Contains("\\r", StringComparison.Ordinal))
            && NormalizeSnapshotLineEndings(snapshot) == NormalizedSavedSnapshot());

    private string NormalizedSavedSnapshot()
    {
        var raw = _savedSnapshot;
        if (_cachedSavedNormalized is { } cached && ReferenceEquals(cached.Raw, raw))
        {
            return cached.Normalized;
        }

        var normalized = NormalizeSnapshotLineEndings(raw);
        _cachedSavedNormalized = (raw, normalized);
        return normalized;
    }

    private static bool SnapshotsMatch(string a, string b)
    {
        if (a == b)
        {
            return true;
        }

        if (a.Length == 0 || b.Length == 0)
        {
            return false;
        }

        if (!a.Contains("\\r", StringComparison.Ordinal) && !b.Contains("\\r", StringComparison.Ordinal))
        {
            return false;
        }

        return NormalizeSnapshotLineEndings(a) == NormalizeSnapshotLineEndings(b);
    }

    private static string NormalizeSnapshotLineEndings(string json)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(json);
        NormalizeNodeLineEndings(node);
        return node?.ToJsonString() ?? string.Empty;
    }

    private static string NormalizeCrLf(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static void NormalizeNodeLineEndings(System.Text.Json.Nodes.JsonNode? node)
    {
        switch (node)
        {
            case System.Text.Json.Nodes.JsonObject obj:
                foreach (var key in obj.Select(kv => kv.Key).ToList())
                {
                    if (obj[key] is System.Text.Json.Nodes.JsonValue val && val.TryGetValue<string>(out var text) && text.Contains('\r'))
                    {
                        obj[key] = NormalizeCrLf(text);
                    }
                    else
                    {
                        NormalizeNodeLineEndings(obj[key]);
                    }
                }
                break;
            case System.Text.Json.Nodes.JsonArray arr:
                for (var i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is System.Text.Json.Nodes.JsonValue val && val.TryGetValue<string>(out var text) && text.Contains('\r'))
                    {
                        arr[i] = NormalizeCrLf(text);
                    }
                    else
                    {
                        NormalizeNodeLineEndings(arr[i]);
                    }
                }
                break;
        }
    }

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

    /// <summary>True when <paramref name="folder"/> is the untouched default output marker of a new project.</summary>
    public static bool IsDefaultOutputMarker(string? folder) =>
        string.IsNullOrWhiteSpace(folder) || string.Equals(folder.Trim(), "Output", StringComparison.OrdinalIgnoreCase);

    // Two projects saved side by side must not replace each other's Package folders.
    // Keep a legacy "Output" destination on ordinary saves. A copy gets its own folder.
    public static string DefaultOutput(string projectPath)
    {
        var name = Path.GetFileNameWithoutExtension(projectPath).TrimEnd(' ', '.');
        return Path.Combine("Output", name.Length == 0 ? "Package" : name);
    }

    /// <summary>
    /// The default output destination for <paramref name="projectPath"/>: a subfolder inside
    /// <paramref name="outputsRoot"/> when a central outputs folder is set, or <c>Output\&lt;Name&gt;</c> beside the
    /// project otherwise.
    /// </summary>
    public static string DefaultOutput(string projectPath, string? outputsRoot)
    {
        var name = Path.GetFileNameWithoutExtension(projectPath).TrimEnd(' ', '.');
        var stem = name.Length == 0 ? "Package" : name;
        if (string.IsNullOrWhiteSpace(outputsRoot))
        {
            return Path.Combine("Output", stem);
        }

        var root = outputsRoot.Trim();
        if (root.Contains('\0') || !Path.IsPathFullyQualified(root))
        {
            return Path.Combine("Output", stem);
        }

        try
        {
            var fullTarget = Path.GetFullPath(Path.Combine(root, stem));
            var projectDir = Path.GetDirectoryName(Path.GetFullPath(projectPath));
            return projectDir is not null ? ProjectSerializer.MakeRelative(projectDir, fullTarget) : fullTarget;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Path.Combine("Output", stem);
        }
    }

    /// <summary>The full path where <see cref="DefaultOutput(string, string?)"/> puts the build.</summary>
    public static string? DefaultOutputPath(string projectPath, string? outputsRoot)
    {
        var output = DefaultOutput(projectPath, outputsRoot);
        try
        {
            if (Path.IsPathRooted(output))
            {
                return Path.GetFullPath(output);
            }

            var dir = Path.GetDirectoryName(Path.GetFullPath(projectPath));
            return dir is not null ? Path.GetFullPath(Path.Combine(dir, output)) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>True when <paramref name="folder"/> is where <paramref name="currentFilePath"/> builds unless someone chose another folder.</summary>
    internal static bool IsDefaultOutput(string folder, string? currentFilePath, string? outputsRoot)
    {
        if (IsDefaultOutputMarker(folder))
        {
            return true;
        }

        if (currentFilePath is null)
        {
            return false;
        }

        if (SameOutput(folder, currentFilePath, DefaultOutput(currentFilePath)))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(outputsRoot)
            && SameOutput(folder, currentFilePath, DefaultOutput(currentFilePath, outputsRoot));
    }

    private static bool SameOutput(string folder, string projectPath, string candidate)
    {
        if (string.Equals(folder.Trim(), candidate.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(projectPath));
            if (dir is null)
            {
                return false;
            }

            var resolvedFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.IsPathRooted(folder) ? folder : Path.Combine(dir, folder)));
            var resolvedCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.IsPathRooted(candidate) ? candidate : Path.Combine(dir, candidate)));
            return string.Equals(resolvedFolder, resolvedCandidate, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <param name="onlyIfUnchanged">True to throw, and write nothing, when the file isn't what this session last read or saved.</param>
    public void Save(string path, string? outputsRoot = null, bool onlyIfUnchanged = false)
    {
        var folder = Project.Intune.OutputFolder;
        var newFile = FilePath is null || !string.Equals(FilePath, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);
        if (newFile && IsDefaultOutput(folder, FilePath, outputsRoot))
        {
            Project.Intune.OutputFolder = DefaultOutput(path, outputsRoot);
        }

        try
        {
            ProjectSerializer.Save(Project, path, onlyIfUnchanged);
        }
        catch
        {
            Project.Intune.OutputFolder = folder;
            throw;
        }

        _savedSnapshot = ProjectSerializer.Serialize(Project);
        _lastSnapshot = string.Empty;
        _modelDirty = true;
        _isRestored = false;
        FileTime = ReadFileTime();
        OnPropertyChanged(nameof(FilePath));
        Refresh(force: true);
    }
}
