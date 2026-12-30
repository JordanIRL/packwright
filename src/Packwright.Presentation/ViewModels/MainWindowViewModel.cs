using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core;
using Packwright.Core.Analysis;
using Packwright.Core.Import;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;
using Packwright.Core.Workflow;

namespace Packwright.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly IUiTimer _timer;
    private readonly IUiTimer _toastTimer;
    private OverviewPageViewModel? _overviewPage;
    private InstallerHubViewModel? _installerHub;
    private DeploymentHubViewModel? _deploymentHub;
    private ExperiencePageViewModel? _experiencePage;
    private IntuneHubViewModel? _intuneHub;
    private IntunePageViewModel? _remediationPage;
    private FlowPageViewModel? _remediationStepsPage;
    private InstallerPageViewModel? _remediationInstaller;
    private BuildPageViewModel? _buildPage;
    private AppIconViewModel? _appIcon;
    private bool _disposed;
    private bool _isOpeningProject;
    private bool _isPickingProject;
    private bool _isRefreshingInBackground;

    public MainWindowViewModel(IDialogs dialogs, AppSettings settings, ToolkitLibrary toolkits, ExtensionLibrary? extensions = null)
    {
        Dialogs = dialogs;
        Settings = settings;
        Toolkits = toolkits;
        Extensions = extensions ?? new ExtensionLibrary(Path.Combine(settings.StorageFolder, "Extensions"));
        Templates = new TemplateLibraryViewModel(this);
        StepGroups = new StepGroupLibraryViewModel(this);
        Snippets = new SnippetLibraryViewModel(this);
        SettingsPage = new SettingsPageViewModel(this);
        Recovery = new RecoveryStore(Path.Combine(settings.StorageFolder, "Recovery"), settings.PersistChanges);
        Home = new HomeViewModel(this);
        PackagesPage = new PackagesPageViewModel(this);
        RemediationsPage = new RemediationsPageViewModel(this);
        SettingsPage.PropertyChanged += OnSettingsPagePropertyChanged;
        RebuildNavigation();
        SelectedNav = NavItems[0];

        _toastTimer = UiPlatform.Current.CreateTimer(TimeSpan.FromSeconds(4), () =>
        {
            _toastTimer?.Stop();
            Toast = null;
        });

        var ticks = 0;
        _timer = UiPlatform.Current.CreateTimer(TimeSpan.FromMilliseconds(900), () =>
        {
            _ = RefreshWhenPausedSafeAsync();
            _ = SaveRecoveryCopySafeAsync();
            if (++ticks % 6 == 0 && Session is { } session)
            {
                _ = VerifySourcesSafeAsync(session, full: false);
            }
        });
        _timer.Start();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        _toastTimer.Stop();
        SettingsPage.PropertyChanged -= OnSettingsPagePropertyChanged;
        // Without an answer to "Save changes?", such as when Windows shuts down, the copy stays for the next start.
        if (_discarded is { } discarded && discarded.Session == Session && discarded.Snapshot == Session.LastSnapshot)
        {
            ClearRecovery();
        }

        DisposeSessionPages();
        DialogPreviewRenderer.Dispose();
        Session?.Dispose();
        Home.Dispose();
        SettingsPage.Dispose();
        PackagesPage.Dispose();
        RemediationsPage.Dispose();
    }

    private void OnSettingsPagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SettingsPage.HasToolkits) or nameof(SettingsPage.DefaultToolkit))
        {
            _buildPage?.NotifyToolkitChanged();
            if (Session is not null)
            {
                RefreshSession(force: true);
                _deploymentHub?.OnProjectChanged();
                _remediationStepsPage?.OnProjectChanged();
                _remediationPage?.OnProjectChanged();
                _experiencePage?.OnProjectChanged();
                _overviewPage?.Application.OnProjectChanged();
                _overviewPage?.Refresh();
            }

            UpdateBadges();
            RefreshWorkspaceHeader();
        }
        else if (e.PropertyName is nameof(SettingsPage.DefaultLogoPath)
            or nameof(SettingsPage.DefaultDarkLogoPath)
            or nameof(SettingsPage.DefaultTaskbarIconPath))
        {
            _appIcon?.Refresh();
            if (Session is not null)
            {
                _deploymentHub?.Script.OnProjectChanged();
                _experiencePage?.OnProjectChanged();
                _overviewPage?.Refresh();
                CheckSourcesInBackground(Session, full: true);
            }
        }
        else if (e.PropertyName == nameof(SettingsPage.UpdateIntuneAutomatically))
        {
            _intuneHub?.Intune.RaiseRemediationPublishing();
            _remediationPage?.RaiseRemediationPublishing();
        }
        else if (e.PropertyName is nameof(SettingsPage.ProjectsFolder) or nameof(SettingsPage.OutputsFolder))
        {
            _buildPage?.NotifyOutputDefaultsChanged();
            _overviewPage?.Refresh();
            if (e.PropertyName == nameof(SettingsPage.ProjectsFolder) && CurrentPage == PackagesPage)
            {
                PackagesPage.Refresh();
            }
        }
        else if (e.PropertyName == nameof(SettingsPage.RemediationsFolder))
        {
            _intuneHub?.Intune.NotifyRemediationsFolderChanged();
            _remediationPage?.NotifyRemediationsFolderChanged();
            if (CurrentPage == RemediationsPage)
            {
                RemediationsPage.Refresh();
            }

            RefreshWorkspaceHeader();
        }
        else if (e.PropertyName == nameof(SettingsPage.HasExtensions))
        {
            if (Session is not null)
            {
                RefreshSession(force: true);
                _overviewPage?.Application.OnProjectChanged();
                _deploymentHub?.OnProjectChanged();
                _buildPage?.Signing.Refresh();
                CheckSourcesInBackground(Session, full: true);
            }
        }
    }

    private void OnBuildPagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is BuildPageViewModel build && build == _buildPage && Session == build.Session
            && e.PropertyName is nameof(build.CanUseBuild) or nameof(build.IsBuilding) or nameof(build.IsGettingToolkit)
                or nameof(build.HasPublishFiles) or nameof(build.HasSandboxFiles) or nameof(build.BuildError) or nameof(build.IsPublishing))
        {
            RefreshWorkspaceHeader();
        }
    }

    private void OnOverviewPagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender == _overviewPage && e.PropertyName is nameof(OverviewPageViewModel.Next) or nameof(OverviewPageViewModel.ShowArchive))
        {
            RefreshWorkspaceHeader();
        }
    }

    private void OnInstallerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender == _installerHub?.Installer && e.PropertyName is nameof(InstallerPageViewModel.IsCheckingInstaller) or nameof(InstallerPageViewModel.SupportsUpdate))
        {
            _overviewPage?.Application.RefreshDetails();
            RefreshWorkspaceHeader();
        }
    }

    private void OnRemediationPagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender == _remediationPage && e.PropertyName is nameof(IntunePageViewModel.ExportedRemediationPath)
            or nameof(IntunePageViewModel.HasExportedRemediation) or nameof(IntunePageViewModel.ExportedMatchesCurrent)
            or nameof(IntunePageViewModel.ExportedOutOfDate) or nameof(IntunePageViewModel.IsExportingRemediation)
            or nameof(IntunePageViewModel.IsPublishingRemediation)
            or nameof(IntunePageViewModel.IsReadingInstaller) or nameof(IntunePageViewModel.IsCheckingInstaller)
            or nameof(IntunePageViewModel.CanExportRemediation))
        {
            RefreshWorkspaceHeader();
        }
    }

    private bool IsPersistentPage(PageViewModel page) =>
        page == Home || page == SettingsPage || page == PackagesPage || page == RemediationsPage;

    private void DisposeSessionPages()
    {
        // Clearing SelectedNav invokes OnHidden() once via OnSelectedNavChanged before pages are disposed.
        if (SelectedNav is { Page: var active } && !IsPersistentPage(active))
        {
            SelectedNav = null;
        }

        if (_buildPage is not null)
        {
            _buildPage.PropertyChanged -= OnBuildPagePropertyChanged;
            _buildPage = null;
        }

        if (_overviewPage is not null)
        {
            _overviewPage.PropertyChanged -= OnOverviewPagePropertyChanged;
            _overviewPage = null;
        }

        if (_installerHub is not null)
        {
            _installerHub.Installer.PropertyChanged -= OnInstallerPropertyChanged;
            _installerHub = null;
        }

        if (_remediationPage is not null)
        {
            _remediationPage.PropertyChanged -= OnRemediationPagePropertyChanged;
            _remediationPage = null;
        }

        _remediationInstaller?.Dispose();
        _remediationInstaller = null;
        _remediationStepsPage = null;
        _deploymentHub = null;
        _experiencePage = null;
        _intuneHub = null;

        _appIcon?.Dispose();
        _appIcon = null;

        for (var i = NavItems.Count - 1; i >= 0; i--)
        {
            var page = NavItems[i].Page;
            if (!IsPersistentPage(page))
            {
                NavItems.RemoveAt(i);
                page.Dispose();
            }
        }

        OnPropertyChanged(nameof(AppIcon));
    }

    public IDialogs Dialogs { get; }

    public AppSettings Settings { get; }

    public ToolkitLibrary Toolkits { get; }

    public ExtensionLibrary Extensions { get; }

    /// <summary>Persistent worker that renders real PSAppDeployToolkit dialogs for User experience.</summary>
    internal PsadtDialogPreviewRenderer DialogPreviewRenderer { get; } = new();

    /// <summary>Starts Publish-IntuneApp.ps1 in a PowerShell window and waits for it to close. Tests replace it.</summary>
    internal Func<PublishLaunch, CancellationToken, Task<int>> PublishRunner { get; set; } = IntunePublisher.RunInWindowAsync;

    /// <summary>Signs scripts and finds the certificates for it. Tests replace it.</summary>
    internal IScriptSigner Signer { get; set; } = new WindowsScriptSigner();

    /// <summary>Named settings to start new packages with.</summary>
    public TemplateLibraryViewModel Templates { get; }

    /// <summary>Deployment steps kept to add to other packages.</summary>
    public StepGroupLibraryViewModel StepGroups { get; }

    /// <summary>PowerShell kept to put into Custom PowerShell steps.</summary>
    public SnippetLibraryViewModel Snippets { get; }

    public HomeViewModel Home { get; }

    public SettingsPageViewModel SettingsPage { get; }

    /// <summary>Every project in the Projects folder set in Settings, and others opened lately.</summary>
    public PackagesPageViewModel PackagesPage { get; }

    /// <summary>Every app's removal remediation, kept in the remediations folder set in Settings.</summary>
    public RemediationsPageViewModel RemediationsPage { get; }

    public AppIconViewModel? AppIcon => _appIcon;

    /// <summary>Where the details of an app are looked up.</summary>
    internal WingetLookup Winget { get; set; } = WingetLookup.Default;

    /// <summary>The page that reads the open package's installer. A removal project has none of its own.</summary>
    internal InstallerPageViewModel? InstallerPage => _installerHub?.Installer;

    public ObservableCollection<NavItem> NavItems { get; } = [];

    [ObservableProperty] public partial NavItem? SelectedNav { get; set; }

    [ObservableProperty] public partial ProjectSession? Session { get; set; }

    /// <summary>Shown briefly at the bottom of the window after an action.</summary>
    [ObservableProperty] public partial string? Toast { get; set; }

    // ------------------------------------------------------------------ Persistent Workspace Command Header

    [ObservableProperty] public partial string StagePillText { get; private set; } = string.Empty;

    [ObservableProperty] public partial string StagePillTone { get; private set; } = "Default";

    [ObservableProperty] public partial string PrimaryCtaLabel { get; private set; } = "Save and build";

    [ObservableProperty] public partial string PrimaryCtaIcon { get; private set; } = "hammer";

    [ObservableProperty] public partial bool PrimaryCtaAccent { get; private set; } = true;

    [ObservableProperty] public partial bool ShowPrimaryCta { get; private set; }

    [ObservableProperty] public partial bool ShowQuickArchive { get; private set; }

    [ObservableProperty] public partial bool IsBuilding { get; private set; }

    [ObservableProperty] public partial string BuildingLabel { get; private set; } = "Building…";

    [ObservableProperty] public partial bool IsBusyWorking { get; private set; }

    public bool HasActiveBuild => _buildPage?.IsBuilding == true;

    public bool HasActiveBulkRemediation => RemediationsPage.IsGenerating;

    public void CancelActiveBulkRemediation()
    {
        if (RemediationsPage.IsGenerating && RemediationsPage.CancelBulkCommand.CanExecute(null))
        {
            RemediationsPage.CancelBulkCommand.Execute(null);
        }
    }

    public void CancelActiveBuild()
    {
        if (_buildPage is { IsBuilding: true } build && build.CancelBuildCommand.CanExecute(null))
        {
            build.CancelBuildCommand.Execute(null);
        }
    }

    public PageViewModel? CurrentPage => SelectedNav?.Page;

    public bool HasProject => Session is not null;

    public bool IsRemediationOnly => Session?.Project.RemediationOnly == true;

    public string PackageSectionHeader => IsRemediationOnly ? "Remediation" : "Package";

    public string ProjectIconKey => IsRemediationOnly ? "shield-check" : "package";

    public string CloseProjectLabel => IsRemediationOnly ? "Close remediation" : "Close package";

    public string QuickArchiveTooltip => IsRemediationOnly ? "Open the exported remediation folder" : "Open the Intune output folder";

    public string PrimaryCtaTooltip => IsRemediationOnly ? "Next step to export the remediation" : "Next step to build, test and publish the package";

    public bool IsDirty => Session?.IsDirty == true;

    public bool IsStart => CurrentPage == Home;

    public bool ShowRail => HasProject || !IsStart;

    /// <summary>True on the 6 project hubs where the persistent workspace command bar sits at top.</summary>
    public bool ShowWorkspaceBar => HasProject && SelectedNav?.Group is NavGroup.Package or NavGroup.Output;

    /// <summary>True on utility pages like Settings that use a simple page title without package actions.</summary>
    public bool ShowSimpleHeader => !IsStart && !ShowWorkspaceBar;

    public string HeaderTitle => CurrentPage?.Title ?? string.Empty;

    public string HeaderSubtitle => CurrentPage?.Subtitle ?? string.Empty;

    public bool CanUpdateInstaller => _installerHub?.Installer.SupportsUpdate == true && !IsBuilding;

    public string WindowTitle => Session is null ? "Packwright" : $"{Session.DisplayName}{(Session.IsDirty ? " •" : string.Empty)} – Packwright";

    /// <summary>Clean app name for the sidebar identity card without repeating the version.</summary>
    public string ProjectPrimaryLabel
    {
        get
        {
            if (Session is not { } s)
            {
                return string.Empty;
            }

            var name = s.Project.App.DefaultInstallTitle;
            return name.Length > 0 ? name : s.DisplayName;
        }
    }

    /// <summary>Compact version and save status shown under the sidebar app name.</summary>
    public string ProjectSecondaryLabel
    {
        get
        {
            if (Session is not { } s)
            {
                return string.Empty;
            }

            var state = s.IsDirty ? (s.FilePath is null ? "Not saved yet" : "Unsaved") : "Saved";
            if (s.Project.RemediationOnly)
            {
                return $"Remediation · {state}";
            }

            var version = s.Project.App.Version.Trim();
            return version.Length > 0 ? $"v{version} · {state}" : state;
        }
    }

    public bool HasPackageItems => NavItems.Any(n => n.Group == NavGroup.Package);

    public bool HasOutputItems => NavItems.Any(n => n.Group == NavGroup.Output);

    public IEnumerable<NavItem> StartItems => NavItems.Where(n => n.Group == NavGroup.Start);

    public IEnumerable<NavItem> PackageItems => NavItems.Where(n => n.Group == NavGroup.Package);

    public IEnumerable<NavItem> OutputItems => NavItems.Where(n => n.Group == NavGroup.Output);

    public IEnumerable<NavItem> ToolItems => NavItems.Where(n => n.Group == NavGroup.Tools);

    partial void OnSelectedNavChanged(NavItem? oldValue, NavItem? newValue)
    {
        var pageChanged = oldValue?.Page != newValue?.Page;
        if (pageChanged)
        {
            oldValue?.Page.OnHidden();
        }

        OnPropertyChanged(nameof(CurrentPage));
        OnPropertyChanged(nameof(IsStart));
        OnPropertyChanged(nameof(ShowRail));
        OnPropertyChanged(nameof(ShowWorkspaceBar));
        OnPropertyChanged(nameof(ShowSimpleHeader));
        OnPropertyChanged(nameof(HeaderTitle));
        OnPropertyChanged(nameof(HeaderSubtitle));

        if (pageChanged)
        {
            if (Session is { } session && newValue?.Page is InstallerHubViewModel or OverviewPageViewModel or BuildPageViewModel)
            {
                // Files can move outside Packwright without changing the project snapshot.
                RefreshSession(force: true);
                if (ProjectFingerprint.TracksSources(session.Project.Status.LastBuildFingerprint))
                {
                    _ = VerifySourcesSafeAsync(session);
                }
            }

            newValue?.Page.OnShown();
        }

        RefreshWorkspaceHeader();
    }

    partial void OnSessionChanged(ProjectSession? oldValue, ProjectSession? newValue)
    {
        oldValue?.Dispose();
        OnPropertyChanged(nameof(HasProject));
        OnPropertyChanged(nameof(IsRemediationOnly));
        OnPropertyChanged(nameof(PackageSectionHeader));
        OnPropertyChanged(nameof(ProjectIconKey));
        OnPropertyChanged(nameof(CloseProjectLabel));
        OnPropertyChanged(nameof(QuickArchiveTooltip));
        OnPropertyChanged(nameof(PrimaryCtaTooltip));
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(ShowRail));
        OnPropertyChanged(nameof(ShowWorkspaceBar));
        OnPropertyChanged(nameof(ShowSimpleHeader));
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(ProjectPrimaryLabel));
        OnPropertyChanged(nameof(ProjectSecondaryLabel));
        RefreshWorkspaceHeader();
    }

    // ------------------------------------------------------------------ navigation (fixed 6-hub model)

    private void RebuildNavigation()
    {
        DisposeSessionPages();
        NavItems.Clear();

        if (Session is { } s)
        {
            if (s.Project.RemediationOnly)
            {
                var appIcon = new AppIconViewModel(this, s);
                var installer = new InstallerPageViewModel(this, s);
                var remediation = new IntunePageViewModel(this, s, appIcon, installer);
                var uninstall = new FlowPageViewModel(this, s, DeploymentType.Uninstall);

                _appIcon = appIcon;
                _remediationInstaller = installer;
                _remediationPage = remediation;
                _remediationStepsPage = uninstall;
                remediation.PropertyChanged += OnRemediationPagePropertyChanged;

                NavItems.Add(new NavItem(remediation, NavGroup.Package, IssueArea.Intune, IssueArea.Detection, IssueArea.Application, IssueArea.Experience, IssueArea.Signing));
                NavItems.Add(new NavItem(uninstall, NavGroup.Package, IssueArea.Uninstall));
                NavItems.Add(new NavItem(Home, NavGroup.Tools));
                NavItems.Add(new NavItem(PackagesPage, NavGroup.Tools));
                NavItems.Add(new NavItem(RemediationsPage, NavGroup.Tools));
                NavItems.Add(new NavItem(SettingsPage, NavGroup.Tools));
            }
            else
            {
                var appIcon = new AppIconViewModel(this, s);
                var application = new ApplicationPageViewModel(s, appIcon, this);
                var installerHub = new InstallerHubViewModel(this, s);
                var deploymentHub = new DeploymentHubViewModel(this, s);
                var experience = new ExperiencePageViewModel(this, s, appIcon);
                var intuneHub = new IntuneHubViewModel(this, s, appIcon);
                var build = new BuildPageViewModel(this, s, installerHub.Installer, intuneHub.Intune);
                var overview = new OverviewPageViewModel(this, s, build, intuneHub.Intune, application, appIcon);

                _appIcon = appIcon;
                _overviewPage = overview;
                _installerHub = installerHub;
                _deploymentHub = deploymentHub;
                _experiencePage = experience;
                _intuneHub = intuneHub;
                _buildPage = build;

                build.PropertyChanged += OnBuildPagePropertyChanged;
                overview.PropertyChanged += OnOverviewPagePropertyChanged;
                installerHub.Installer.PropertyChanged += OnInstallerPropertyChanged;

                // Fixed 6-Hub Workspace (Package: 5, Deliver: 1, Footer: Start, Packages, Remediations and Settings)
                NavItems.Add(new NavItem(overview, NavGroup.Package, IssueArea.Application, IssueArea.Toolkit));
                NavItems.Add(new NavItem(installerHub, NavGroup.Package, IssueArea.Files));
                NavItems.Add(new NavItem(deploymentHub, NavGroup.Package, IssueArea.Install, IssueArea.Uninstall, IssueArea.Repair, IssueArea.Upgrade, IssueArea.Script));
                NavItems.Add(new NavItem(experience, NavGroup.Package, IssueArea.Experience));
                NavItems.Add(new NavItem(intuneHub, NavGroup.Package, IssueArea.Detection, IssueArea.Intune));
                NavItems.Add(new NavItem(build, NavGroup.Output, IssueArea.Signing));
                NavItems.Add(new NavItem(Home, NavGroup.Tools));
                NavItems.Add(new NavItem(PackagesPage, NavGroup.Tools));
                NavItems.Add(new NavItem(RemediationsPage, NavGroup.Tools));
                NavItems.Add(new NavItem(SettingsPage, NavGroup.Tools));
            }
        }
        else
        {
            NavItems.Add(new NavItem(Home, NavGroup.Start));
            NavItems.Add(new NavItem(PackagesPage, NavGroup.Tools));
            NavItems.Add(new NavItem(RemediationsPage, NavGroup.Tools));
            NavItems.Add(new NavItem(SettingsPage, NavGroup.Tools));
        }

        if (SelectedNav is { Page: var kept } && !NavItems.Contains(SelectedNav))
        {
            SelectedNav = NavItems.FirstOrDefault(n => n.Page == kept);
        }

        OnPropertyChanged(nameof(AppIcon));
        RaiseNavigationChanged();
        RefreshWorkspaceHeader();
    }

    private void RaiseNavigationChanged()
    {
        OnPropertyChanged(nameof(StartItems));
        OnPropertyChanged(nameof(HasPackageItems));
        OnPropertyChanged(nameof(HasOutputItems));
        OnPropertyChanged(nameof(IsRemediationOnly));
        OnPropertyChanged(nameof(PackageSectionHeader));
        OnPropertyChanged(nameof(ProjectIconKey));
        OnPropertyChanged(nameof(CloseProjectLabel));
        OnPropertyChanged(nameof(QuickArchiveTooltip));
        OnPropertyChanged(nameof(PrimaryCtaTooltip));
        OnPropertyChanged(nameof(PackageItems));
        OnPropertyChanged(nameof(OutputItems));
        OnPropertyChanged(nameof(ToolItems));
    }

    /// <summary>Opens a hub and exact sub-tab from Overview or anywhere in the app.</summary>
    public void GoToSection(string key)
    {
        switch (key)
        {
            case "toolkit":
                SettingsPage.SelectToolkits();
                Navigate(SettingsPage);
                break;
            case "settings-extensions":
                SettingsPage.SelectExtensions();
                Navigate(SettingsPage);
                break;
            case "settings-templates":
                SettingsPage.SelectTemplates();
                Navigate(SettingsPage);
                break;
            case "settings-general":
                SettingsPage.SelectGeneral();
                Navigate(SettingsPage);
                break;
            case "packages":
                Navigate(PackagesPage);
                break;
            case "remediations":
                Navigate(RemediationsPage);
                break;
            case "overview":
                if (_overviewPage is not null)
                {
                    _overviewPage.SelectSummary();
                    Navigate(_overviewPage);
                }
                break;
            case "application":
                if (_overviewPage is not null)
                {
                    _overviewPage.SelectDetails();
                    Navigate(_overviewPage);
                }
                break;
            case "toolkit-settings":
                if (_overviewPage is not null)
                {
                    _overviewPage.SelectToolkit();
                    Navigate(_overviewPage);
                }
                break;
            case "extensions":
                if (_overviewPage is not null)
                {
                    _overviewPage.SelectExtensions();
                    Navigate(_overviewPage);
                }
                break;
            case "installer":
                if (_installerHub is not null)
                {
                    _installerHub.SelectInstaller();
                    Navigate(_installerHub);
                }
                break;
            case "files":
                if (_installerHub is not null)
                {
                    _installerHub.SelectFiles();
                    Navigate(_installerHub);
                }
                break;
            case "install":
                if (_deploymentHub is not null)
                {
                    _deploymentHub.SelectFlow(DeploymentType.Install);
                    Navigate(_deploymentHub);
                }
                break;
            case "uninstall":
                if (_remediationStepsPage is not null)
                {
                    Navigate(_remediationStepsPage);
                }
                else if (_deploymentHub is not null)
                {
                    _deploymentHub.SelectFlow(DeploymentType.Uninstall);
                    Navigate(_deploymentHub);
                }
                break;
            case "repair":
                if (_deploymentHub is not null)
                {
                    _deploymentHub.SelectFlow(DeploymentType.Repair);
                    Navigate(_deploymentHub);
                }
                break;
            case "upgrade":
                if (_deploymentHub is not null)
                {
                    _deploymentHub.SelectUpgrade();
                    Navigate(_deploymentHub);
                }
                break;
            case "script":
                if (_deploymentHub is not null)
                {
                    _deploymentHub.SelectScript();
                    Navigate(_deploymentHub);
                }
                break;
            case "experience":
                if (_experiencePage is not null)
                {
                    Navigate(_experiencePage);
                }
                break;
            case "detection":
                if (_intuneHub is not null)
                {
                    _intuneHub.SelectDetection();
                    Navigate(_intuneHub);
                }
                break;
            case "intune":
                if (_intuneHub is not null)
                {
                    _intuneHub.SelectCompanyPortal();
                    Navigate(_intuneHub);
                }
                break;
            case "remediation":
                if (_remediationPage is not null)
                {
                    Navigate(_remediationPage);
                }
                else if (_intuneHub is not null)
                {
                    _intuneHub.SelectRemediation();
                    Navigate(_intuneHub);
                }
                break;
            case "upgrade-test":
                if (_buildPage is not null)
                {
                    _buildPage.SelectScenario(TestScenario.Upgrade);
                    GoToSection("test");
                }
                break;
            case "build":
            case "test":
            case "publish":
            case "signing":
            case "progress":
            case "warnings":
                if (_buildPage is not null)
                {
                    Navigate(_buildPage);
                    _buildPage.Focus(key == "warnings" ? "build" : key);
                }
                break;
        }
    }

    internal bool IsActiveSession(ProjectSession session) => !_disposed && Session == session;

    /// <summary>
    /// Records a build or test in the project. The project file is updated straight away when it
    /// has no other unsaved changes.
    /// </summary>
    public void RecordStatus(ProjectSession s, Action<ProjectStatus> update)
    {
        if (!IsActiveSession(s))
        {
            return;
        }

        var clean = s.IsSavedAndClean;
        update(s.Project.Status);
        if (clean && s.FilePath is { } path)
        {
            if (TrySave(s, path) is { } error)
            {
                _ = AskSafeAsync("Couldn't save the package status", error);
            }
        }
        else
        {
            s.Refresh(force: true);
        }

        UpdateBadges();
        CurrentPage?.OnProjectChanged();
    }

    /// <summary>
    /// Keeps something in the project that is handy later but that nobody asked to save. It's saved straight away when the
    /// project has no other unsaved changes and its file is still what this window last read or saved. When that can't be done,
    /// it's dropped without a word and the project stays as it was. With other unsaved changes, it's saved with them.
    /// </summary>
    internal void RecordQuietly(ProjectSession s, Action update, Action undo)
    {
        if (!IsActiveSession(s))
        {
            return;
        }

        var clean = s.IsSavedAndClean;
        update();
        if (clean && s.FilePath is { } path)
        {
            TrySave(s, path, undo);
        }
        else
        {
            s.Refresh(force: true);
        }

        UpdateBadges();
        CurrentPage?.OnProjectChanged();
    }

    /// <summary>
    /// Adds an app the project published. It's saved with the publishing choices straight away, unless the project
    /// has other unsaved changes: then it's saved with them.
    /// </summary>
    public void RecordPublication(ProjectSession s, PublishedApp app)
    {
        if (IsActiveSession(s) && !s.Project.Publishing.History.Any(p => string.Equals(p.AppId, app.AppId, StringComparison.OrdinalIgnoreCase)))
        {
            SavePublishing(s, () => s.Project.Publishing.History.Add(app));
        }
    }

    /// <summary>Adds a publish of the removal remediation, saved like <see cref="RecordPublication"/>.</summary>
    public void RecordRemediationPublication(ProjectSession s, PublishedRemediation remediation)
    {
        if (IsActiveSession(s) && !s.Project.Publishing.Remediations.Any(r => RemediationLibrary.Same(r, remediation)))
        {
            SavePublishing(s, () => s.Project.Publishing.Remediations.Add(remediation));
            if (remediation.MatchesScope(s.Project.Intune.RemovalScope) && LibraryFolderFor(s) is { } folder)
            {
                try
                {
                    RemediationLibrary.AddPublication(folder, remediation);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    /// <summary>The project's folder in the remediations folder, when it has a copy there.</summary>
    internal string? LibraryFolderFor(ProjectSession s)
    {
        if (Settings.RemediationsRoot is not { } root)
        {
            return null;
        }

        try
        {
            var folder = RemediationLibrary.FolderFor(root, Core.Generation.RemovalPlan.For(s.Project), s.FilePath);
            return Directory.Exists(folder) ? folder : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Replaces the app's copy in the remediations folder set in Settings with the scripts in <paramref name="folder"/>.
    /// Scripts that can't identify the app, which only stop with a warning, aren't kept. Returns false when copying failed.
    /// </summary>
    public bool KeepRemediationCopy(ProjectSession s, string folder)
    {
        if (Settings.RemediationsRoot is not { } root || !IsActiveSession(s)
            || !IntunePublisher.CanReportResult(Path.Combine(folder, Core.Generation.RemovalRemediation.PublishFile)))
        {
            return true;
        }

        try
        {
            var plan = Core.Generation.RemovalPlan.For(s.Project);
            // Publishes made from the remediations folder belong to this app's remediation for the same scope.
            if (LibraryFolderFor(s) is { } existing)
            {
                foreach (var publication in RemediationLibrary.ReadRecord(existing).Published.Where(p => p.MatchesScope(plan.Scope)))
                {
                    RecordRemediationPublication(s, publication);
                }
            }

            if (RemediationLibrary.Save(root, folder, plan, s.FilePath, s.Project.Publishing.Remediations) is null)
            {
                RemediationLibrary.UpdateRecord(root, folder, plan, s.FilePath, s.Project.Publishing.Remediations);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ShowToast($"Couldn't keep a copy in the remediations folder: {ex.Message}");
            return false;
        }
    }

    private void SavePublishing(ProjectSession s, Action add)
    {
        var clean = s.IsSavedApartFromPublishing;
        add();
        if (clean && s.FilePath is { } path)
        {
            if (TrySave(s, path) is { } error)
            {
                _ = AskSafeAsync("Couldn't save the publish record", error);
            }
        }
        else
        {
            s.Refresh(force: true);
        }

        UpdateBadges();
        CurrentPage?.OnProjectChanged();
    }

    /// <summary>Navigates to either a top-level hub or Detection inside its hub.</summary>
    public void Navigate<T>()
        where T : PageViewModel
    {
        if (NavItems.FirstOrDefault(n => n.Page is T) is { } direct)
        {
            SelectedNav = direct;
            return;
        }

        if (typeof(T) == typeof(DetectionPageViewModel))
        {
            GoToSection("detection");
        }
    }

    public void Navigate(PageViewModel page)
    {
        if (NavItems.FirstOrDefault(n => n.Page == page) is { } item)
        {
            SelectedNav = item;
        }
    }

    /// <summary>Makes the change that solves a problem, or opens the place where the person can fix it.</summary>
    public void Fix(ValidationIssue issue)
    {
        if (issue.Fix is not { } fix || Session is not { } s)
        {
            GoTo(issue);
            return;
        }

        if (fix.ReadsInstaller)
        {
            _installerHub?.Installer.ReadInstallerAgainCommand.Execute(null);
            return;
        }

        // The list can be older than the project: the step may be gone, solved by hand, or have other switches since then.
        RefreshSession(force: true);
        if (s.Issues.FirstOrDefault(i => i.Fix?.Label == fix.Label && i.Area == issue.Area && ReferenceEquals(i.Step, issue.Step)) is not { Fix: { } current } found)
        {
            return;
        }

        (fix, issue) = (current, found);
        fix.Apply(s.Project, issue.Step);
        RefreshSession(force: true);
        ShowToast(fix.Done);
    }

    /// <summary>Opens the exact hub, sub-tab and item where a validation problem can be fixed.</summary>
    public void GoTo(ValidationIssue issue)
    {
        switch (issue.Area)
        {
            case IssueArea.Toolkit:
                GoToSection("toolkit");
                return;
            case IssueArea.Application:
                if (_remediationPage is not null)
                {
                    Navigate(_remediationPage);
                }
                else if (_overviewPage is not null)
                {
                    if ((issue.Target is string target && target.Equals("Extensions", StringComparison.OrdinalIgnoreCase))
                        || (issue.Target is null && issue.Message.Contains("PSADT extension", StringComparison.OrdinalIgnoreCase)))
                    {
                        _overviewPage.SelectExtensions();
                    }
                    else if (issue.Target is ToolkitOptions)
                    {
                        _overviewPage.SelectToolkit();
                    }
                    else if (string.IsNullOrWhiteSpace(Session?.Project.App.Name))
                    {
                        _overviewPage.SelectSummary();
                    }
                    else
                    {
                        _overviewPage.SelectDetails();
                    }

                    Navigate(_overviewPage);
                }
                return;
            case IssueArea.Files:
                if (_installerHub is not null)
                {
                    _installerHub.SelectFiles(issue.Target as PackageFile);
                    Navigate(_installerHub);
                }
                return;
            case IssueArea.Install:
                if (_deploymentHub is not null)
                {
                    _deploymentHub.SelectFlow(DeploymentType.Install, issue.Step);
                    Navigate(_deploymentHub);
                }
                return;
            case IssueArea.Uninstall:
                if (_remediationStepsPage is not null)
                {
                    if (issue.Step is not null)
                    {
                        _remediationStepsPage.Select(issue.Step);
                    }

                    Navigate(_remediationStepsPage);
                }
                else if (_deploymentHub is not null)
                {
                    _deploymentHub.SelectFlow(DeploymentType.Uninstall, issue.Step);
                    Navigate(_deploymentHub);
                }
                return;
            case IssueArea.Repair:
                if (_deploymentHub is not null)
                {
                    _deploymentHub.SelectFlow(DeploymentType.Repair, issue.Step);
                    Navigate(_deploymentHub);
                }
                return;
            case IssueArea.Upgrade:
                GoToSection("upgrade");
                return;
            case IssueArea.Signing:
                GoToSection(_remediationPage is null ? "signing" : "remediation");
                return;
            case IssueArea.Script:
                if (_deploymentHub is not null)
                {
                    _deploymentHub.SelectScript();
                    Navigate(_deploymentHub);
                }
                return;
            case IssueArea.Experience:
                if (_remediationPage is not null)
                {
                    Navigate(_remediationPage);
                }
                else if (_experiencePage is not null)
                {
                    if (issue.Message.Contains("dark mode logo", StringComparison.OrdinalIgnoreCase)
                        || issue.Message.Contains("taskbar icon", StringComparison.OrdinalIgnoreCase)
                        || issue.Message.Contains("accent", StringComparison.OrdinalIgnoreCase))
                    {
                        _experiencePage.SelectBranding();
                    }
                    else if (issue.Message.Contains("restart prompt", StringComparison.OrdinalIgnoreCase)
                        || issue.Message.Contains("completion", StringComparison.OrdinalIgnoreCase)
                        || issue.Message.Contains("progress", StringComparison.OrdinalIgnoreCase))
                    {
                        if (issue.Message.Contains("restart prompt", StringComparison.OrdinalIgnoreCase)
                            || issue.Message.Contains("completion", StringComparison.OrdinalIgnoreCase))
                        {
                            _experiencePage.SelectedType = DeploymentType.Install;
                        }

                        _experiencePage.SelectProgress();
                    }
                    else
                    {
                        if (issue.Message.StartsWith("Uninstall ", StringComparison.OrdinalIgnoreCase))
                        {
                            _experiencePage.SelectedType = DeploymentType.Uninstall;
                        }
                        else if (issue.Message.StartsWith("Repair ", StringComparison.OrdinalIgnoreCase))
                        {
                            _experiencePage.SelectedType = DeploymentType.Repair;
                        }
                        else if (issue.Message.StartsWith("Install ", StringComparison.OrdinalIgnoreCase))
                        {
                            _experiencePage.SelectedType = DeploymentType.Install;
                        }

                        _experiencePage.SelectWelcome();
                        if (issue.Target is not ProcessToClose)
                        {
                            _experiencePage.ExpandWelcomeDetails = true;
                        }
                    }

                    Navigate(_experiencePage);
                }
                return;
            case IssueArea.Detection:
                if (_remediationPage is not null)
                {
                    Navigate(_remediationPage);
                }
                else if (_intuneHub is not null)
                {
                    _intuneHub.SelectDetection(issue.Target as DetectionRule);
                    if (issue.Target is null && issue.Message.Contains("cannot be negative", StringComparison.OrdinalIgnoreCase))
                    {
                        _intuneHub.Detection.IsHardwareRequirementsExpanded = true;
                    }

                    Navigate(_intuneHub);
                }
                return;
            case IssueArea.Intune:
                if (_remediationPage is not null)
                {
                    if (issue.Step is { } step && _remediationStepsPage is not null
                        && (step != _remediationPage.PrimaryInlineStep
                            || issue.Message.Contains("FilterScript", StringComparison.OrdinalIgnoreCase)
                            || issue.Message.Contains("isn't used by removal remediation", StringComparison.OrdinalIgnoreCase)
                            || issue.Message.Contains("match mode", StringComparison.OrdinalIgnoreCase)
                            || issue.Message.Contains("regular expression", StringComparison.OrdinalIgnoreCase)))
                    {
                        _remediationStepsPage.Select(step);
                        Navigate(_remediationStepsPage);
                    }
                    else
                    {
                        Navigate(_remediationPage);
                    }
                }
                else if (_intuneHub is not null)
                {
                    if (IntunePageViewModel.IsRemediationIssue(issue))
                    {
                        _intuneHub.SelectRemediation();
                    }
                    else
                    {
                        _intuneHub.SelectCompanyPortal();
                        if (issue.Message.Contains("Information URL", StringComparison.OrdinalIgnoreCase)
                            || issue.Message.Contains("Privacy URL", StringComparison.OrdinalIgnoreCase))
                        {
                            _intuneHub.Intune.IsCatalogueDetailsExpanded = true;
                        }
                        else if (issue.Message.Contains("Deploy mode", StringComparison.OrdinalIgnoreCase)
                            || issue.Message.Contains("Restart behaviour", StringComparison.OrdinalIgnoreCase))
                        {
                            _intuneHub.Intune.IsRuntimeOverridesExpanded = true;
                        }
                    }

                    Navigate(_intuneHub);
                }
                return;
            default:
                GoToSection("build");
                return;
        }
    }

    /// <summary>
    /// Rebuilds one deployment flow inside the Deployment hub after steps were added from elsewhere,
    /// such as from Sandbox leftover results, without leaving the page the user is on.
    /// </summary>
    public void ReloadFlowPage(DeploymentType type)
    {
        if (Session is not { } s)
        {
            return;
        }

        _deploymentHub?.ReloadFlow(type);
        if (type == DeploymentType.Uninstall)
        {
            _remediationStepsPage?.SyncFromModel();
        }

        s.Refresh(force: true);
        UpdateBadges();
    }

    /// <summary>
    /// True, and says so, while a build runs. Actions that recreate the pages have to wait, because the page that shows the
    /// build stops it when it goes.
    /// </summary>
    internal bool IsHeldUpByBuild()
    {
        if (HasActiveBuild)
        {
            ShowToast("Wait for the build to finish, or stop it first.");
        }

        return HasActiveBuild;
    }

    /// <summary>True when the last build failed and the page on screen doesn't say why.</summary>
    private bool HidesBuildError => _buildPage is { HasBuildError: true, IsBuilding: false } build && CurrentPage != build;

    /// <summary>Recreates the hub pages after a bulk model change while preserving the current hub and sub-tab.</summary>
    public void RefreshPagesAfterBulkChange()
    {
        var currentType = SelectedNav?.Page.GetType();
        var overviewTab = _overviewPage?.SelectedTab ?? OverviewTab.Summary;
        var installerTab = _installerHub?.SelectedTab ?? InstallerHubTab.Installer;
        var deployTab = _deploymentHub?.SelectedTab ?? DeploymentHubTab.Install;
        var experienceTab = _experiencePage?.SelectedTab ?? ExperienceTab.Welcome;
        var experienceType = _experiencePage?.SelectedType ?? DeploymentType.Install;
        var intuneTab = _intuneHub?.SelectedTab ?? IntuneHubTab.Detection;
        var buildTab = _buildPage?.SelectedTab ?? BuildTab.Build;

        RebuildNavigation();

        if (_overviewPage is not null)
        {
            _overviewPage.SelectedTab = overviewTab;
        }

        if (_installerHub is not null)
        {
            _installerHub.SelectedTab = installerTab;
        }

        if (_deploymentHub is not null)
        {
            _deploymentHub.SelectedTab = deployTab;
        }

        if (_experiencePage is not null)
        {
            _experiencePage.SelectedType = experienceType;
            _experiencePage.SelectedTab = experienceTab;
        }

        if (_intuneHub is not null)
        {
            _intuneHub.SelectedTab = intuneTab;
        }

        if (_buildPage is not null)
        {
            _buildPage.SelectedTab = buildTab;
        }

        SelectedNav = NavItems.FirstOrDefault(n => n.Page.GetType() == currentType) ?? NavItems[0];
        Session?.Refresh(force: true);
        UpdateBadges();
    }

    public void ShowToast(string message)
    {
        if (_disposed)
        {
            return;
        }

        Toast = message;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // ------------------------------------------------------------------ session & badges

    internal void CheckSourcesInBackground(ProjectSession session, bool full = true) => _ = VerifySourcesSafeAsync(session, full);

    private async Task AskSafeAsync(string title, string message)
    {
        try
        {
            await Dialogs.AskAsync(title, message, "OK");
        }
        catch (Exception)
        {
            // Ignore dialog failures triggered from background status saves.
        }
    }

    private async Task VerifySourcesSafeAsync(ProjectSession session, bool full = true)
    {
        try
        {
            await VerifySourcesAsync(session, full);
        }
        catch (Exception)
        {
            // Background source checks are best-effort; explicit build/test actions verify again.
        }
    }

    public async Task<bool> VerifySourcesAsync(ProjectSession session, bool full = true)
    {
        if (!IsActiveSession(session))
        {
            return false;
        }

        if (ProjectFingerprint.TracksSources(session.Project.Status.LastBuildFingerprint))
        {
            if (!await session.CheckSourcesAsync(full) || !IsActiveSession(session))
            {
                return false;
            }
        }
        else if (!full)
        {
            return false;
        }

        RefreshSession(force: true);
        return true;
    }

    // ------------------------------------------------------------------ recovery of unsaved work

    private (ProjectSession Session, string Snapshot)? _discarded;
    private string? _recoverySnapshot;
    private long? _recoveryWritten;
    private bool _isWritingRecovery;

    internal RecoveryStore Recovery { get; }

    /// <summary>The least time between two recovery copies of the same work.</summary>
    internal TimeSpan RecoveryInterval { get; set; } = TimeSpan.FromSeconds(30);

    private async Task SaveRecoveryCopySafeAsync()
    {
        try
        {
            await SaveRecoveryCopyAsync();
        }
        catch (Exception)
        {
            // The copy is a safety net, and errors in it must not crash the UI timer.
        }
    }

    /// <summary>Copies unsaved work to the recovery folder when it has changed since the last copy. Never touches the project file.</summary>
    internal async Task SaveRecoveryCopyAsync()
    {
        if (_disposed || _isWritingRecovery || Session is not { LastSnapshot: { Length: > 0 } snapshot } s)
        {
            return;
        }

        if (!s.IsDirty)
        {
            ClearRecovery();
            return;
        }

        if (snapshot == _recoverySnapshot
            || (_discarded is { } discarded && discarded.Session == s && discarded.Snapshot == snapshot)
            || (_recoveryWritten is { } written && Stopwatch.GetElapsedTime(written) < RecoveryInterval))
        {
            return;
        }

        _discarded = null;
        _isWritingRecovery = true;
        _recoveryWritten = Stopwatch.GetTimestamp();
        try
        {
            var (ticket, path, fileTime) = (Recovery.Ticket, s.FilePath, s.FileTime);
            if (await Task.Run(() => Recovery.Write(ticket, snapshot, path, fileTime)) && ticket == Recovery.Ticket)
            {
                _recoverySnapshot = snapshot;
            }
        }
        finally
        {
            _isWritingRecovery = false;
        }
    }

    /// <summary>Deletes the recovery copy of the open work. Only for work that has just been saved or discarded.</summary>
    private void ClearRecovery()
    {
        _discarded = null;
        _recoverySnapshot = null;
        _recoveryWritten = null;
        Recovery.Clear();
    }

    /// <summary>
    /// Opens work that an earlier window left unsaved. It stays unsaved, and its copy stays until it's saved or discarded.
    /// </summary>
    internal async Task RestoreAsync(string id)
    {
        if (_isOpeningProject || _disposed)
        {
            return;
        }

        _isOpeningProject = true;
        using var _ = Home.EnterBusy();
        try
        {
            var copy = await Task.Run(() => Recovery.Find(id));
            var onDisk = await Task.Run(() => SnapshotOnDisk(copy?.ProjectPath));
            if (_disposed)
            {
                return;
            }

            if (copy is not null)
            {
                var replacesSameFile = Session?.FilePath is { } open && string.Equals(open, copy.ProjectPath, StringComparison.OrdinalIgnoreCase);
                if (!await ConfirmCloseCurrentSessionAsync() || _disposed)
                {
                    return;
                }

                // Answering "Save" to that wrote the file again.
                if (replacesSameFile)
                {
                    onDisk = SnapshotOnDisk(copy.ProjectPath);
                }
            }

            // Nothing may wait between claiming the copy and opening it, or the work that was open could change unnoticed.
            if (copy is null || !Recovery.Claim(id))
            {
                _discarded = null;
                await Dialogs.AskAsync("Couldn't restore the changes", "Another Packwright window has them open, or the copy can't be read any more.", "OK");
                return;
            }

            OpenSession(copy.Project, copy.ProjectPath, recovered: (onDisk, copy.FileTime));
            Recovery.Adopt(id);
            ReturnToProject();
            ShowToast("Restored your unsaved changes. Save the project to keep them.");
        }
        finally
        {
            _isOpeningProject = false;
            Home.RefreshRecovered();
        }
    }

    /// <summary>The project file as a session would compare with. Empty when there's none, or it can't be read.</summary>
    private static string SnapshotOnDisk(string? path)
    {
        try
        {
            return path is null ? string.Empty : ProjectSerializer.Serialize(ProjectSerializer.Load(path));
        }
        catch (Exception)
        {
            // Everything in the restored work counts as unsaved then.
            return string.Empty;
        }
    }

    private async Task RefreshWhenPausedSafeAsync()
    {
        try
        {
            await RefreshWhenPausedAsync();
        }
        catch (Exception)
        {
            // Background validation errors must not crash the UI timer.
        }
    }

    /// <summary>Checks the open package in the background for changes since last time, unless it's a slow one that's still being typed in.</summary>
    internal async Task<bool> RefreshWhenPausedAsync()
    {
        if (_disposed || Session is not { } s || s.WaitsForPause() || _isRefreshingInBackground)
        {
            return false;
        }

        _isRefreshingInBackground = true;
        try
        {
            if (!await s.RefreshInBackgroundAsync() || _disposed || Session != s)
            {
                return false;
            }

            UpdateBadges();
            CurrentPage?.OnProjectChanged();
            return true;
        }
        finally
        {
            _isRefreshingInBackground = false;
        }
    }

    public void RefreshSession(bool force = false)
    {
        if (_disposed || Session is not { } s)
        {
            return;
        }

        if (s.Refresh(force))
        {
            UpdateBadges();
            CurrentPage?.OnProjectChanged();
        }
    }

    private void UpdateBadges()
    {
        if (Session is not { } s)
        {
            return;
        }

        foreach (var item in NavItems)
        {
            if (item.Areas.Count > 0)
            {
                item.ErrorCount = s.Issues.Count(i => item.Covers(i.Area) && i.Severity == IssueSeverity.Error);
                item.WarningCount = s.Issues.Count(i => item.Covers(i.Area) && i.Severity == IssueSeverity.Warning);
            }
        }

        _overviewPage?.Refresh();
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(ProjectPrimaryLabel));
        OnPropertyChanged(nameof(ProjectSecondaryLabel));
        OnPropertyChanged(nameof(IsDirty));
        RefreshWorkspaceHeader();
    }

    private void RefreshWorkspaceHeader()
    {
        var s = Session;
        if (s is not null && s.Project.RemediationOnly && _remediationPage is { } rem)
        {
            IsBuilding = rem.IsExportingRemediation;
            BuildingLabel = "Exporting…";
            OnPropertyChanged(nameof(HasActiveBuild));
            IsBusyWorking = rem.IsExportingRemediation || rem.IsPublishingRemediation || rem.IsReadingInstaller || rem.IsCheckingInstaller;
            ShowQuickArchive = rem.HasExportedRemediation;

            if (rem.IsExportingRemediation)
            {
                StagePillText = "Exporting…";
                StagePillTone = "Accent";
            }
            else if (rem.IsCheckingInstaller)
            {
                StagePillText = "Checking installer…";
                StagePillTone = "Accent";
            }
            else if (s.ErrorCount > 0)
            {
                StagePillText = PackageWorkflow.Plural(s.ErrorCount, "problem");
                StagePillTone = "Error";
            }
            else if (rem.ExportedMatchesCurrent)
            {
                StagePillText = "Exported";
                StagePillTone = "Success";
            }
            else if (rem.ExportedOutOfDate)
            {
                StagePillText = "Export again";
                StagePillTone = "Warning";
            }
            else if (s.WarningCount > 0)
            {
                StagePillText = $"Ready · {PackageWorkflow.Plural(s.WarningCount, "warning")}";
                StagePillTone = "Warning";
            }
            else
            {
                StagePillText = "Ready to export";
                StagePillTone = "Accent";
            }

            if (rem.IsExportingRemediation)
            {
                ShowPrimaryCta = false;
            }
            else if (rem.IsCheckingInstaller)
            {
                ShowPrimaryCta = true;
                PrimaryCtaLabel = "Skip checks";
                PrimaryCtaIcon = "close";
                PrimaryCtaAccent = false;
            }
            else if (s.ErrorCount > 0)
            {
                ShowPrimaryCta = true;
                PrimaryCtaLabel = $"Fix {PackageWorkflow.Plural(s.ErrorCount, "problem")}";
                PrimaryCtaIcon = "triangle-alert";
                PrimaryCtaAccent = true;
            }
            else
            {
                ShowPrimaryCta = true;
                PrimaryCtaLabel = rem.ExportButtonLabel;
                PrimaryCtaIcon = "download";
                PrimaryCtaAccent = true;
            }

            OnPropertyChanged(nameof(CanUpdateInstaller));
            PrimaryCtaCommand.NotifyCanExecuteChanged();
            UpdateInstallerCommand.NotifyCanExecuteChanged();
            ConvertToPackageCommand.NotifyCanExecuteChanged();
            SaveAsTemplateCommand.NotifyCanExecuteChanged();
            return;
        }

        var build = _buildPage;
        var overview = _overviewPage;
        if (s is null || build is null || overview is null)
        {
            StagePillText = string.Empty;
            StagePillTone = "Default";
            ShowPrimaryCta = false;
            ShowQuickArchive = false;
            IsBuilding = false;
            BuildingLabel = "Building…";
            OnPropertyChanged(nameof(HasActiveBuild));
            IsBusyWorking = false;
            OnPropertyChanged(nameof(CanUpdateInstaller));
            PrimaryCtaCommand.NotifyCanExecuteChanged();
            UpdateInstallerCommand.NotifyCanExecuteChanged();
            ConvertToPackageCommand.NotifyCanExecuteChanged();
            SaveAsTemplateCommand.NotifyCanExecuteChanged();
            return;
        }

        IsBuilding = build.IsBuilding;
        BuildingLabel = "Building…";
        OnPropertyChanged(nameof(HasActiveBuild));
        IsBusyWorking = build.IsBuilding || build.Installer.IsCheckingInstaller || s.IsCheckingSources || build.IsGettingToolkit;
        ShowQuickArchive = overview.ShowArchive;

        var wf = s.Workflow;
        var next = overview.Next;
        var built = wf?.Stage is WorkflowStage.Built or WorkflowStage.Tested && build.HasPublishFiles && build.HasSandboxFiles;
        var tested = wf?.Stage == WorkflowStage.Tested && built;
        var testFailed = built && wf?.Steps.FirstOrDefault(st => st.Key == "test")?.State == GuideState.Attention;

        if (build.IsBuilding)
        {
            StagePillText = "Building…";
            StagePillTone = "Accent";
        }
        else if (s.ErrorCount > 0)
        {
            StagePillText = PackageWorkflow.Plural(s.ErrorCount, "problem");
            StagePillTone = "Error";
        }
        else if (build.Installer.IsCheckingInstaller)
        {
            StagePillText = "Checking installer…";
            StagePillTone = "Accent";
        }
        else if (!build.HasToolkits)
        {
            StagePillText = "Toolkit needed";
            StagePillTone = "Warning";
        }
        else if (HidesBuildError)
        {
            StagePillText = "Build failed";
            StagePillTone = "Error";
        }
        else if (wf?.ChangedSinceBuild == true || (wf?.Stage is WorkflowStage.Built or WorkflowStage.Tested && (!build.HasPublishFiles || !build.HasSandboxFiles)))
        {
            StagePillText = "Rebuild needed";
            StagePillTone = "Warning";
        }
        else if (testFailed)
        {
            StagePillText = "Test failed";
            StagePillTone = "Error";
        }
        else if (tested)
        {
            StagePillText = build.IsPublished ? "Published" : "Tested";
            StagePillTone = "Success";
        }
        else if (built)
        {
            StagePillText = "Built";
            StagePillTone = "Success";
        }
        else if (s.WarningCount > 0)
        {
            StagePillText = $"Ready · {PackageWorkflow.Plural(s.WarningCount, "warning")}";
            StagePillTone = "Warning";
        }
        else
        {
            StagePillText = "Ready to build";
            StagePillTone = "Accent";
        }

        // Context-aware Primary CTA in the workspace header.
        if (next.Key is "progress" or "verifying")
        {
            ShowPrimaryCta = false;
        }
        else if (next.Key == "toolkit")
        {
            ShowPrimaryCta = true;
            PrimaryCtaLabel = build.IsGettingToolkit ? "Downloading…" : "Download toolkit";
            PrimaryCtaIcon = "download";
            PrimaryCtaAccent = true;
        }
        else if (next.Key == "checking")
        {
            ShowPrimaryCta = true;
            PrimaryCtaLabel = "Skip checks";
            PrimaryCtaIcon = "close";
            PrimaryCtaAccent = false;
        }
        else if (s.ErrorCount > 0)
        {
            ShowPrimaryCta = true;
            PrimaryCtaLabel = $"Fix {PackageWorkflow.Plural(s.ErrorCount, "problem")}";
            PrimaryCtaIcon = "triangle-alert";
            PrimaryCtaAccent = true;
        }
        else if (HidesBuildError)
        {
            ShowPrimaryCta = true;
            PrimaryCtaLabel = "See what went wrong";
            PrimaryCtaIcon = "triangle-alert";
            PrimaryCtaAccent = true;
        }
        else if (tested && !testFailed && (build.CanPublish || build.IsPublishing))
        {
            // Publishing the same build again makes another app, so that isn't the next step once it's in Intune.
            var published = build.IsPublished && !build.IsPublishing;
            ShowPrimaryCta = true;
            PrimaryCtaLabel = published ? "View publish details" : "Publish to Intune";
            PrimaryCtaIcon = published ? "circle-check" : "cloud-upload";
            PrimaryCtaAccent = !published;
        }
        else if (built && !tested)
        {
            ShowPrimaryCta = true;
            PrimaryCtaLabel = testFailed ? "View test results" : "Test in Sandbox";
            PrimaryCtaIcon = testFailed ? "triangle-alert" : "shield-check";
            PrimaryCtaAccent = true;
        }
        else if (next.Key == "switches" && CurrentPage != _installerHub)
        {
            ShowPrimaryCta = true;
            PrimaryCtaLabel = "Review switches";
            PrimaryCtaIcon = "scan-search";
            PrimaryCtaAccent = true;
        }
        else
        {
            ShowPrimaryCta = true;
            PrimaryCtaLabel = build.BuildLabel;
            PrimaryCtaIcon = "hammer";
            PrimaryCtaAccent = true;
        }

        OnPropertyChanged(nameof(CanUpdateInstaller));
        PrimaryCtaCommand.NotifyCanExecuteChanged();
        UpdateInstallerCommand.NotifyCanExecuteChanged();
        ConvertToPackageCommand.NotifyCanExecuteChanged();
        SaveAsTemplateCommand.NotifyCanExecuteChanged();
    }

    public void ReturnToProject()
    {
        if (_remediationPage is not null)
        {
            Navigate(_remediationPage);
        }
        else if (_overviewPage is not null)
        {
            Navigate(_overviewPage);
        }
    }

    public async Task<bool> OpenSessionAsync(PackageProject project, string? path, IEnumerable<Guid>? stepsToReview = null)
    {
        if (_disposed || !await ConfirmCloseCurrentSessionAsync() || _disposed)
        {
            return false;
        }

        OpenSession(project, path, stepsToReview);
        ReturnToProject();
        return true;
    }

    /// <summary>Replaces the open project without asking.</summary>
    public void OpenSession(PackageProject project, string? path, IEnumerable<Guid>? stepsToReview = null) =>
        OpenSession(project, path, recovered: null, stepsToReview);

    /// <param name="recovered">For restored work, the project file as it is now and when it was written that the work started from.</param>
    private void OpenSession(PackageProject project, string? path, (string OnDisk, DateTime? FileTime)? recovered, IEnumerable<Guid>? stepsToReview = null)
    {
        if (_disposed)
        {
            return;
        }

        ClearRecovery();
        DisposeSessionPages();
        var session = new ProjectSession(
            project,
            path,
            () => SettingsPage.DefaultToolkit,
            () => Settings.DefaultLogoPath,
            () => Settings.DefaultDarkLogoPath,
            () => Settings.DefaultTaskbarIconPath,
            () => Extensions.Root,
            () => Signer);
        if (recovered is { } baseline)
        {
            session.StartFromRecovery(baseline.OnDisk, baseline.FileTime);
        }

        Session = session;
        foreach (var id in stepsToReview ?? [])
        {
            Session.StepsToReview.Add(id);
        }

        RebuildNavigation();
        Session.Refresh(force: true);
        UpdateBadges();
        if (path is not null)
        {
            Settings.AddRecentProject(path);
            Home.RefreshRecent();
        }
    }

    /// <summary>Pulls central branding, toolkit and extension defaults from Settings into the open package.</summary>
    public void ApplySettingsDefaults()
    {
        if (Session is not { } session)
        {
            return;
        }

        Settings.ApplyBrandingAndToolkitDefaults(session.Project);
        session.MarkDirty();
        RefreshSession(force: true);
        _appIcon?.Refresh();
        _overviewPage?.Application.OnProjectChanged();
        _overviewPage?.Refresh();
        _experiencePage?.OnProjectChanged();
        _deploymentHub?.Script.OnProjectChanged();
        CheckSourcesInBackground(session, full: true);
        ShowToast("Applied Settings defaults to this package.");
    }

    internal void NotifyExtensionsChanged()
    {
        if (Session is not { } s)
        {
            return;
        }

        RefreshSession(force: true);
        _overviewPage?.Refresh();
        _deploymentHub?.OnProjectChanged();
        _buildPage?.Signing.Refresh();
        CheckSourcesInBackground(s, full: true);
    }

    /// <summary>Takes in what's in the output folder of the last build, such as the record of a publish from PowerShell.</summary>
    internal void ReadBuildOutput() => _buildPage?.RefreshOutputs();

    public void ApplyInstallerUpdate(InstallerUpdate update)
    {
        ShowUpdated(Session!.WithChanges(update.Updated));
        ShowToast("Installer updated. Review the package before saving.");
    }

    /// <summary>
    /// Saves an installer update as a project of its own and opens that. The project it came from keeps its file and output.
    /// Throws when the new project can't be saved, with the open one as it was.
    /// </summary>
    /// <param name="previousPackage">The package of the last build, to test the upgrade from.</param>
    internal void ApplyInstallerUpdateAsNewProject(InstallerUpdate update, string? previousPackage)
    {
        var current = Session!;
        var project = update.Updated;
        var hadOwnOutput = !ProjectSession.IsDefaultOutput(project.Intune.OutputFolder, current.FilePath, Settings.OutputsRoot);
        project.Intune.OutputFolder = "Output";

        // The last build and its tests are the other project's. What was published goes along, for the next version to replace.
        project.Status = new ProjectStatus { PreviousPackage = previousPackage ?? project.Status.PreviousPackage };
        if (!TryResolveAutomaticProjectPath(project, out var path, out _))
        {
            path = FreeProjectPath(current.Project.ProjectDirectory!, project);
        }

        var next = current.WithChanges(project);
        try
        {
            next.Save(path, Settings.OutputsRoot);
        }
        catch
        {
            next.Dispose();
            throw;
        }

        ClearRecovery();
        Settings.AddRecentProject(path);
        Home.RefreshRecent();
        var kept = current.Project.App.Version.Trim();
        ShowUpdated(next);
        ShowToast($"Saved {Path.GetFileName(path)} as a new project. {kept} is still in its own."
            + (hadOwnOutput ? " The new one builds to the default output folder." : string.Empty));
    }

    private void ShowUpdated(ProjectSession session)
    {
        DisposeSessionPages();
        Session = session;
        RebuildNavigation();
        Navigate<OverviewPageViewModel>();
        _installerHub?.Installer.StartChecks();
    }

    /// <summary>Asks to stop any active build and save unsaved changes before closing or replacing the session.</summary>
    private async Task<bool> ConfirmCloseCurrentSessionAsync()
    {
        if (HasActiveBuild)
        {
            var answer = await Dialogs.AskAsync("Stop the build?", "A package build is still running. Stop it and close this package?", "Stop and close", "Keep building");
            if (answer != 0)
            {
                return false;
            }

            CancelActiveBuild();
        }

        return await ConfirmDiscardAsync();
    }

    /// <summary>Asks to save unsaved changes. Returns false when the user cancels.</summary>
    public async Task<bool> ConfirmDiscardAsync()
    {
        if (Session is not { } s)
        {
            return true;
        }

        s.Refresh();
        if (!s.IsDirty)
        {
            ClearRecovery();
            return true;
        }

        var choice = await Dialogs.AskAsync("Save changes?", $"{s.DisplayName} has changes that haven't been saved.", "Save", "Don't save", "Cancel");
        if (choice == 1)
        {
            // The recovery copy goes when the project does. Until then, something can still keep it open.
            _discarded = (s, s.LastSnapshot);
        }

        return choice switch
        {
            0 => await SaveAsync(),
            1 => true,
            _ => false,
        };
    }

    // ------------------------------------------------------------------ commands

    [RelayCommand]
    private void Select(NavItem item) => SelectedNav = item;

    private bool CanRunPrimaryCta() => Session is not null && !Session.IsCheckingSources && !(_buildPage?.IsGettingToolkit == true);

    [RelayCommand(CanExecute = nameof(CanRunPrimaryCta))]
    private async Task PrimaryCta()
    {
        if (Session is null)
        {
            return;
        }

        RefreshSession(force: true);
        if (Session.Project.RemediationOnly && _remediationPage?.IsCheckingInstaller == true)
        {
            _remediationPage.SkipInstallerChecksCommand.Execute(null);
            return;
        }

        if (Session.ErrorCount > 0 && Session.Issues.FirstOrDefault(i => i.Severity == IssueSeverity.Error) is { } firstError)
        {
            GoTo(firstError);
            return;
        }

        if (Session.Project.RemediationOnly)
        {
            if (_remediationPage?.ExportRemediationCommand.CanExecute(null) == true)
            {
                await _remediationPage.ExportRemediationCommand.ExecuteAsync(null);
            }

            return;
        }

        if (_overviewPage is null || _buildPage is null)
        {
            return;
        }

        if (HidesBuildError)
        {
            GoToSection("build");
            return;
        }

        var wf = Session.Workflow;
        var built = wf?.Stage is WorkflowStage.Built or WorkflowStage.Tested && _buildPage.HasPublishFiles && _buildPage.HasSandboxFiles;
        var tested = wf?.Stage == WorkflowStage.Tested && built;
        var testFailed = built && wf?.Steps.FirstOrDefault(st => st.Key == "test")?.State == GuideState.Attention;

        if (tested && !testFailed && (_buildPage.CanPublish || _buildPage.IsPublishing))
        {
            GoToSection("publish");
            return;
        }

        if (built && !tested)
        {
            GoToSection("test");
            return;
        }

        if (_overviewPage.Next.Key == "switches" && CurrentPage != _installerHub)
        {
            GoToSection("installer");
            return;
        }

        if (_overviewPage.Next.Key is "build" or "switches" or "warnings")
        {
            if (_buildPage.BuildCommand.CanExecute(null))
            {
                await _buildPage.BuildCommand.ExecuteAsync(null);
            }
            else
            {
                GoToSection("build");
            }

            return;
        }

        if (_overviewPage.ContinueCommand.CanExecute(null))
        {
            await _overviewPage.ContinueCommand.ExecuteAsync(null);
        }
    }

    [RelayCommand]
    private void StagePill()
    {
        if (Session is null)
        {
            return;
        }

        if (Session.Issues.FirstOrDefault(i => i.Severity == IssueSeverity.Error) is { } error)
        {
            GoTo(error);
        }
        else if (Session.Project.RemediationOnly)
        {
            GoToSection("remediation");
        }
        else if (Session.Workflow?.Stage == WorkflowStage.Tested && _buildPage is { CanPublish: true } or { IsPublishing: true })
        {
            GoToSection("publish");
        }
        else if (Session.Workflow?.Stage == WorkflowStage.Built && _buildPage?.HasSandboxFiles == true)
        {
            GoToSection("test");
        }
        else
        {
            GoToSection("build");
        }
    }

    [RelayCommand]
    private void StopBuild() => CancelActiveBuild();

    [RelayCommand]
    private void OpenQuickArchive()
    {
        if (IsRemediationOnly)
        {
            if (_remediationPage?.OpenExportedRemediationCommand.CanExecute(null) == true)
            {
                _remediationPage.OpenExportedRemediationCommand.Execute(null);
            }

            return;
        }

        if (_buildPage?.OpenOutputCommand.CanExecute("Intune") == true)
        {
            _buildPage.OpenOutputCommand.Execute("Intune");
        }
    }

    private bool CanConvertToPackage() => IsRemediationOnly && !IsBuilding && !IsBusyWorking;

    [RelayCommand(CanExecute = nameof(CanConvertToPackage))]
    private void ConvertToPackage()
    {
        if (!CanConvertToPackage() || Session is not { } s || !s.Project.RemediationOnly)
        {
            return;
        }

        _remediationInstaller?.StopChecks();
        s.Project.RemediationOnly = false;
        ProjectFactory.ResetProgressWindow(s.Project);
        var hasInstaller = Core.Analysis.InstallerSwitches.MainInstaller(s.Project) is { Analysis: not null };
        if (Core.Analysis.InstallerSwitches.MainInstaller(s.Project) is { Analysis: not null } installer)
        {
            if (string.IsNullOrWhiteSpace(s.Project.App.Version))
            {
                s.Project.App.Version = installer.Analysis.BestVersion;
            }

            ProjectFactory.AddDefaultSteps(s.Project, installer, installer.Analysis, onlyIntoEmpty: true);
            ProjectFactory.AddRepairs(s.Project, installer);
            ProjectFactory.AddDefaultDetection(s.Project, installer.Analysis);
            ProjectFactory.TakeDetails(s.Project, installer.Analysis);
        }

        RebuildNavigation();
        Navigate<OverviewPageViewModel>();
        if (hasInstaller)
        {
            _installerHub?.Installer.StartChecks();
        }

        s.Refresh(force: true);
        UpdateBadges();
        ShowToast("Switched to a full Intune package.");
    }

    private async Task<string?> PickOpenFileForProjectAsync(string title, params FileType[] types)
    {
        if (_isOpeningProject || _isPickingProject)
        {
            return null;
        }

        _isPickingProject = true;
        try
        {
            return await Dialogs.OpenFileAsync(title, types);
        }
        finally
        {
            _isPickingProject = false;
        }
    }

    [RelayCommand]
    private async Task NewRemediationFromInstaller()
    {
        var path = await PickOpenFileForProjectAsync("Choose an installer for the removal remediation", FileTypes.Installers, FileTypes.AllFiles);
        if (path is not null)
        {
            await CreateRemediationFromInstallerAsync(path);
        }
    }

    public Task CreateRemediationFromInstallerAsync(string path) => CreateRemediationFromInstallerAsync(path, configure: null);

    /// <param name="configure">Changes the new project before it opens.</param>
    internal async Task CreateRemediationFromInstallerAsync(string path, Action<PackageProject>? configure)
    {
        if (_isOpeningProject || _disposed)
        {
            return;
        }

        _isOpeningProject = true;
        using var _ = Home.EnterBusy();
        try
        {
            var project = await Task.Run(() => ProjectFactory.CreateForRemovalFromInstaller(path, Settings.Author, Settings.Company));
            if (_disposed)
            {
                return;
            }

            configure?.Invoke(project);

            if (await OpenSessionAsync(project, null) && !_disposed)
            {
                _remediationInstaller?.StartChecks();
            }
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                await Dialogs.AskAsync("Couldn't read the installer", $"{Path.GetFileName(path)}: {ex.Message}", "OK");
            }
        }
        finally
        {
            _isOpeningProject = false;
        }
    }

    [RelayCommand]
    private async Task NewRemediation()
    {
        if (_isOpeningProject || _disposed)
        {
            return;
        }

        _isOpeningProject = true;
        using var _ = Home.EnterBusy();
        try
        {
            var project = ProjectFactory.CreateForRemoval(Settings.Author, Settings.Company);
            await OpenSessionAsync(project, null);
        }
        finally
        {
            _isOpeningProject = false;
        }
    }

    private bool CanSaveAsTemplate() => Session is not null && !IsRemediationOnly;

    [RelayCommand(CanExecute = nameof(CanSaveAsTemplate))]
    private async Task SaveAsTemplate()
    {
        if (Session is { } session)
        {
            await Templates.SaveFromAsync(session.Project);
        }
    }

    [RelayCommand(CanExecute = nameof(CanUpdateInstaller))]
    private async Task UpdateInstaller()
    {
        if (_installerHub?.Installer.UpdateInstallerCommand.CanExecute(null) == true)
        {
            await _installerHub.Installer.UpdateInstallerCommand.ExecuteAsync(null);
        }
    }

    [RelayCommand]
    private async Task NewFromInstaller()
    {
        var path = await PickOpenFileForProjectAsync("Choose an installer", FileTypes.Installers, FileTypes.AllFiles);
        if (path is not null)
        {
            await Home.OpenDroppedAsync(path);
        }
    }

    public async Task CreateFromInstallerAsync(string path)
    {
        if (_isOpeningProject || _disposed)
        {
            return;
        }

        _isOpeningProject = true;
        using var _ = Home.EnterBusy();
        try
        {
            var (proceed, template) = await Templates.ChosenAsync();
            if (!proceed || _disposed)
            {
                return;
            }

            // The installer's own details come first, then the defaults in Settings, then the template. The template is
            // only ever used here: opening, updating or rebuilding a project never applies one.
            var project = await Task.Run(() => ProjectFactory.CreateFromInstaller(path, Settings.Author, Settings.Company));
            if (_disposed)
            {
                return;
            }

            Settings.ApplyToNewPackage(project);
            project.Toolkit.Version = SettingsPage.DefaultToolkit?.Version ?? string.Empty;
            var leftOut = template?.ApplyTo(project, Templates.ToolkitVersion);
            if (await OpenSessionAsync(project, null) && !_disposed)
            {
                _installerHub?.Installer.StartChecks();
                if (template is not null)
                {
                    ShowToast(leftOut is { Count: > 0 }
                        ? $"Used the template \"{template.Name}\", without {PackageWorkflow.Plural(leftOut.Count, "setting")} that {(leftOut.Count == 1 ? "needs" : "need")} a newer toolkit."
                        : $"Used the template \"{template.Name}\".");
                }
            }
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                await Dialogs.AskAsync("Couldn't read the installer", $"{Path.GetFileName(path)}: {ex.Message}", "OK");
            }
        }
        finally
        {
            _isOpeningProject = false;
        }
    }

    [RelayCommand]
    private async Task OpenProject()
    {
        var path = await PickOpenFileForProjectAsync("Open a Packwright project", FileTypes.Projects);
        if (path is not null)
        {
            await OpenProjectAsync(path);
        }
    }

    public async Task OpenProjectAsync(string path)
    {
        if (_isOpeningProject || _disposed)
        {
            return;
        }

        _isOpeningProject = true;
        using var _ = Home.EnterBusy();
        try
        {
            var sameAsCurrent = Session?.FilePath is { } current
                && string.Equals(Path.GetFullPath(current), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);

            // Opening the current project from Recent may save it in this dialog before reloading from disk.
            if (sameAsCurrent && !await ConfirmCloseCurrentSessionAsync())
            {
                return;
            }

            if (_disposed)
            {
                return;
            }

            var project = await Task.Run(() => ProjectSerializer.Load(path));
            if (_disposed)
            {
                return;
            }

            if (sameAsCurrent)
            {
                if (Session is not null && (HasActiveBuild || Session.IsDirty) && !await ConfirmCloseCurrentSessionAsync())
                {
                    return;
                }

                if (_disposed)
                {
                    return;
                }

                OpenSession(project, path);
                ReturnToProject();
            }
            else
            {
                await OpenSessionAsync(project, path);
            }
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                await Dialogs.AskAsync("Couldn't open the project", $"{Path.GetFileName(path)}: {ex.Message}", "OK");
            }
        }
        finally
        {
            _isOpeningProject = false;
        }
    }

    [RelayCommand]
    private async Task ImportPackage()
    {
        var path = await PickOpenFileForProjectAsync("Choose Invoke-AppDeployToolkit.ps1 or Deploy-Application.ps1", FileTypes.Scripts);
        if (path is not null)
        {
            await ImportPackageAsync(path);
        }
    }

    public async Task ImportPackageAsync(string path)
    {
        if (_isOpeningProject || _disposed)
        {
            return;
        }

        _isOpeningProject = true;
        using var _ = Home.EnterBusy();
        try
        {
            var result = await Task.Run(() => Directory.Exists(path) ? ScriptImporter.ImportFolder(path) : ScriptImporter.ImportFile(path));
            if (_disposed)
            {
                return;
            }

            if (!result.Success)
            {
                var reason = result.Messages.FirstOrDefault()?.Message ?? "The script couldn't be read.";
                await Dialogs.AskAsync("Couldn't import the package", reason, "OK");
                return;
            }

            result.Project.App.ScriptAuthor = string.IsNullOrWhiteSpace(result.Project.App.ScriptAuthor) ? Settings.Author : result.Project.App.ScriptAuthor;
            if (await OpenSessionAsync(result.Project, null, result.StepsToReview) && !_disposed)
            {
                if (_deploymentHub is not null)
                {
                    _deploymentHub.SelectFlow(DeploymentType.Install);
                    _deploymentHub.Install.ImportSummary = new ImportSummaryViewModel(result);
                    Navigate(_deploymentHub);
                }

                // Now, as filling them in when a page is opened later could change a package that's built by then.
                _installerHub?.Installer.FindDetailsNow();
                ShowToast($"Imported {result.StepCount} steps from a PSAppDeployToolkit {(result.Format == ScriptFormat.V3 ? "3" : "4")} package.");
            }
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                await Dialogs.AskAsync("Couldn't import the package", ex.Message, "OK");
            }
        }
        finally
        {
            _isOpeningProject = false;
        }
    }

    internal static string SuggestedProjectStem(PackageProject project)
    {
        var fallback = project.RemediationOnly ? "RemovalRemediation" : "Package";
        var raw = string.IsNullOrWhiteSpace(project.App.NameWithVersion) ? fallback : project.App.NameWithVersion;
        var safe = PackageBuilder.SafeFileName(raw);
        return safe.Length > 0 ? safe : fallback;
    }

    private static bool HasExistingBuildOutput(string folder) =>
        Directory.Exists(Path.Combine(folder, "Package"))
        || Directory.Exists(Path.Combine(folder, "Intune"))
        || Directory.Exists(Path.Combine(folder, "Sandbox"))
        || Directory.Exists(Path.Combine(folder, Core.Generation.RemovalRemediation.FolderName));

    /// <summary>
    /// Chooses a free .pwproj path inside <see cref="AppSettings.ProjectsRoot"/> so new projects save without
    /// overwriting an earlier project or its build output.
    /// </summary>
    internal bool TryResolveAutomaticProjectPath(PackageProject project, out string path, out string? error)
    {
        path = string.Empty;
        error = null;
        if (Settings.ProjectsRoot is not { } rawRoot)
        {
            return false;
        }

        if (rawRoot.Contains('\0') || !Path.IsPathFullyQualified(rawRoot))
        {
            error = "Your changes are still open. Enter a full path for the Projects folder in Settings, or use Save As to choose another location.";
            return false;
        }

        string fullRoot;
        try
        {
            fullRoot = Path.GetFullPath(rawRoot);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"Your changes are still open. Check the Projects folder in Settings or use Save As to choose another location.\n\n{ex.Message}";
            return false;
        }

        path = FreeProjectPath(fullRoot, project);
        return true;
    }

    /// <summary>A path in <paramref name="folder"/> named after the project, which neither another project nor its build output uses.</summary>
    private string FreeProjectPath(string folder, PackageProject project)
    {
        var stem = SuggestedProjectStem(project);
        var usesDefaultOutput = !project.RemediationOnly && ProjectSession.IsDefaultOutputMarker(project.Intune.OutputFolder);
        for (var index = 1; ; index++)
        {
            var candidateStem = index == 1 ? stem : $"{stem} ({index})";
            var candidatePath = Path.Combine(folder, candidateStem + ProjectSerializer.Extension);
            if (File.Exists(candidatePath) || Directory.Exists(candidatePath))
            {
                continue;
            }

            if (usesDefaultOutput)
            {
                var candidateOutput = ProjectSession.DefaultOutputPath(candidatePath, Settings.OutputsRoot);
                if (candidateOutput is not null && HasExistingBuildOutput(candidateOutput))
                {
                    continue;
                }
            }

            return candidatePath;
        }
    }

    /// <summary>Where a new, unsaved project's build output will go when central folders are configured in Settings.</summary>
    internal string? PlannedOutputPath(PackageProject project)
    {
        if (Settings.ProjectsRoot is not null && TryResolveAutomaticProjectPath(project, out var autoPath, out _))
        {
            return ProjectSession.DefaultOutputPath(autoPath, Settings.OutputsRoot);
        }

        if (Settings.OutputsRoot is { } rawOutputs && !rawOutputs.Contains('\0') && Path.IsPathFullyQualified(rawOutputs))
        {
            try
            {
                return Path.GetFullPath(Path.Combine(rawOutputs, SuggestedProjectStem(project)));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }
        }

        return null;
    }

    [RelayCommand]
    public async Task<bool> SaveAsync()
    {
        if (Session is not { } s)
        {
            return false;
        }

        if (s.FilePath is null)
        {
            if (Settings.ProjectsRoot is not null)
            {
                if (!TryResolveAutomaticProjectPath(s.Project, out var autoPath, out var pathError))
                {
                    await Dialogs.AskAsync("Couldn't save the project", pathError!, "OK");
                    return false;
                }

                return await SaveToAsync(s, autoPath);
            }

            return await SaveAsAsync();
        }

        if (s.WouldReplaceNewerFile)
        {
            var answer = await Dialogs.AskAsync("Replace the changed project file?",
                $"{Path.GetFileName(s.FilePath)} was saved again after the changes you restored were made. Saving here replaces that version.",
                "Save as…", "Replace", "Cancel");
            if (answer is not (0 or 1) || Session != s)
            {
                return false;
            }

            if (answer == 0)
            {
                return await SaveAsAsync();
            }
        }

        return await SaveToAsync(s, s.FilePath);
    }

    [RelayCommand]
    public async Task<bool> SaveAsAsync()
    {
        if (Session is not { } s)
        {
            return false;
        }

        var suggested = SuggestedProjectStem(s.Project) + ProjectSerializer.Extension;
        var path = await Dialogs.SaveFileAsync("Save project", suggested, ProjectSerializer.Extension.TrimStart('.'), FileTypes.Projects);
        if (path is null || Session != s)
        {
            return false;
        }

        return await SaveToAsync(s, path);
    }

    private async Task<bool> SaveToAsync(ProjectSession session, string path)
    {
        var error = TrySave(session, path);
        UpdateBadges();
        CurrentPage?.OnProjectChanged();
        if (error is not null)
        {
            await Dialogs.AskAsync("Couldn't save the project", error, "OK");
            return false;
        }

        ShowToast($"Saved {Path.GetFileName(path)}.");
        return true;
    }

    /// <param name="undo">For a save nobody asked for. It never replaces a file that something else wrote, and this takes back what it was to save.</param>
    private string? TrySave(ProjectSession session, string path, Action? undo = null)
    {
        try
        {
            session.Save(path, Settings.OutputsRoot, onlyIfUnchanged: undo is not null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            undo?.Invoke();
            session.Refresh(force: true);
            return $"Your changes are still open. Check the folder or use Save As to choose another location.\n\n{ex.Message}";
        }

        if (session == Session)
        {
            ClearRecovery();
        }

        Settings.AddRecentProject(path);
        Home.RefreshRecent();
        if (CurrentPage == PackagesPage)
        {
            // A save from the package menu, or a build that finishes, changes what its row says.
            PackagesPage.Refresh();
        }

        return null;
    }

    [RelayCommand]
    private async Task CloseProject()
    {
        if (_isOpeningProject || _disposed || !await ConfirmCloseCurrentSessionAsync() || _isOpeningProject || _disposed)
        {
            return;
        }

        ClearRecovery();
        DisposeSessionPages();
        Session = null;
        RebuildNavigation();
        SelectedNav = NavItems[0];
    }
}
