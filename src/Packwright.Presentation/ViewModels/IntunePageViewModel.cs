using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.App.ViewModels;

/// <summary>The Win32 app as it appears in Intune and the Company Portal.</summary>
public sealed partial class IntunePageViewModel : PageViewModel
{
    private readonly MainWindowViewModel _main;
    private readonly ProjectSession _session;
    private readonly InstallerPageViewModel? _installer;
    private bool _disposed;

    public IntunePageViewModel(MainWindowViewModel main, ProjectSession session, AppIconViewModel appIcon, InstallerPageViewModel? installer = null)
    {
        _main = main;
        _session = session;
        AppIcon = appIcon;
        _installer = installer;
        Signing = session.Project.RemediationOnly ? new SigningViewModel(main, session) : null;
        Intune.PropertyChanged += OnIntunePropertyChanged;
        Intune.ReturnCodes.CollectionChanged += OnReturnCodesCollectionChanged;
        Project.App.PropertyChanged += OnAppPropertyChanged;
        _session.PropertyChanged += OnSessionPropertyChanged;
        if (_installer is not null)
        {
            _installer.PropertyChanged += OnInstallerPropertyChanged;
        }

        _main.RemediationsPage.PropertyChanged += OnRemediationsPagePropertyChanged;
        SyncInlineFieldsFromModel();
        IsCatalogueDetailsExpanded = HasCatalogueDetails;
        IsRuntimeOverridesExpanded = HasRuntimeOverrides;
    }

    public override void Dispose()
    {
        _disposed = true;
        Intune.PropertyChanged -= OnIntunePropertyChanged;
        Intune.ReturnCodes.CollectionChanged -= OnReturnCodesCollectionChanged;
        Project.App.PropertyChanged -= OnAppPropertyChanged;
        _session.PropertyChanged -= OnSessionPropertyChanged;
        _main.RemediationsPage.PropertyChanged -= OnRemediationsPagePropertyChanged;
        if (_installer is not null)
        {
            _installer.PropertyChanged -= OnInstallerPropertyChanged;
        }
    }

    private void OnRemediationsPagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RemediationsPageViewModel.IsPublishingFromList))
        {
            RaiseRemediationPublishing();
        }
    }

    private void OnInstallerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(InstallerPageViewModel.IsCheckingInstaller))
        {
            OnPropertyChanged(nameof(IsCheckingInstaller));
            SyncInlineFieldsFromModel();
            RefreshRemoval(readTest: false);
        }
    }

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ProjectSession.Workflow) or nameof(ProjectSession.ErrorCount))
        {
            RefreshExportState();
            Signing?.Refresh();
        }
    }

    /// <summary>Signing the exported scripts, for a remediation on its own. A package has these choices under Build &amp; test.</summary>
    public SigningViewModel? Signing { get; }

    private void OnReturnCodesCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(ReturnCodesSummary));
    }

    private void OnIntunePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(IntuneSettings.InstallCommandOverride):
            case nameof(IntuneSettings.UninstallCommandOverride):
            case nameof(IntuneSettings.DeployMode):
                OnPropertyChanged(nameof(InstallCommand));
                OnPropertyChanged(nameof(UninstallCommand));
                OnPropertyChanged(nameof(RuntimeOverridesSummary));
                OnPropertyChanged(nameof(HasRuntimeOverrides));
                if (e.PropertyName == nameof(IntuneSettings.DeployMode))
                {
                    OnPropertyChanged(nameof(SelectedDeployMode));
                }

                break;
            case nameof(IntuneSettings.InstallExperience):
                OnPropertyChanged(nameof(SelectedInstallExperience));
                OnPropertyChanged(nameof(HasRemovalConflict));
                OnPropertyChanged(nameof(ShowConflictWarning));
                break;
            case nameof(IntuneSettings.RestartBehavior):
                OnPropertyChanged(nameof(SelectedRestartBehavior));
                OnPropertyChanged(nameof(RuntimeOverridesSummary));
                OnPropertyChanged(nameof(HasRuntimeOverrides));
                break;
            case nameof(IntuneSettings.MaxRuntimeMinutes):
                OnPropertyChanged(nameof(MaxRuntime));
                break;
            case nameof(IntuneSettings.Categories):
            case nameof(IntuneSettings.InformationUrl):
            case nameof(IntuneSettings.PrivacyUrl):
            case nameof(IntuneSettings.Developer):
            case nameof(IntuneSettings.Owner):
            case nameof(IntuneSettings.ScopeTags):
            case nameof(IntuneSettings.Notes):
                OnPropertyChanged(nameof(CatalogueDetailsSummary));
                OnPropertyChanged(nameof(HasCatalogueDetails));
                break;
            case nameof(IntuneSettings.RemovalScope):
            case nameof(IntuneSettings.RestartIntuneAfterRemoval):
                RefreshRemoval(readTest: false);
                break;
        }
    }

    private void OnAppPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppInfo.Name) or nameof(AppInfo.Vendor) or nameof(AppInfo.Version) or nameof(AppInfo.Description))
        {
            OnPropertyChanged(nameof(IntuneName));
            OnPropertyChanged(nameof(IntunePublisher));
            OnPropertyChanged(nameof(IntuneVersion));
            OnPropertyChanged(nameof(IntuneDescription));
            OnPropertyChanged(nameof(HasIntuneDescription));
            if (e.PropertyName is nameof(AppInfo.Name) or nameof(AppInfo.Vendor))
            {
                RefreshRemoval(readTest: false);
            }
        }
    }

    public bool IsRemediationOnly => Project.RemediationOnly;

    public override string Title => IsRemediationOnly ? "Removal remediation" : "Intune";

    public override string Subtitle => IsRemediationOnly
        ? "Create Detect.ps1 and Remediate.ps1 to find and remove an app across devices."
        : "How the app appears in Intune and the Company Portal, and how Intune runs it.";

    public override string Icon => IsRemediationOnly ? "shield-check" : "cloud-upload";

    public IntuneSettings Intune => _session.Project.Intune;

    public PackageProject Project => _session.Project;

    public AppIconViewModel AppIcon { get; }

    public ObservableCollection<ReturnCodeEntry> ReturnCodes => Intune.ReturnCodes;

    /// <summary>The app's name in Intune and the Company Portal: its name alone, as the publisher has its own field.</summary>
    public string IntuneName => IntuneArtifacts.DisplayName(Project) is { Length: > 0 } name ? name : "Not set";

    public string IntunePublisher => IntuneArtifacts.Publisher(Project) is { Length: > 0 } publisher ? publisher : "Not set";

    public string IntuneVersion => Project.App.Version.Trim() is { Length: > 0 } version ? version : "Not set";

    public string IntuneDescription => Project.App.Description.Trim();

    public bool HasIntuneDescription => IntuneDescription.Length > 0;

    public static string ReturnCodeTypeLabel(string? type) => (type ?? string.Empty).Trim() switch
    {
        "success" => "Success",
        "softReboot" => "Soft reboot",
        "hardReboot" => "Hard reboot",
        "retry" => "Retry",
        "failed" => "Failed",
        var other => other,
    };

    public string InstallCommand => IntuneArtifacts.InstallCommand(Project);

    public string UninstallCommand => IntuneArtifacts.UninstallCommand(Project);

    public bool HasCatalogueDetails =>
        !string.IsNullOrWhiteSpace(Intune.Categories)
        || !string.IsNullOrWhiteSpace(Intune.InformationUrl)
        || !string.IsNullOrWhiteSpace(Intune.PrivacyUrl)
        || !string.IsNullOrWhiteSpace(Intune.Developer)
        || !string.IsNullOrWhiteSpace(Intune.Owner)
        || !string.IsNullOrWhiteSpace(Intune.ScopeTags)
        || !string.IsNullOrWhiteSpace(Intune.Notes);

    [ObservableProperty] public partial bool IsCatalogueDetailsExpanded { get; set; }

    public string CatalogueDetailsSummary
    {
        get
        {
            var count = new[] { Intune.Categories, Intune.InformationUrl, Intune.PrivacyUrl, Intune.Developer, Intune.Owner, Intune.ScopeTags, Intune.Notes }
                .Count(v => !string.IsNullOrWhiteSpace(v));
            return count == 0 ? "Catalogue details · Optional" : count == 1 ? "Catalogue details · 1 field set" : $"Catalogue details · {count} fields set";
        }
    }

    public bool HasRuntimeOverrides =>
        !string.IsNullOrWhiteSpace(Intune.DeployMode)
        || !string.Equals(Intune.RestartBehavior, "basedOnReturnCode", StringComparison.OrdinalIgnoreCase)
        || !string.IsNullOrWhiteSpace(Intune.InstallCommandOverride)
        || !string.IsNullOrWhiteSpace(Intune.UninstallCommandOverride);

    [ObservableProperty] public partial bool IsRuntimeOverridesExpanded { get; set; }

    public string RuntimeOverridesSummary
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Intune.DeployMode))
            {
                parts.Add(Intune.DeployMode);
            }

            if (!string.Equals(Intune.RestartBehavior, "basedOnReturnCode", StringComparison.OrdinalIgnoreCase))
            {
                parts.Add($"Restart: {Intune.RestartBehavior}");
            }

            if (!string.IsNullOrWhiteSpace(Intune.InstallCommandOverride) || !string.IsNullOrWhiteSpace(Intune.UninstallCommandOverride))
            {
                parts.Add("Custom command");
            }

            return parts.Count == 0 ? "Dialogs, restarts & command overrides · Defaults" : $"Dialogs, restarts & command overrides · {string.Join(", ", parts)}";
        }
    }

    public string ReturnCodesSummary => ReturnCodes.Count == 1 ? "Return codes · 1 code" : $"Return codes · {ReturnCodes.Count} codes";

    public IReadOnlyList<ChoiceItem> InstallExperiences { get; } =
    [
        new("system", "System (all users)"),
        new("user", "Signed-in user"),
    ];

    public ChoiceItem SelectedInstallExperience
    {
        get => InstallExperiences.FirstOrDefault(c => string.Equals(c.Value, Intune.InstallExperience, StringComparison.OrdinalIgnoreCase)) ?? InstallExperiences[0];
        set
        {
            if (value is not null && !string.Equals(Intune.InstallExperience, value.Value, StringComparison.OrdinalIgnoreCase))
            {
                Intune.InstallExperience = value.Value;
                Project.App.RequireAdmin = string.Equals(value.Value, "system", StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    public IReadOnlyList<ChoiceItem> RestartBehaviors { get; } =
    [
        new("basedOnReturnCode", "Restart based on the return code"),
        new("allow", "Intune may restart the device"),
        new("suppress", "Never restart"),
        new("force", "Always restart"),
    ];

    public ChoiceItem SelectedRestartBehavior
    {
        get => RestartBehaviors.FirstOrDefault(c => string.Equals(c.Value, Intune.RestartBehavior, StringComparison.OrdinalIgnoreCase)) ?? RestartBehaviors[0];
        set
        {
            if (value is not null && !string.Equals(Intune.RestartBehavior, value.Value, StringComparison.OrdinalIgnoreCase))
            {
                Intune.RestartBehavior = value.Value;
            }
        }
    }

    public IReadOnlyList<ChoiceItem> DeployModes { get; } =
    [
        new(string.Empty, "Toolkit decides (Auto)"),
        new("Interactive", "Interactive"),
        new("NonInteractive", "Non-interactive"),
        new("Silent", "Silent"),
    ];

    public ChoiceItem SelectedDeployMode
    {
        get
        {
            var mode = string.Equals(Intune.DeployMode, "Auto", StringComparison.OrdinalIgnoreCase) ? string.Empty : Intune.DeployMode;
            return DeployModes.FirstOrDefault(c => string.Equals(c.Value, mode, StringComparison.OrdinalIgnoreCase)) ?? DeployModes[0];
        }
        set
        {
            if (value is not null && !string.Equals(Intune.DeployMode, value.Value, StringComparison.OrdinalIgnoreCase))
            {
                Intune.DeployMode = value.Value;
            }
        }
    }

    public double MaxRuntime
    {
        get => Intune.MaxRuntimeMinutes;
        set
        {
            var wasNaN = double.IsNaN(value);
            var minutes = wasNaN ? 60 : (int)Math.Clamp(Math.Round(value), 1, 1440);
            if (Intune.MaxRuntimeMinutes == minutes)
            {
                if (wasNaN)
                {
                    OnPropertyChanged();
                }

                return;
            }

            Intune.MaxRuntimeMinutes = minutes;
        }
    }

    // ------------------------------------------------------------------ removal remediation

    private TestReport? _latestTest;
    private RemovalPlan? _removal;
    private bool _syncingInline;
    private string _removalDisplayName = string.Empty;
    private string _removalProductCode = string.Empty;
    private string _removalUninstallArgs = string.Empty;
    private string _removalProcesses = string.Empty;
    private string _exportedFingerprint = string.Empty;

    private RemovalPlan Removal => _removal ??= RemovalPlan.For(Project, _latestTest);

    public bool RemovesUserCopies
    {
        get => Intune.RemovalScope == RemovalScope.InstalledByUsers;
        set
        {
            if (value)
            {
                SetRemovalScope(RemovalScope.InstalledByUsers);
            }
        }
    }

    public bool RemovesEveryCopy
    {
        get => Intune.RemovalScope == RemovalScope.Everywhere;
        set
        {
            if (value)
            {
                SetRemovalScope(RemovalScope.Everywhere);
            }
        }
    }

    public bool RemovalCanFind => Removal.CanFind;

    public string RemovalCantFindText => IsRemediationOnly
        ? "Add an Installed apps name, MSI product code or MSIX package name so the remediation can find the app."
        : RemovalPlan.CantFindMessage;

    public string RemovalStatusMissingLabel => IsRemediationOnly ? "Needs matching rule" : "Needs detection";

    public string RemediationScopeHeading => IsRemediationOnly ? "Which copies to remove" : "Removal remediation";

    public string RemediationScopeHelp => IsRemediationOnly
        ? "Detect.ps1 and Remediate.ps1 find and uninstall all matching versions, including older and newer releases."
        : "Every build creates Detect.ps1 and Remediate.ps1 for all matching versions, including older and newer releases. You can also export them on their own.";

    public IReadOnlyList<string> RemovalSummary => Removal.Summary();

    /// <summary>Where the cleanup comes from: the latest full lifecycle test, or a nudge to run one.</summary>
    public string RemovalTestText
    {
        get
        {
            if (IsRemediationOnly)
            {
                var leftOutOnly = Removal.LeftOut.Count;
                var baseText = HasReadInstaller
                    ? "Need extra matching rules or leftover cleanup? Add them under Uninstall & cleanup, or convert to a full package from the menu (…) to discover leftovers in Windows Sandbox."
                    : "Need extra matching rules, wildcards or leftover cleanup (folders, registry keys, services or tasks)?";
                return leftOutOnly == 0
                    ? baseText
                    : baseText + (leftOutOnly == 1
                        ? " 1 cleanup item uses a toolkit variable a remediation can't, so it's left out."
                        : $" {leftOutOnly} cleanup items use toolkit variables a remediation can't, so they're left out.");
            }

            var text = Removal.Test is { } test && (test.Finished ?? test.Started) is { } when
                ? $"The cleanup includes what the full lifecycle test on {when.ToLocalTime():d MMM} found."
                : "Run the full lifecycle test on Build & test, then build again, to add what the uninstall leaves behind.";
            var leftOut = Removal.LeftOut.Count;
            return leftOut == 0
                ? text
                : text + (leftOut == 1
                    ? " 1 cleanup item uses a toolkit variable a remediation can't, so it's left out."
                    : $" {leftOut} cleanup items use toolkit variables a remediation can't, so they're left out.");
        }
    }

    public bool HasUntestedRemediation => Removal.Test is null;

    public bool ShowSandboxTestCta => !IsRemediationOnly && HasUntestedRemediation;

    public bool ShowCleanupLink => IsRemediationOnly;

    /// <summary>The remediation would also remove what this package installs.</summary>
    public bool HasRemovalConflict => RemovesEveryCopy || string.Equals(Intune.InstallExperience, "user", StringComparison.OrdinalIgnoreCase);

    public bool ShowConflictWarning => IsRemediationOnly ? RemovesEveryCopy : HasRemovalConflict;

    public string ConflictWarningText => IsRemediationOnly
        ? "Removes copies installed by Intune too. Avoid assigning this remediation to devices that still need the app."
        : "This scope includes copies installed by this package. Avoid assigning the remediation to devices that still need the app.";

    public bool ShowImeRestartConflictWarning => RemovesEveryCopy && Intune.RestartIntuneAfterRemoval;

    public string ImeRestartConflictWarningText =>
        "Triggering an Intune check-in is intended for 'User profiles only' removals so a Required app reinstalls. With 'Every copy', the remediation removes Intune-managed copies too.";

    // ------------------------------------------------------------------ remediation-only inline editor

    private Step? PrimaryUninstallStep =>
        Project.Uninstall.Main.FirstOrDefault(s => s.Enabled && s.Type == "uninstall-app")
        ?? Project.Uninstall.Main.FirstOrDefault(s => s.Type == "uninstall-app");

    private Step? PrimaryMsiUninstallStep =>
        Project.Uninstall.Main.FirstOrDefault(s => s.Enabled && s.Type == "msi" && s.Get("Action") == "Uninstall");

    internal Step? PrimaryInlineStep => PrimaryUninstallStep ?? PrimaryMsiUninstallStep;

    public string RemovalDisplayName
    {
        get => _removalDisplayName;
        set
        {
            var next = value ?? string.Empty;
            if (SetProperty(ref _removalDisplayName, next))
            {
                UpdatePrimaryUninstallStep(step => step.Set("Name", next));
            }
        }
    }

    public string RemovalProductCode
    {
        get => _removalProductCode;
        set
        {
            var next = value ?? string.Empty;
            if (SetProperty(ref _removalProductCode, next))
            {
                if (PrimaryUninstallStep is null && PrimaryMsiUninstallStep is { } msiStep)
                {
                    if (Ps.SplitCsv(next).Count() > 1)
                    {
                        UpdatePrimaryUninstallStep(step => step.Set("ProductCode", next));
                    }
                    else
                    {
                        _syncingInline = true;
                        try
                        {
                            msiStep.Set("ProductCode", next);
                            if (!msiStep.Has("ProductCode") && !msiStep.Has("FilePath"))
                            {
                                Project.Uninstall.Main.Remove(msiStep);
                                _main.ReloadFlowPage(DeploymentType.Uninstall);
                            }

                            RefreshRemoval(readTest: false);
                            _main.RefreshSession(force: true);
                        }
                        finally
                        {
                            _syncingInline = false;
                        }
                    }
                }
                else
                {
                    UpdatePrimaryUninstallStep(step => step.Set("ProductCode", next));
                }
            }
        }
    }

    public string RemovalUninstallArgs
    {
        get => _removalUninstallArgs;
        set
        {
            var next = value ?? string.Empty;
            if (SetProperty(ref _removalUninstallArgs, next))
            {
                UpdatePrimaryUninstallStep(step => step.Set("ArgumentList", next));
            }
        }
    }

    public string RemovalExclusions
    {
        get => Project.Experience.RemovalExclusions ?? "";
        set
        {
            Project.Experience.RemovalExclusions = string.IsNullOrWhiteSpace(value) ? null : value;
            RefreshRemoval(readTest: false);
        }
    }

    public string EffectiveProcesses => "Names used by the removal script (including catalogue defaults): "
        + (Removal.Processes.Count == 0 ? "none" : string.Join(", ", Removal.Processes))
        + ". It can also close programs in the app folder. Exclusions apply to both, and only during remediation.";

    public string RemovalProcesses
    {
        get => _removalProcesses;
        set
        {
            var next = value ?? string.Empty;
            if (SetProperty(ref _removalProcesses, next))
            {
                _syncingInline = true;
                try
                {
                    var parsed = next
                        .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .ToList();
                    var current = Project.Experience.ProcessesToClose.Select(p => p.Name).ToList();
                    if (!parsed.SequenceEqual(current, StringComparer.Ordinal))
                    {
                        Project.Experience.ProcessesToClose.Clear();
                        foreach (var name in parsed)
                        {
                            Project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = name });
                        }
                    }

                    RefreshRemoval(readTest: false);
                    _main.RefreshSession(force: true);
                }
                finally
                {
                    _syncingInline = false;
                }
            }
        }
    }

    public string ReadInstallerName => InstallerSwitches.MainInstaller(Project)?.FileName ?? string.Empty;

    public string ReadInstallerDetail => InstallerSwitches.MainInstaller(Project)?.Analysis is { } a
        ? (string.IsNullOrWhiteSpace(a.FrameworkDisplayName) ? a.Kind.ToString() : a.FrameworkDisplayName)
        : string.Empty;

    public bool HasReadInstaller => ReadInstallerName.Length > 0;

    public bool HasReadInstallerDetail => ReadInstallerDetail.Length > 0;

    public string AppCardHeading => HasReadInstaller ? "Installer & matching" : "App to remove";

    public string AppCardHelp => HasReadInstaller
        ? "Packwright read these details from the installer without running it. Edit any field below if needed."
        : "Choose or drop an installer to fill this in automatically, or enter what the app shows in Windows Installed apps.";

    public string ReadInstallerButtonLabel => HasReadInstaller ? "Change installer…" : "Choose installer…";

    public bool IsCheckingInstaller => _installer?.IsCheckingInstaller == true;

    [RelayCommand]
    private void SkipInstallerChecks() => _installer?.StopChecks();

    [ObservableProperty] public partial bool IsReadingInstaller { get; set; }

    partial void OnIsReadingInstallerChanged(bool value)
    {
        ReadInstallerCommand.NotifyCanExecuteChanged();
        ExportRemediationCommand.NotifyCanExecuteChanged();
    }

    private void UpdatePrimaryUninstallStep(Action<Step> edit)
    {
        _syncingInline = true;
        try
        {
            var step = PrimaryUninstallStep;
            var anyValue = !string.IsNullOrWhiteSpace(_removalDisplayName)
                || !string.IsNullOrWhiteSpace(_removalProductCode)
                || !string.IsNullOrWhiteSpace(_removalUninstallArgs);
            if (step is null)
            {
                if (anyValue)
                {
                    if (PrimaryMsiUninstallStep is { } msiStep)
                    {
                        Project.Uninstall.Main.Remove(msiStep);
                    }

                    step = StepCatalog.Create("uninstall-app");
                    step.Set("Name", _removalDisplayName);
                    step.Set("ProductCode", _removalProductCode);
                    step.Set("ArgumentList", _removalUninstallArgs);
                    Project.Uninstall.Main.Insert(0, step);
                    _main.ReloadFlowPage(DeploymentType.Uninstall);
                }
            }
            else
            {
                edit(step);
                if (!step.Has("Name") && !step.Has("ProductCode") && !step.Has("FilterScript") && !step.Has("ArgumentList"))
                {
                    Project.Uninstall.Main.Remove(step);
                    _main.ReloadFlowPage(DeploymentType.Uninstall);
                }
            }

            RefreshRemoval(readTest: false);
            _main.RefreshSession(force: true);
        }
        finally
        {
            _syncingInline = false;
        }
    }

    private void SyncInlineFieldsFromModel()
    {
        if (_syncingInline)
        {
            return;
        }

        var step = PrimaryUninstallStep;
        var displayName = step?.Get("Name") ?? string.Empty;
        var productCode = step is not null ? step.Get("ProductCode") : PrimaryMsiUninstallStep?.Get("ProductCode") ?? string.Empty;
        var args = step?.Get("ArgumentList") ?? string.Empty;
        var processes = string.Join(", ", Project.Experience.ProcessesToClose.Select(p => p.Name).Where(n => !string.IsNullOrWhiteSpace(n)));

        SetProperty(ref _removalDisplayName, displayName, nameof(RemovalDisplayName));
        SetProperty(ref _removalProductCode, productCode, nameof(RemovalProductCode));
        SetProperty(ref _removalUninstallArgs, args, nameof(RemovalUninstallArgs));
        SetProperty(ref _removalProcesses, processes, nameof(RemovalProcesses));
        OnPropertyChanged(nameof(ReadInstallerName));
        OnPropertyChanged(nameof(ReadInstallerDetail));
        OnPropertyChanged(nameof(HasReadInstaller));
        OnPropertyChanged(nameof(HasReadInstallerDetail));
        OnPropertyChanged(nameof(AppCardHeading));
        OnPropertyChanged(nameof(AppCardHelp));
        OnPropertyChanged(nameof(ReadInstallerButtonLabel));
    }

    private bool CanReadInstaller() => !IsReadingInstaller && !IsExportingRemediation && !IsPublishingRemediation;

    [RelayCommand(CanExecute = nameof(CanReadInstaller))]
    private async Task ReadInstaller()
    {
        var path = await _main.Dialogs.OpenFileAsync("Choose an installer to inspect", FileTypes.Installers, FileTypes.AllFiles);
        if (path is null || _disposed || !_main.IsActiveSession(_session))
        {
            return;
        }

        await ReadInstallerFromPathAsync(path);
    }

    public async Task ReadInstallerFromPathAsync(string path)
    {
        if (IsReadingInstaller || _disposed || !_main.IsActiveSession(_session))
        {
            return;
        }

        IsReadingInstaller = true;
        try
        {
            var analysis = await Task.Run(() => InstallerAnalyzer.Analyze(path));
            if (_disposed || !_main.IsActiveSession(_session))
            {
                return;
            }

            _installer?.StopChecks();
            if (IsRemediationOnly)
            {
                Project.Repair.Main.Clear();
            }

            ProjectFactory.PopulateRemovalFromInstaller(Project, path, analysis);
            SyncInlineFieldsFromModel();
            _main.ReloadFlowPage(DeploymentType.Uninstall);
            RefreshRemoval(readTest: false);
            _main.RefreshSession(force: true);
            _installer?.StartChecks();
            _main.ShowToast($"Read removal details from {Path.GetFileName(path)}.");
        }
        catch (Exception ex)
        {
            await _main.Dialogs.AskAsync("Couldn't read the installer", $"{Path.GetFileName(path)}: {ex.Message}", "OK");
        }
        finally
        {
            IsReadingInstaller = false;
        }
    }

    [RelayCommand]
    private void ClearReadInstaller()
    {
        if (Project.Files.Count == 0 || IsReadingInstaller || IsExportingRemediation || IsPublishingRemediation)
        {
            return;
        }

        _installer?.StopChecks();
        Project.Files.Clear();
        if (IsRemediationOnly)
        {
            Project.App.InstallerIcon = null;
            Project.Detection.Rules.Clear();
            Project.Install.Main.Clear();
            Project.Repair.Main.Clear();
            for (var i = Project.Uninstall.Main.Count - 1; i >= 0; i--)
            {
                if (Project.Uninstall.Main[i].Type is "uninstall-app" or "msi" or "msix-remove")
                {
                    Project.Uninstall.Main.RemoveAt(i);
                }
            }

            _main.ReloadFlowPage(DeploymentType.Uninstall);
        }

        SyncInlineFieldsFromModel();
        RefreshRemoval(readTest: false);
        _main.RefreshSession(force: true);
    }

    // ------------------------------------------------------------------ standalone remediation export

    [ObservableProperty] public partial string ExportedRemediationPath { get; private set; } = string.Empty;

    [ObservableProperty] public partial string ExportError { get; private set; } = string.Empty;

    [ObservableProperty] public partial bool IsExportingRemediation { get; set; }

    public bool HasExportedRemediation => ExportedRemediationPath.Length > 0 && RemovalRemediation.HasExistingFiles(ExportedRemediationPath);

    public bool ExportedMatchesCurrent => HasExportedRemediation && _exportedFingerprint == ProjectFingerprint.Compute(Project, string.Empty);

    public bool ExportedOutOfDate => HasExportedRemediation && !ExportedMatchesCurrent;

    public bool HasExportError => ExportError.Length > 0;

    public string RemediationPublishCommandText => Packwright.Core.Packaging.IntunePublisher.RemediationCommandText(Project);

    /// <summary>Says whether the exported scripts are signed, once signing is on. A remediation on its own shows its choices instead.</summary>
    public string ExportSigningText => IsRemediationOnly || !Project.Signing.Enabled ? string.Empty
        : Project.Signing.Remediation ? "Signs Detect.ps1 and Remediate.ps1 with the certificate chosen under Build & test → Script signing."
        : "These scripts aren't signed. Choose Removal remediation under Build & test → Script signing to sign them too.";

    public bool HasExportSigningText => ExportSigningText.Length > 0;

    public bool UsesRemediationsFolder => _main.Settings.RemediationsRoot is not null;

    public string ExportHelpText => UsesRemediationsFolder
        ? "Writes Detect.ps1, Remediate.ps1, Publish-Remediation.ps1 and README.txt to your Remediations folder without needing PSAppDeployToolkit or a package build."
        : "Writes Detect.ps1, Remediate.ps1, Publish-Remediation.ps1 and README.txt without needing PSAppDeployToolkit or a package build.";

    public string ExportButtonLabel => HasExportedRemediation
        ? (UsesRemediationsFolder ? "Export scripts again" : "Export scripts again…")
        : (UsesRemediationsFolder ? "Export scripts" : "Export scripts…");

    public bool CanExportRemediation => !IsExportingRemediation && !IsPublishingRemediation && !IsReadingInstaller && !IsCheckingInstaller && RemovalCanFind
        && (!IsRemediationOnly || (!string.IsNullOrWhiteSpace(Project.App.Name) && _session.ErrorCount == 0));

    internal void NotifyRemediationsFolderChanged()
    {
        OnPropertyChanged(nameof(UsesRemediationsFolder));
        OnPropertyChanged(nameof(ExportHelpText));
        OnPropertyChanged(nameof(ExportButtonLabel));
        ExportRemediationToFolderCommand.NotifyCanExecuteChanged();
    }

    partial void OnExportedRemediationPathChanged(string value) => RefreshExportState();

    partial void OnExportErrorChanged(string value) => OnPropertyChanged(nameof(HasExportError));

    partial void OnIsExportingRemediationChanged(bool value)
    {
        ReadInstallerCommand.NotifyCanExecuteChanged();
        RefreshExportState();
    }

    private void RefreshExportState(bool raisePublishing = true)
    {
        OnPropertyChanged(nameof(HasExportedRemediation));
        OnPropertyChanged(nameof(ExportedMatchesCurrent));
        OnPropertyChanged(nameof(ExportedOutOfDate));
        OnPropertyChanged(nameof(UsesRemediationsFolder));
        OnPropertyChanged(nameof(ExportHelpText));
        OnPropertyChanged(nameof(ExportButtonLabel));
        OnPropertyChanged(nameof(ExportSigningText));
        OnPropertyChanged(nameof(HasExportSigningText));
        OnPropertyChanged(nameof(CanExportRemediation));
        ExportRemediationCommand.NotifyCanExecuteChanged();
        ExportRemediationToFolderCommand.NotifyCanExecuteChanged();
        OpenExportedRemediationCommand.NotifyCanExecuteChanged();
        CopyRemediationPublishCommand.NotifyCanExecuteChanged();
        if (raisePublishing)
        {
            RaiseRemediationPublishing();
        }
    }

    [RelayCommand(CanExecute = nameof(CanExportRemediation))]
    private Task ExportRemediation() => ExportRemediationAsync(askForFolder: _main.Settings.RemediationsRoot is null);

    [RelayCommand(CanExecute = nameof(CanExportRemediation))]
    private Task ExportRemediationToFolder() => ExportRemediationAsync(askForFolder: true);

    private async Task ExportRemediationAsync(bool askForFolder)
    {
        _main.RefreshSession(force: true);
        RefreshRemoval(readTest: true);
        if (!CanExportRemediation || _disposed || !_main.IsActiveSession(_session))
        {
            return;
        }

        // Exporting again replaces the scripts and the record of publishing them.
        ImportManualRemediationResult(HasExportedRemediation ? ExportedRemediationPath : null);
        string? folder;
        if (askForFolder)
        {
            folder = await _main.Dialogs.PickFolderAsync("Choose where to export the removal remediation");
            if (string.IsNullOrWhiteSpace(folder) || _disposed || !_main.IsActiveSession(_session))
            {
                return;
            }
        }
        else
        {
            var root = _main.Settings.RemediationsRoot!;
            if (root.Contains('\0') || !Path.IsPathFullyQualified(root))
            {
                ExportError = "Enter a full path for the Remediations folder in Settings, or use Export to another folder…";
                return;
            }

            try
            {
                folder = RemediationLibrary.FolderFor(Path.GetFullPath(root), RemovalPlan.For(Project, _latestTest), _session.FilePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
            {
                ExportError = ex.Message;
                return;
            }
        }

        if (askForFolder
            && RemovalRemediation.HasExistingFiles(folder)
            && !string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)),
                Path.TrimEndingDirectorySeparator(ExportedRemediationPath),
                StringComparison.OrdinalIgnoreCase))
        {
            var answer = await _main.Dialogs.AskAsync("Replace existing remediation files?",
                $"This folder already contains remediation scripts. Exporting here replaces Detect.ps1, Remediate.ps1, Publish-Remediation.ps1 and README.txt.\n\n{folder}",
                "Replace", "Cancel");
            if (answer != 0 || _disposed || !_main.IsActiveSession(_session))
            {
                return;
            }
        }

        // Capture any manual publish result sitting in the target folder before replacing its scripts.
        if (Directory.Exists(folder)
            && (string.IsNullOrEmpty(ExportedRemediationPath)
                || !string.Equals(
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)),
                    Path.TrimEndingDirectorySeparator(ExportedRemediationPath),
                    StringComparison.OrdinalIgnoreCase)))
        {
            ImportManualRemediationResult(folder);
        }

        var snapshot = ProjectSerializer.Snapshot(Project);
        var test = _latestTest;
        string? exported = null;
        IsExportingRemediation = true;
        ExportError = string.Empty;
        try
        {
            exported = await Task.Run(() => RemovalRemediation.Export(folder, snapshot, test, _main.Signer));
            if (_disposed || !_main.IsActiveSession(_session))
            {
                return;
            }

            _exportedFingerprint = ProjectFingerprint.Compute(snapshot, string.Empty);
            ExportedRemediationPath = exported;
            RefreshExportState();
            var folderLabel = Path.GetFileName(Path.TrimEndingDirectorySeparator(exported));
            _main.ShowToast($"Exported removal remediation to {(folderLabel.Length > 0 ? folderLabel : exported)}.");
        }
        catch (Exception ex)
        {
            ExportError = ex.Message;
            return;
        }
        finally
        {
            IsExportingRemediation = false;
        }

        if (exported is not null && !_disposed && _main.IsActiveSession(_session))
        {
            await AfterRemediationWrittenAsync(exported);
        }
    }

    [RelayCommand(CanExecute = nameof(HasExportedRemediation))]
    private void OpenExportedRemediation()
    {
        if (HasExportedRemediation)
        {
            Shell.OpenFolder(ExportedRemediationPath);
        }
        else
        {
            RefreshExportState();
            _main.ShowToast("The exported remediation files were moved or deleted. Export again to recreate them.");
        }
    }

    [RelayCommand(CanExecute = nameof(HasExportedRemediation))]
    private async Task CopyRemediationPublish()
    {
        await _main.Dialogs.CopyTextAsync(RemediationPublishCommandText);
        _main.ShowToast("Copied the remediation publish command.");
    }

    // ------------------------------------------------------------------ publish the removal remediation

    /// <summary>Publish over the remediation published before, which keeps its assignments.</summary>
    public bool UpdateRemediation
    {
        get => Project.Publishing.UpdateRemediation;
        set
        {
            if (Project.Publishing.UpdateRemediation != value)
            {
                Project.Publishing.UpdateRemediation = value;
                RaiseRemediationPublishing();
            }
        }
    }

    public bool HasPreviousRemediation => Project.Publishing.PreviousRemediations(Intune.RemovalScope).Count > 0;

    /// <summary>Lets automatic updates, once they're on in Settings, update this project's remediation.</summary>
    public bool UpdateRemediationAfterBuild
    {
        get => Project.Publishing.UpdateRemediationAfterBuild;
        set
        {
            if (Project.Publishing.UpdateRemediationAfterBuild != value)
            {
                Project.Publishing.UpdateRemediationAfterBuild = value;
                RaiseRemediationPublishing();
            }
        }
    }

    public bool ShowUpdateAfterBuildOption => _main.Settings.UpdateIntuneAutomatically && HasPreviousRemediation && UpdateRemediation;

    /// <summary>The exported scripts aren't the ones Intune has.</summary>
    public bool ExportHasUnpublishedChanges => ExportedMatchesCurrent && DiffersFromPublished(ExportedRemediationPath);

    private PublishedRemediation? LastPublishedRemediation => Project.Publishing.Remediations
        .Where(r => r.MatchesScope(Intune.RemovalScope))
        .OrderBy(r => r.PublishedAt)
        .LastOrDefault();

    /// <summary>True when the scripts in <paramref name="folder"/> aren't the ones last published for the current scope.</summary>
    internal bool DiffersFromPublished(string? folder) => !string.IsNullOrEmpty(folder)
        && LastPublishedRemediation is { ScriptsHash.Length: > 0 } last
        && RemediationLibrary.ScriptsHash(folder) is { Length: > 0 } hash
        && hash != last.ScriptsHash;

    [ObservableProperty] public partial bool IsPublishingRemediation { get; set; }

    [ObservableProperty] public partial string? RemediationPublishError { get; set; }

    [ObservableProperty] public partial string RemediationPublishWarnings { get; set; } = string.Empty;

    public bool HasRemediationPublishError => !string.IsNullOrEmpty(RemediationPublishError);

    public bool HasRemediationPublishWarnings => RemediationPublishWarnings.Length > 0;

    /// <summary>What the latest publish of the removal remediation did for the current scope.</summary>
    public string RemediationPublishedText => LastPublishedRemediation is { } last ? Describe(last) : string.Empty;

    public bool HasRemediationPublished => RemediationPublishedText.Length > 0;

    public string PublishRemediationLabel => HasPreviousRemediation && UpdateRemediation ? "Update in Intune" : "Publish to Intune";

    /// <summary>The Remediations page can be publishing this app too. A second publish would add another one to Intune.</summary>
    internal bool WaitsForRemediationsPage => _main.RemediationsPage.IsPublishingFromList;

    public bool CanPublishExportedRemediation => ExportedMatchesCurrent && !IsPublishingRemediation && !WaitsForRemediationsPage;

    private static string Describe(PublishedRemediation remediation) => remediation.Updated
        ? $"Updated {remediation.DisplayName} on {remediation.PublishedAt.ToLocalTime():d MMM yyyy 'at' HH:mm}. It keeps its assignments, so devices run the new scripts at their next check."
        : $"Published {remediation.DisplayName} on {remediation.PublishedAt.ToLocalTime():d MMM yyyy 'at' HH:mm}. Assign it in the Intune admin center under Devices > Scripts and remediations.";

    [RelayCommand(CanExecute = nameof(CanPublishExportedRemediation))]
    private Task PublishRemediation() => CanPublishExportedRemediation ? PublishRemediationAsync(ExportedRemediationPath) : Task.CompletedTask;

    /// <summary>Runs Publish-Remediation.ps1 from <paramref name="folder"/> in a PowerShell window and records what it published.</summary>
    internal async Task PublishRemediationAsync(string folder)
    {
        if (IsPublishingRemediation || _disposed || !_main.IsActiveSession(_session))
        {
            return;
        }

        if (!Packwright.Core.Packaging.IntunePublisher.CanReportResult(Path.Combine(folder, RemovalRemediation.PublishFile)))
        {
            RemediationPublishError = "These scripts were made by an earlier version of Packwright. Build or export them again, then publish.";
            return;
        }

        // A bulk run can be replacing them.
        if (_main.RemediationsPage.IsGenerating)
        {
            _main.ShowToast("Wait for the bulk run to finish, then publish.");
            return;
        }

        if (WaitsForRemediationsPage)
        {
            _main.ShowToast("Wait until the Remediations page has finished publishing, then publish.");
            return;
        }

        // A run from PowerShell may have published these scripts already.
        ImportManualRemediationResult(folder);
        var scriptsHash = RemediationLibrary.ScriptsHash(folder);
        IsPublishingRemediation = true;
        RemediationPublishError = null;
        RemediationPublishWarnings = string.Empty;
        _main.RemediationsPage.OnProjectPublishing(started: true);
        try
        {
            var result = await Packwright.Core.Packaging.IntunePublisher.RunRemediationAsync(folder, Project, _main.PublishRunner);
            if (_disposed || !_main.IsActiveSession(_session))
            {
                return;
            }

            if (result.Succeeded && result.ScriptId.Length > 0)
            {
                var record = result.ToPublishedRemediation(Intune.RemovalScope);
                record.ScriptsHash = scriptsHash;
                _main.RecordRemediationPublication(_session, record);
                RemediationPublishWarnings = string.Join(Environment.NewLine, result.Warnings);
                _main.ShowToast(record.Updated ? $"Updated {record.DisplayName} in Intune." : $"Published {record.DisplayName} to Intune.");
            }
            else
            {
                RemediationPublishError = result.Error ?? "Publishing finished without saying which remediation it created. Check Intune.";
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            RemediationPublishError = $"Couldn't start Windows PowerShell: {ex.Message}";
        }
        finally
        {
            _main.RemediationsPage.OnProjectPublishing(started: false);
            IsPublishingRemediation = false;
            RaiseRemediationPublishing();
        }
    }

    /// <summary>Records what someone's own run of Publish-Remediation.ps1 in <paramref name="folder"/> published.</summary>
    internal void ImportManualRemediationResult(string? folder)
    {
        if (!string.IsNullOrEmpty(folder) && Packwright.Core.Packaging.IntunePublisher.ReadManualResult(folder) is { Succeeded: true, ScriptId.Length: > 0 } result)
        {
            // Writing new scripts drops the result, so the scripts beside it are the ones it published unless it says otherwise.
            var record = result.ToPublishedRemediation(string.IsNullOrWhiteSpace(result.DisplayName) ? Intune.RemovalScope : null);
            if (record.ScriptsHash.Length == 0)
            {
                record.ScriptsHash = RemediationLibrary.ScriptsHash(folder);
            }

            _main.RecordRemediationPublication(_session, record);
            RaiseRemediationPublishing();
        }
    }

    /// <summary>
    /// After a build or export wrote the remediation to <paramref name="folder"/>: keeps the copy in the remediations
    /// folder. When its scripts changed since the last publish, updates the remediation published before if automatic
    /// updates are on in Settings, and otherwise says that Intune still has the earlier ones.
    /// </summary>
    internal async Task AfterRemediationWrittenAsync(string folder, bool updateIntune = true)
    {
        if (_disposed || !_main.IsActiveSession(_session))
        {
            return;
        }

        var kept = _main.KeepRemediationCopy(_session, folder);
        RaiseRemediationPublishing();
        if (!updateIntune || _disposed || !_main.IsActiveSession(_session) || IsPublishingRemediation)
        {
            return;
        }

        var publishing = Project.Publishing;
        if (_main.Settings.UpdateIntuneAutomatically
            && publishing.UpdateRemediation
            && publishing.UpdateRemediationAfterBuild
            && HasPreviousRemediation
            && LastPublishedRemediation is { } last
            && Packwright.Core.Packaging.IntunePublisher.CanReportResult(Path.Combine(folder, RemovalRemediation.PublishFile))
            && RemediationLibrary.ScriptsHash(folder) is { Length: > 0 } hash
            && hash != last.ScriptsHash)
        {
            if (WaitsForRemediationsPage)
            {
                _main.ShowToast("The Remediations page is publishing, so this one wasn't updated. Intune has the earlier scripts until you publish these.");
                return;
            }

            _main.ShowToast("The remediation's scripts changed. Updating it in Intune.");
            await PublishRemediationAsync(folder);
        }
        else if (kept && DiffersFromPublished(folder))
        {
            _main.ShowToast("The remediation's scripts changed. Intune has the earlier ones until you publish these.");
        }
    }

    partial void OnIsPublishingRemediationChanged(bool value)
    {
        ReadInstallerCommand.NotifyCanExecuteChanged();
        RefreshExportState(raisePublishing: false);
        RaiseRemediationPublishing();
    }

    partial void OnRemediationPublishErrorChanged(string? value) => OnPropertyChanged(nameof(HasRemediationPublishError));

    partial void OnRemediationPublishWarningsChanged(string value) => OnPropertyChanged(nameof(HasRemediationPublishWarnings));

    internal void RaiseRemediationPublishing()
    {
        OnPropertyChanged(nameof(UpdateRemediation));
        OnPropertyChanged(nameof(UpdateRemediationAfterBuild));
        OnPropertyChanged(nameof(ShowUpdateAfterBuildOption));
        OnPropertyChanged(nameof(HasPreviousRemediation));
        OnPropertyChanged(nameof(RemediationPublishedText));
        OnPropertyChanged(nameof(HasRemediationPublished));
        OnPropertyChanged(nameof(ExportHasUnpublishedChanges));
        OnPropertyChanged(nameof(PublishRemediationLabel));
        OnPropertyChanged(nameof(RemediationPublishCommandText));
        OnPropertyChanged(nameof(CanPublishExportedRemediation));
        PublishRemediationCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void OpenUninstallSteps() => _main.GoToSection("uninstall");

    private void SetRemovalScope(RemovalScope scope)
    {
        if (Intune.RemovalScope != scope)
        {
            Intune.RemovalScope = scope;
            if (scope == RemovalScope.Everywhere && Intune.RestartIntuneAfterRemoval)
            {
                Intune.RestartIntuneAfterRemoval = false;
            }
        }
    }

    private void RefreshRemoval(bool readTest)
    {
        if (readTest)
        {
            var output = Project.Status.LastBuildOutput;
            _latestTest = !IsRemediationOnly && !string.IsNullOrWhiteSpace(output)
                ? RemovalPlan.LatestTest(Path.Combine(output, "Sandbox"), Project)
                : null;
        }

        _removal = null;
        OnPropertyChanged(nameof(EffectiveProcesses));
        OnPropertyChanged(nameof(RemovesUserCopies));
        OnPropertyChanged(nameof(RemovesEveryCopy));
        OnPropertyChanged(nameof(RemovalCanFind));
        OnPropertyChanged(nameof(RemovalCantFindText));
        OnPropertyChanged(nameof(RemovalStatusMissingLabel));
        OnPropertyChanged(nameof(RemovalSummary));
        OnPropertyChanged(nameof(RemovalTestText));
        OnPropertyChanged(nameof(HasUntestedRemediation));
        OnPropertyChanged(nameof(ShowSandboxTestCta));
        OnPropertyChanged(nameof(ShowCleanupLink));
        OnPropertyChanged(nameof(HasRemovalConflict));
        OnPropertyChanged(nameof(ShowConflictWarning));
        OnPropertyChanged(nameof(ConflictWarningText));
        OnPropertyChanged(nameof(ShowImeRestartConflictWarning));
        RefreshExportState();
    }

    [ObservableProperty] public partial IReadOnlyList<ValidationIssueView> CompanyPortalIssues { get; set; } = [];

    public bool HasCompanyPortalIssues => CompanyPortalIssues.Count > 0;

    partial void OnCompanyPortalIssuesChanged(IReadOnlyList<ValidationIssueView> value) => OnPropertyChanged(nameof(HasCompanyPortalIssues));

    [ObservableProperty] public partial IReadOnlyList<ValidationIssueView> RemediationIssues { get; set; } = [];

    public bool HasRemediationIssues => RemediationIssues.Count > 0;

    partial void OnRemediationIssuesChanged(IReadOnlyList<ValidationIssueView> value) => OnPropertyChanged(nameof(HasRemediationIssues));

    public override void OnShown()
    {
        AppIcon.Refresh();
        SyncInlineFieldsFromModel();
        RefreshCommands();
        RefreshRemoval(readTest: true);
        ImportManualRemediationResult(HasExportedRemediation ? ExportedRemediationPath : null);
        RaiseRemediationPublishing();
    }

    public override void OnProjectChanged()
    {
        AppIcon.Refresh();
        SyncInlineFieldsFromModel();
        RefreshCommands();
        RefreshRemoval(readTest: false);
        RaiseRemediationPublishing();
    }

    private void RefreshCommands()
    {
        if (IsRemediationOnly)
        {
            var all = _session.Issues.Where(i =>
                i.Area is IssueArea.Intune or IssueArea.Uninstall
                && !(i.Severity == IssueSeverity.Error && i.Step is null && i.Target is null
                    && i.Message.Contains("so the remediation can find the app", StringComparison.OrdinalIgnoreCase))).ToList();
            CompanyPortalIssues = [];
            RemediationIssues = ValidationIssueView.From(all);
        }
        else
        {
            var all = _session.Issues.Where(i => i.Area == IssueArea.Intune).ToList();
            CompanyPortalIssues = ValidationIssueView.From(all.Where(i => !IsRemediationIssue(i)));
            RemediationIssues = ValidationIssueView.From(all.Where(IsRemediationIssue));
        }
        OnPropertyChanged(nameof(IntuneName));
        OnPropertyChanged(nameof(IntunePublisher));
        OnPropertyChanged(nameof(IntuneVersion));
        OnPropertyChanged(nameof(IntuneDescription));
        OnPropertyChanged(nameof(HasIntuneDescription));
        OnPropertyChanged(nameof(InstallCommand));
        OnPropertyChanged(nameof(UninstallCommand));
    }

    internal static bool IsRemediationIssue(ValidationIssue issue) =>
        issue.Target is ProcessToClose
        || issue.Message.Contains("remediation", StringComparison.OrdinalIgnoreCase)
        || issue.Message.Contains("removal exclusion", StringComparison.OrdinalIgnoreCase)
        || issue.Message.Contains("Detect.ps1", StringComparison.OrdinalIgnoreCase)
        || issue.Message.Contains("Remediate.ps1", StringComparison.OrdinalIgnoreCase)
        || issue.Message.Contains("Publish-Remediation.ps1", StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    private void AddReturnCode()
    {
        // A code that isn't listed yet, so the new row doesn't start as a duplicate that stops the build.
        var code = 1;
        while (ReturnCodes.Any(r => r.Code == code))
        {
            code++;
        }

        ReturnCodes.Add(new ReturnCodeEntry { Code = code, Type = "failed" });
    }

    [RelayCommand]
    private void RemoveReturnCode(ReturnCodeEntry entry) => ReturnCodes.Remove(entry);

    [RelayCommand]
    private void ResetReturnCodes()
    {
        ReturnCodes.Clear();
        foreach (var entry in ReturnCodeEntry.Defaults())
        {
            ReturnCodes.Add(entry);
        }
    }

    [RelayCommand]
    private void EditDetails() => _main.GoToSection("application");

    [RelayCommand]
    private void OpenSandboxTest() => _main.GoToSection("test");

    [RelayCommand]
    private async Task CopyText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        await _main.Dialogs.CopyTextAsync(text);
        _main.ShowToast("Copied.");
    }
}
