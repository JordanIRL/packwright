using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;
using Packwright.Core.Workflow;

namespace Packwright.App.ViewModels;

/// <summary>Checks the project, builds the package and .intunewin, and tests the result.</summary>
public sealed partial class BuildPageViewModel : PageViewModel
{
    private readonly MainWindowViewModel _main;
    private readonly ProjectSession _session;
    private readonly DispatcherTimer _resultsTimer;
    private CancellationTokenSource? _cts;
    private bool _loadingToolkits;

    public BuildPageViewModel(MainWindowViewModel main, ProjectSession session)
    {
        _main = main;
        _session = session;
        Log.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasLog));
        Scenarios = SandboxConfig.Scenarios.Select(s => new TestScenarioOption(s)).ToList();
        SelectedScenario = Scenarios[0];
        _resultsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _resultsTimer.Tick += (_, _) => RefreshReports();
        RefreshToolkits();
        RefreshReports();
    }

    /// <summary>Raised when another page asks to show the test or publish section.</summary>
    public event EventHandler<string>? FocusRequested;

    public void Focus(string section) => Dispatcher.UIThread.Post(() => FocusRequested?.Invoke(this, section), DispatcherPriority.Background);

    // ------------------------------------------------------------------ tests

    public IReadOnlyList<TestScenarioOption> Scenarios { get; }

    [ObservableProperty] public partial TestScenarioOption SelectedScenario { get; set; }

    public ObservableCollection<TestReport> Reports { get; } = [];

    [ObservableProperty] public partial TestReport? SelectedReport { get; set; }

    public bool HasReports => Reports.Count > 0;

    public bool HasManyReports => Reports.Count > 1;

    public IReadOnlyList<TestCheckView> SelectedChecks => SelectedReport?.Checks.Select(c => new TestCheckView(c)).ToList() ?? [];

    public IReadOnlyList<TestRunView> SelectedRuns => SelectedReport?.Runs.Select(r => new TestRunView(r)).ToList() ?? [];

    public bool ShowTestCard => HasResult || HasSandboxFiles;

    public bool ShowPublishCard => HasResult || (IntuneFolder is { } f && Directory.Exists(f));

    public bool SelectedHasLeftovers => SelectedReport?.Leftovers.Count > 0;

    public string SelectedLeftoversText => SelectedReport is null ? string.Empty : string.Join(Environment.NewLine, SelectedReport.Leftovers);

    // ------------------------------------------------------------------ leftovers

    private LeftoverAnalysis? _leftovers;

    /// <summary>What the selected test found after the uninstall, sorted by cause.</summary>
    public bool HasLeftoverReview => _leftovers is { Total: > 0 };

    public string LeftoverSummary => _leftovers?.Summary ?? string.Empty;

    public IReadOnlyList<LeftoverGroupView> LeftoverGroups { get; private set; } = [];

    public IReadOnlyList<LeftoverItem> IgnoredLeftovers => _leftovers?.Ignored.Items ?? [];

    public bool HasIgnoredLeftovers => IgnoredLeftovers.Count > 0;

    public string IgnoredLeftoversHeader => IgnoredLeftovers.Count == 1
        ? "Ignored: 1 change Windows, the toolkit or the test made"
        : $"Ignored: {IgnoredLeftovers.Count} changes Windows, the toolkit or the test made";

    public string AllLeftoversHeader => $"Everything the test found ({SelectedReport?.Leftovers.Count ?? 0})";

    public bool CanApplyAllLeftovers => LeftoverGroups.Count(g => g.CanApply) >= 2;

    private void RefreshLeftovers()
    {
        try
        {
            _leftovers = SelectedReport is { } report && report.Checks.Any(c => c.Id is "uninstall-leftovers" or "uninstall-apps")
                ? LeftoverAnalysis.Analyze(report, Project.App.Name, Project.App.Vendor)
                : null;
        }
        catch (Exception)
        {
            // The full list below still shows everything the test found.
            _leftovers = null;
        }

        LeftoverGroups = _leftovers?.Groups.Select(g => new LeftoverGroupView(g, Project)).ToList() ?? [];
        OnPropertyChanged(nameof(HasLeftoverReview));
        OnPropertyChanged(nameof(LeftoverSummary));
        OnPropertyChanged(nameof(LeftoverGroups));
        OnPropertyChanged(nameof(IgnoredLeftovers));
        OnPropertyChanged(nameof(HasIgnoredLeftovers));
        OnPropertyChanged(nameof(IgnoredLeftoversHeader));
        OnPropertyChanged(nameof(AllLeftoversHeader));
        OnPropertyChanged(nameof(CanApplyAllLeftovers));
    }

    [RelayCommand]
    private void ApplyLeftoverFix(LeftoverGroupView? group)
    {
        if (group is not null)
        {
            AfterLeftoverFix(LeftoverAnalysis.Apply(group.Group, Project));
        }
    }

    [RelayCommand]
    private void ApplyAllLeftoverFixes()
    {
        // Uninstalling the other apps first lets their own uninstall remove their files.
        var added = 0;
        foreach (var group in LeftoverGroups.Where(g => g.CanApply).OrderBy(g => g.Group.Kind == LeftoverGroupKind.StillInstalled ? 0 : 1))
        {
            added += LeftoverAnalysis.Apply(group.Group, Project);
        }

        AfterLeftoverFix(added);
    }

    private void AfterLeftoverFix(int added)
    {
        if (added > 0)
        {
            _main.ReloadFlowPage(DeploymentType.Uninstall);
        }

        foreach (var group in LeftoverGroups)
        {
            group.Refresh();
        }

        OnPropertyChanged(nameof(CanApplyAllLeftovers));
        _main.ShowToast(added switch
        {
            0 => "Those steps are already in the uninstall.",
            1 => "Added 1 step to Post-Uninstall. Build and run the test again to check it.",
            _ => $"Added {added} steps to Post-Uninstall. Build and run the test again to check them.",
        });
    }

    public string SelectedReportHeadline => SelectedReport is null ? string.Empty : $"{SelectedReport.Title}: {SelectedReport.Summary}";

    public string SelectedReportWhen => SelectedReport switch
    {
        null => string.Empty,
        { Finished: { } f } => $"Finished {PackageWorkflow.When(f)} in Windows Sandbox"
            + (SelectedReport.WindowsText is { Length: > 0 } windows ? $" on {windows}" : string.Empty),
        { StoppedEarly: true } => $"Stopped {PackageWorkflow.When(new DateTimeOffset(SelectedReport.LastSignUtc, TimeSpan.Zero))} without finishing. Windows Sandbox was closed, or Windows stopped it. Run the test again to get full results.",
        _ => "Still running in Windows Sandbox",
    };

    public bool SelectedReportFailed => SelectedReport is { IsFinished: true, FailedCount: > 0 };

    public bool SelectedReportPassed => SelectedReport is { Succeeded: true, WarningCount: 0 };

    public bool SelectedReportWarned => SelectedReport is { Succeeded: true, WarningCount: > 0 };

    public bool SelectedReportRunning => SelectedReport is { IsRunning: true };

    /// <summary>The Sandbox folder of the current build, or of the last build recorded in the project.</summary>
    public string? SandboxPath
    {
        get
        {
            if (Result is not null)
            {
                return Result.SandboxPath;
            }

            var output = Project.Status.LastBuildOutput;
            return string.IsNullOrWhiteSpace(output) ? null : Path.Combine(output, "Sandbox");
        }
    }

    public bool HasSandboxFiles { get; private set; }

    private bool HasPublishFiles { get; set; }

    public bool MissingSandboxFiles => CanUseBuild && !HasSandboxFiles;

    public bool CanPublish => CanUseBuild && HasPublishFiles;

    public bool MissingPublishFiles => CanUseBuild && !HasPublishFiles;

    public bool IsBuiltForCurrentVersion => _session.Workflow?.Stage is WorkflowStage.Built or WorkflowStage.Tested or WorkflowStage.Published;

    public bool CanUseBuild => !IsBuilding && IsBuiltForCurrentVersion;

    public bool IsLegacyBuild => IsBuiltForCurrentVersion && !ProjectFingerprint.TracksSources(Project.Status.LastBuildFingerprint);

    public bool IsHistoricalReport => SelectedReport is { } report && (!IsBuiltForCurrentVersion || !report.MatchesBuild(Project.Status));

    private void RefreshOutputs()
    {
        HasSandboxFiles = SandboxPath is { } p && File.Exists(Path.Combine(p, "Run-Test.ps1"))
            && SandboxConfig.MatchesBuild(p, Project.Status.LastBuildId);
        HasPublishFiles = IntuneFolder is { } folder && PackageBuilder.HasPublishFiles(folder, Project.Status.LastBuildId);
        RaiseWorkflow();
    }

    private async Task<bool> VerifyBuildAsync()
    {
        if (IsBuilding || !await _main.VerifySourcesAsync(_session))
        {
            return false;
        }

        RefreshOutputs();
        return CanUseBuild;
    }

    partial void OnSelectedReportChanged(TestReport? value)
    {
        OnPropertyChanged(nameof(IsHistoricalReport));
        OnPropertyChanged(nameof(SelectedChecks));
        OnPropertyChanged(nameof(SelectedRuns));
        OnPropertyChanged(nameof(SelectedHasLeftovers));
        OnPropertyChanged(nameof(SelectedLeftoversText));
        RefreshLeftovers();
        OnPropertyChanged(nameof(SelectedReportHeadline));
        OnPropertyChanged(nameof(SelectedReportWhen));
        OnPropertyChanged(nameof(SelectedReportFailed));
        OnPropertyChanged(nameof(SelectedReportPassed));
        OnPropertyChanged(nameof(SelectedReportWarned));
        OnPropertyChanged(nameof(SelectedReportRunning));
    }

    private void RefreshReports()
    {
        if (SandboxPath is not { } sandbox)
        {
            return;
        }

        var reports = TestReport.ReadAll(sandbox);
        var selectedFolder = SelectedReport?.Folder;
        var changed = reports.Count != Reports.Count
            || reports.Zip(Reports).Any(p => p.First.Folder != p.Second.Folder || p.First.BuildId != p.Second.BuildId
                || p.First.Checks.Count != p.Second.Checks.Count || p.First.Finished != p.Second.Finished);
        if (!changed)
        {
            // Keep the time each running test last saved, so one that stops saving shows as stopped.
            foreach (var (fresh, shown) in reports.Zip(Reports))
            {
                shown.Heartbeat = fresh.Heartbeat;
                shown.WrittenUtc = fresh.WrittenUtc;
            }

            if (SelectedReport is { IsFinished: false })
            {
                OnPropertyChanged(nameof(SelectedReportHeadline));
                OnPropertyChanged(nameof(SelectedReportWhen));
                OnPropertyChanged(nameof(SelectedReportRunning));
            }

            RecordLatestTest();
            return;
        }

        // Follow a newly started test for this build, but keep a manually selected
        // report open when the timer is just refreshing the existing checks.
        var current = reports.FirstOrDefault(r => r.MatchesBuild(Project.Status));
        var newTest = current is not null && !Reports.Any(r => r.Folder == current.Folder && r.BuildId == current.BuildId);
        Reports.Clear();
        foreach (var report in reports)
        {
            Reports.Add(report);
        }

        SelectedReport = newTest ? current
            : Reports.FirstOrDefault(r => r.Folder == selectedFolder) ?? current ?? Reports.FirstOrDefault();
        OnPropertyChanged(nameof(HasReports));
        OnPropertyChanged(nameof(HasManyReports));

        RecordLatestTest();
    }

    private void RecordLatestTest()
    {
        if (!CanUseBuild || _session.IsCheckingSources || _main.Session != _session)
        {
            return;
        }

        var latest = TestReport.LatestForBuild(Reports, Project.Status);
        var previous = Project.Status.LastTest;
        if (latest?.Finished is { } finished && (previous is null || previous.BuildId != latest.BuildId || previous.Finished < finished))
        {
            _main.RecordStatus(_session, st => st.LastTest = new TestSummary
            {
                BuildId = latest.BuildId,
                Scenario = latest.Scenario,
                Finished = finished,
                Passed = latest.PassedCount,
                Warnings = latest.WarningCount,
                Failed = latest.FailedCount,
                Fingerprint = st.LastBuildFingerprint,
            });
            _main.ShowToast(latest.Succeeded ? $"{latest.Title} test passed." : $"{latest.Title} test: {latest.Summary}.");
        }
    }

    [RelayCommand(CanExecute = nameof(CanUseSandbox))]
    private async Task RunTest()
    {
        if (!await VerifyBuildAsync() || !CanUseSandbox || SandboxPath is not { } sandbox)
        {
            return;
        }

        var path = Path.Combine(sandbox, SandboxConfig.FileName(SelectedScenario.Scenario));
        if (File.Exists(path))
        {
            Shell.OpenFile(path);
            TestResult = "Windows Sandbox is starting. Results appear here as each check finishes.";
            _resultsTimer.Start();
        }
    }

    [RelayCommand]
    private void OpenTestFolder()
    {
        if (SandboxPath is { } sandbox)
        {
            Shell.OpenFolder(sandbox);
        }
    }

    [RelayCommand]
    private async Task OpenReportLog()
    {
        if (SelectedReport is null)
        {
            return;
        }

        // The toolkit's own log first; the logs other installers wrote are kept apart in Logs\Installers.
        var logs = Path.Combine(SelectedReport.Folder, "Logs");
        var installers = Path.Combine(logs, "Installers") + Path.DirectorySeparatorChar;
        var newest = Directory.Exists(logs)
            ? new DirectoryInfo(logs).EnumerateFiles("*.log", SearchOption.AllDirectories)
                .Where(f => !f.FullName.StartsWith(installers, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.Name.Contains("PSAppDeployToolkit", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault()
            : null;
        if (newest is null)
        {
            await _main.Dialogs.AskAsync("No log in this test", "The test didn't copy any toolkit logs back.", "OK");
            return;
        }

        _main.Navigate<LogsPageViewModel>();
        await _main.LogsPage.OpenAsync(newest.FullName);
    }

    // ------------------------------------------------------------------ publish

    public bool IsPublished => _session.Workflow?.Stage == WorkflowStage.Published;

    public string PublishState => Project.Status.Published is { } p
        ? IsPublished ? $"Published {PackageWorkflow.When(p)}." : $"An earlier version was published {PackageWorkflow.When(p)}. This version hasn't been published yet."
        : "Not published yet.";

    public string PublishCommandText => ".\\Publish-IntuneApp.ps1 -TenantId <your tenant> -ClientId <app registration ID>";

    public string? IntuneFolder => Result?.IntunePath ?? (string.IsNullOrWhiteSpace(Project.Status.LastBuildOutput) ? null : Path.Combine(Project.Status.LastBuildOutput, "Intune"));

    [RelayCommand]
    private void OpenIntuneFolder()
    {
        if (IntuneFolder is { } folder && Directory.Exists(folder))
        {
            Shell.OpenFolder(folder);
        }
    }

    [RelayCommand(CanExecute = nameof(CanPublish))]
    private async Task CopyPublishCommand()
    {
        if (!await VerifyBuildAsync() || !CanPublish)
        {
            return;
        }

        await _main.Dialogs.CopyTextAsync(PublishCommandText);
        _main.ShowToast("Copied the publish command.");
    }

    [RelayCommand(CanExecute = nameof(CanPublish))]
    private async Task MarkPublished()
    {
        if (!await VerifyBuildAsync() || !CanPublish)
        {
            return;
        }

        _main.RecordStatus(_session, st =>
        {
            st.Published = DateTimeOffset.Now;
            st.PublishedFingerprint = st.LastBuildFingerprint;
        });
        RaiseWorkflow();
        _main.ShowToast("Marked as published.");
    }

    [RelayCommand]
    private void MarkNotPublished()
    {
        _main.RecordStatus(_session, st =>
        {
            st.Published = null;
            st.PublishedFingerprint = string.Empty;
        });
        RaiseWorkflow();
    }

    private void RaiseWorkflow()
    {
        OnPropertyChanged(nameof(IsPublished));
        OnPropertyChanged(nameof(PublishState));
        OnPropertyChanged(nameof(IsBuiltForCurrentVersion));
        OnPropertyChanged(nameof(IsLegacyBuild));
        OnPropertyChanged(nameof(CanPublish));
        OnPropertyChanged(nameof(MissingPublishFiles));
        OnPropertyChanged(nameof(MissingSandboxFiles));
        OnPropertyChanged(nameof(ResultHeadline));
        OnPropertyChanged(nameof(CanUseBuild));
        OnPropertyChanged(nameof(IsHistoricalReport));
        RunTestCommand.NotifyCanExecuteChanged();
        RunHereCommand.NotifyCanExecuteChanged();
        CopyPublishCommandCommand.NotifyCanExecuteChanged();
        MarkPublishedCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(HasSandboxFiles));
        OnPropertyChanged(nameof(SandboxPath));
        OnPropertyChanged(nameof(IntuneFolder));
        OnPropertyChanged(nameof(CanUseSandbox));
        OnPropertyChanged(nameof(ShowTestCard));
        OnPropertyChanged(nameof(ShowPublishCard));
    }

    public override string Title => "Build & test";

    public override string Subtitle => "Check for problems, build the package and the .intunewin file, then try it out.";

    public override string Icon => "hammer";

    public ProjectSession Session => _session;

    public PackageProject Project => _session.Project;

    public ObservableCollection<ToolkitInfo> Toolkits { get; } = [];

    [ObservableProperty] public partial ToolkitInfo? SelectedToolkit { get; set; }

    public bool HasToolkits => Toolkits.Count > 0;

    [ObservableProperty] public partial bool CreateIntuneWin { get; set; } = true;

    [ObservableProperty] public partial bool CreateSandboxFiles { get; set; } = true;

    [ObservableProperty] public partial bool IsBuilding { get; set; }

    [ObservableProperty] public partial bool IsTesting { get; set; }

    [ObservableProperty] public partial BuildResult? Result { get; set; }

    [ObservableProperty] public partial string? BuildError { get; set; }

    [ObservableProperty] public partial string TestResult { get; set; } = string.Empty;

    public ObservableCollection<string> Log { get; } = [];

    public IReadOnlyList<ValidationIssueView> Errors => ValidationIssueView.From(_session.Issues.Where(i => i.Severity == IssueSeverity.Error));

    public IReadOnlyList<ValidationIssueView> Warnings => ValidationIssueView.From(_session.Issues.Where(i => i.Severity == IssueSeverity.Warning));

    public bool HasErrors => Errors.Count > 0;

    public bool HasWarnings => Warnings.Count > 0;

    public bool IsClean => !HasErrors && !HasWarnings;

    public bool HasWarningsOnlyState => !HasErrors && HasWarnings;

    public bool HasLog => Log.Count > 0;

    public string CheckHeadline => HasErrors
        ? (Errors.Count == 1 ? "1 problem stops the build" : $"{Errors.Count} problems stop the build")
        : !HasToolkits
            ? (HasWarnings ? "The package checks out, with warnings. Download the toolkit to build it." : "The package checks out. Download the toolkit to build it.")
            : HasWarnings
                ? (Warnings.Count == 1 ? "Ready to build, with 1 warning" : $"Ready to build, with {Warnings.Count} warnings")
                : "Ready to build";

    /// <summary>The resolved output folder, or null when the project hasn't been saved and the folder is relative.</summary>
    public string? OutputPath
    {
        get
        {
            var folder = Project.Intune.OutputFolder.Trim();
            if (folder.Length == 0)
            {
                folder = "Output";
            }

            if (Path.IsPathRooted(folder))
            {
                return folder;
            }

            return Project.ProjectDirectory is { } dir ? Path.GetFullPath(Path.Combine(dir, folder)) : null;
        }
    }

    public string OutputDisplay => OutputPath ?? "Save the project first, or choose a folder.";

    public bool HasResult => Result is not null;

    public bool HasBuildError => !string.IsNullOrEmpty(BuildError);

    public bool HasIntuneWin => Result?.IntuneWinFile is not null;

    public bool HasResultWarnings => Result?.Warnings.Count > 0;

    public bool HasTestResult => TestResult.Length > 0;

    public bool CanRunHere => Shell.IsWindows && HasResult;

    public bool CanUseSandbox => CanUseBuild && HasSandboxFiles && Shell.IsSandboxAvailable;

    public bool IsWindows => Shell.IsWindows;

    public string SandboxHint => !Shell.IsWindows
        ? "Windows Sandbox runs on Windows. Copy the output folder to a Windows PC with Windows Sandbox turned on and open a .wsb file in the Sandbox folder. Results appear here when the folder is back."
        : Shell.IsSandboxAvailable
            ? "Each test starts a clean, disposable copy of Windows, runs the package and checks the result. Nothing changes on this computer."
            : "Windows Sandbox isn't turned on. Turn on the Windows Sandbox feature in Windows Features, then restart.";

    public string ResultHeadline => Result is null ? string.Empty
        : !IsBuiltForCurrentVersion ? "Previous build"
        : $"Built in {Result.Duration.TotalSeconds:0.0} seconds";

    public string IntuneWinName => Result?.IntuneWinFile is { } f ? Path.GetFileName(f) : string.Empty;

    public string IntuneWinSize => Result?.IntuneWinFile is { } f && File.Exists(f) ? $"{new FileInfo(f).Length / 1024.0 / 1024.0:0.0} MB" : string.Empty;

    partial void OnSelectedToolkitChanged(ToolkitInfo? value)
    {
        // Picking a default when the page loads isn't a change to the project; choosing one or building is.
        if (!_loadingToolkits && value is not null && Project.Toolkit.Version != value.Version)
        {
            Project.Toolkit.Version = value.Version;
        }

        BuildCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsBuildingChanged(bool value)
    {
        BuildCommand.NotifyCanExecuteChanged();
        RaiseWorkflow();
    }

    partial void OnResultChanged(BuildResult? value)
    {
        OnPropertyChanged(nameof(HasResult));
        OnPropertyChanged(nameof(HasIntuneWin));
        OnPropertyChanged(nameof(HasResultWarnings));
        OnPropertyChanged(nameof(CanRunHere));
        OnPropertyChanged(nameof(CanUseSandbox));
        OnPropertyChanged(nameof(IntuneWinName));
        OnPropertyChanged(nameof(IntuneWinSize));
        RefreshOutputs();
        RefreshReports();
    }

    partial void OnBuildErrorChanged(string? value) => OnPropertyChanged(nameof(HasBuildError));

    partial void OnTestResultChanged(string value) => OnPropertyChanged(nameof(HasTestResult));

    partial void OnCreateSandboxFilesChanged(bool value) => OnPropertyChanged(nameof(CanUseSandbox));

    public override void OnShown()
    {
        RefreshToolkits();
        RefreshChecks();
        RefreshOutputs();
        RefreshReports();
        foreach (var group in LeftoverGroups)
        {
            group.Refresh();
        }

        OnPropertyChanged(nameof(CanApplyAllLeftovers));
        _resultsTimer.Start();
    }

    public override void OnHidden() => _resultsTimer.Stop();

    public override void OnProjectChanged()
    {
        RefreshChecks();
        RaiseWorkflow();
        RecordLatestTest();
    }

    private void RefreshChecks()
    {
        OnPropertyChanged(nameof(Errors));
        OnPropertyChanged(nameof(Warnings));
        OnPropertyChanged(nameof(HasErrors));
        OnPropertyChanged(nameof(HasWarnings));
        OnPropertyChanged(nameof(IsClean));
        OnPropertyChanged(nameof(HasWarningsOnlyState));
        OnPropertyChanged(nameof(CheckHeadline));
        OnPropertyChanged(nameof(OutputPath));
        OnPropertyChanged(nameof(OutputDisplay));
        BuildCommand.NotifyCanExecuteChanged();
    }

    private void RefreshToolkits()
    {
        var current = SelectedToolkit?.Version;
        _loadingToolkits = true;
        Toolkits.Clear();
        foreach (var toolkit in _main.Toolkits.List())
        {
            Toolkits.Add(toolkit);
        }

        SelectedToolkit = Toolkits.FirstOrDefault(t => t.Version == Project.Toolkit.Version)
            ?? Toolkits.FirstOrDefault(t => t.Version == current)
            ?? Toolkits.FirstOrDefault(t => t.Version == _main.Settings.DefaultToolkitVersion)
            ?? Toolkits.FirstOrDefault(t => !t.IsPrerelease)
            ?? Toolkits.FirstOrDefault();
        _loadingToolkits = false;
        OnPropertyChanged(nameof(HasToolkits));
        OnPropertyChanged(nameof(CheckHeadline));
    }

    private bool CanBuild() => !IsBuilding && SelectedToolkit is not null && !HasErrors;

    [RelayCommand(CanExecute = nameof(CanBuild))]
    private async Task Build()
    {
        _main.RefreshSession(force: true);
        if (SelectedToolkit is not { } toolkit || HasErrors)
        {
            return;
        }

        var output = OutputPath;
        if (output is null)
        {
            output = await _main.Dialogs.PickFolderAsync("Choose where to put the package");
            if (output is null)
            {
                return;
            }

            Project.Intune.OutputFolder = output;
            OnPropertyChanged(nameof(OutputPath));
            OnPropertyChanged(nameof(OutputDisplay));
        }

        if (Project.Toolkit.Version != toolkit.Version)
        {
            Project.Toolkit.Version = toolkit.Version;
        }

        // The user can keep editing or save a copy while the build runs.
        var snapshot = ProjectSerializer.Snapshot(Project);
        IsBuilding = true;
        BuildError = null;
        Result = null;
        TestResult = string.Empty;
        Log.Clear();
        _cts = new CancellationTokenSource();
        var progress = new Progress<string>(line => Log.Add(line));
        try
        {
            var options = new BuildOptions
            {
                ToolkitPath = toolkit.Path,
                OutputPath = output,
                CreateIntuneWin = CreateIntuneWin,
                CreateSandboxFiles = CreateSandboxFiles,
            };
            var result = await Task.Run(() => PackageBuilder.BuildAsync(snapshot, options, progress, _cts.Token));
            if (_main.Session != _session)
            {
                return;
            }

            _main.RecordStatus(_session, st =>
            {
                st.LastBuilt = DateTimeOffset.Now;
                st.LastBuildId = result.BuildId;
                st.LastBuildFingerprint = result.Fingerprint;
                st.LastBuildOutput = output;
            });
            Result = result;
            if (await _main.VerifySourcesAsync(_session) && IsBuiltForCurrentVersion)
            {
                _main.ShowToast(result.IntuneWinFile is null ? "Package built." : $"Built {Path.GetFileName(result.IntuneWinFile)}.");
            }
        }
        catch (OperationCanceledException)
        {
            BuildError = "The build was stopped.";
        }
        catch (Exception ex)
        {
            BuildError = ex.Message;
            _main.RefreshSession(force: true);
        }
        finally
        {
            IsBuilding = false;
            _cts.Dispose();
            _cts = null;
        }
    }

    [RelayCommand]
    private void CancelBuild() => _cts?.Cancel();

    [RelayCommand]
    private async Task ChooseOutputFolder()
    {
        var folder = await _main.Dialogs.PickFolderAsync("Choose where to put the package");
        if (folder is null)
        {
            return;
        }

        if (Project.ProjectDirectory is { } dir && folder.StartsWith(dir, StringComparison.OrdinalIgnoreCase))
        {
            var relative = Path.GetRelativePath(dir, folder);
            Project.Intune.OutputFolder = relative == "." ? "Output" : relative;
        }
        else
        {
            Project.Intune.OutputFolder = folder;
        }

        OnPropertyChanged(nameof(OutputPath));
        OnPropertyChanged(nameof(OutputDisplay));
    }

    [ObservableProperty] public partial bool IsGettingToolkit { get; set; }

    [ObservableProperty] public partial string ToolkitMessage { get; set; } = string.Empty;

    public bool HasToolkitMessage => ToolkitMessage.Length > 0;

    partial void OnToolkitMessageChanged(string value) => OnPropertyChanged(nameof(HasToolkitMessage));

    /// <summary>Downloads the newest toolkit from GitHub in one go, so a first build needs no trip to Settings.</summary>
    [RelayCommand]
    private async Task GetToolkit()
    {
        IsGettingToolkit = true;
        ToolkitMessage = "Downloading PSAppDeployToolkit from GitHub...";
        try
        {
            var progress = new Progress<double>(p => ToolkitMessage = $"Downloading PSAppDeployToolkit from GitHub... {p * 100:N0}%");
            var info = await _main.SettingsPage.DownloadLatestAsync(progress);
            ToolkitMessage = string.Empty;
            RefreshToolkits();
            _main.ShowToast($"Added PSAppDeployToolkit {info.Display}.");
        }
        catch (Exception ex)
        {
            ToolkitMessage = $"The download didn't work ({ex.Message}). Add the toolkit from a downloaded zip in Settings instead.";
        }
        finally
        {
            IsGettingToolkit = false;
        }
    }

    [RelayCommand]
    private void OpenToolkitSettings() => _main.Navigate<SettingsPageViewModel>();

    [RelayCommand]
    private void GoTo(ValidationIssueView issue) => _main.GoTo(issue.Issue);

    [RelayCommand]
    private void OpenOutput(string which)
    {
        if (Result is null)
        {
            return;
        }

        var path = which switch
        {
            "Package" => Result.PackagePath,
            "Intune" => Result.IntuneWinFile ?? Result.IntunePath,
            "Sandbox" => Result.SandboxPath,
            _ => Path.GetDirectoryName(Result.PackagePath)!,
        };
        Shell.OpenFolder(path);
    }

    [RelayCommand(CanExecute = nameof(CanUseBuild))]
    private async Task RunHere(string deploymentType)
    {
        if (Result is null || !Shell.IsWindows)
        {
            return;
        }

        var verb = deploymentType.ToLowerInvariant();
        var answer = await _main.Dialogs.AskAsync(
            $"{deploymentType} on this computer?",
            $"This runs the package's {verb} as an administrator on this computer, showing every dialog. Changes it makes are real.",
            deploymentType,
            "Cancel");
        if (answer != 0 || !await VerifyBuildAsync() || Result is null)
        {
            return;
        }

        IsTesting = true;
        TestResult = string.Empty;
        try
        {
            var code = await Shell.RunPackageAsync(Result.PackagePath, deploymentType, "Interactive");
            TestResult = $"{deploymentType} finished with exit code {code}. {ExitCodeMeaning(code)}";
        }
        catch (Exception ex)
        {
            TestResult = $"The package didn't start: {ex.Message}";
        }
        finally
        {
            IsTesting = false;
        }
    }

    public static string ExitCodeMeaning(int code) => code switch
    {
        0 => "It succeeded.",
        3010 => "It succeeded and a restart is needed.",
        1641 => "It succeeded and a restart was started.",
        1602 => "The user deferred it.",
        1618 => "Another installation was running, or a dialog timed out.",
        60001 => "The script stopped with an error. Open the log to see why.",
        60008 => "The toolkit module couldn't be loaded. Check that the PSAppDeployToolkit folder is complete.",
        _ => "Open the log to see what happened.",
    };
}

/// <summary>A test scenario offered on the Build &amp; test page.</summary>
public sealed class TestScenarioOption(TestScenario scenario)
{
    public TestScenario Scenario { get; } = scenario;

    public string Title => SandboxConfig.Title(Scenario);

    public string Description => SandboxConfig.Description(Scenario);
}

/// <summary>Leftovers that share a cause, with the button that adds their fix to the uninstall.</summary>
public sealed partial class LeftoverGroupView(LeftoverGroup group, PackageProject project) : ObservableObject
{
    public LeftoverGroup Group { get; } = group;

    public string Title => Group.Title;

    public string Explanation => Group.Explanation;

    public IReadOnlyList<LeftoverItemView> Items { get; } = group.Items.Select(i => new LeftoverItemView(i)).ToList();

    public bool HasFix => Group.HasFix;

    public string FixLabel => Group.FixLabel;

    public string FixDescription => Group.FixDescription;

    public bool IsApplied => LeftoverAnalysis.IsApplied(Group, project);

    public bool CanApply => HasFix && !IsApplied;

    public bool ShowApplied => HasFix && IsApplied;

    public bool IsWarning => Group.Kind is LeftoverGroupKind.LeftBehind or LeftoverGroupKind.StillInstalled;

    public string Icon => Group.Kind switch
    {
        LeftoverGroupKind.LeftBehind => "trash",
        LeftoverGroupKind.StillInstalled => "package",
        LeftoverGroupKind.Kept => "shield-check",
        _ => "info",
    };

    public void Refresh()
    {
        OnPropertyChanged(nameof(IsApplied));
        OnPropertyChanged(nameof(CanApply));
        OnPropertyChanged(nameof(ShowApplied));
    }
}

/// <summary>One leftover: a folder, file, registry key, service, task or app.</summary>
public sealed class LeftoverItemView(LeftoverItem item)
{
    public string Text => item.Text;

    public string Detail => item.Detail;

    public bool HasDetail => !string.IsNullOrWhiteSpace(item.Detail);

    /// <summary>Paths and keys show in the code font; app names don't.</summary>
    public bool IsCode => item.Kind != LeftoverItemKind.App;

    public string Icon => item.Kind switch
    {
        LeftoverItemKind.Folder => item.PerUser ? "user" : "folder",
        LeftoverItemKind.File => item.PerUser ? "user" : "file",
        LeftoverItemKind.RegistryKey => "list-tree",
        LeftoverItemKind.Service => "cog",
        LeftoverItemKind.ScheduledTask => "clock",
        _ => "package",
    };
}

/// <summary>A test check with how to show it.</summary>
public sealed class TestCheckView(TestCheck check)
{
    public TestCheck Check { get; } = check;

    public string Title => Check.Title;

    public string Detail => Check.Detail;

    public bool IsPassed => Check.IsPassed;

    public bool IsWarning => Check.IsWarning;

    public bool IsFailed => Check.IsFailed;

    public bool IsNeutral => Check.IsNeutral;

    public bool HasDetail => !string.IsNullOrWhiteSpace(Check.Detail);

    public string Icon => Check.Status switch
    {
        "passed" => "circle-check",
        "warning" => "triangle-alert",
        "failed" => "circle-x",
        "info" => "info",
        _ => "circle-minus",
    };
}

/// <summary>One run of the package during a test: what ran, how it ended and how long it took.</summary>
public sealed class TestRunView(TestRun run)
{
    public TestRun Run { get; } = run;

    public string Title => string.IsNullOrWhiteSpace(Run.Run) ? Run.DeploymentType : Run.Run;

    public string Detail
    {
        get
        {
            var seconds = Run.Seconds >= 90 ? $"{Run.Seconds / 60:0.#} min" : $"{Run.Seconds:0} s";
            return Run.ExitCode is { } code ? $"Exit code {code}, {seconds}" : $"Stopped after {seconds}";
        }
    }
}
