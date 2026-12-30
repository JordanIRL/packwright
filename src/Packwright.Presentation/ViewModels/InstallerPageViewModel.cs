using System.ComponentModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core;
using Packwright.Core.Analysis;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;

namespace Packwright.App.ViewModels;

/// <summary>What the installer is, and the switches that make it install without asking anything.</summary>
public sealed partial class InstallerPageViewModel : PageViewModel
{
    private readonly MainWindowViewModel _main;
    private readonly ProjectSession _session;

    public InstallerPageViewModel(MainWindowViewModel main, ProjectSession session)
    {
        _main = main;
        _session = session;
        Refresh();
    }

    public override string Title => "Installer";

    public override string Subtitle => "Review the installer and its silent install options.";

    public override string Icon => "scan-search";

    public PackageProject Project => _session.Project;

    public PackageFile? Installer => InstallerSwitches.MainInstaller(Project);

    public InstallerAnalysis? Analysis => Installer?.Analysis;

    public bool HasInstaller => Analysis is not null;

    public bool SupportsUpdate => InstallerUpdate.Supports(Analysis);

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

    /// <summary>The certainty chip only makes sense next to an installer type that was recognised.</summary>
    public bool IsRecognised => Analysis?.Framework is not (null or InstallerFramework.Generic or InstallerFramework.None);

    public bool ShowsSure => IsRecognised && Analysis?.Confidence == Confidence.High;

    public bool ShowsLikely => IsRecognised && Analysis?.Confidence == Confidence.Medium;

    public bool ShowsGuess => IsRecognised && Analysis?.Confidence is Confidence.Low or Confidence.None;

    public string KnownApp => Analysis?.KnownApp ?? string.Empty;

    public bool HasKnownApp => KnownApp.Length > 0;

    public IReadOnlyList<string> Evidence => Analysis?.Evidence ?? [];

    public bool HasEvidence => Evidence.Count > 0;

    [ObservableProperty] public partial bool IsEvidenceOpen { get; set; }

    /// <summary>The installer-type evidence is tucked away until asked for.</summary>
    public bool ShowsEvidence => HasEvidence && IsEvidenceOpen;

    public string EvidenceToggleText => IsEvidenceOpen ? "Hide details" : "How Packwright can tell";

    partial void OnIsEvidenceOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowsEvidence));
        OnPropertyChanged(nameof(EvidenceToggleText));
    }

    [RelayCommand]
    private void ToggleEvidence() => IsEvidenceOpen = !IsEvidenceOpen;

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

    private readonly HashSet<string> _autoChecked = new(StringComparer.OrdinalIgnoreCase);
    private CheckScope? _checkScope;

    private CheckScope CurrentScope => _checkScope ??= new CheckScope();

    internal CancellationToken CheckToken => CurrentScope.Cts.Token;

    private sealed class CheckScope
    {
        public CancellationTokenSource Cts { get; } = new();
        public int Active;
        public bool Retired;

        public void Retire()
        {
            if (Retired)
            {
                return;
            }

            Retired = true;
            Cts.Cancel();
            if (Active == 0)
            {
                Cts.Dispose();
            }
        }

        public void Release()
        {
            Active--;
            if (Retired && Active == 0)
            {
                Cts.Dispose();
            }
        }
    }

    public bool IsCheckingInstaller => IsCheckingWinget || IsScanningOptions || IsReadingHelp || IsReadingInstaller || IsReadingIcon || IsFindingDetails;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsCheckingInstaller))]
    public partial bool IsFindingDetails { get; private set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsCheckingInstaller))]
    public partial bool IsReadingIcon { get; private set; }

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

        return new SwitchSourceRowViewModel(title,
            $"This runs the installer with {argument} under your account for a few seconds. Only use it with an installer you trust.",
            SourceState.NotChecked, "Read its help", ReadHelpCommand);
    }

    /// <summary>Let a build proceed immediately, even when a pending lookup takes time to stop.</summary>
    public void StopChecks()
    {
        var scope = _checkScope;
        _checkScope = null;
        _optionScan = null;
        scope?.Retire();
        IsCheckingWinget = IsScanningOptions = IsReadingHelp = IsReadingInstaller = IsReadingIcon = IsFindingDetails = IsCheckingVersion = false;
    }

    public override void Dispose() => StopChecks();

    // Checks can finish after a build starts, an installer is moved or a different project opens.
    // Apply findings and errors only to the same file and the same analysis that started the check.
    private async Task RunCheckAsync<T>(PackageFile file, Action<bool> setBusy,
        Func<CancellationToken, Task<T>> read, Action<T> apply, Action<string> failed)
    {
        var scope = CurrentScope;
        scope.Active++;
        var token = scope.Cts.Token;
        var path = Project.ResolvePath(file.SourcePath);
        var analysis = file.Analysis;
        bool IsCurrent() => !token.IsCancellationRequested && _main.Session == _session
            && (Installer == file || AppInstaller == file) && file.Analysis == analysis && Project.ResolvePath(file.SourcePath) == path;

        setBusy(true);
        try
        {
            var result = await read(token);
            if (IsCurrent())
            {
                apply(result);
                _session.MarkDirty();
            }
        }
        catch (Exception ex)
        {
            if (IsCurrent())
            {
                failed(ex.Message);
                _session.MarkDirty();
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
                    Refresh();
                }
            }

            scope.Release();
        }
    }

    private void AdoptBetterSuggestion(PackageFile file, SwitchCandidate? before, string sourceName)
    {
        if (InstallerSwitches.TryAdoptSuggestion(Project, file, before))
        {
            _main.ShowToast($"Using {InstallArguments}, from {sourceName}.");
        }
    }

    private bool InstallsAsUser => string.Equals(Project.Intune.InstallExperience.Trim(), "user", StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    private async Task CheckWinget()
    {
        if (Installer is not { } f || f.Analysis is not { } a || IsCheckingWinget)
        {
            return;
        }

        async Task<(WingetFinding, AppDetails)> Lookup(CancellationToken token)
        {
            var found = await LookUp(f, a, token);
            return (found, FillsIn(a) ? await DetailsOf(a, found, token) : new AppDetails());
        }

        void Apply((WingetFinding Finding, AppDetails Details) found)
        {
            var finding = found.Finding;
            if (FillsIn(a))
            {
                a.WantsDetails = false;
                ProjectFactory.FillDetails(Project, found.Details, replaces: a.Details);
            }

            var before = a.SwitchCandidates.FirstOrDefault();
            var defaultDetection = DetectionSuggestions.HasDefaultRule(Project);
            var filledIn = DetectionSuggestions.FilledIn(Project);
            WingetCatalog.Apply(a, finding, InstallsAsUser);
            AdoptBetterSuggestion(f, before, "the winget catalogue");
            var previousMethod = Project.Detection.Rules.FirstOrDefault()?.Kind;
            if ((DetectionSuggestions.Improve(Project, defaultDetection) ?? DetectionSuggestions.Refill(Project, filledIn)) is { } detection)
            {
                var method = RuleKindOption.For(detection.Rule.Kind).Title;
                _main.ShowToast((detection.Rule.Kind == previousMethod || !defaultDetection, detection.FromCatalogue) switch
                {
                    (true, true) => $"Updated the {method} rule from the winget catalogue.",
                    (true, false) => $"Updated the {method} rule.",
                    (false, true) => $"Detection now uses {method}, from the winget catalogue.",
                    _ => $"Detection now uses {method}.",
                });
            }
        }

        await RunCheckAsync(f, busy => IsCheckingWinget = busy, Lookup, Apply,
            error => a.Winget = new WingetFinding { CheckedUtc = DateTime.UtcNow, Problem = $"The lookup failed: {error}" });
    }

    private Task<WingetFinding> LookUp(PackageFile file, InstallerAnalysis analysis, CancellationToken token)
    {
        var path = Project.ResolvePath(file.SourcePath);
        return _main.Winget.FindAsync(analysis, File.Exists(path) ? path : null, InstallsAsUser, token);
    }

    /// <summary>The description and links of a catalogue entry. They're a bonus, so not reaching them doesn't lose the entry.</summary>
    private async Task<AppDetails> DetailsOf(InstallerAnalysis analysis, WingetFinding finding, CancellationToken token)
    {
        try
        {
            return await _main.Winget.FindDetailsAsync(analysis, finding, token);
        }
        catch (WingetUnavailableException)
        {
            return new AppDetails();
        }
    }

    /// <summary>True for a package that was just made. A removal remediation has no use for a description.</summary>
    private bool FillsIn(InstallerAnalysis analysis) => analysis.WantsDetails && !Project.RemediationOnly;

    /// <summary>
    /// Fills in the description and links of a package that was just made. For an EXE, the look-up of its switches does that.
    /// An MSI or MSIX has no other reason for one.
    /// </summary>
    private void FindDetailsOnce()
    {
        if (AppInstaller?.Analysis is { } a && (a != Analysis || IsAlwaysSilent || a.Winget is not null))
        {
            FindDetailsNow();
        }
    }

    /// <summary>Fills in the description and links of a package that was just made, without waiting for another look-up.</summary>
    internal void FindDetailsNow()
    {
        if (AppInstaller?.Analysis is { } a && FillsIn(a))
        {
            a.WantsDetails = false;
            _ = FindDetailsAsync(a.Details, says: false);
        }
    }

    /// <summary>Looks for the description and links that are still empty in the winget catalogue.</summary>
    internal Task FindDetailsAsync() => _main.IsHeldUpByBuild() ? Task.CompletedTask : FindDetailsAsync(replaces: null, says: true);

    /// <summary>The app's own installer, which isn't the first one in a package that brings a runtime along.</summary>
    private PackageFile? AppInstaller => InstallerSwitches.AppInstaller(Project);

    /// <summary>How long a look-up may take that nobody asked for. A build waits for it.</summary>
    private static readonly TimeSpan DetailsLimit = TimeSpan.FromSeconds(20);

    /// <param name="replaces">What the installer said itself, which the catalogue usually says better.</param>
    /// <param name="says">True to say what came of it, as someone asked.</param>
    private async Task FindDetailsAsync(AppDetails? replaces, bool says)
    {
        if (AppInstaller is not { } f || f.Analysis is not { } a || IsFindingDetails)
        {
            return;
        }

        async Task<(WingetFinding, AppDetails)> Lookup(CancellationToken token)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            if (!says)
            {
                limit.CancelAfter(DetailsLimit);
            }

            // An entry found earlier saves a search, but the catalogue drops old versions.
            if (a.Winget is { Found: true } known && await _main.Winget.FindDetailsAsync(a, known, limit.Token) is { IsEmpty: false } details)
            {
                return (known, details);
            }

            var found = await LookUp(f, a, limit.Token);
            return (found, await _main.Winget.FindDetailsAsync(a, found, limit.Token));
        }

        void Apply((WingetFinding Finding, AppDetails Details) found)
        {
            // What someone empties from here on stays empty.
            a.WantsDetails = false;
            var filled = ProjectFactory.FillDetails(Project, found.Details, replaces);
            if (says)
            {
                _main.ShowToast(filled.Count > 0 ? $"Filled in the {InstallerOptions.List(filled)} from the winget catalogue. Check them before you publish."
                    : !found.Finding.Found && found.Finding.Problem.Length > 0 ? found.Finding.Problem
                    : found.Details.IsEmpty ? $"The winget catalogue has no details that are surely for {a.BestName}."
                    : "The winget catalogue has nothing for the fields that are still empty.");
            }
        }

        await RunCheckAsync(f, busy => IsFindingDetails = busy, Lookup, Apply, error =>
        {
            if (says)
            {
                _main.ShowToast($"The lookup failed: {error}");
            }
        });
    }

    [RelayCommand]
    private void OpenWingetManifest()
    {
        if (Analysis?.Winget is { ManifestUrl.Length: > 0 } w)
        {
            Shell.OpenUrl(PageOf(w.ManifestUrl));
        }
    }

    /// <summary>The page on GitHub that shows a manifest.</summary>
    private static string PageOf(string manifestUrl) =>
        manifestUrl.Replace("https://raw.githubusercontent.com/microsoft/winget-pkgs/master/", "https://github.com/microsoft/winget-pkgs/blob/master/", StringComparison.Ordinal);

    // ------------------------------------------------------------------ a newer version

    /// <summary>The catalogue lists installers, not patches.</summary>
    public bool CanCheckVersion => AppInstaller?.Analysis?.Kind is InstallerKind.Msi or InstallerKind.Exe or InstallerKind.Msix;

    /// <summary>It isn't one of the checks a build waits for, as it changes nothing in the package.</summary>
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(CheckVersionCommand))]
    public partial bool IsCheckingVersion { get; private set; }

    /// <summary>What the last check found, or why it couldn't. Null before the first one.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasVersionCheck), nameof(HasListedVersion), nameof(VersionCheckText), nameof(VersionCheckTone), nameof(VersionCheckIcon))]
    internal partial (VersionCheck? Found, string Problem)? VersionCheckResult { get; private set; }

    /// <summary>The installer that <see cref="VersionCheckResult"/> is about.</summary>
    private InstallerAnalysis? _versionCheckedFor;

    public bool HasVersionCheck => VersionCheckResult is not null;

    /// <summary>True when the check found a version that is or may be newer.</summary>
    public bool HasListedVersion => VersionCheckResult?.Found?.Outcome is VersionCheckOutcome.Newer or VersionCheckOutcome.PerhapsNewer;

    public string VersionCheckText => VersionCheckResult switch
    {
        null => string.Empty,
        { Found: { Outcome: VersionCheckOutcome.Newer } newer } => $"Version {newer.Version} is in the winget catalogue. This package has {newer.Current}.",
        { Found: { Outcome: VersionCheckOutcome.PerhapsNewer } other } => $"Version {other.Version} is in the winget catalogue. This package has {other.Current}. Packwright can't tell from the numbers which is newer.",
        { Found: { Outcome: VersionCheckOutcome.UpToDate } same } => $"No newer version found in the winget catalogue. This package has {same.Current}.",
        { Found: not null } => "Packwright can't tell which catalogue entry is this app.",
        { Problem: var problem } => problem,
    };

    public string VersionCheckTone => VersionCheckResult?.Found?.Outcome switch
    {
        VersionCheckOutcome.Newer => "Accent",
        VersionCheckOutcome.UpToDate => "Success",
        _ => "Warning",
    };

    public string VersionCheckIcon => VersionCheckTone switch
    {
        "Accent" => "info",
        "Success" => "circle-check",
        _ => "triangle-alert",
    };

    /// <summary>Looks in the catalogue for a later release of the app. Only the button on Overview starts it.</summary>
    [RelayCommand(CanExecute = nameof(MayCheckVersion))]
    private async Task CheckVersion()
    {
        if (!CanCheckVersion || IsCheckingVersion || AppInstaller is not { } f || f.Analysis is not { } a)
        {
            return;
        }

        VersionCheckResult = null;
        _versionCheckedFor = a;
        var (path, forOneUser) = (Project.ResolvePath(f.SourcePath), InstallsAsUser);
        await RunCheckAsync(f, busy => IsCheckingVersion = busy,
            token => Task.Run(() => _main.Winget.FindNewerAsync(a, File.Exists(path) ? path : null, forOneUser, token), token),
            found =>
            {
                VersionCheckResult = (found, string.Empty);
                RememberEntry(a, found);
            },
            error => VersionCheckResult = (null, error));
    }

    private bool MayCheckVersion() => !IsCheckingVersion;

    /// <summary>
    /// Keeps which entry is the app for the next check, by when the catalogue may have dropped this version. A project without
    /// other changes is saved with it or left as it was, so checking never leaves something to save.
    /// </summary>
    private void RememberEntry(InstallerAnalysis analysis, VersionCheck found)
    {
        var version = found.Current == analysis.BestVersion ? null : found.Current;
        if (found.Id.Length > 0 && (analysis.WingetId != found.Id || analysis.WingetVersion != version))
        {
            var before = (analysis.WingetId, analysis.WingetVersion);
            _main.RecordQuietly(_session, () => (analysis.WingetId, analysis.WingetVersion) = (found.Id, version),
                undo: () => (analysis.WingetId, analysis.WingetVersion) = before);
        }
    }

    /// <summary>Clears the last answer once the app has another installer, which it says nothing about.</summary>
    internal void DropOldVersionCheck()
    {
        if (VersionCheckResult is not null && AppInstaller?.Analysis != _versionCheckedFor)
        {
            VersionCheckResult = null;
        }
    }

    [RelayCommand]
    private void OpenNewerVersion()
    {
        if (VersionCheckResult?.Found is { ManifestUrl.Length: > 0 } found)
        {
            Shell.OpenUrl(PageOf(found.ManifestUrl));
        }
    }

    [RelayCommand]
    private async Task ReadHelp()
    {
        if (Installer is not { } f || f.Analysis is not { } a || IsReadingHelp)
        {
            return;
        }

        var argument = InstallerHelp.ArgumentFor(a, out _);
        var path = Project.ResolvePath(f.SourcePath);
        if (argument is null || !File.Exists(path))
        {
            return;
        }

        Task<HelpFinding> Read(CancellationToken token) => Task.Run(() => InstallerHelp.ReadAsync(path, argument, token), token);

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

    /// <summary>Reads the installer again, keeping what winget, its help and an earlier Windows Sandbox check already said.</summary>
    [RelayCommand]
    private async Task ReadInstallerAgain()
    {
        if (Installer is not { } f || f.Analysis is not { } old || IsReadingInstaller)
        {
            return;
        }

        var path = Project.ResolvePath(f.SourcePath);
        if (!File.Exists(path))
        {
            _main.ShowToast("The installer file isn't where the project expects it. Check the Package files tab.");
            return;
        }

        await RunCheckAsync(f, busy => IsReadingInstaller = busy,
            token => Task.Run(() => InstallerAnalyzer.Analyze(path), token),
            fresh => ReplaceAnalysis(f, old, fresh),
            error => _main.ShowToast($"Couldn't read {f.FileName}: {error}"));
    }

    /// <summary>
    /// Takes the app's icon from the installer again, in place of another image or none. It's one of the checks a build waits
    /// for, as the package would lack the icon otherwise.
    /// </summary>
    internal async Task ReadIconAsync()
    {
        if (AppInstaller is not { } f || IsReadingIcon || _main.IsHeldUpByBuild())
        {
            return;
        }

        var path = Project.ResolvePath(f.SourcePath);
        if (!File.Exists(path))
        {
            _main.ShowToast("The installer file isn't where the project expects it. Check the Package files tab.");
            return;
        }

        // Saving can make the path of an image relative, which doesn't make it another image.
        var before = Project.ResolvePath(Project.App.IconPath);
        void Apply(byte[]? icon)
        {
            if (Project.ResolvePath(Project.App.IconPath) != before)
            {
                return;
            }

            if (icon is null)
            {
                _main.ShowToast($"{f.FileName} has no icon of the app. Choose an image instead.");
                return;
            }

            Project.App.IconPath = string.Empty;
            Project.App.InstallerIcon = icon;
        }

        await RunCheckAsync(f, busy => IsReadingIcon = busy, token => Task.Run(() => InstallerAnalyzer.FindIcon(path, token), token), Apply,
            error => _main.ShowToast($"Couldn't read {f.FileName}: {error}"));
    }

    /// <summary>What the checks that hold up a build are for, and what skipping them does.</summary>
    public string CheckingText => IsCheckingWinget || IsScanningOptions || IsReadingHelp || IsReadingInstaller
            ? "Looking for silent switches and detection details. Skip to keep the current settings."
        : IsReadingIcon ? "Reading the app's icon from the installer. Skip to keep the current one."
        : "Looking for the app's description and links in the winget catalogue. Skip to leave them as they are.";

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName == nameof(IsCheckingInstaller))
        {
            OnPropertyChanged(nameof(CheckingText));
        }
    }

    private void ReplaceAnalysis(PackageFile f, InstallerAnalysis old, InstallerAnalysis fresh)
    {
        if (!fresh.IsSameFileAs(old))
        {
            _main.ShowToast("The file has changed. Choose Update installer to review the new release.");
            return;
        }

        fresh.KeepSwitches = old.KeepSwitches;
        var before = old.SwitchCandidates.FirstOrDefault();
        if (old.Winget is { } w)
        {
            WingetCatalog.Apply(fresh, w, InstallsAsUser);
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

        fresh.InstalledApp = old.InstalledApp;
        (fresh.WingetId, fresh.WingetVersion) = (old.WingetId, old.WingetVersion);

        // A rule nobody changed follows what the installer says now.
        var defaultDetection = DetectionSuggestions.HasDefaultRule(Project);
        var filledIn = DetectionSuggestions.FilledIn(Project);

        // So do the uninstall step and the version, or the uninstall would look for a name the app doesn't have.
        var uninstall = UninstallDefaults.FindUntouched(Project, old);
        if (fresh.BestVersion.Length > 0 && Project.App.Version.Trim() == old.BestVersion)
        {
            // Before the new reading, which a detection script from the old one no longer matches.
            Project.App.Version = fresh.BestVersion;
        }

        f.Analysis = fresh;
        var changed = (DetectionSuggestions.Improve(Project, defaultDetection) ?? DetectionSuggestions.Refill(Project, filledIn)) is null ? string.Empty : "detection";
        AdoptBetterSuggestion(f, before, "the installer");
        if (uninstall is not null && UninstallDefaults.Follow(Project, uninstall, f, old, old.KeepSwitches))
        {
            changed = changed.Length > 0 ? "the uninstall step and detection" : "the uninstall step";
        }

        fresh.WantsIcon = old.WantsIcon;
        fresh.WantsDetails = old.WantsDetails;
        ProjectFactory.FollowIcon(Project, f, fresh);
        ProjectFactory.AddExitCodes(Project, fresh, old);
        _main.ShowToast(changed.Length > 0 ? $"Read {f.FileName} again and updated {changed}. Build and test the package again." : $"Read {f.FileName} again.");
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
                _session.MarkDirty();
            }

            OnPropertyChanged();
            RefreshCandidates();
            SyncOptionStates();
        }
    }

    private Step? UninstallStep => InstallerSwitches.UninstallStep(Project);

    public bool HasUninstallStep => UninstallStep is not null;

    public bool UninstallUsesMsi => string.Equals(UninstallStep?.Get("ApplicationType"), "MSI", StringComparison.OrdinalIgnoreCase);

    public bool UninstallTakesSwitches => HasUninstallStep && !UninstallUsesMsi;

    public string UninstallName => UninstallStep is not { } step ? string.Empty
        : step.Get("Name") is { Length: > 0 } name ? name
        : step.Get("ProductCode");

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
                _session.MarkDirty();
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

    private SwitchCandidateViewModel? InUse => Candidates.FirstOrDefault(c => c.IsInUse);

    public bool ShowSuggestions => HasCandidates && (Candidates.Count > 1 || !HasInstallStep || SwitchesUnverified);

    public bool SwitchesUnverified => InUse?.Candidate.Confidence is null or Confidence.Low or Confidence.None;

    public string HowFoundSummary => !HasInstallStep ? "Review the suggestions before adding an install step."
        : SwitchesUnverified ? "Check these switches against the vendor’s instructions, then test the built package."
        : InUse is { HasReason: true } choice ? choice.Reason : $"Suggested by {InUse?.SourceText}.";

    private void RaiseHowFound()
    {
        OnPropertyChanged(nameof(ShowSuggestions));
        OnPropertyChanged(nameof(SwitchesUnverified));
        OnPropertyChanged(nameof(HowFoundSummary));
    }

    private void RefreshCandidates()
    {
        var all = Analysis?.SwitchCandidates ?? [];
        var matches = InstallerSwitches.MatchingCandidates(Analysis, InstallArguments.Trim());

        // Once a real source names switches, the common guesses only add noise; the one in use stays.
        var hasRealSource = all.Any(c => c.Source != SwitchSource.Common);
        Candidates = all
            .Where(c => !hasRealSource || c.Source != SwitchSource.Common || matches.Contains(c))
            .Select(c => new SwitchCandidateViewModel(c, matches.Contains(c)))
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
        _session.MarkDirty();
        InstallArguments = WithOptionsFrom(InstallArguments, before);
        _main.RefreshSession();
        _main.ShowToast($"Using {candidate.Install} for the install.");
        Refresh();
    }

    [RelayCommand]
    private void AddInstallStep()
    {
        if (Installer is { } f && !_main.IsHeldUpByBuild())
        {
            InstallerSwitches.EnsureInstallStep(Project, f);
            _main.RefreshPagesAfterBulkChange();
        }
    }

    private bool CanUpdateInstaller() => _main.Session == _session &&
        _main.NavItems.Any(n => n.Page is BuildPageViewModel { IsBuilding: false } build && build.Installer == this);

    [RelayCommand(CanExecute = nameof(CanUpdateInstaller))]
    private async Task UpdateInstaller()
    {
        if (Installer is not { } current || !SupportsUpdate)
        {
            return;
        }

        bool IsCurrent() => CanUpdateInstaller() && Installer == current;
        if (!IsCurrent())
        {
            return;
        }

        var path = await _main.Dialogs.OpenFileAsync("Choose another release of this app", FileTypes.Installers);
        if (path is null || !IsCurrent())
        {
            return;
        }

        try
        {
            // Hold the selected file open for reading until the user finishes reviewing its details.
            using var source = await Task.Run(() => File.OpenRead(path));
            var fresh = await Task.Run(() => InstallerAnalyzer.Analyze(path));
            if (!IsCurrent() || _main.CurrentPage is HomeViewModel or SettingsPageViewModel)
            {
                return;
            }

            // What someone's own run of the publish script did with the last build goes along to the next version.
            _main.ReadBuildOutput();
            var before = ProjectSerializer.Serialize(Project);
            var update = InstallerUpdate.Preview(Project, path, fresh);
            var offer = KeepPreviousOffer.For(_session, update);
            var choice = await _main.Dialogs.ConfirmInstallerUpdateAsync(update, offer);
            if (choice == InstallerUpdateChoice.Cancel || !IsCurrent())
            {
                return;
            }

            var keep = choice == InstallerUpdateChoice.KeepPrevious && offer is not null;
            var status = Project.Status;
            var (output, build) = (status.LastBuildOutput, status.LastBuildId);
            var previous = keep ? await Task.Run(() => PreviousBuild(output, build)) : null;
            if (!IsCurrent())
            {
                return;
            }

            // An earlier EXE check could finish while the comparison is open.
            if (before != ProjectSerializer.Serialize(Project))
            {
                await _main.Dialogs.AskAsync("The project changed", "Choose Update installer again to review the latest settings.", "OK");
                return;
            }

            if (keep)
            {
                _main.ApplyInstallerUpdateAsNewProject(update, previous);
            }
            else
            {
                _main.ApplyInstallerUpdate(update);
            }
        }
        catch (Exception ex)
        {
            if (_main.Session == _session)
            {
                await _main.Dialogs.AskAsync("Couldn't update the installer", ex.Message, "OK");
            }
        }
    }

    /// <summary>The package of the last build, to test the next version's upgrade from. Null when it's gone or another build replaced it.</summary>
    private static string? PreviousBuild(string output, Guid? build)
    {
        if (build is null || string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        try
        {
            var previous = PreviousPackage.Read(output);
            return previous.BuildId is { } id && id != build ? null : previous.Folder;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    [RelayCommand]
    private async Task AddInstaller()
    {
        if (_main.IsHeldUpByBuild())
        {
            return;
        }

        var path = await _main.Dialogs.OpenFileAsync("Choose an installer", FileTypes.Installers, FileTypes.AllFiles);
        if (path is null || _main.Session != _session)
        {
            return;
        }

        try
        {
            var analysis = await Task.Run(() => InstallerAnalyzer.Analyze(path));
            if (_main.Session != _session || _main.IsHeldUpByBuild())
            {
                return;
            }

            var file = ProjectFactory.AddInstaller(Project, path, analysis, populateMetadata: true);
            _main.RefreshPagesAfterBulkChange();
            var nextInstaller = _main.NavItems.Select(n => n.Page).OfType<InstallerPageViewModel>().FirstOrDefault()
                ?? _main.NavItems.Select(n => n.Page).OfType<InstallerHubViewModel>().FirstOrDefault()?.Installer;
            nextInstaller?.StartChecks();
            _main.ShowToast(analysis.Framework == InstallerFramework.Generic ? $"Added {file.FileName}." : $"Recognised {analysis.FrameworkDisplayName}.");
        }
        catch (Exception ex)
        {
            await _main.Dialogs.AskAsync("Couldn't read the installer", $"{Path.GetFileName(path)}: {ex.Message}", "OK");
        }
    }

    public bool InstallerFileExists => Installer is { } f && File.Exists(Project.ResolvePath(f.SourcePath));

    // ------------------------------------------------------------------ lifecycle

    public override void OnShown()
    {
        Refresh();
        CheckWingetOnce();
        ScanOptionsOnce();
        FindDetailsOnce();
    }

    /// <summary>Starts the look-ups the page makes on its own, without showing it, so they're done by the time anyone looks.</summary>
    public void StartChecks()
    {
        CheckWingetOnce();
        ScanOptionsOnce();
        FindDetailsOnce();
    }

    public override void OnProjectChanged() => Refresh();

    private void Refresh()
    {
        DropOldVersionCheck();
        foreach (var name in new[]
        {
            nameof(Installer), nameof(Analysis), nameof(HasInstaller), nameof(SupportsUpdate), nameof(IsEmpty), nameof(FileName), nameof(FileDetail),
            nameof(Framework), nameof(KnownApp), nameof(CanCheckVersion),
            nameof(HasKnownApp), nameof(Evidence), nameof(HasEvidence), nameof(ShowsEvidence), nameof(Notes), nameof(HasNotes), nameof(IsAlwaysSilent),
            nameof(NeedsSwitches), nameof(AlwaysSilentText), nameof(HasInstallStep), nameof(LacksInstallStep), nameof(InstallArguments),
            nameof(HasUninstallStep), nameof(UninstallUsesMsi), nameof(UninstallTakesSwitches), nameof(UninstallName),
            nameof(UninstallArguments), nameof(UninstallHelp), nameof(InstallerFileExists),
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
public sealed class SwitchCandidateViewModel(SwitchCandidate candidate, bool isInUse)
{
    public SwitchCandidate Candidate { get; } = candidate;

    public string Install => string.IsNullOrWhiteSpace(Candidate.Install) ? "No switches" : Candidate.Install;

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

    public string ShortSourceText => Candidate.Source switch
    {
        SwitchSource.Tested => "Tested",
        SwitchSource.KnownApp => "Known app",
        SwitchSource.Framework => "Installer type",
        SwitchSource.Winget => "winget",
        SwitchSource.InstallerHelp => "Installer's help",
        SwitchSource.PackedHelp => "Usage text",
        SwitchSource.InstallerText => "Installer text",
        _ => "Common",
    };

    public string ToolTipText
    {
        get
        {
            var parts = new List<string>();
            if (HasReason)
            {
                parts.Add(Reason);
            }

            if (HasUninstall)
            {
                parts.Add(UninstallText);
            }

            return parts.Count > 0 ? string.Join(Environment.NewLine, parts) : SourceText;
        }
    }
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

    public bool IsNothing => State == SourceState.Nothing;

    public string Icon => State switch
    {
        SourceState.Found => "circle-check",
        SourceState.Busy => "loader-circle",
        SourceState.Problem => "triangle-alert",
        SourceState.NotChecked => "circle-dot",
        _ => "circle-minus",
    };

    /// <summary>The installer's help text, when it's shown.</summary>
    public string HelpText { get; set; } = string.Empty;

    public bool HasHelpText => HelpText.Length > 0;
}
