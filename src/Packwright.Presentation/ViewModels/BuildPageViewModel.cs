using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core.Generation;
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
    private readonly IUiTimer _resultsTimer;
    private CancellationTokenSource? _cts;

    public BuildPageViewModel(MainWindowViewModel main, ProjectSession session, InstallerPageViewModel installer)
    {
        _main = main;
        _session = session;
        Installer = installer;
        installer.PropertyChanged += OnInstallerPropertyChanged;
        Log.CollectionChanged += OnLogCollectionChanged;
        Scenarios = SandboxConfig.Scenarios.Select(s => new TestScenarioOption(s)).ToList();
        SelectedScenario = Scenarios[0];
        _resultsTimer = UiPlatform.Current.CreateTimer(TimeSpan.FromSeconds(3), RefreshReports);
        RefreshReports();
    }

    public override void Dispose()
    {
        _resultsTimer.Stop();
        Installer.PropertyChanged -= OnInstallerPropertyChanged;
        Log.CollectionChanged -= OnLogCollectionChanged;
        _cts?.Cancel();
    }

    private void OnInstallerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Installer.IsCheckingInstaller))
        {
            BuildCommand.NotifyCanExecuteChanged();
            RaiseWorkflow();
        }
    }

    private void OnLogCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasLog));
        OnPropertyChanged(nameof(LatestProgress));
    }

    /// <summary>Raised when another page asks to show the build or test section.</summary>
    public event EventHandler<string>? FocusRequested;

    public void Focus(string section) => UiPlatform.Current.Post(() => FocusRequested?.Invoke(this, section));

    // ------------------------------------------------------------------ tests

    public IReadOnlyList<TestScenarioOption> Scenarios { get; }

    [ObservableProperty] public partial TestScenarioOption SelectedScenario { get; set; }

    public ObservableCollection<TestReport> Reports { get; } = [];

    [ObservableProperty] public partial TestReport? SelectedReport { get; set; }

    public bool HasReports => Reports.Count > 0;

    public bool HasManyReports => Reports.Count > 1;

    public IReadOnlyList<TestCheckView> SelectedChecks => SelectedReport?.Checks.Select(c => new TestCheckView(c)).ToList() ?? [];

    public IReadOnlyList<TestRunView> SelectedRuns => SelectedReport?.Runs.Select(r => new TestRunView(r)).ToList() ?? [];

    public bool ShowTestCard => HasResult || HasSandboxFiles || MissingSandboxFiles;

    public bool ShowPublishCard => HasResult || HasPublishFiles || MissingPublishFiles;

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
        OnPropertyChanged(nameof(IsCleanupRebuild));
        OnPropertyChanged(nameof(ShowsEarlierBuildWarning));
    }

    [RelayCommand]
    private void ApplyLeftoverFix(LeftoverGroupView? selected)
    {
        if (selected is not { CanApply: true })
        {
            return;
        }

        var added = LeftoverAnalysis.Apply(selected.Group, Project);
        if (added > 0)
        {
            _main.ReloadFlowPage(DeploymentType.Uninstall);
        }

        foreach (var group in LeftoverGroups)
        {
            group.Refresh();
        }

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
            + (SelectedReport.WindowsText is { Length: > 0 } windows ? $" on {windows}" : string.Empty)
            + (SelectedReport.Started is { } s && f > s ? $". Took {Duration((f - s).TotalSeconds)}." : string.Empty),
        { StoppedEarly: true } => $"Stopped {PackageWorkflow.When(new DateTimeOffset(SelectedReport.LastSignUtc, TimeSpan.Zero))} without finishing. Windows Sandbox was closed, or Windows stopped it. Run the test again to get full results.",
        _ => "Still running in Windows Sandbox",
    };

    /// <summary>"40 s" or "9 min", for a run or a whole test.</summary>
    public static string Duration(double seconds) => seconds >= 90 ? $"{seconds / 60:0.#} min" : $"{seconds:0} s";

    /// <summary>
    /// The report is from an earlier build, and the uninstall now cleans up what it found: Packwright added the cleanup
    /// and built the package again when the test finished.
    /// </summary>
    public bool IsCleanupRebuild => IsHistoricalReport && _leftovers?.Group(LeftoverGroupKind.LeftBehind) is { HasFix: true } group
        && LeftoverAnalysis.IsApplied(group, Project);

    public bool ShowsEarlierBuildWarning => IsHistoricalReport && !IsCleanupRebuild;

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

    public bool HasRemediationFiles { get; private set; }

    private string? _archivePath;

    public bool HasPublishFiles => _archivePath is not null;

    public bool MissingSandboxFiles => CanUseBuild && !HasSandboxFiles;

    public bool CanPublish => CanUseBuild && HasPublishFiles;

    public bool MissingPublishFiles => CanUseBuild && !HasPublishFiles;

    public bool IsBuiltForCurrentVersion => _session.Workflow?.Stage is WorkflowStage.Built or WorkflowStage.Tested;

    public bool CanUseBuild => !IsBuilding && !Installer.IsCheckingInstaller && IsBuiltForCurrentVersion;

    public bool IsLegacyBuild => IsBuiltForCurrentVersion && !ProjectFingerprint.TracksSources(Project.Status.LastBuildFingerprint);

    public bool IsHistoricalReport => SelectedReport is { } report && (!IsBuiltForCurrentVersion || !report.MatchesBuild(Project.Status));

    internal void RefreshOutputs()
    {
        HasSandboxFiles = SandboxConfig.HasTestFiles(Project);
        var output = Project.Status.LastBuildOutput;
        HasRemediationFiles = !string.IsNullOrWhiteSpace(output)
            && File.Exists(Path.Combine(output, RemovalRemediation.FolderName, RemovalRemediation.DetectionFile))
            && File.Exists(Path.Combine(output, RemovalRemediation.FolderName, RemovalRemediation.RemediationFile));
        OnPropertyChanged(nameof(HasRemediationFiles));
        _archivePath = IntuneFolder is { } folder ? PackageBuilder.FindPublishArchive(folder, Project.Status.LastBuildId) : null;
        OnPropertyChanged(nameof(HasPublishFiles));
        OnPropertyChanged(nameof(HasResult));
        OnPropertyChanged(nameof(IntuneWinName));
        OnPropertyChanged(nameof(IntuneWinSize));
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
        OnPropertyChanged(nameof(IsCleanupRebuild));
        OnPropertyChanged(nameof(ShowsEarlierBuildWarning));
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
            if (Reports.Count > 0)
            {
                Reports.Clear();
                SelectedReport = null;
                OnPropertyChanged(nameof(HasReports));
                OnPropertyChanged(nameof(HasManyReports));
            }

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
            if (!AddLeftoversToCleanup(latest))
            {
                _main.ShowToast(latest.Succeeded ? $"{latest.Title} test passed." : $"{latest.Title} test: {latest.Summary}.");
            }
        }
    }

    /// <summary>
    /// After a full lifecycle test, adds what the app left behind to the uninstall's cleanup and builds again, so the
    /// package removes it. Other apps the install added stay a choice on the results.
    /// </summary>
    private bool AddLeftoversToCleanup(TestReport report)
    {
        if (report.ScenarioValue != TestScenario.Lifecycle || !report.Checks.Any(c => c.Id == "uninstall-leftovers"))
        {
            return false;
        }

        int added;
        try
        {
            added = LeftoverAnalysis.Analyze(report, Project.App.Name, Project.App.Vendor).ApplyLeftBehind(Project);
        }
        catch (Exception)
        {
            // The results still show everything the test found, with the fix to add by hand.
            return false;
        }

        if (added == 0)
        {
            return false;
        }

        _main.ReloadFlowPage(DeploymentType.Uninstall);
        RefreshLeftovers();
        _main.ShowToast(added == 1
            ? "The test found 1 leftover. Added it to the uninstall's cleanup and building again."
            : $"The test found {added} leftovers. Added them to the uninstall's cleanup and building again.");
        if (BuildCommand.CanExecute(null))
        {
            BuildCommand.Execute(null);
        }

        return true;
    }

    [RelayCommand(CanExecute = nameof(CanUseSandbox))]
    private async Task RunTest()
    {
        if (!await VerifyBuildAsync() || _main.Session != _session || !CanUseSandbox || SandboxPath is not { } sandbox)
        {
            return;
        }

        var path = Path.Combine(sandbox, SandboxConfig.FileName(SelectedScenario.Scenario));
        if (!File.Exists(path) || !Shell.OpenFile(path))
        {
            TestResult = "Couldn't open the Sandbox test. Check that Windows Sandbox is enabled and rebuild if the test file is missing.";
            return;
        }

        TestResult = "Windows Sandbox is starting. Results appear here as each check finishes.";
        if (_main.CurrentPage == this)
        {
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

        if (!Shell.OpenFile(newest.FullName))
        {
            Shell.OpenFolder(newest.FullName);
        }
    }

    // ------------------------------------------------------------------ publish

    public string PublishCommandText => ".\\Publish-IntuneApp.ps1";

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

    private void RaiseWorkflow()
    {
        OnPropertyChanged(nameof(IsBuiltForCurrentVersion));
        OnPropertyChanged(nameof(IsLegacyBuild));
        OnPropertyChanged(nameof(CanPublish));
        OnPropertyChanged(nameof(MissingPublishFiles));
        OnPropertyChanged(nameof(MissingSandboxFiles));
        OnPropertyChanged(nameof(ResultHeadline));
        OnPropertyChanged(nameof(CanUseBuild));
        OnPropertyChanged(nameof(IsHistoricalReport));
        OnPropertyChanged(nameof(IsCleanupRebuild));
        OnPropertyChanged(nameof(ShowsEarlierBuildWarning));
        RunTestCommand.NotifyCanExecuteChanged();
        CopyPublishCommandCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(HasSandboxFiles));
        OnPropertyChanged(nameof(SandboxPath));
        OnPropertyChanged(nameof(IntuneFolder));
        OnPropertyChanged(nameof(CanUseSandbox));
        OnPropertyChanged(nameof(ShowTestCard));
        OnPropertyChanged(nameof(ShowPublishCard));
    }

    public override string Title => "Build & test";

    public override string Subtitle => "Create the Intune package and test it in Windows Sandbox.";

    public override string Icon => "hammer";

    public ProjectSession Session => _session;

    public InstallerPageViewModel Installer { get; }

    [RelayCommand]
    private void SkipChecks() => Installer.StopChecks();

    public PackageProject Project => _session.Project;

    public ToolkitInfo? DefaultToolkit => _main.SettingsPage.DefaultToolkit;

    public bool HasToolkits => DefaultToolkit is not null;

    [ObservableProperty] public partial bool IsBuilding { get; set; }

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

    public string LatestProgress => Log.LastOrDefault() ?? "Preparing the package…";

    public string CheckHeadline => HasErrors
        ? $"Fix {PackageWorkflow.Plural(Errors.Count, "problem")} before building"
        : $"Review {PackageWorkflow.Plural(Warnings.Count, "warning")}";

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

    public string OutputDisplay => OutputPath ?? "A folder named after your project inside Output";

    public string BuildLabel => IsBuilding ? "Building…" : Session.IsDirty || Session.FilePath is null ? "Save and build"
        : Project.Status.LastBuilt is null ? "Build package" : "Rebuild package";

    public bool HasResult => !IsBuilding && HasPublishFiles;

    public bool HasBuildError => !string.IsNullOrEmpty(BuildError);

    public bool HasResultWarnings => Result?.Warnings.Count > 0;

    public bool HasTestResult => TestResult.Length > 0;

    public bool CanUseSandbox => CanUseBuild && HasSandboxFiles && Shell.IsSandboxAvailable;

    public string SandboxHint => Shell.IsSandboxAvailable
        ? "Each test starts a clean, disposable copy of Windows, runs the package and checks the result. Nothing changes on this computer."
        : "Windows Sandbox isn't turned on. Turn on the Windows Sandbox feature in Windows Features, then restart.";

    public string ResultHeadline => !IsBuiltForCurrentVersion ? "Previous build"
        : Result is { } result ? $"Built in {result.Duration.TotalSeconds:0.0} seconds"
        : $"Built {PackageWorkflow.When(Project.Status.LastBuilt)}";

    public string IntuneWinName => Path.GetFileName(_archivePath) ?? string.Empty;

    public string IntuneWinSize => _archivePath is { } f && new FileInfo(f) is { Exists: true } file ? $"{file.Length / 1024.0 / 1024.0:0.0} MB" : string.Empty;

    partial void OnIsBuildingChanged(bool value)
    {
        BuildCommand.NotifyCanExecuteChanged();
        Installer.UpdateInstallerCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(BuildLabel));
        OnPropertyChanged(nameof(HasResult));
        RaiseWorkflow();
    }

    partial void OnResultChanged(BuildResult? value)
    {
        OnPropertyChanged(nameof(HasResultWarnings));
        RefreshReports();
    }

    partial void OnBuildErrorChanged(string? value) => OnPropertyChanged(nameof(HasBuildError));

    partial void OnTestResultChanged(string value) => OnPropertyChanged(nameof(HasTestResult));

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
        OnPropertyChanged(nameof(BuildLabel));
        BuildCommand.NotifyCanExecuteChanged();
    }

    private void RefreshToolkits()
    {
        _main.SettingsPage.RefreshToolkits();
        OnPropertyChanged(nameof(DefaultToolkit));
        BuildCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(HasToolkits));
        OnPropertyChanged(nameof(CheckHeadline));
    }

    private bool CanBuild() => !IsBuilding && !Installer.IsCheckingInstaller && DefaultToolkit is not null && !HasErrors;

    [RelayCommand(CanExecute = nameof(CanBuild))]
    private async Task Build()
    {
        _main.RefreshSession(force: true);
        if (!CanBuild() || DefaultToolkit is not { } toolkit || _main.Session != _session)
        {
            return;
        }

        if (Session.IsDirty && !await _main.SaveAsync())
        {
            return;
        }

        if (OutputPath is not { } output || _main.Session != _session || !CanBuild())
        {
            return;
        }

        if (HasUnrelatedOutput(output))
        {
            var answer = await _main.Dialogs.AskAsync("Replace existing output?",
                $"Packwright cannot match this folder to your last build. Building here replaces the Package folder and updates Intune, Sandbox and Remediation files.\n\n{output}",
                "Choose folder", "Replace", "Cancel");
            if (answer == 0)
            {
                await ChooseOutputFolder();
            }

            if (answer != 1 || _main.Session != _session || !CanBuild())
            {
                return;
            }
        }

        // The user can keep editing or save a copy while the build runs.
        Installer.StopChecks();
        var snapshot = ProjectSerializer.Snapshot(Project);
        snapshot.Toolkit.Version = toolkit.Version;
        IsBuilding = true;
        BuildError = null;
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
            };
            var result = await Task.Run(() => PackageBuilder.BuildAsync(snapshot, options, progress, _cts.Token));
            if (_main.Session != _session)
            {
                return;
            }

            _main.RecordStatus(_session, st =>
            {
                Project.Toolkit.Version = toolkit.Version;
                st.LastBuilt = DateTimeOffset.Now;
                st.LastBuildId = result.BuildId;
                st.LastBuildFingerprint = result.Fingerprint;
                st.LastBuildOutput = output;
            });
            Result = result;
        }
        catch (OperationCanceledException)
        {
            _main.ShowToast("Build stopped. Existing output was kept.");
            return;
        }
        catch (Exception ex)
        {
            BuildError = ex.Message;
            _main.RefreshSession(force: true);
            return;
        }
        finally
        {
            RefreshOutputs();
            IsBuilding = false;
            _cts.Dispose();
            _cts = null;
        }

        if (await _main.VerifySourcesAsync(_session) && IsBuiltForCurrentVersion && _main.CurrentPage == this)
        {
            _main.ShowToast($"Built {IntuneWinName}.");
        }
    }

    private bool HasUnrelatedOutput(string output)
    {
        var intune = Path.Combine(output, "Intune");
        var sandbox = Path.Combine(output, "Sandbox");
        return (Directory.Exists(Path.Combine(output, "Package")) || Directory.Exists(intune) || Directory.Exists(sandbox)
                || Directory.Exists(Path.Combine(output, RemovalRemediation.FolderName)))
            && (Project.Status.LastBuildId is not { } id
                || !PackageBuilder.HasPublishFiles(intune, id) || !SandboxConfig.MatchesBuild(sandbox, id));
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

        if (Project.ProjectDirectory is { } dir && Project.FilePath is { } path)
        {
            Project.Intune.OutputFolder = Path.GetRelativePath(dir, folder) == "."
                ? ProjectSession.DefaultOutput(path) : ProjectSerializer.MakeRelative(dir, folder);
        }
        else
        {
            Project.Intune.OutputFolder = folder;
        }

        _main.RefreshSession(force: true);
    }

    [ObservableProperty] public partial bool IsGettingToolkit { get; set; }

    [ObservableProperty] public partial string ToolkitMessage { get; set; } = string.Empty;

    public bool HasToolkitMessage => ToolkitMessage.Length > 0;

    partial void OnIsGettingToolkitChanged(bool value) => GetToolkitCommand.NotifyCanExecuteChanged();

    partial void OnToolkitMessageChanged(string value) => OnPropertyChanged(nameof(HasToolkitMessage));

    private bool CanGetToolkit() => !IsGettingToolkit;

    /// <summary>Downloads the newest toolkit from GitHub in one go, so a first build needs no trip to Settings.</summary>
    [RelayCommand(CanExecute = nameof(CanGetToolkit))]
    private async Task GetToolkit()
    {
        if (IsGettingToolkit)
        {
            return;
        }

        IsGettingToolkit = true;
        ToolkitMessage = "Downloading PSAppDeployToolkit from GitHub…";
        try
        {
            var progress = new Progress<double>(p => ToolkitMessage = $"Downloading PSAppDeployToolkit from GitHub… {p * 100:N0}%");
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
        RefreshOutputs();
        if (!HasResult || (which == RemovalRemediation.FolderName && !HasRemediationFiles))
        {
            _main.ShowToast("The build files have changed. Rebuild to restore them.");
            return;
        }

        var output = Project.Status.LastBuildOutput;
        if (string.IsNullOrWhiteSpace(output) || (which == "Intune" && _archivePath is null))
        {
            _main.ShowToast("The build files have changed. Rebuild to restore them.");
            return;
        }

        var path = which switch
        {
            "Package" => Path.Combine(output, "Package"),
            "Intune" => _archivePath!,
            RemovalRemediation.FolderName => Path.Combine(output, RemovalRemediation.FolderName),
            "Sandbox" => Path.Combine(output, "Sandbox"),
            _ => output,
        };
        Shell.OpenFolder(path);
    }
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
            var seconds = BuildPageViewModel.Duration(Run.Seconds);
            return Run.ExitCode is { } code ? $"Exit code {code}, {seconds}" : $"Stopped after {seconds}";
        }
    }
}
