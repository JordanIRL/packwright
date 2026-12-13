using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core;
using Packwright.Core.Analysis;
using Packwright.Core.Models;
using Packwright.Core.Packaging;

namespace Packwright.App.ViewModels;

/// <summary>What the installer is, and the switches that make it install without asking anything.</summary>
public sealed partial class InstallerPageViewModel : PageViewModel
{
    private readonly MainWindowViewModel _main;
    private readonly ProjectSession _session;
    private readonly DispatcherTimer _finderTimer;
    private DateTime _reportTime;

    public InstallerPageViewModel(MainWindowViewModel main, ProjectSession session)
    {
        _main = main;
        _session = session;
        _finderTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _finderTimer.Tick += (_, _) => RefreshReport();
        Refresh();
        RefreshReport();
    }

    public override string Title => "Installer";

    public override string Subtitle => "What the installer is, and the switches that make it install without asking anything.";

    public override string Icon => "scan-search";

    public PackageProject Project => _session.Project;

    public PackageFile? Installer => InstallerSwitches.MainInstaller(Project);

    public InstallerAnalysis? Analysis => Installer?.Analysis;

    public bool HasInstaller => Analysis is not null;

    public bool IsEmpty => !HasInstaller;

    public string FileName => Installer?.FileName ?? string.Empty;

    public string FileDetail
    {
        get
        {
            if (Analysis is not { } a)
            {
                return string.Empty;
            }

            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(a.BestName))
            {
                parts.Add(a.BestName);
            }

            if (!string.IsNullOrWhiteSpace(a.BestVersion))
            {
                parts.Add("version " + a.BestVersion);
            }

            if (!string.IsNullOrWhiteSpace(a.BestPublisher))
            {
                parts.Add("from " + a.BestPublisher);
            }

            if (a.FileSize > 0)
            {
                parts.Add(a.FileSize >= 1024 * 1024 ? $"{a.FileSize / 1024.0 / 1024.0:0.0} MB" : $"{Math.Max(1, a.FileSize / 1024)} KB");
            }

            return string.Join(", ", parts);
        }
    }

    public string Framework => Analysis?.FrameworkDisplayName ?? string.Empty;

    public string ConfidenceText => Analysis?.ConfidenceText ?? string.Empty;

    public bool IsSure => Analysis?.Confidence == Confidence.High;

    public bool IsLikely => Analysis?.Confidence == Confidence.Medium;

    public bool IsGuess => Analysis?.Confidence is Confidence.Low or Confidence.None;

    public string KnownApp => Analysis?.KnownApp ?? string.Empty;

    public bool HasKnownApp => KnownApp.Length > 0;

    public IReadOnlyList<string> Evidence => Analysis?.Evidence ?? [];

    public bool HasEvidence => Evidence.Count > 0;

    public IReadOnlyList<string> Notes => Analysis?.Notes ?? [];

    public bool HasNotes => Notes.Count > 0;

    public bool IsAlwaysSilent => Analysis?.IsAlwaysSilent == true;

    public bool NeedsSwitches => HasInstaller && !IsAlwaysSilent;

    public string AlwaysSilentText => Analysis?.Kind switch
    {
        InstallerKind.Msix => "MSIX packages always install without asking anything, so there are no switches to find.",
        InstallerKind.Msp => "Windows Installer patches (.msp) always install silently with the options PSAppDeployToolkit adds, so there are no switches to find.",
        _ => "Windows Installer packages (.msi) always install silently with the options PSAppDeployToolkit adds, so there are no switches to find.",
    };

    public string GuessWarning => "Packwright couldn't tell which tool made this installer, so the switches below are common ones that may not work. Find switches in Windows Sandbox to know for sure.";

    // ------------------------------------------------------------------ switches in use

    public bool HasInstallStep => Installer is { } f && InstallerSwitches.InstallStep(Project, f) is not null;

    public bool LacksInstallStep => NeedsSwitches && !HasInstallStep;

    public string InstallArguments
    {
        get => Installer is { } f && InstallerSwitches.InstallStep(Project, f) is { } step ? step.Get("ArgumentList") : string.Empty;
        set
        {
            if (Installer is not { } f || value == InstallArguments)
            {
                return;
            }

            InstallerSwitches.SetInstallArguments(Project, f, value ?? string.Empty);
            if (f.Analysis is { } a)
            {
                a.SilentInstallArgs = value ?? string.Empty;
            }

            OnPropertyChanged();
            RefreshCandidates();
        }
    }

    private Step? UninstallStep => InstallerSwitches.UninstallStep(Project);

    public bool HasUninstallStep => UninstallStep is not null;

    public bool UninstallUsesMsi => string.Equals(UninstallStep?.Get("ApplicationType"), "MSI", StringComparison.OrdinalIgnoreCase);

    public bool UninstallTakesSwitches => HasUninstallStep && !UninstallUsesMsi;

    public string UninstallName => UninstallStep?.Get("Name") ?? string.Empty;

    public string UninstallArguments
    {
        get => UninstallStep?.Get("ArgumentList") ?? string.Empty;
        set
        {
            if (UninstallStep is not { } step || value == UninstallArguments)
            {
                return;
            }

            step.Set("ArgumentList", value);
            if (Analysis is { } a)
            {
                a.SilentUninstallArgs = value ?? string.Empty;
            }

            OnPropertyChanged();
        }
    }

    public string UninstallHelp => UninstallUsesMsi
        ? $"Removes \"{UninstallName}\" through Windows Installer, which needs no switches."
        : $"Removes \"{UninstallName}\" by running the uninstaller it registered in Installed apps with these switches.";

    [ObservableProperty] public partial IReadOnlyList<SwitchCandidateViewModel> Candidates { get; set; } = [];

    public bool HasCandidates => Candidates.Count > 0;

    partial void OnCandidatesChanged(IReadOnlyList<SwitchCandidateViewModel> value) => OnPropertyChanged(nameof(HasCandidates));

    private void RefreshCandidates()
    {
        var current = InstallArguments.Trim();
        Candidates = (Analysis?.SwitchCandidates ?? [])
            .Select(c => new SwitchCandidateViewModel(this, c, string.Equals(c.Install.Trim(), current, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    [RelayCommand]
    private void UseCandidate(SwitchCandidateViewModel candidate)
    {
        if (Installer is not { } f)
        {
            return;
        }

        InstallerSwitches.EnsureInstallStep(Project, f);
        InstallerSwitches.Use(Project, f, candidate.Candidate);
        _main.ShowToast($"Using {candidate.Install} for the install.");
        Refresh();
    }

    [RelayCommand]
    private void AddInstallStep()
    {
        if (Installer is { } f)
        {
            InstallerSwitches.EnsureInstallStep(Project, f);
            _main.RefreshPagesAfterBulkChange();
        }
    }

    [RelayCommand]
    private async Task AddInstaller()
    {
        var path = await _main.Dialogs.OpenFileAsync("Choose an installer", Dialogs.Installers, Dialogs.AllFiles);
        if (path is null)
        {
            return;
        }

        try
        {
            var analysis = await Task.Run(() => InstallerAnalyzer.Analyze(path));
            var file = ProjectFactory.AddInstaller(Project, path, analysis, populateMetadata: true);
            if (InstallerSwitches.InstallStep(Project, file) is null && Project.Install.Main.Count == 0)
            {
                ProjectFactory.AddDefaultSteps(Project, file, analysis);
            }

            ProjectFactory.AddDefaultDetection(Project, analysis);
            _main.RefreshPagesAfterBulkChange();
            _main.ShowToast($"Recognised {analysis.FrameworkDisplayName}.");
        }
        catch (Exception ex)
        {
            await _main.Dialogs.AskAsync("Couldn't read the installer", $"{Path.GetFileName(path)}: {ex.Message}", "OK");
        }
    }

    // ------------------------------------------------------------------ switch finder

    /// <summary>Where the switch finder and its results go: next to the project, or in the app's data folder.</summary>
    public string FinderFolder
    {
        get
        {
            if (Project.ProjectDirectory is { } dir)
            {
                return Path.Combine(dir, "Output", "Switch finder");
            }

            var name = PackageBuilder.SafeFileName(string.IsNullOrWhiteSpace(Project.App.DisplayTitle) ? Path.GetFileNameWithoutExtension(FileName) : Project.App.DisplayTitle);
            return Path.Combine(AppSettings.Folder, "Switch finder", name);
        }
    }

    public bool InstallerFileExists => Installer is { } f && File.Exists(Project.ResolvePath(f.SourcePath));

    public bool CanFindSwitches => NeedsSwitches && InstallerFileExists;

    public string FinderHint => !InstallerFileExists && HasInstaller
        ? "The installer file isn't where the project expects it, so the switch finder can't use it. Check the Files page."
        : Shell.IsSandboxAvailable
            ? "Packwright starts a clean copy of Windows and tries the switches below in order until one installs without asking anything, then checks that the app uninstalls. A busy installer is given the time it needs, so a large one can take 10 to 20 minutes. Nothing changes on this computer."
            : Shell.IsWindows
                ? "Windows Sandbox isn't turned on. Turn on the Windows Sandbox feature in Windows Features, restart, and try again."
                : "Windows Sandbox runs on Windows. Packwright writes the switch finder to a folder; open Find-Switches.wsb from it on a Windows PC with Windows Sandbox. Results appear here when the folder is back.";

    public string FindButtonText => Shell.IsSandboxAvailable ? "Find switches in Windows Sandbox" : "Create the switch finder";

    [ObservableProperty] public partial SwitchProbeReport? Report { get; set; }

    [ObservableProperty] public partial bool IsWaitingForFinder { get; set; }

    public IReadOnlyList<SwitchAttemptViewModel> Attempts => Report?.Attempts.Select(a => new SwitchAttemptViewModel(this, a, Report.Folder, a == Report.Best)).ToList() ?? [];

    public bool HasReport => Report is not null;

    public SwitchAttemptViewModel? BestAttempt => Attempts.FirstOrDefault(a => a.IsBest);

    public bool HasBestAttempt => BestAttempt is not null && !IsReportRunning;

    /// <summary>The run is still going: it hasn't finished and wrote its progress in the last few minutes.</summary>
    public bool IsReportRunning => Report is { Finished: false, Current: not null } && DateTime.UtcNow - _reportTime < TimeSpan.FromMinutes(3);

    public bool ReportFoundNothing => Report is { Attempts.Count: > 0 } && Report.Best is null && !IsReportRunning;

    public bool ShowsStartingNotice => IsWaitingForFinder && Report is null;

    public string ReportHeadline => Report is null ? string.Empty
        : IsReportRunning && Report.Current is { } current
            ? string.IsNullOrWhiteSpace(current.Install) ? $"Trying {current.Label}" : $"Trying {current.Install}"
            : Report.Best is { } best
                ? best.Removed ? $"{SwitchesText(best.Install)} installs and uninstalls without asking anything" : $"{SwitchesText(best.Install)} installs without asking anything"
                : Report.Attempts.Count == 0 ? "The switch finder didn't get to try any switches" : "None of the switches installed silently";

    public string ReportDetail
    {
        get
        {
            if (Report is null)
            {
                return string.Empty;
            }

            if (IsReportRunning && Report.Current is { } current)
            {
                var done = Report.Attempts.Count == 0 ? string.Empty : $" {Core.Workflow.PackageWorkflow.Plural(Report.Attempts.Count, "set")} of switches tried so far.";
                return current.Text + done;
            }

            var tried = $"Tried {Core.Workflow.PackageWorkflow.Plural(Report.Attempts.Count, "set")} of switches {Core.Workflow.PackageWorkflow.When(new DateTimeOffset(Report.Started))}.";
            return string.IsNullOrWhiteSpace(Report.StopReason) ? tried : $"{tried} {Report.StopReason}";
        }
    }

    public string NothingFoundHelp => "Look at the screenshots to see what each installer was waiting for. The vendor's documentation or support site usually lists the switches; type them into the install switches above and run the finder again.";

    private static string SwitchesText(string install) => string.IsNullOrWhiteSpace(install) ? "The installer without switches" : install;

    partial void OnReportChanged(SwitchProbeReport? value) => RaiseReportProperties();

    partial void OnIsWaitingForFinderChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowsStartingNotice));
    }

    private void RaiseReportProperties()
    {
        OnPropertyChanged(nameof(Attempts));
        OnPropertyChanged(nameof(HasReport));
        OnPropertyChanged(nameof(BestAttempt));
        OnPropertyChanged(nameof(HasBestAttempt));
        OnPropertyChanged(nameof(IsReportRunning));
        OnPropertyChanged(nameof(ShowsStartingNotice));
        OnPropertyChanged(nameof(ReportFoundNothing));
        OnPropertyChanged(nameof(ReportHeadline));
        OnPropertyChanged(nameof(ReportDetail));
    }

    private void RefreshReport()
    {
        var folder = FinderFolder;
        var report = Directory.Exists(folder) ? SwitchProbe.ReadLatest(folder) : null;
        var time = report is null ? DateTime.MinValue : File.GetLastWriteTimeUtc(Path.Combine(report.Folder, "switches.json"));

        // While a new run starts, the results of the previous one stay out of the way.
        if (IsWaitingForFinder && report is not null && time < _finderStartedUtc)
        {
            report = null;
            time = DateTime.MinValue;
        }

        // A report caught half-written is skipped; the next check reads it whole.
        if (report is null && Report is not null && time == DateTime.MinValue && Directory.Exists(folder) && !IsWaitingForFinder)
        {
            return;
        }

        if (time == _reportTime && report?.Folder == Report?.Folder)
        {
            // Nothing new, but a run that stopped writing is no longer shown as running.
            if (Report is { Finished: false } && !IsReportRunning)
            {
                RaiseReportProperties();
            }

            return;
        }

        _reportTime = time;
        Report = report;
        if (report is not null && IsWaitingForFinder && (report.Finished || report.Best is not null && !IsReportRunning))
        {
            IsWaitingForFinder = false;
            _main.ShowToast(report.Best is null ? "The switch finder finished without finding silent switches." : "The switch finder found silent switches.");
        }
    }

    private DateTime _finderStartedUtc;

    [RelayCommand]
    private async Task FindSwitches()
    {
        if (Installer is not { } f || Analysis is not { } a)
        {
            return;
        }

        try
        {
            var candidates = a.SwitchCandidates.ToList();
            var current = InstallArguments.Trim();
            if (current.Length > 0 && !candidates.Any(c => string.Equals(c.Install.Trim(), current, StringComparison.OrdinalIgnoreCase)))
            {
                candidates.Insert(0, new SwitchCandidate { Label = "Your switches", Install = current, Uninstall = UninstallArguments, Source = SwitchSource.Common });
            }

            var wsb = SwitchProbe.Write(Project.ResolvePath(f.SourcePath), candidates, FinderFolder, Project.App.Name);
            _finderStartedUtc = DateTime.UtcNow.AddSeconds(-5);
            IsWaitingForFinder = true;
            RefreshReport();
            _finderTimer.Start();
            if (Shell.IsSandboxAvailable)
            {
                Shell.OpenFile(wsb);
                _main.ShowToast("Windows Sandbox is starting. Results appear here as each set of switches is tried.");
            }
            else
            {
                Shell.OpenFolder(FinderFolder);
            }
        }
        catch (Exception ex)
        {
            await _main.Dialogs.AskAsync("Couldn't create the switch finder", ex.Message, "OK");
        }
    }

    [RelayCommand]
    private void SkipAttempt()
    {
        try
        {
            SwitchProbe.RequestSkip(FinderFolder);
            _main.ShowToast("Skipping this attempt. The switch finder moves on within a few seconds.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _main.ShowToast($"Couldn't skip the attempt: {ex.Message}");
        }
    }

    [RelayCommand]
    private void OpenFinderFolder()
    {
        Directory.CreateDirectory(FinderFolder);
        Shell.OpenFolder(FinderFolder);
    }

    [RelayCommand]
    private void UseAttempt(SwitchAttemptViewModel attempt)
    {
        if (Installer is not { } f)
        {
            return;
        }

        InstallerSwitches.EnsureInstallStep(Project, f);
        SwitchProbe.Apply(Project, f, attempt.Attempt);
        _main.RefreshPagesAfterBulkChange();
        _main.ShowToast(attempt.Attempt.Apps.Any()
            ? "Using the tested switches, with the uninstall and detection rule they revealed."
            : "Using the tested switches.");
    }

    [RelayCommand]
    private void OpenScreenshot(SwitchAttemptViewModel attempt)
    {
        if (attempt.ScreenshotPath is { } path && File.Exists(path))
        {
            Shell.OpenFile(path);
        }
    }

    // ------------------------------------------------------------------ lifecycle

    public override void OnShown()
    {
        Refresh();
        RefreshReport();
        _finderTimer.Start();
    }

    public override void OnHidden() => _finderTimer.Stop();

    public override void OnProjectChanged() => Refresh();

    private void Refresh()
    {
        foreach (var name in new[]
        {
            nameof(Installer), nameof(Analysis), nameof(HasInstaller), nameof(IsEmpty), nameof(FileName), nameof(FileDetail),
            nameof(Framework), nameof(ConfidenceText), nameof(IsSure), nameof(IsLikely), nameof(IsGuess), nameof(KnownApp),
            nameof(HasKnownApp), nameof(Evidence), nameof(HasEvidence), nameof(Notes), nameof(HasNotes), nameof(IsAlwaysSilent),
            nameof(NeedsSwitches), nameof(AlwaysSilentText), nameof(HasInstallStep), nameof(LacksInstallStep), nameof(InstallArguments),
            nameof(HasUninstallStep), nameof(UninstallUsesMsi), nameof(UninstallTakesSwitches), nameof(UninstallName),
            nameof(UninstallArguments), nameof(UninstallHelp), nameof(InstallerFileExists), nameof(CanFindSwitches), nameof(FinderHint),
        })
        {
            OnPropertyChanged(name);
        }

        RefreshCandidates();
    }
}

/// <summary>A suggested set of switches.</summary>
public sealed class SwitchCandidateViewModel(InstallerPageViewModel owner, SwitchCandidate candidate, bool isInUse)
{
    public InstallerPageViewModel Owner { get; } = owner;

    public SwitchCandidate Candidate { get; } = candidate;

    public string Label => Candidate.Label;

    public string Install => string.IsNullOrWhiteSpace(Candidate.Install) ? "No switches" : Candidate.Install;

    public string Uninstall => Candidate.Uninstall;

    public bool HasUninstall => !string.IsNullOrWhiteSpace(Candidate.Uninstall);

    public string UninstallText => $"Uninstall: {Candidate.Uninstall}";

    public string Reason => Candidate.Reason;

    public bool HasReason => !string.IsNullOrWhiteSpace(Candidate.Reason);

    public bool IsInUse { get; } = isInUse;

    public bool CanUse => !IsInUse;

    public string SourceText => Candidate.Source switch
    {
        SwitchSource.Tested => "Tested in Sandbox",
        SwitchSource.KnownApp => "Known app",
        SwitchSource.Framework => "Installer type",
        _ => "Commonly used",
    };

    public bool IsTested => Candidate.Source == SwitchSource.Tested;

    public bool IsKnown => Candidate.Source is SwitchSource.KnownApp or SwitchSource.Framework;
}

/// <summary>A set of switches the switch finder tried.</summary>
public sealed class SwitchAttemptViewModel(InstallerPageViewModel owner, SwitchAttempt attempt, string folder, bool isBest)
{
    public InstallerPageViewModel Owner { get; } = owner;

    public SwitchAttempt Attempt { get; } = attempt;

    public bool IsBest { get; } = isBest;

    public string Install => string.IsNullOrWhiteSpace(Attempt.Install) ? "No switches" : Attempt.Install;

    public string Label => Attempt.Label;

    public string Outcome => Attempt.OutcomeText;

    public bool ShowsUninstall => Attempt.Installed;

    public string UninstallOutcome => Attempt.UninstallOutcomeText;

    public bool IsSuccess => Attempt.Installed && Attempt.Removed;

    public bool IsPartial => Attempt.Installed && !Attempt.Removed;

    public bool IsFailure => !Attempt.Installed;

    public string Icon => IsSuccess ? "circle-check" : IsPartial ? "triangle-alert" : "circle-x";

    public string Apps => HasApps ? "Added to Installed apps: " + string.Join(", ", Attempt.Apps.Select(a => a.Title)) : string.Empty;

    public bool HasApps => Attempt.Apps.Any();

    public string Prerequisites => HasPrerequisites ? "Prerequisites it installed: " + string.Join(", ", Attempt.Prerequisites.Select(a => a.Title)) : string.Empty;

    public bool HasPrerequisites => Attempt.Prerequisites.Any();

    public string? ScreenshotPath => string.IsNullOrWhiteSpace(Attempt.Screenshot) ? null : Path.Combine(folder, Attempt.Screenshot);

    public bool HasScreenshot => ScreenshotPath is { } p && File.Exists(p);

    public bool CanUse => Attempt.Installed;
}
