using System.Windows.Input;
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

    public override string Subtitle => "Review the installer and its silent install options.";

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

    /// <summary>The certainty chip only makes sense next to an installer type that was recognised.</summary>
    public bool IsRecognised => Analysis?.Framework is not (null or InstallerFramework.Generic or InstallerFramework.None);

    public bool ShowsSure => IsRecognised && IsSure;

    public bool ShowsLikely => IsRecognised && IsLikely;

    public bool ShowsGuess => IsRecognised && IsGuess;

    public string KnownApp => Analysis?.KnownApp ?? string.Empty;

    public bool HasKnownApp => KnownApp.Length > 0;

    public IReadOnlyList<string> Evidence => Analysis?.Evidence ?? [];

    public bool HasEvidence => Evidence.Count > 0;

    /// <summary>The installer-type evidence is detail for people who chose to see more.</summary>
    public bool ShowsEvidence => HasEvidence && UiPreferences.Current.ShowAdvanced;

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

    // ------------------------------------------------------------------ where the switches come from

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly HashSet<string> _autoChecked = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _checks;

    internal CancellationToken CheckToken => (_checks ??= new()).Token;

    public bool IsCheckingInstaller => IsCheckingWinget || IsScanningOptions || IsReadingHelp || IsReadingInstaller;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsCheckingInstaller))]
    public partial bool IsCheckingWinget { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsCheckingInstaller))]
    public partial bool IsReadingHelp { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsCheckingInstaller))]
    public partial bool IsReadingInstaller { get; private set; }

    [ObservableProperty] public partial bool ShowsHelpText { get; set; }

    partial void OnIsCheckingWingetChanged(bool value) => OnPropertyChanged(nameof(Sources));

    partial void OnIsReadingHelpChanged(bool value) => OnPropertyChanged(nameof(Sources));

    partial void OnShowsHelpTextChanged(bool value) => OnPropertyChanged(nameof(Sources));

    /// <summary>Each place Packwright looks for switches, and what it found there.</summary>
    public IReadOnlyList<SwitchSourceRowViewModel> Sources
    {
        get
        {
            if (Analysis is not { } a || !NeedsSwitches)
            {
                return [];
            }

            var rows = new List<SwitchSourceRowViewModel>();
            var recognised = a.Framework is not InstallerFramework.Generic and not InstallerFramework.None;
            rows.Add(new SwitchSourceRowViewModel(
                "Installer type",
                recognised
                    ? FrameworkSwitches(a) is { Length: > 0 } fw ? $"{a.FrameworkDisplayName}, which installs silently with {fw}." : $"{a.FrameworkDisplayName}."
                    : "Not recognised. The installer has none of the marks the installer tools Packwright knows leave behind.",
                recognised ? SourceState.Found : SourceState.Nothing));

            rows.Add(new SwitchSourceRowViewModel(
                "Packwright's list of known apps",
                a.KnownApp.Length > 0
                    ? $"Matches {a.KnownApp}: {a.SwitchCandidates.FirstOrDefault(c => c.Source == SwitchSource.KnownApp)?.Install ?? a.SilentInstallArgs}."
                    : $"Not one of the {KnownInstallers.All.Count} apps on the list.",
                a.KnownApp.Length > 0 ? SourceState.Found : SourceState.Nothing));

            rows.Add(new SwitchSourceRowViewModel(
                "Text inside the installer",
                a.MentionedSwitches.Count > 0 ? $"Mentions {SwitchText.List(a.MentionedSwitches)}." : "Doesn't mention any silent switches.",
                a.MentionedSwitches.Count > 0 ? SourceState.Found : SourceState.Nothing));

            rows.Add(PackedFilesRow(a));
            rows.Add(WingetRow(a));
            rows.Add(HelpRow(a));
            return rows;
        }
    }

    private static string FrameworkSwitches(InstallerAnalysis a) =>
        a.SwitchCandidates.FirstOrDefault(c => c.Source == SwitchSource.Framework)?.Install ?? string.Empty;

    private SwitchSourceRowViewModel WingetRow(InstallerAnalysis a)
    {
        const string title = "winget community catalogue";
        if (IsCheckingWinget)
        {
            return new SwitchSourceRowViewModel(title, $"Looking up {a.BestName}...", SourceState.Busy);
        }

        if (a.Winget is not { } w)
        {
            return new SwitchSourceRowViewModel(title, "Not checked yet. The catalogue Windows' winget command installs from lists switches for thousands of apps.", SourceState.NotChecked, "Check winget", CheckWingetCommand);
        }

        if (!w.Found)
        {
            return string.IsNullOrWhiteSpace(w.Problem) || w.Problem.StartsWith("The catalogue has no entry", StringComparison.Ordinal)
                ? new SwitchSourceRowViewModel(title, $"No entry for {a.BestName}.", SourceState.Nothing, "Check again", CheckWingetCommand)
                : new SwitchSourceRowViewModel(title, w.Problem, SourceState.Problem, "Try again", CheckWingetCommand);
        }

        var which = w.ExactFile ? $"{w.Id} {w.Version}, the exact file you have," : w.VersionMatched ? $"{w.Id} {w.Version}" : $"{w.Id} {w.Version} (the closest version to yours)";
        var detail = WingetCatalog.AppliesTo(w)
            ? w.SwitchesListed ? $"{which} lists {w.Silent}." : $"{which} is listed as {TypeWord(w.InstallerType)}, which takes {w.Silent}."
            : w.InstallerType is "wix" or "msi"
                ? $"{which} is listed as an MSI, so its switches don't apply to this EXE."
                : string.IsNullOrWhiteSpace(w.Silent)
                    ? $"{which} is listed, without switches."
                    : $"{which} is listed as {TypeWord(w.InstallerType)}, so its switches don't apply to this file.";
        return new SwitchSourceRowViewModel(title, detail, WingetCatalog.AppliesTo(w) ? SourceState.Found : SourceState.Nothing, "Open the entry", OpenWingetManifestCommand);
    }

    private static string TypeWord(string type) => type switch
    {
        "inno" => "an Inno Setup installer",
        "nullsoft" => "an NSIS installer",
        "burn" => "a WiX Burn bundle",
        "exe" => "an EXE installer",
        "zip" => "a zip file",
        "msix" or "appx" => "an MSIX package",
        "portable" => "a portable app",
        _ => $"a {type} installer",
    };

    private SwitchSourceRowViewModel HelpRow(InstallerAnalysis a)
    {
        var argument = InstallerHelp.ArgumentFor(a, out var reason);
        var title = argument is null ? "The installer's own help" : $"The installer's own help ({argument})";
        if (IsReadingHelp)
        {
            return new SwitchSourceRowViewModel(title, "Waiting for the installer to show its help. Packwright closes it within a few seconds.", SourceState.Busy);
        }

        if (a.Help is { } h)
        {
            var toggle = string.IsNullOrWhiteSpace(h.Text) ? null : ShowsHelpText ? "Hide the help" : "Show the help";
            var row = h.Switches.Count > 0
                ? new SwitchSourceRowViewModel(title, $"Lists {SwitchText.List(h.Switches)}.", SourceState.Found, toggle, toggle is null ? null : ToggleHelpTextCommand)
                : new SwitchSourceRowViewModel(title, h.Problem, SourceState.Nothing, toggle ?? "Read it again", toggle is null ? ReadHelpCommand : ToggleHelpTextCommand);
            row.HelpText = ShowsHelpText ? h.Text : string.Empty;
            return row;
        }

        if (argument is null)
        {
            return new SwitchSourceRowViewModel(title, reason, SourceState.Nothing);
        }

        if (!Shell.IsWindows)
        {
            return new SwitchSourceRowViewModel(title, $"Packwright can start the installer with {argument} and read the switches it lists, on a Windows PC.", SourceState.NotChecked);
        }

        return new SwitchSourceRowViewModel(title,
            $"This runs the installer with {argument} under your account for a few seconds. Only use it with an installer you trust.",
            SourceState.NotChecked, "Read its help", ReadHelpCommand);
    }

    /// <summary>Let a build proceed immediately, even when a pending lookup takes time to stop.</summary>
    public void StopChecks()
    {
        var checks = _checks;
        _checks = null;
        _optionScan = null;
        checks?.Cancel();
        checks?.Dispose();
        IsCheckingWinget = IsScanningOptions = IsReadingHelp = IsReadingInstaller = false;
    }

    // Checks can finish after a build starts, an installer is moved or a different project opens.
    // Apply findings and errors only to the same file and the same analysis that started the check.
    private async Task RunCheckAsync<T>(PackageFile file, Action<bool> setBusy,
        Func<CancellationToken, Task<T>> read, Action<T> apply, Action<string> failed)
    {
        var token = CheckToken;
        var path = Project.ResolvePath(file.SourcePath);
        var analysis = file.Analysis;
        bool IsCurrent() => !token.IsCancellationRequested && _main.Session == _session
            && Installer == file && file.Analysis == analysis && Project.ResolvePath(file.SourcePath) == path;

        setBusy(true);
        try
        {
            var result = await read(token);
            if (IsCurrent())
            {
                apply(result);
            }
        }
        catch (Exception ex)
        {
            if (IsCurrent())
            {
                failed(ex.Message);
            }
        }
        finally
        {
            // StopChecks already cleared the flags. A newer check may own them now.
            if (!token.IsCancellationRequested)
            {
                setBusy(false);
                if (_main.Session == _session)
                {
                    _main.RefreshSession();
                    if (_main.CurrentPage != this)
                    {
                        Refresh();
                    }
                }
            }
        }
    }

    private void AdoptBetterSuggestion(PackageFile file, SwitchCandidate? before, string sourceName)
    {
        if (InstallerSwitches.TryAdoptSuggestion(Project, file, before))
        {
            _main.ShowToast($"Using {InstallArguments}, from {sourceName}.");
        }
    }

    [RelayCommand]
    private async Task CheckWinget()
    {
        if (Installer is not { } f || f.Analysis is not { } a || IsCheckingWinget)
        {
            return;
        }

        async Task<WingetFinding> Lookup(CancellationToken token)
        {
            var path = Project.ResolvePath(f.SourcePath);
            var ids = await WingetCatalog.SearchWithWingetAsync(a, token);
            token.ThrowIfCancellationRequested();
            return await WingetCatalog.FindAsync(a, File.Exists(path) ? path : null, new GitHubWingetRepository(Http), ids, token);
        }

        void Apply(WingetFinding finding)
        {
            var before = a.SwitchCandidates.FirstOrDefault();
            var defaultDetection = DetectionSuggestions.HasDefaultRule(Project);
            WingetCatalog.Apply(a, finding);
            AdoptBetterSuggestion(f, before, "the winget catalogue");
            if (DetectionSuggestions.Improve(Project, defaultDetection) is { } detection)
            {
                _main.ShowToast($"Detection now uses {RuleKindOption.For(detection.Rule.Kind).Title.ToLowerInvariant()}, from the winget catalogue.");
            }
        }

        await RunCheckAsync(f, busy => IsCheckingWinget = busy, Lookup, Apply,
            error => a.Winget = new WingetFinding { CheckedUtc = DateTime.UtcNow, Problem = $"The lookup failed: {error}" });
    }

    [RelayCommand]
    private void OpenWingetManifest()
    {
        if (Analysis?.Winget is { ManifestUrl.Length: > 0 } w)
        {
            var url = w.ManifestUrl.Replace("https://raw.githubusercontent.com/microsoft/winget-pkgs/master/", "https://github.com/microsoft/winget-pkgs/blob/master/", StringComparison.Ordinal);
            Shell.OpenUrl(url);
        }
    }

    [RelayCommand]
    private async Task ReadHelp()
    {
        if (!OperatingSystem.IsWindows() || Installer is not { } f || f.Analysis is not { } a || IsReadingHelp)
        {
            return;
        }

        var argument = InstallerHelp.ArgumentFor(a, out _);
        var path = Project.ResolvePath(f.SourcePath);
        if (argument is null || !File.Exists(path))
        {
            return;
        }

        Task<HelpFinding> Read(CancellationToken token) => Task.Run(() => OperatingSystem.IsWindows()
            ? InstallerHelp.ReadAsync(path, argument, token)
            : Task.FromResult(new HelpFinding { Argument = argument, Problem = "Reading an installer's help needs Windows." }), token);

        void Apply(HelpFinding finding)
        {
            var before = a.SwitchCandidates.FirstOrDefault();
            InstallerHelp.Apply(a, finding);
            AdoptBetterSuggestion(f, before, "the installer's own help");
            ShowsHelpText = finding.Switches.Count == 0 && finding.Text.Length > 0;
        }

        await RunCheckAsync(f, busy => IsReadingHelp = busy, Read, Apply,
            error => a.Help = new HelpFinding { CheckedUtc = DateTime.UtcNow, Argument = argument, Problem = $"Couldn't read the help: {error}" });
    }

    [RelayCommand]
    private void ToggleHelpText() => ShowsHelpText = !ShowsHelpText;

    /// <summary>Reads the installer again, keeping what winget, its help and Windows Sandbox already said.</summary>
    [RelayCommand]
    private async Task ReadInstallerAgain()
    {
        if (Installer is not { } f || f.Analysis is not { } old)
        {
            return;
        }

        var path = Project.ResolvePath(f.SourcePath);
        if (!File.Exists(path))
        {
            _main.ShowToast("The installer file isn't where the project expects it. Check the Files page.");
            return;
        }

        await RunCheckAsync(f, busy => IsReadingInstaller = busy,
            token => Task.Run(() => InstallerAnalyzer.Analyze(path), token),
            fresh => ReplaceAnalysis(f, old, fresh),
            error => _main.ShowToast($"Couldn't read {f.FileName}: {error}"));
    }

    private void ReplaceAnalysis(PackageFile f, InstallerAnalysis old, InstallerAnalysis fresh)
    {
        var before = old.SwitchCandidates.FirstOrDefault();
        if (old.Winget is { } w)
        {
            WingetCatalog.Apply(fresh, w);
        }

        if (old.Help is { } h)
        {
            InstallerHelp.Apply(fresh, h);
        }

        foreach (var tested in old.SwitchCandidates.Where(c => c.Source == SwitchSource.Tested))
        {
            SwitchSuggestions.Add(fresh, tested, "Windows Sandbox confirmed the same switches.");
        }

        if (old.Options is { } options)
        {
            InstallerContents.Apply(fresh, options);
        }

        f.Analysis = fresh;
        AdoptBetterSuggestion(f, before, "the installer");
        _main.ShowToast($"Read {f.FileName} again.");
    }

    /// <summary>Checks the catalogue once on its own the first time an installer that needs switches is shown.</summary>
    private void CheckWingetOnce()
    {
        if (Analysis is { Winget: null } && NeedsSwitches && Installer is { } f && _autoChecked.Add(Project.ResolvePath(f.SourcePath)))
        {
            _ = CheckWinget();
        }
    }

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
            foreach (var row in MainOptions.Concat(MsiOptions))
            {
                row.Refresh();
            }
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

    partial void OnCandidatesChanged(IReadOnlyList<SwitchCandidateViewModel> value)
    {
        OnPropertyChanged(nameof(HasCandidates));
        RaiseHowFound();
    }

    [ObservableProperty] public partial bool IsHowFoundOpen { get; set; }

    private SwitchCandidateViewModel? InUse => Candidates.FirstOrDefault(c => c.IsInUse);

    public bool ShowSuggestions => HasCandidates && (ShowsHowFound || Candidates.Count > 1 || !HasInstallStep || SwitchesUnverified);

    public bool SwitchesUnverified => InUse?.Candidate.Confidence is null or Confidence.Low or Confidence.None;

    public bool ShowsHowFound => IsHowFoundOpen || UiPreferences.Current.ShowAdvanced;

    public bool CanFoldHowFound => !UiPreferences.Current.ShowAdvanced;

    public string HowFoundToggleText => IsHowFoundOpen ? "Hide checks" : "Show checks";

    public string HowFoundSummary => !HasInstallStep ? "Review the suggestions before adding an install step."
        : SwitchesUnverified ? "Check these switches against the vendor’s instructions or test them in Windows Sandbox."
        : InUse is { HasReason: true } choice ? choice.Reason : $"Suggested by {InUse?.SourceText}.";

    partial void OnIsHowFoundOpenChanged(bool value) => RaiseHowFound();

    private void RaiseHowFound()
    {
        OnPropertyChanged(nameof(ShowSuggestions));
        OnPropertyChanged(nameof(SwitchesUnverified));
        OnPropertyChanged(nameof(ShowsHowFound));
        OnPropertyChanged(nameof(CanFoldHowFound));
        OnPropertyChanged(nameof(HowFoundToggleText));
        OnPropertyChanged(nameof(HowFoundSummary));
    }

    [RelayCommand]
    private void ToggleHowFound() => IsHowFoundOpen = !IsHowFoundOpen;

    private void RefreshCandidates()
    {
        var current = InstallArguments.Trim();
        var all = Analysis?.SwitchCandidates ?? [];

        // Options picked under Installer options come on top of the silent switches, so they don't count against a suggestion.
        var bare = WithoutOptions(current);
        bool Matches(SwitchCandidate c) => SwitchSuggestions.Same(c.Install, current) || (bare.Length > 0 && SwitchSuggestions.Same(c.Install, bare));

        // Once a real source names switches, the common guesses only add noise; the one in use stays.
        var hasRealSource = all.Any(c => c.Source != SwitchSource.Common);
        Candidates = all
            .Where(c => !hasRealSource || c.Source != SwitchSource.Common || Matches(c))
            .Select(c => new SwitchCandidateViewModel(this, c, Matches(c)))
            .ToList();
    }

    [RelayCommand]
    private void UseCandidate(SwitchCandidateViewModel candidate)
    {
        if (Installer is not { } f)
        {
            return;
        }

        var before = InstallArguments;
        InstallerSwitches.EnsureInstallStep(Project, f);
        InstallerSwitches.Use(Project, f, candidate.Candidate);
        InstallArguments = WithOptionsFrom(InstallArguments, before);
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
            _main.RefreshPagesAfterBulkChange();
            _main.NavItems.Select(n => n.Page).OfType<InstallerPageViewModel>().FirstOrDefault()?.StartChecks();
            _main.ShowToast(analysis.Framework == InstallerFramework.Generic ? $"Added {file.FileName}." : $"Recognised {analysis.FrameworkDisplayName}.");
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
            if (Project.ProjectDirectory is { } dir && Project.FilePath is { } path)
            {
                var folder = Project.Intune.OutputFolder == ProjectSession.DefaultOutput(path) ? Project.Intune.OutputFolder : "Output";
                return Path.Combine(dir, folder, "Switch finder");
            }

            var name = PackageBuilder.SafeFileName(string.IsNullOrWhiteSpace(Project.App.DisplayTitle) ? Path.GetFileNameWithoutExtension(FileName) : Project.App.DisplayTitle);
            return Path.Combine(AppSettings.Folder, "Switch finder", name);
        }
    }

    public bool InstallerFileExists => Installer is { } f && File.Exists(Project.ResolvePath(f.SourcePath));

    public bool CanFindSwitches => NeedsSwitches && InstallerFileExists;

    public string FinderHint => !InstallerFileExists && HasInstaller
        ? "The installer file isn't where the project expects it, so the check can't use it. Check the Files page."
        : Shell.IsSandboxAvailable
            ? "Installs the app in a throwaway copy of Windows with the suggested switches, one set at a time, until one installs without asking anything, then checks that it uninstalls. Large installers take 10 to 30 minutes. Nothing changes on this computer."
            : Shell.IsWindows
                ? "Windows Sandbox isn't turned on. Turn on the Windows Sandbox feature in Windows Features, restart, and try again."
                : "Windows Sandbox runs on Windows. Packwright writes the check to a folder; open Find-Switches.wsb from it on a Windows PC with Windows Sandbox. Results appear here when the folder is back.";

    public string FinderIntro => "The sources above usually settle the switches, and testing the built package installs it for real anyway. Use this when they disagree or find nothing.";

    public string FindButtonText => Shell.IsSandboxAvailable ? "Install it in Windows Sandbox" : "Create the Sandbox check";

    [ObservableProperty] public partial bool IsSandboxCheckOpen { get; set; }

    /// <summary>The Sandbox check stays folded away until it's opened or has a run to show.</summary>
    public bool ShowsSandboxCheck => IsSandboxCheckOpen;

    public string SandboxToggleText => IsSandboxCheckOpen ? "Hide" : "Show";

    partial void OnIsSandboxCheckOpenChanged(bool value) => OnPropertyChanged(nameof(SandboxToggleText));

    private bool _sandboxFolded;

    [RelayCommand]
    private void ToggleSandboxCheck()
    {
        IsSandboxCheckOpen = !IsSandboxCheckOpen;
        _sandboxFolded = !IsSandboxCheckOpen;
    }

    [ObservableProperty] public partial SwitchProbeReport? Report { get; set; }

    [ObservableProperty] public partial bool IsWaitingForFinder { get; set; }

    public IReadOnlyList<SwitchAttemptViewModel> Attempts => Report?.Attempts.Select(a => new SwitchAttemptViewModel(this, a, Report.Folder, a == Report.Best)).ToList() ?? [];

    public bool HasReport => Report is not null;

    public SwitchAttemptViewModel? BestAttempt => Attempts.FirstOrDefault(a => a.IsBest);

    public bool HasBestAttempt => BestAttempt is not null && !IsReportRunning;

    /// <summary>The run is still going: it hasn't finished and wrote its progress in the last few minutes.</summary>
    public bool IsReportRunning => Report is { Finished: false, Current: not null } && DateTime.UtcNow - _reportTime < TimeSpan.FromMinutes(3);

    public bool ReportFoundNothing => Report is { Attempts.Count: > 0 } && Report.Best is null && !IsReportRunning && !SandboxFailed;

    /// <summary>The run's small test package didn't install, so the sandbox itself is the problem.</summary>
    public bool SandboxFailed => Report?.Sandbox?.SelfTest is { Works: false, Outcome: not "Missing" } && !IsReportRunning;

    public bool ShowsFailureIcon => ReportFoundNothing || SandboxFailed || StoppedEarly && Report?.Best is null;

    /// <summary>The run stopped writing before it finished: Windows Sandbox was closed or the script hit an error.</summary>
    public bool StoppedEarly => Report is { Finished: false } && !IsReportRunning;

    public bool HasSandboxInfo => Report?.Sandbox is not null;

    public bool SandboxWorks => Report?.Sandbox?.SelfTest is { Works: true } && !SandboxHasWarnings;

    public bool SandboxHasProblem => HasSandboxInfo && !SandboxWorks && !SandboxFailed && SandboxHasWarnings;

    public string SandboxIcon => SandboxWorks ? "circle-check" : SandboxFailed ? "circle-x" : SandboxHasWarnings ? "triangle-alert" : "monitor";

    public string SandboxTitle => Report?.Sandbox is not { } sandbox ? string.Empty
        : sandbox.SelfTest is null
            ? IsReportRunning && Report.Current?.Phase is "Checking Windows Sandbox" or "Getting Windows Sandbox ready" ? "Checking Windows Sandbox" : "Windows Sandbox"
            : sandbox.SelfTest.Works ? "Windows Sandbox can install apps" : sandbox.SelfTest.Outcome == "Missing" ? "Windows Sandbox" : "Windows Sandbox couldn't install a test package";

    public string SandboxDetail
    {
        get
        {
            if (Report?.Sandbox is not { } sandbox)
            {
                return string.Empty;
            }

            var parts = new List<string>();
            if (sandbox.SelfTest is { Text.Length: > 0 } test)
            {
                parts.Add(test.Text);
            }

            parts.Add(sandbox.SmartAppControl switch
            {
                "TurnedOff" or "TurnedOffNotRefreshed" or "AlreadyOff" => "The Smart App Control check that makes packages wait for minutes in Windows Sandbox is off.",
                "NotPresent" => "This Windows doesn't have the Smart App Control check that slows packages down.",
                _ => string.Empty,
            });
            parts.Add(sandbox.WindowsText(Core.Packaging.WindowsBuild.ThisPc()));

            return string.Join(" ", parts.Where(p => p.Length > 0));
        }
    }

    public IReadOnlyList<string> SandboxWarnings => Report?.Sandbox?.Warnings.ToList() ?? [];

    public bool SandboxHasWarnings => SandboxWarnings.Count > 0;

    /// <summary>While running: the newest process, which is usually the package being installed.</summary>
    public string RunningNow => IsReportRunning ? Report?.Current?.RunningText ?? string.Empty : string.Empty;

    public bool HasRunningNow => RunningNow.Length > 0;

    /// <summary>While running: the last line an installer wrote to its log.</summary>
    public string LatestLogLine => IsReportRunning && Report?.Current?.LastLog is { Line.Length: > 0 } log ? $"{log.File}: {log.Line}" : string.Empty;

    public bool HasLatestLogLine => LatestLogLine.Length > 0;

    /// <summary>Folder the run copied the installers' logs into.</summary>
    public string? LogsFolder => Report is { Folder.Length: > 0 } r && Directory.Exists(Path.Combine(r.Folder, "Logs")) ? Path.Combine(r.Folder, "Logs") : null;

    public bool HasLogs => LogsFolder is not null;

    public bool ShowsStartingNotice => IsWaitingForFinder && Report is null;

    public string ReportHeadline => Report is null ? string.Empty
        : IsReportRunning && Report.Current is { } current
            ? string.IsNullOrWhiteSpace(current.Install) ? $"Trying {current.Label}" : $"Trying {current.Install}"
            : Report.Best is { } best
                ? best.Removed ? $"{SwitchesText(best.Install)} installs and uninstalls without asking anything" : $"{SwitchesText(best.Install)} installs without asking anything"
                : SandboxFailed ? "Windows Sandbox couldn't install apps, so no switches were tried"
                : Report.Attempts.Count == 0
                    ? StoppedEarly ? "The switch check stopped before it finished" : "The switch finder didn't get to try any switches"
                    : "None of the switches installed silently";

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

            if (SandboxFailed)
            {
                return $"Checked {Core.Workflow.PackageWorkflow.When(new DateTimeOffset(Report.Started))}. The problem is Windows Sandbox on this PC, not the installer or its switches.";
            }

            var tried = $"Tried {Core.Workflow.PackageWorkflow.Plural(Report.Attempts.Count, "set")} of switches {Core.Workflow.PackageWorkflow.When(new DateTimeOffset(Report.Started))}.";
            if (!string.IsNullOrWhiteSpace(Report.StopReason))
            {
                return $"{tried} {Report.StopReason}";
            }

            if (StoppedEarly)
            {
                var doing = Report.Current is { Phase.Length: > 0 } last
                    ? string.IsNullOrWhiteSpace(last.Install) ? $" while {last.Phase.ToLowerInvariant()}" : $" while {last.Phase.ToLowerInvariant()} with {last.Install}"
                    : string.Empty;
                return $"{tried} It stopped{doing}, before it finished: Windows Sandbox was closed, or the check hit an error. The transcript in the logs says which.";
            }

            return tried;
        }
    }

    public string NothingFoundHelp => "Look at the screenshots to see what each installer was waiting for, and at what was running when an attempt was stopped. The logs hold what the installer and Windows Installer wrote. The vendor's documentation or support site usually lists the switches; type them into the install switches above and run the finder again.";

    public string SandboxFailedHelp => "Open the logs to see what Windows Installer reported. Restarting the PC often clears a stuck Windows Sandbox; if it doesn't, turn Windows Sandbox off and on again in Windows Features.";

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
        foreach (var name in new[]
        {
            nameof(SandboxFailed), nameof(ShowsFailureIcon), nameof(StoppedEarly), nameof(HasSandboxInfo), nameof(SandboxWorks), nameof(SandboxHasProblem), nameof(SandboxIcon),
            nameof(SandboxTitle), nameof(SandboxDetail), nameof(SandboxWarnings), nameof(SandboxHasWarnings), nameof(RunningNow),
            nameof(HasRunningNow), nameof(LatestLogLine), nameof(HasLatestLogLine), nameof(LogsFolder), nameof(HasLogs),
        })
        {
            OnPropertyChanged(name);
        }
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
        if ((report is not null || IsWaitingForFinder) && !_sandboxFolded)
        {
            IsSandboxCheckOpen = true;
        }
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
            IsSandboxCheckOpen = true;
            _sandboxFolded = false;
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
    private void OpenLogs()
    {
        if (LogsFolder is { } folder)
        {
            Shell.OpenFolder(folder);
        }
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
        CheckWingetOnce();
        ScanOptionsOnce();
    }

    public override void OnHidden() => _finderTimer.Stop();

    public override void OnAdvancedChanged()
    {
        RaiseHowFound();
        OnPropertyChanged(nameof(ShowsOptionsCard));
        OnPropertyChanged(nameof(ShowsEvidence));
    }

    /// <summary>Starts the look-ups the page makes on its own, without showing it, so they're done by the time anyone looks.</summary>
    public void StartChecks()
    {
        CheckWingetOnce();
        ScanOptionsOnce();
    }

    public override void OnProjectChanged() => Refresh();

    private void Refresh()
    {
        foreach (var name in new[]
        {
            nameof(Installer), nameof(Analysis), nameof(HasInstaller), nameof(IsEmpty), nameof(FileName), nameof(FileDetail),
            nameof(Framework), nameof(ConfidenceText), nameof(IsSure), nameof(IsLikely), nameof(IsGuess), nameof(KnownApp),
            nameof(HasKnownApp), nameof(Evidence), nameof(HasEvidence), nameof(ShowsEvidence), nameof(Notes), nameof(HasNotes), nameof(IsAlwaysSilent),
            nameof(NeedsSwitches), nameof(AlwaysSilentText), nameof(HasInstallStep), nameof(LacksInstallStep), nameof(InstallArguments),
            nameof(HasUninstallStep), nameof(UninstallUsesMsi), nameof(UninstallTakesSwitches), nameof(UninstallName),
            nameof(UninstallArguments), nameof(UninstallHelp), nameof(InstallerFileExists), nameof(CanFindSwitches), nameof(FinderHint),
            nameof(Sources), nameof(IsRecognised), nameof(ShowsSure), nameof(ShowsLikely), nameof(ShowsGuess),
        })
        {
            OnPropertyChanged(name);
        }

        RefreshCandidates();
        RefreshOptions();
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
        SwitchSource.Winget => "winget catalogue",
        SwitchSource.InstallerHelp => "Installer's help",
        SwitchSource.PackedHelp => "Installer's usage text",
        SwitchSource.InstallerText => "Found in the installer",
        _ => "Commonly used",
    };

    public bool IsTested => Candidate.Source == SwitchSource.Tested;
}

public enum SourceState
{
    Found,
    Nothing,
    NotChecked,
    Busy,
    Problem,
}

/// <summary>One place Packwright looks for switches, with what it found there.</summary>
public sealed class SwitchSourceRowViewModel(string title, string detail, SourceState state, string? actionText = null, ICommand? command = null)
{
    public string Title { get; } = title;

    public string Detail { get; } = detail;

    public SourceState State { get; } = state;

    public string ActionText { get; } = actionText ?? string.Empty;

    public ICommand? Command { get; } = command;

    public bool HasAction => Command is not null && ActionText.Length > 0;

    public string Icon => State switch
    {
        SourceState.Found => "circle-check",
        SourceState.Busy => "loader-circle",
        SourceState.Problem => "triangle-alert",
        SourceState.NotChecked => "circle-dot",
        _ => "circle-minus",
    };

    public bool IsFound => State == SourceState.Found;

    public bool IsBusy => State == SourceState.Busy;

    public bool IsProblem => State == SourceState.Problem;

    public bool IsQuiet => State is SourceState.Nothing or SourceState.NotChecked;

    /// <summary>The installer's help text, when it's shown.</summary>
    public string HelpText { get; set; } = string.Empty;

    public bool HasHelpText => HelpText.Length > 0;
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

    /// <summary>For a stopped attempt: what was running then, which is usually what it was stuck on.</summary>
    public string StuckOn => HasStuckOn ? $"Was running: {Attempt.StuckOn}" : string.Empty;

    public bool HasStuckOn => !Attempt.Installed && !string.IsNullOrWhiteSpace(Attempt.StuckOn);

    public string LastLog => HasLastLog ? $"Last log line, {Attempt.LastLog!.File}: {Attempt.LastLog.Line}" : string.Empty;

    public bool HasLastLog => !Attempt.Installed && Attempt.LastLog is { Line.Length: > 0 };

    public string? ScreenshotPath => string.IsNullOrWhiteSpace(Attempt.Screenshot) ? null : Path.Combine(folder, Attempt.Screenshot);

    public bool HasScreenshot => ScreenshotPath is { } p && File.Exists(p);

    public bool CanUse => Attempt.Installed;
}
