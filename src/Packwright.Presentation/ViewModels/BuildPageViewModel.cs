using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core.Analysis;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;
using Packwright.Core.Workflow;

namespace Packwright.App.ViewModels;

/// <summary>The delivery stages inside the Build &amp; test hub.</summary>
public enum BuildTab
{
    Build,
    Signing,
    Test,
    Publish,
}

/// <summary>Checks the project, builds the package and .intunewin, and tests the result.</summary>
public sealed partial class BuildPageViewModel : PageViewModel
{
    private readonly MainWindowViewModel _main;
    private readonly ProjectSession _session;
    private readonly IUiTimer _resultsTimer;
    private readonly IUiTimer _sandboxTimer;
    private CancellationTokenSource? _cts;
    private int _buildGeneration;
    private bool _pollingReports;
    private bool _disposed;
    private IReadOnlyList<ValidationIssueView> _errors = [];
    private IReadOnlyList<ValidationIssueView> _warnings = [];

    public BuildPageViewModel(MainWindowViewModel main, ProjectSession session, InstallerPageViewModel installer, IntunePageViewModel intune)
    {
        _main = main;
        _session = session;
        Installer = installer;
        Intune = intune;
        Signing = new SigningViewModel(main, session);
        installer.PropertyChanged += OnInstallerPropertyChanged;
        intune.PropertyChanged += OnIntunePropertyChanged;
        _session.PropertyChanged += OnSessionPropertyChanged;
        Log.CollectionChanged += OnLogCollectionChanged;
        Scenarios = SandboxConfig.Scenarios.Append(TestScenario.Upgrade).Select(s => new TestScenarioOption(s)).ToList();
        SelectedScenario = Scenarios[0];
        SelectedScenario.IsSelected = true;
        _resultsTimer = UiPlatform.Current.CreateTimer(TimeSpan.FromSeconds(3), () => _ = RefreshReportsAsync());
        _sandboxTimer = UiPlatform.Current.CreateTimer(TimeSpan.FromSeconds(2), () => _ = BuildOnceSandboxClosesAsync());
        RefreshChecks();
        RefreshReports();
    }

    public override void Dispose()
    {
        _disposed = true;
        _resultsTimer.Stop();
        _sandboxTimer.Stop();
        Installer.PropertyChanged -= OnInstallerPropertyChanged;
        Intune.PropertyChanged -= OnIntunePropertyChanged;
        _session.PropertyChanged -= OnSessionPropertyChanged;
        Log.CollectionChanged -= OnLogCollectionChanged;
        CancelBuild();
    }

    private void OnIntunePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(IntunePageViewModel.ExportedRemediationPath)
            or nameof(IntunePageViewModel.HasExportedRemediation)
            or nameof(IntunePageViewModel.ExportedMatchesCurrent)
            or nameof(IntunePageViewModel.CanExportRemediation)
            or nameof(IntunePageViewModel.RemovalCanFind)
            or nameof(IntunePageViewModel.IsPublishingRemediation))
        {
            OnPropertyChanged(nameof(HasRemediationFiles));
            OnPropertyChanged(nameof(CanPublishRemediation));
            OnPropertyChanged(nameof(RemediationHasUnpublishedChanges));
            OnPropertyChanged(nameof(RemediationPublishCommandText));
            BuildCommand.NotifyCanExecuteChanged();
            CopyRemediationPublishCommand.NotifyCanExecuteChanged();
            PublishRemediationCommand.NotifyCanExecuteChanged();
        }
        else if (e.PropertyName == nameof(IntunePageViewModel.RemediationPublishCommandText))
        {
            OnPropertyChanged(nameof(RemediationHasUnpublishedChanges));
            OnPropertyChanged(nameof(RemediationPublishCommandText));
            BuildCommand.NotifyCanExecuteChanged();
            PublishRemediationCommand.NotifyCanExecuteChanged();
        }
    }

    private void OnInstallerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Installer.IsCheckingInstaller))
        {
            BuildCommand.NotifyCanExecuteChanged();
            RaiseWorkflow();
        }
    }

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProjectSession.IsCheckingSources))
        {
            RaiseWorkflow();
        }
        else if (e.PropertyName == nameof(ProjectSession.Workflow))
        {
            RefreshChecks();
            RaiseWorkflow();
            if (IsSigningTab)
            {
                Signing.Refresh();
            }
        }
    }

    private void OnLogCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasLog));
        OnPropertyChanged(nameof(LatestProgress));
    }

    /// <summary>Raised when another page asks to show the build, test or publish section.</summary>
    public event EventHandler<string>? FocusRequested;

    [ObservableProperty] public partial BuildTab SelectedTab { get; set; } = BuildTab.Build;

    partial void OnSelectedTabChanged(BuildTab value)
    {
        OnPropertyChanged(nameof(IsBuildTab));
        OnPropertyChanged(nameof(IsSigningTab));
        OnPropertyChanged(nameof(IsTestTab));
        OnPropertyChanged(nameof(IsPublishTab));
        if (IsSigningTab)
        {
            Signing.Refresh(findCertificates: true);
        }
    }

    public bool IsBuildTab => SelectedTab == BuildTab.Build;

    public bool IsSigningTab => SelectedTab == BuildTab.Signing;

    public bool IsTestTab => SelectedTab == BuildTab.Test;

    public bool IsPublishTab => SelectedTab == BuildTab.Publish;

    [RelayCommand]
    private void SelectTab(string tab)
    {
        if (Enum.TryParse<BuildTab>(tab, ignoreCase: true, out var parsed))
        {
            SelectedTab = parsed;
        }
    }

    public void Focus(string section)
    {
        SelectedTab = section switch
        {
            "signing" => BuildTab.Signing,
            "test" => BuildTab.Test,
            "publish" => BuildTab.Publish,
            _ => BuildTab.Build,
        };
        UiPlatform.Current.Post(() => FocusRequested?.Invoke(this, section));
    }

    /// <summary>Whether the scripts are signed, with which certificate and which of them.</summary>
    public SigningViewModel Signing { get; }

    // ------------------------------------------------------------------ tests

    public IReadOnlyList<TestScenarioOption> Scenarios { get; }

    [ObservableProperty] public partial TestScenarioOption SelectedScenario { get; set; }

    partial void OnSelectedScenarioChanged(TestScenarioOption value)
    {
        foreach (var option in Scenarios)
        {
            option.IsSelected = ReferenceEquals(option, value);
        }

        OnPropertyChanged(nameof(IsUpgradeScenario));
        OnPropertyChanged(nameof(CanRunTest));
        RunTestCommand.NotifyCanExecuteChanged();
    }

    public void SelectScenario(TestScenario scenario) => SelectedScenario = Scenarios.First(s => s.Scenario == scenario);

    // ------------------------------------------------------------------ upgrade test

    private PreviousPackage? _previous;
    private int _previousGeneration;

    public bool IsUpgradeScenario => SelectedScenario.Scenario == TestScenario.Upgrade;

    public bool HasPrevious => _previous is not null;

    /// <summary>The package that's installed first, such as "Contoso Agent 2.3.0".</summary>
    public string PreviousTitle => _previous?.Title ?? "No previous package chosen";

    public string PreviousDetail => _previous?.Folder ?? "Choose the output folder of an earlier build. A project saved with Save as… before you updated the installer still has one.";

    /// <summary>Why the chosen folder can't be used.</summary>
    [ObservableProperty] public partial string PreviousProblem { get; private set; } = string.Empty;

    public bool HasPreviousProblem => PreviousProblem.Length > 0;

    partial void OnPreviousProblemChanged(string value) => OnPropertyChanged(nameof(HasPreviousProblem));

    /// <summary>What the test should show, going by both versions and the upgrade rules.</summary>
    public string ExpectationText => _previous is { } previous ? UpgradeTest.Describe(Project, previous) : string.Empty;

    /// <summary>Which two packages the selected report is about. Empty for tests of this package on its own.</summary>
    public string SelectedReportInputs => SelectedReport?.InputsText ?? string.Empty;

    public bool HasSelectedReportInputs => SelectedReportInputs.Length > 0;

    [RelayCommand]
    private async Task ChoosePrevious()
    {
        var folder = await _main.Dialogs.PickFolderAsync("Choose the output folder of an earlier build");
        if (folder is null || _disposed || _main.Session != _session)
        {
            return;
        }

        var generation = ++_previousGeneration;
        // Keep the package that works when the new choice doesn't.
        if (await ReadPreviousAsync(folder, generation) is { } previous)
        {
            _previous = previous;
            _main.RecordStatus(_session, st => st.PreviousPackage = previous.Folder);
            RaisePrevious();
        }
    }

    /// <summary>Reads the chosen package again, as it may have been rebuilt or moved since.</summary>
    internal async Task RefreshPreviousAsync()
    {
        if (_disposed || _main.Session != _session)
        {
            return;
        }

        var generation = ++_previousGeneration;
        var folder = Project.Status.PreviousPackage;
        if (string.IsNullOrWhiteSpace(folder))
        {
            _previous = null;
            PreviousProblem = string.Empty;
            RaisePrevious();
            return;
        }

        var previous = await ReadPreviousAsync(folder, generation);
        if (_disposed || _main.Session != _session || generation != _previousGeneration)
        {
            return;
        }

        _previous = previous;
        RaisePrevious();
    }

    private async Task<PreviousPackage?> ReadPreviousAsync(string folder, int generation)
    {
        try
        {
            var previous = await Task.Run(() => PreviousPackage.Read(folder));
            if (_disposed || _main.Session != _session || generation != _previousGeneration)
            {
                return null;
            }

            PreviousProblem = UpgradeTest.Problem(Project, previous, Project.Status.LastBuildOutput) ?? string.Empty;
            return HasPreviousProblem ? null : previous;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (!_disposed && _main.Session == _session && generation == _previousGeneration)
            {
                PreviousProblem = ex.Message;
            }

            return null;
        }
    }

    private void RaisePrevious()
    {
        OnPropertyChanged(nameof(HasPrevious));
        OnPropertyChanged(nameof(PreviousTitle));
        OnPropertyChanged(nameof(PreviousDetail));
        OnPropertyChanged(nameof(ExpectationText));
        OnPropertyChanged(nameof(CanRunTest));
        RunTestCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void OpenUpgradeRules() => _main.GoToSection("upgrade");

    public ObservableCollection<TestReport> Reports { get; } = [];

    [ObservableProperty] public partial TestReport? SelectedReport { get; set; }

    public bool HasReports => Reports.Count > 0;

    public bool HasManyReports => Reports.Count > 1;

    public IReadOnlyList<TestCheckView> SelectedChecks => SelectedReport?.Checks.Select(c => new TestCheckView(c)).ToList() ?? [];

    public IReadOnlyList<TestRunView> SelectedRuns => SelectedReport?.Runs.Select(r => new TestRunView(r)).ToList() ?? [];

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
        RaiseCleanup();
        RefreshSeenEntry();
    }

    /// <summary>The registry rule for the entry the selected test saw the app add, when detection doesn't use it yet.</summary>
    private DetectionFill? _seenEntry;

    private InstalledAppRecord? _seenApp;

    /// <summary>The entry's name in Installed apps, which its key may not resemble.</summary>
    public string SeenEntryName => _seenApp switch
    {
        null => string.Empty,
        { DisplayVersion: var version, DisplayName: var name } when name.Contains(version, StringComparison.OrdinalIgnoreCase) => name,
        { DisplayVersion: var version, DisplayName: var name } => $"{name}, version {version}",
    };

    public bool HasSeenEntry => _seenEntry is not null;

    public string SeenEntryKey => _seenEntry?.Rule.Path ?? string.Empty;

    public string SeenEntryText => _seenEntry is { Rule: var rule }
        ? $"This is the app's own entry in Installed apps.{OtherEntriesText} Intune can look for version {rule.Value} or later with a built-in registry rule{(Project.Detection.Rules.Any(r => r.IsScriptBased) ? ", without a script" : string.Empty)}. Build and test again after you switch."
        : string.Empty;

    private string OtherEntriesText => (SelectedReport?.Apps.Count ?? 0) switch
    {
        <= 1 => string.Empty,
        2 => " The install also added an entry for another component, which the rule doesn't use.",
        var all => $" The install also added {all - 1} entries for other components, which the rule doesn't use.",
    };

    private void RefreshSeenEntry()
    {
        DetectionFill? offer = null;
        InstalledAppRecord? app = null;
        try
        {
            if (SelectedReport is { } report && DetectionSuggestions.BetterThanCurrent(Project) is { } fill
                && TestedApp.Find(report, Project) is { } seen && seen.Key == InstallerSwitches.MainInstaller(Project)?.Analysis?.InstalledApp?.Key)
            {
                offer = fill;
                app = seen;
            }
        }
        catch (Exception)
        {
            // The results still show what the test found, and Detection can still be changed by hand.
        }

        _seenEntry = offer;
        _seenApp = app;
        OnPropertyChanged(nameof(HasSeenEntry));
        OnPropertyChanged(nameof(SeenEntryName));
        OnPropertyChanged(nameof(SeenEntryKey));
        OnPropertyChanged(nameof(SeenEntryText));
    }

    [RelayCommand]
    private void UseSeenEntry()
    {
        if (_seenEntry is not { Rule: var rule } || DetectionSuggestions.BetterThanCurrent(Project) is null)
        {
            return;
        }

        if (Project.Detection.Rules.Count == 0)
        {
            Project.Detection.Rules.Add(rule);
        }
        else
        {
            Project.Detection.Rules[0] = rule;
        }

        _main.RefreshSession();
        RefreshSeenEntry();
        _main.ShowToast("Detection now checks the registry entry the test found. Build and test again to check it.");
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

    /// <summary>The report is from an earlier build or earlier settings, and the uninstall now cleans up what it found.</summary>
    public bool IsCleanupAdded => IsHistoricalReport && _leftovers?.Group(LeftoverGroupKind.LeftBehind) is { HasFix: true } group
        && LeftoverAnalysis.IsApplied(group, Project);

    /// <summary>Whether the package has been built again with the cleanup, and what to do next.</summary>
    public string CleanupText => "Packwright added what this test found to the uninstall's cleanup" + (
        IsBuilding ? " and is building the package again."
        : IsBuiltForCurrentVersion ? " and built the package again. Test the new build to check it."
        : IsWaitingForSandbox ? ". Packwright will build the package again once Windows Sandbox has closed and nothing else uses the Package folder."
        : ". Build the package again, then test it.");

    public bool ShowsEarlierBuildWarning => IsHistoricalReport && !IsCleanupAdded;

    private void RaiseCleanup()
    {
        OnPropertyChanged(nameof(IsCleanupAdded));
        OnPropertyChanged(nameof(CleanupText));
        OnPropertyChanged(nameof(ShowsEarlierBuildWarning));
    }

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

    private bool _hasBuiltRemediationFiles;

    public bool HasRemediationFiles => _hasBuiltRemediationFiles || Intune.HasExportedRemediation;

    private string? _archivePath;

    // Builds made before Packwright published from the app have scripts that can't report what they publish.
    private bool _publishScriptCurrent;
    private bool _remediationScriptCurrent;

    // A rebuild before publishing the remediation leaves the publishing to that.
    private bool _publishingRemediationAfterBuild;

    public bool HasPublishFiles => _archivePath is not null;

    public bool MissingSandboxFiles => CanUseBuild && !HasSandboxFiles;

    public bool CanPublish => CanUseBuild && HasPublishFiles && !_session.IsCheckingSources && !IsPublishing;

    public bool CanPublishRemediation => Intune.RemovalCanFind
        && ((CanUseBuild && _hasBuiltRemediationFiles && !_session.IsCheckingSources) || Intune.ExportedMatchesCurrent);

    /// <summary>The scripts that would be published aren't the ones Intune has.</summary>
    public bool RemediationHasUnpublishedChanges => CanPublishRemediation
        && Intune.DiffersFromPublished(UsesExportedRemediation ? Intune.ExportedRemediationPath : BuiltRemediationFolder);

    public IAsyncRelayCommand ExportRemediationCommand => Intune.ExportRemediationCommand;

    public bool MissingPublishFiles => CanUseBuild && !HasPublishFiles;

    public bool NeedsBuildBeforeTestOrPublish => !IsBuiltForCurrentVersion && !IsBuilding;

    public bool NeedsBuildBeforeTest => NeedsBuildBeforeTestOrPublish && !IsWaitingForSandbox;

    public string PublishAppSummary
    {
        get
        {
            var name = IntuneArtifacts.DisplayName(Project);
            var version = Project.App.Version.Trim();
            var who = string.Equals(Project.Intune.InstallExperience, "user", StringComparison.OrdinalIgnoreCase) ? "Signed-in user" : "System";
            var title = string.IsNullOrEmpty(name) ? "Package" : string.IsNullOrEmpty(version) ? name : $"{name} {version}";
            return $"{title}  ·  {who}";
        }
    }

    public string RemediationScopeSummary => Project.Intune.RemovalScope == RemovalScope.Everywhere
        ? "Removes every copy (user and PC-wide installs)."
        : "Removes copies installed in user profiles only.";

    public bool IsBuiltForCurrentVersion => _session.Workflow?.Stage is WorkflowStage.Built or WorkflowStage.Tested;

    public bool CanUseBuild => !IsBuilding && !Installer.IsCheckingInstaller && IsBuiltForCurrentVersion;

    public bool IsLegacyBuild => IsBuiltForCurrentVersion && !ProjectFingerprint.TracksSources(Project.Status.LastBuildFingerprint);

    public bool IsHistoricalReport => SelectedReport is { } report && (!IsBuiltForCurrentVersion || !report.MatchesBuild(Project.Status));

    internal void RefreshOutputs()
    {
        HasSandboxFiles = SandboxConfig.HasTestFiles(Project);
        var output = Project.Status.LastBuildOutput;
        _hasBuiltRemediationFiles = !string.IsNullOrWhiteSpace(output)
            && File.Exists(Path.Combine(output, RemovalRemediation.FolderName, RemovalRemediation.DetectionFile))
            && File.Exists(Path.Combine(output, RemovalRemediation.FolderName, RemovalRemediation.RemediationFile));
        OnPropertyChanged(nameof(HasRemediationFiles));
        _archivePath = IntuneFolder is { } folder ? PackageBuilder.FindPublishArchive(folder, Project.Status.LastBuildId) : null;
        _publishScriptCurrent = IntuneFolder is { } intune && IntunePublisher.CanReportResult(Path.Combine(intune, IntunePublisher.ScriptName));
        _remediationScriptCurrent = BuiltRemediationFolder is { } built && IntunePublisher.CanReportResult(Path.Combine(built, RemovalRemediation.PublishFile));
        OnPropertyChanged(nameof(HasPublishFiles));
        OnPropertyChanged(nameof(HasResult));
        OnPropertyChanged(nameof(IntuneWinName));
        OnPropertyChanged(nameof(IntuneWinSize));
        ImportManualPublishResult();
        Intune.ImportManualRemediationResult(BuiltRemediationFolder);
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
        OnPropertyChanged(nameof(SelectedReportInputs));
        OnPropertyChanged(nameof(HasSelectedReportInputs));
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
            ApplyReports(null);
            return;
        }

        ApplyReports(TestReport.ReadAll(sandbox));
    }

    private async Task RefreshReportsAsync()
    {
        if (_pollingReports || _disposed || _main.Session != _session)
        {
            return;
        }

        var sandbox = SandboxPath;
        if (sandbox is null)
        {
            ApplyReports(null);
            return;
        }

        _pollingReports = true;
        try
        {
            var reports = await Task.Run(() => TestReport.ReadAll(sandbox));
            if (!_disposed && _main.Session == _session && string.Equals(SandboxPath, sandbox, StringComparison.OrdinalIgnoreCase))
            {
                ApplyReports(reports);
            }
        }
        catch (Exception)
        {
            // Polling test results is best-effort; explicit page navigation refreshes again.
        }
        finally
        {
            _pollingReports = false;
        }
    }

    private void ApplyReports(IReadOnlyList<TestReport>? reports)
    {
        if (reports is null)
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

        // Once the test that was started has results, they say how it's going.
        if (_reportsBeforeTest is { } before && reports.Any(r => !before.Contains(r.Folder)))
        {
            _reportsBeforeTest = null;
            TestResult = string.Empty;
        }

        var selectedFolder = SelectedReport?.Folder;
        var changed = reports.Count != Reports.Count
            || reports.Zip(Reports).Any(p => ReportsDiffer(p.First, p.Second));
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

    private static bool ReportsDiffer(TestReport fresh, TestReport shown)
    {
        if (fresh.Folder != shown.Folder || fresh.BuildId != shown.BuildId
            || fresh.Checks.Count != shown.Checks.Count || fresh.Finished != shown.Finished
            || fresh.Runs.Count != shown.Runs.Count || fresh.Leftovers.Count != shown.Leftovers.Count)
        {
            return true;
        }

        for (var i = 0; i < fresh.Checks.Count; i++)
        {
            if (fresh.Checks[i].Status != shown.Checks[i].Status || fresh.Checks[i].Detail != shown.Checks[i].Detail)
            {
                return true;
            }
        }

        return false;
    }

    private void RecordLatestTest()
    {
        if (!CanUseBuild || _session.IsCheckingSources || _main.Session != _session)
        {
            return;
        }

        RecordLatestUpgradeTest();
        var latest = TestReport.LatestForBuild(Reports, Project.Status);
        var previous = Project.Status.LastTest;
        if (latest?.Finished is { } finished && (previous is null || previous.BuildId != latest.BuildId || previous.Finished < finished))
        {
            _main.RecordStatus(_session, st =>
            {
                st.LastTest = new TestSummary
                {
                    BuildId = latest.BuildId,
                    Scenario = latest.Scenario,
                    Finished = finished,
                    Passed = latest.PassedCount,
                    Warnings = latest.WarningCount,
                    Failed = latest.FailedCount,
                    Fingerprint = st.LastBuildFingerprint,
                };
                RememberApp(latest);
            });
            RefreshSeenEntry();
            if (!AddLeftoversToCleanup(latest))
            {
                _main.ShowToast(latest.Succeeded ? $"{latest.Title} test passed." : $"{latest.Title} test: {latest.Summary}.");
            }
        }
    }

    /// <summary>Keeps the result of an upgrade test apart, as it doesn't show that the package works on its own.</summary>
    private void RecordLatestUpgradeTest()
    {
        var latest = TestReport.LatestUpgradeForBuild(Reports, Project.Status);
        var recorded = Project.Status.LastUpgradeTest;
        if (latest is not { Finished: { } finished, Previous: { } previous } || (recorded?.BuildId == latest.BuildId && recorded?.Finished >= finished))
        {
            return;
        }

        _main.RecordStatus(_session, st => st.LastUpgradeTest = new UpgradeTestSummary
        {
            BuildId = latest.BuildId,
            Previous = previous.App,
            PreviousFingerprint = previous.Fingerprint,
            Target = latest.Target?.App ?? Project.App.NameWithVersion,
            Finished = finished,
            Passed = latest.PassedCount,
            Warnings = latest.WarningCount,
            Failed = latest.FailedCount,
        });
        _main.ShowToast(latest.Succeeded ? $"Upgrade from {previous.App} passed." : $"Upgrade from {previous.App}: {latest.Summary}.");
    }

    /// <summary>Keeps what the test saw the app add to Installed apps, which isn't part of the package.</summary>
    private void RememberApp(TestReport report)
    {
        try
        {
            if (TestedApp.Remember(report, Project))
            {
                _session.MarkDirty();
            }
        }
        catch (Exception)
        {
            // Detection keeps the details it has.
        }
    }

    /// <summary>
    /// After a full lifecycle test, adds what the app left behind to the uninstall's cleanup and builds again, so the
    /// package removes it. That uninstalls plug-ins with files in the app's folders too. Other apps the install added
    /// stay a choice on the results.
    /// </summary>
    private bool AddLeftoversToCleanup(TestReport report)
    {
        if (report.ScenarioValue != TestScenario.Lifecycle || !report.Checks.Any(c => c.Id == "uninstall-leftovers"))
        {
            return false;
        }

        var wasClean = _session.IsSavedAndClean;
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
        if (wasClean && BuildCommand.CanExecute(null))
        {
            _ = SaveAndBuildCleanupAsync(added);
        }
        else
        {
            _main.ShowToast(added == 1
                ? "The test found 1 leftover and added it to Post-Uninstall. Save and rebuild when ready."
                : $"The test found {added} leftovers and added them to Post-Uninstall. Save and rebuild when ready.");
        }

        return true;
    }

    /// <summary>True after a test's leftovers were added to the cleanup, until Windows Sandbox closes and the package can be built.</summary>
    [ObservableProperty] public partial bool IsWaitingForSandbox { get; set; }

    // The build running now is one Packwright started, so a package in use is waited for instead of shown as an error.
    private bool _buildingCleanup;
    private bool _checkingSandbox;

    // The package the wait is for. Once it's edited or saved elsewhere, building it is left to the user.
    private (string? File, string? Output, string Settings) _waitingFor;

    // Without the source files, which can be too large to read every time.
    private (string? File, string? Output, string Settings) CurrentPackage =>
        (_session.FilePath, OutputPath, ProjectFingerprint.Compute(Project, sourceHash: string.Empty));

    private bool IsWaitOver => _main.Session != _session || !_session.IsSavedAndClean || CurrentPackage != _waitingFor;

    partial void OnIsWaitingForSandboxChanged(bool value)
    {
        if (value && !_disposed)
        {
            _sandboxTimer.Start();
        }
        else
        {
            _sandboxTimer.Stop();
        }

        OnPropertyChanged(nameof(CleanupText));
        OnPropertyChanged(nameof(NeedsBuildBeforeTest));
    }

    private async Task SaveAndBuildCleanupAsync(int added)
    {
        try
        {
            // Saving shows its own message, so what the test found comes after it.
            if (!await _main.SaveAsync() || _disposed || !_main.IsActiveSession(_session))
            {
                return;
            }

            var prefix = added == 1
                ? "The test found 1 leftover. Added it to the uninstall's cleanup"
                : $"The test found {added} leftovers. Added them to the uninstall's cleanup";
            _main.ShowToast(prefix + " and building again.");
            await BuildCleanupAsync();
            if (!_disposed && _main.IsActiveSession(_session) && IsWaitingForSandbox)
            {
                _main.ShowToast(prefix + ". Building again once Windows Sandbox has closed.");
            }
        }
        catch (Exception)
        {
            // Fire-and-forget cleanup flow must not surface unobserved task exceptions.
        }
    }

    private async Task BuildCleanupAsync()
    {
        _buildingCleanup = true;
        try
        {
            await BuildCommand.ExecuteAsync(null);
        }
        finally
        {
            _buildingCleanup = false;
        }
    }

    /// <summary>Makes the build that was waiting for Windows Sandbox, whichever page is open.</summary>
    internal async Task BuildOnceSandboxClosesAsync()
    {
        if (_checkingSandbox || IsBuilding || !IsWaitingForSandbox)
        {
            return;
        }

        if (IsWaitOver || OutputPath is not { } output)
        {
            IsWaitingForSandbox = false;
            return;
        }

        _checkingSandbox = true;
        try
        {
            if (await Task.Run(() => PackageInUseException.IsInUse(output)))
            {
                return;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            IsWaitingForSandbox = false;
            return;
        }
        catch (Exception)
        {
            return;
        }
        finally
        {
            _checkingSandbox = false;
        }

        if (_disposed || !IsWaitingForSandbox)
        {
            return;
        }

        var over = IsWaitOver || HasErrors || DefaultToolkit is null;
        if (!over && !BuildCommand.CanExecute(null))
        {
            // A publish or an installer check is running. The next check tries again.
            return;
        }

        // One try: a build that asks something or can't start isn't repeated. It waits again if the package is back in use.
        IsWaitingForSandbox = false;
        if (!over)
        {
            try
            {
                await BuildCleanupAsync();
            }
            catch (Exception)
            {
                // Timer callback must not leave an unobserved faulted task.
            }
        }
    }

    /// <summary>An upgrade test also needs a package to upgrade from.</summary>
    public bool CanRunTest => CanUseSandbox && (!IsUpgradeScenario || HasPrevious);

    [RelayCommand(CanExecute = nameof(CanRunTest))]
    private async Task RunTest()
    {
        if (!await VerifyBuildAsync() || _main.Session != _session || !CanRunTest || SandboxPath is not { } sandbox)
        {
            return;
        }

        if (IsUpgradeScenario && !await PrepareUpgradeTestAsync(sandbox))
        {
            return;
        }

        var path = Path.Combine(sandbox, SandboxConfig.FileName(SelectedScenario.Scenario));
        if (!File.Exists(path) || !Shell.OpenFile(path))
        {
            TestResult = "Couldn't open the Sandbox test. Check that Windows Sandbox is enabled and rebuild if the test file is missing.";
            return;
        }

        NoteTestStarted();
        if (_main.CurrentPage == this)
        {
            _resultsTimer.Start();
        }
    }

    /// <summary>The results that were there when a test was started. Null when none is starting.</summary>
    private HashSet<string>? _reportsBeforeTest;

    internal void NoteTestStarted()
    {
        _reportsBeforeTest = Reports.Select(r => r.Folder).ToHashSet(StringComparer.OrdinalIgnoreCase);
        TestResult = "Windows Sandbox is starting. Results appear here as each check finishes, and it closes by itself at the end.";
    }

    /// <summary>Writes the test for the chosen package. It isn't part of the build, so choosing another package needs no rebuild.</summary>
    internal async Task<bool> PrepareUpgradeTestAsync(string sandbox)
    {
        try
        {
            var project = ProjectSerializer.Snapshot(Project);
            var package = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(sandbox))!, "Package");
            await Task.Run(() => UpgradeTest.Prepare(project, project.Status.PreviousPackage, package, sandbox));
            return _main.Session == _session;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            TestResult = ex.Message;
            await RefreshPreviousAsync();
            return false;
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
            ? new DirectoryInfo(logs).EnumerateFiles("*.log", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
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

    public string PublishCommandText => _publishScriptCurrent ? IntunePublisher.CommandText(Project) : ".\\" + IntunePublisher.ScriptName;

    public string RemediationPublishCommandText => UsesExportedRemediation || _remediationScriptCurrent
        ? IntunePublisher.RemediationCommandText(Project)
        : ".\\" + RemovalRemediation.PublishFile;

    private bool UsesExportedRemediation => Intune.ExportedMatchesCurrent && !(CanUseBuild && _hasBuiltRemediationFiles);

    /// <summary>The Remediation folder of the last build, when it holds the scripts.</summary>
    private string? BuiltRemediationFolder => _hasBuiltRemediationFiles && !string.IsNullOrWhiteSpace(Project.Status.LastBuildOutput)
        ? Path.Combine(Project.Status.LastBuildOutput, RemovalRemediation.FolderName)
        : null;

    private bool CanPublishRemediationNow() => CanPublishRemediation && !Intune.IsPublishingRemediation && !Intune.WaitsForRemediationsPage;

    /// <summary>Publishes the current build's remediation, or the scripts exported for the current version.</summary>
    [RelayCommand(CanExecute = nameof(CanPublishRemediationNow))]
    private async Task PublishRemediation()
    {
        var usingExport = UsesExportedRemediation;
        if (!usingExport && (!await VerifyBuildAsync() || !CanPublishRemediation))
        {
            return;
        }

        if (!usingExport && !_remediationScriptCurrent && !await BuildAgainFirstAsync(() => _remediationScriptCurrent, publishingRemediation: true))
        {
            return;
        }

        var folder = usingExport ? Intune.ExportedRemediationPath : BuiltRemediationFolder;
        if (folder is not null && !_disposed && _main.IsActiveSession(_session))
        {
            await Intune.PublishRemediationAsync(folder);
        }
    }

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

    /// <summary>Links the new version to the last one published from this project.</summary>
    public bool SupersedePrevious
    {
        get => Project.Publishing.SupersedePrevious;
        set
        {
            if (Project.Publishing.SupersedePrevious != value)
            {
                Project.Publishing.SupersedePrevious = value;
                RaisePublishing();
            }
        }
    }

    public bool UninstallPrevious
    {
        get => Project.Publishing.UninstallPrevious;
        set
        {
            if (Project.Publishing.UninstallPrevious != value)
            {
                Project.Publishing.UninstallPrevious = value;
                RaisePublishing();
            }
        }
    }

    public bool CopyAssignments
    {
        get => Project.Publishing.CopyAssignments;
        set
        {
            if (Project.Publishing.CopyAssignments != value)
            {
                Project.Publishing.CopyAssignments = value;
                RaisePublishing();
            }
        }
    }

    private PublishedApp? PreviousVersion => Project.Publishing.PreviousVersions(Project.Status.LastBuildId).FirstOrDefault();

    public bool HasPreviousVersion => PreviousVersion is not null;

    public string PreviousVersionText => PreviousVersion is { } previous
        ? $"Last published from this project: {previous.Title}, on {previous.PublishedAt.ToLocalTime():d MMM yyyy}."
        : string.Empty;

    /// <summary>Says when Intune and the package would both uninstall the previous version. Empty when only one does.</summary>
    public string DuplicateRemovalText => UpgradePlan.RemovedByIntune(Project) is { } name
        ? $"This package uninstalls {name} itself, under Deployment → Upgrade. Leave one of the two on."
        : string.Empty;

    public bool HasDuplicateRemoval => DuplicateRemovalText.Length > 0;

    /// <summary>Supersedence does nothing on a device until the new version is assigned to it.</summary>
    public bool ShowAssignmentReminder => HasPreviousVersion && SupersedePrevious && !CopyAssignments;

    [ObservableProperty] public partial bool IsPublishing { get; set; }

    [ObservableProperty] public partial string? PublishError { get; set; }

    [ObservableProperty] public partial string PublishWarnings { get; set; } = string.Empty;

    public bool HasPublishError => !string.IsNullOrEmpty(PublishError);

    public bool HasPublishWarnings => PublishWarnings.Length > 0;

    /// <summary>The app the current build was published as, if it was.</summary>
    private PublishedApp? CurrentPublication => Project.Status.LastBuildId is { } build
        ? Project.Publishing.History.LastOrDefault(p => p.BuildId == build)
        : null;

    public bool IsPublished => CurrentPublication is not null;

    public string PublishedAppId => CurrentPublication?.AppId ?? string.Empty;

    public string PublishedText => CurrentPublication is { } app ? Describe(app) : string.Empty;

    /// <summary>The day the current build was published, such as "12 Dec 2026". Empty when it wasn't.</summary>
    public string PublishedOn => CurrentPublication is { } app ? $"{app.PublishedAt.ToLocalTime():d MMM yyyy}" : string.Empty;

    public string PublishButtonLabel => IsPublished ? "Publish again" : "Publish to Intune";

    public bool ShowPublishReadyBadge => CanPublish && !IsPublished;

    public bool ShowPublishedBadge => CanPublish && IsPublished;

    public bool ShowBuildRequiredBadge => !CanPublish && !IsPublishing;

    private static string Describe(PublishedApp app)
    {
        var text = $"Published {app.Title} on {app.PublishedAt.ToLocalTime():d MMM yyyy 'at' HH:mm}.";
        var previous = $"{app.SupersededDisplayName} {app.SupersededVersion}".Trim();
        if (app.SupersededAppId.Length > 0)
        {
            text += app.SupersedenceType == "replace"
                ? $" It replaces {previous}: Intune uninstalls that first."
                : $" It updates {previous}.";
        }

        text += app.AssignmentsCopied switch
        {
            0 => " Assign it in the Intune admin center under Apps > Windows.",
            1 => " It has the earlier version's assignment.",
            var n => $" It has the earlier version's {n} assignments.",
        };
        return text;
    }

    [RelayCommand(CanExecute = nameof(CanPublish))]
    private async Task Publish()
    {
        if (!await VerifyBuildAsync() || !CanPublish || _main.Session != _session)
        {
            return;
        }

        if (!_publishScriptCurrent && !await BuildAgainFirstAsync(() => _publishScriptCurrent))
        {
            return;
        }

        if (!CanPublish || IntuneFolder is not { } folder)
        {
            return;
        }

        // A run from PowerShell may have published this build already.
        ImportManualPublishResult();
        if (CurrentPublication is { } earlier)
        {
            var answer = await _main.Dialogs.AskAsync("Publish this build again?",
                $"This build was published on {earlier.PublishedAt.ToLocalTime():d MMM yyyy} as {earlier.Title}. Publishing it again creates another app in Intune.",
                "Publish again", "Cancel");
            if (answer != 0 || _main.Session != _session || !CanPublish)
            {
                return;
            }
        }

        IsPublishing = true;
        PublishError = null;
        PublishWarnings = string.Empty;
        try
        {
            var result = await IntunePublisher.RunAsync(folder, Project, _main.PublishRunner);
            if (_disposed || !_main.IsActiveSession(_session))
            {
                return;
            }

            if (result.Succeeded)
            {
                _main.RecordPublication(_session, result.ToPublishedApp());
                PublishWarnings = string.Join(Environment.NewLine, result.Warnings);
                _main.ShowToast($"Published {result.ToPublishedApp().Title} to Intune.");
            }
            else
            {
                PublishError = result.Error;
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            PublishError = $"Couldn't start Windows PowerShell: {ex.Message}";
        }
        finally
        {
            IsPublishing = false;
        }
    }

    /// <summary>
    /// Builds again when the last build's publish scripts came from an earlier version of Packwright.
    /// Returns true when the scripts can now report what they publish.
    /// </summary>
    private async Task<bool> BuildAgainFirstAsync(Func<bool> scriptReady, bool publishingRemediation = false)
    {
        var answer = await _main.Dialogs.AskAsync("Build again first?",
            "This build was made by an earlier version of Packwright. Its publish scripts can't tell Packwright what they publish, or update the versions published before. Build again, then publish.",
            "Build and publish", "Cancel");
        if (answer != 0 || _disposed || !_main.IsActiveSession(_session) || !BuildCommand.CanExecute(null))
        {
            return false;
        }

        _publishingRemediationAfterBuild = publishingRemediation;
        try
        {
            await BuildCommand.ExecuteAsync(null);
        }
        finally
        {
            _publishingRemediationAfterBuild = false;
        }

        return !_disposed && _main.IsActiveSession(_session) && CanUseBuild && scriptReady();
    }

    [RelayCommand]
    private async Task CopyPublishedAppId()
    {
        if (PublishedAppId.Length > 0)
        {
            await _main.Dialogs.CopyTextAsync(PublishedAppId);
            _main.ShowToast("Copied the Intune app ID.");
        }
    }

    /// <summary>Records what someone's own run of Publish-IntuneApp.ps1 published from the current build.</summary>
    private void ImportManualPublishResult()
    {
        if (IntuneFolder is { } folder
            && Project.Status.LastBuildId is { } build
            && IntunePublisher.ReadManualResult(folder) is { Succeeded: true } result
            && result.BuildId == build)
        {
            _main.RecordPublication(_session, result.ToPublishedApp());
        }
    }

    partial void OnIsPublishingChanged(bool value)
    {
        BuildCommand.NotifyCanExecuteChanged();
        RaisePublishing();
    }

    partial void OnPublishErrorChanged(string? value) => OnPropertyChanged(nameof(HasPublishError));

    partial void OnPublishWarningsChanged(string value) => OnPropertyChanged(nameof(HasPublishWarnings));

    private void RaisePublishing()
    {
        OnPropertyChanged(nameof(CanPublish));
        OnPropertyChanged(nameof(PublishCommandText));
        OnPropertyChanged(nameof(SupersedePrevious));
        OnPropertyChanged(nameof(UninstallPrevious));
        OnPropertyChanged(nameof(CopyAssignments));
        OnPropertyChanged(nameof(HasPreviousVersion));
        OnPropertyChanged(nameof(PreviousVersionText));
        OnPropertyChanged(nameof(ShowAssignmentReminder));
        OnPropertyChanged(nameof(DuplicateRemovalText));
        OnPropertyChanged(nameof(HasDuplicateRemoval));
        OnPropertyChanged(nameof(IsPublished));
        OnPropertyChanged(nameof(PublishedAppId));
        OnPropertyChanged(nameof(PublishedText));
        OnPropertyChanged(nameof(PublishedOn));
        OnPropertyChanged(nameof(PublishButtonLabel));
        OnPropertyChanged(nameof(ShowPublishReadyBadge));
        OnPropertyChanged(nameof(ShowPublishedBadge));
        OnPropertyChanged(nameof(ShowBuildRequiredBadge));
        PublishCommand.NotifyCanExecuteChanged();
        CopyPublishCommandCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanPublishRemediation))]
    private async Task CopyRemediationPublish()
    {
        var usingExport = Intune.ExportedMatchesCurrent && !(CanUseBuild && _hasBuiltRemediationFiles);
        if (!usingExport && (!await VerifyBuildAsync() || !CanPublishRemediation))
        {
            return;
        }

        await _main.Dialogs.CopyTextAsync(RemediationPublishCommandText);
        _main.ShowToast("Copied the remediation publish command.");
    }

    private void RaiseWorkflow()
    {
        OnPropertyChanged(nameof(IsBuiltForCurrentVersion));
        OnPropertyChanged(nameof(IsLegacyBuild));
        OnPropertyChanged(nameof(CanPublish));
        OnPropertyChanged(nameof(CanPublishRemediation));
        OnPropertyChanged(nameof(RemediationHasUnpublishedChanges));
        OnPropertyChanged(nameof(MissingPublishFiles));
        OnPropertyChanged(nameof(MissingSandboxFiles));
        OnPropertyChanged(nameof(NeedsBuildBeforeTestOrPublish));
        OnPropertyChanged(nameof(NeedsBuildBeforeTest));
        OnPropertyChanged(nameof(PublishAppSummary));
        OnPropertyChanged(nameof(RemediationScopeSummary));
        OnPropertyChanged(nameof(ResultHeadline));
        OnPropertyChanged(nameof(CanUseBuild));
        OnPropertyChanged(nameof(IsHistoricalReport));
        RaiseCleanup();
        RunTestCommand.NotifyCanExecuteChanged();
        CopyPublishCommandCommand.NotifyCanExecuteChanged();
        CopyRemediationPublishCommand.NotifyCanExecuteChanged();
        PublishRemediationCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(RemediationPublishCommandText));
        RaisePublishing();
        OnPropertyChanged(nameof(HasSandboxFiles));
        OnPropertyChanged(nameof(SandboxPath));
        OnPropertyChanged(nameof(IntuneFolder));
        OnPropertyChanged(nameof(CanUseSandbox));
        OnPropertyChanged(nameof(CanRunTest));
        OnPropertyChanged(nameof(ExpectationText));
    }

    public override string Title => "Build & test";

    public override string Subtitle => "Create the Intune package and test it in Windows Sandbox.";

    public override string Icon => "hammer";

    public ProjectSession Session => _session;

    public InstallerPageViewModel Installer { get; }

    public IntunePageViewModel Intune { get; }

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

    public IReadOnlyList<ValidationIssueView> Errors => _errors;

    public IReadOnlyList<ValidationIssueView> Warnings => _warnings;

    public bool HasErrors => _errors.Count > 0;

    public bool HasWarnings => _warnings.Count > 0;

    public bool IsClean => !HasErrors && !HasWarnings;

    public bool HasWarningsOnlyState => !HasErrors && HasWarnings;

    public bool HasLog => Log.Count > 0;

    public string LatestProgress => Log.LastOrDefault() ?? "Preparing the package…";

    public string CheckHeadline => HasErrors
        ? $"Fix {PackageWorkflow.Plural(Errors.Count, "problem")} before building"
        : $"Review {PackageWorkflow.Plural(Warnings.Count, "warning")}";

    /// <summary>The resolved output folder, or null when the project hasn't been saved and no central folder is set.</summary>
    public string? OutputPath
    {
        get
        {
            var raw = Project.Intune.OutputFolder;
            var folder = raw.Trim();
            if (folder.Length == 0)
            {
                folder = "Output";
            }

            if (folder.Contains('\0'))
            {
                return null;
            }

            try
            {
                if (Path.IsPathRooted(folder))
                {
                    return Path.GetFullPath(folder);
                }

                if (Project.ProjectDirectory is { } dir)
                {
                    return Path.GetFullPath(Path.Combine(dir, folder));
                }

                return ProjectSession.IsDefaultOutputMarker(raw) ? _main.PlannedOutputPath(Project) : null;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }
        }
    }

    internal void NotifyOutputDefaultsChanged()
    {
        OnPropertyChanged(nameof(OutputPath));
        OnPropertyChanged(nameof(OutputDisplay));
    }

    public string OutputDisplay => OutputPath ?? "Output folder beside your project";

    public string BuildLabel => IsBuilding ? "Building…" : Session.IsDirty || Session.FilePath is null ? "Save and build"
        : Project.Status.LastBuilt is null ? "Build package" : "Rebuild package";

    public bool HasResult => !IsBuilding && HasPublishFiles;

    public bool HasBuildError => !string.IsNullOrEmpty(BuildError);

    public bool HasResultWarnings => Result?.Warnings.Count > 0;

    public bool HasTestResult => TestResult.Length > 0;

    public bool CanUseSandbox => CanUseBuild && HasSandboxFiles && Shell.IsSandboxAvailable && !_session.IsCheckingSources;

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
        ChooseOutputFolderCommand.NotifyCanExecuteChanged();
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
        Intune.OnProjectChanged();
        RefreshToolkits();
        RefreshChecks();
        RefreshOutputs();
        RefreshReports();
        _ = RefreshPreviousAsync();
        foreach (var group in LeftoverGroups)
        {
            group.Refresh();
        }

        RefreshSeenEntry();
        _resultsTimer.Start();
    }

    public override void OnHidden() => _resultsTimer.Stop();

    public override void OnProjectChanged()
    {
        Intune.OnProjectChanged();
        RefreshChecks();
        RaiseWorkflow();
        RecordLatestTest();
        RefreshSeenEntry();
    }

    private void RefreshChecks()
    {
        _errors = ValidationIssueView.From(_session.Issues.Where(i => i.Severity == IssueSeverity.Error));
        _warnings = ValidationIssueView.From(_session.Issues.Where(i => i.Severity == IssueSeverity.Warning));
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
        OnPropertyChanged(nameof(PublishAppSummary));
        OnPropertyChanged(nameof(RemediationScopeSummary));
        BuildCommand.NotifyCanExecuteChanged();
    }

    private void RefreshToolkits()
    {
        _main.SettingsPage.RefreshToolkits();
        NotifyToolkitChanged();
    }

    internal void NotifyToolkitChanged()
    {
        OnPropertyChanged(nameof(DefaultToolkit));
        BuildCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(HasToolkits));
        OnPropertyChanged(nameof(CheckHeadline));
        Signing.Refresh();
    }

    private bool CanBuild() => !IsBuilding && !IsPublishing && !Intune.IsPublishingRemediation && !Installer.IsCheckingInstaller && DefaultToolkit is not null && !HasErrors;

    [RelayCommand(CanExecute = nameof(CanBuild))]
    private async Task Build()
    {
        _main.RefreshSession(force: true);
        if (!CanBuild() || DefaultToolkit is not { } toolkit || _main.Session != _session)
        {
            return;
        }

        ImportManualPublishResult();
        Intune.ImportManualRemediationResult(BuiltRemediationFolder);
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

        if (DefaultToolkit is not { } activeToolkit)
        {
            return;
        }

        toolkit = activeToolkit;

        // The user can keep editing or save a copy while the build runs.
        Installer.StopChecks();

        // Checks that were skipped don't fill anything in later either, or the package would need another build.
        foreach (var analysis in Project.Files.Select(f => f.Analysis).OfType<InstallerAnalysis>())
        {
            analysis.WantsDetails = analysis.WantsIcon = false;
        }

        var snapshot = ProjectSerializer.Snapshot(Project);
        snapshot.Toolkit.Version = toolkit.Version;
        IsBuilding = true;
        BuildError = null;
        TestResult = string.Empty;
        Log.Clear();
        var cts = new CancellationTokenSource();
        _cts = cts;
        var generation = ++_buildGeneration;
        var progress = new UiProgress<string>(line =>
        {
            if (!_disposed && generation == _buildGeneration && !cts.IsCancellationRequested && _main.IsActiveSession(_session))
            {
                Log.Add(line);
            }
        });
        try
        {
            var options = new BuildOptions
            {
                ToolkitPath = toolkit.Path,
                OutputPath = output,
                DefaultLogoPath = _main.Settings.DefaultLogoPath,
                DefaultDarkLogoPath = _main.Settings.DefaultDarkLogoPath,
                DefaultTaskbarIconPath = _main.Settings.DefaultTaskbarIconPath,
                ExtensionLibraryRoot = _main.Extensions.Root,
                Signer = _main.Signer,
            };
            var result = await Task.Run(() => PackageBuilder.BuildAsync(snapshot, options, progress, cts.Token));
            if (_disposed || !_main.IsActiveSession(_session))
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
            IsWaitingForSandbox = false;
            Result = result;
        }
        catch (OperationCanceledException)
        {
            IsWaitingForSandbox = false;
            if (!_disposed && _main.IsActiveSession(_session))
            {
                _main.ShowToast("Build stopped. Existing output was kept.");
            }

            return;
        }
        catch (PackageInUseException) when (_buildingCleanup)
        {
            if (!_disposed && _main.IsActiveSession(_session))
            {
                _waitingFor = CurrentPackage;
                IsWaitingForSandbox = true;
                _main.RefreshSession(force: true);
            }

            return;
        }
        catch (Exception ex)
        {
            BuildError = ex.Message;
            IsWaitingForSandbox &= ex is PackageInUseException && !_disposed;
            if (!_disposed && _main.IsActiveSession(_session))
            {
                _main.RefreshSession(force: true);
                if (_main.CurrentPage != this)
                {
                    _main.ShowToast(HasPublishFiles ? "The build failed. The previous one is still there." : "The build failed.");
                }
            }

            return;
        }
        finally
        {
            if (ReferenceEquals(_cts, cts))
            {
                _cts = null;
            }

            cts.Dispose();
            if (!_disposed && _main.IsActiveSession(_session))
            {
                RefreshOutputs();
            }

            IsBuilding = false;
        }

        if (!_disposed && _main.IsActiveSession(_session) && await _main.VerifySourcesAsync(_session) && !_disposed && _main.IsActiveSession(_session) && IsBuiltForCurrentVersion)
        {
            _main.ShowToast($"Built {IntuneWinName}.");
        }

        // Keep the copy in the remediations folder, and compare its scripts with the ones published before.
        if (!_disposed && _main.IsActiveSession(_session) && Result is { RemediationPath.Length: > 0 } built && Directory.Exists(built.RemediationPath))
        {
            await Intune.AfterRemediationWrittenAsync(built.RemediationPath, updateIntune: !_publishingRemediationAfterBuild);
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
    private void CancelBuild()
    {
        var cts = _cts;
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

    private bool CanChooseOutputFolder() => !IsBuilding;

    [RelayCommand(CanExecute = nameof(CanChooseOutputFolder))]
    private async Task ChooseOutputFolder()
    {
        var folder = await _main.Dialogs.PickFolderAsync("Choose where to put the package");
        if (folder is null || _main.Session != _session)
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
        if (IsGettingToolkit || !_main.SettingsPage.TryEnterBusy())
        {
            return;
        }

        IsGettingToolkit = true;
        ToolkitMessage = "Downloading PSAppDeployToolkit from GitHub…";
        var active = true;
        try
        {
            var progress = new UiProgress<double>(p =>
            {
                if (active && IsGettingToolkit)
                {
                    ToolkitMessage = $"Downloading PSAppDeployToolkit from GitHub… {p * 100:N0}%";
                }
            });
            var info = await _main.SettingsPage.DownloadLatestAsync(progress);
            active = false;
            ToolkitMessage = string.Empty;
            if (!_disposed && _main.Session == _session)
            {
                RefreshToolkits();
                _main.ShowToast($"Added PSAppDeployToolkit {info.Display}.");
            }
        }
        catch (Exception ex)
        {
            active = false;
            ToolkitMessage = $"The download didn't work ({ex.Message}). Add the toolkit from a downloaded archive (.zip or .7z) in Settings instead.";
        }
        finally
        {
            active = false;
            IsGettingToolkit = false;
            _main.SettingsPage.ExitBusy();
        }
    }

    [RelayCommand]
    private void OpenToolkitSettings() => _main.GoToSection("toolkit");

    [RelayCommand]
    private void GoTo(ValidationIssueView issue) => _main.Fix(issue.Issue);

    [RelayCommand]
    private void OpenOutput(string which)
    {
        RefreshOutputs();
        if (which == RemovalRemediation.FolderName)
        {
            var builtFolder = !string.IsNullOrWhiteSpace(Project.Status.LastBuildOutput)
                ? Path.Combine(Project.Status.LastBuildOutput, RemovalRemediation.FolderName)
                : null;
            if (CanUseBuild && _hasBuiltRemediationFiles && builtFolder is not null)
            {
                Shell.OpenFolder(builtFolder);
                return;
            }

            if (Intune.HasExportedRemediation)
            {
                Shell.OpenFolder(Intune.ExportedRemediationPath);
                return;
            }

            if (HasResult && _hasBuiltRemediationFiles && builtFolder is not null)
            {
                Shell.OpenFolder(builtFolder);
                return;
            }

            _main.ShowToast("The remediation files have changed. Export or rebuild to recreate them.");
            return;
        }

        if (!HasResult)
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
            "Sandbox" => Path.Combine(output, "Sandbox"),
            _ => output,
        };
        Shell.OpenFolder(path);
    }
}

/// <summary>A test scenario offered on the Build &amp; test page.</summary>
public sealed partial class TestScenarioOption(TestScenario scenario) : ObservableObject
{
    public TestScenario Scenario { get; } = scenario;

    public string Title => SandboxConfig.Title(Scenario);

    public string Description => SandboxConfig.Description(Scenario);

    [ObservableProperty] public partial bool IsSelected { get; set; }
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
