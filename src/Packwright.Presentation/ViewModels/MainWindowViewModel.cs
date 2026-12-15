using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Packwright.App.Services;
using Packwright.Core;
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
    private BuildPageViewModel? _buildPage;
    private bool _disposed;

    public MainWindowViewModel(IDialogs dialogs, AppSettings settings, ToolkitLibrary toolkits)
    {
        Dialogs = dialogs;
        Settings = settings;
        Toolkits = toolkits;
        UiPreferences.Current.Attach(settings);
        Home = new HomeViewModel(this);
        SettingsPage = new SettingsPageViewModel(this);
        SettingsPage.PropertyChanged += OnSettingsPagePropertyChanged;
        RebuildNavigation();
        SelectedNav = NavItems[0];
        Ui.PropertyChanged += OnUiPropertyChanged;

        _toastTimer = UiPlatform.Current.CreateTimer(TimeSpan.FromSeconds(4), () =>
        {
            _toastTimer?.Stop();
            Toast = null;
        });

        var ticks = 0;
        _timer = UiPlatform.Current.CreateTimer(TimeSpan.FromMilliseconds(900), () =>
        {
            RefreshSession();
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
        Ui.PropertyChanged -= OnUiPropertyChanged;
        Session?.CancelSourceCheck();
        DisposeSessionPages();
        Home.Dispose();
        SettingsPage.Dispose();
    }

    private void OnSettingsPagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsPage.HasToolkits))
        {
            UpdateBadges();
        }
    }

    private void OnUiPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(UiPreferences.ShowAdvanced))
        {
            return;
        }

        if (SelectedNav is { AdvancedOnly: true, HasErrors: false } && !Ui.ShowAdvanced)
        {
            Navigate<OverviewPageViewModel>();
        }

        RaiseNavigationChanged();
        foreach (var item in NavItems)
        {
            item.Page.OnAdvancedChanged();
        }
    }

    private void OnBuildPagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is BuildPageViewModel build && build == _buildPage && Session == build.Session && e.PropertyName == nameof(build.CanUseBuild))
        {
            RefreshStatus(build.Session, build);
        }
    }

    private void DisposeSessionPages()
    {
        if (_buildPage is not null)
        {
            _buildPage.PropertyChanged -= OnBuildPagePropertyChanged;
            _buildPage = null;
        }

        foreach (var item in NavItems)
        {
            if (item.Page != Home && item.Page != SettingsPage)
            {
                item.Page.Dispose();
            }
        }
    }

    public IDialogs Dialogs { get; }

    public AppSettings Settings { get; }

    public ToolkitLibrary Toolkits { get; }

    public HomeViewModel Home { get; }

    public UiPreferences Ui => UiPreferences.Current;

    public SettingsPageViewModel SettingsPage { get; }

    public ObservableCollection<NavItem> NavItems { get; } = [];

    [ObservableProperty] public partial NavItem? SelectedNav { get; set; }

    [ObservableProperty] public partial ProjectSession? Session { get; set; }

    [ObservableProperty] public partial string StatusText { get; set; } = string.Empty;

    /// <summary>Shown briefly at the bottom of the window after an action.</summary>
    [ObservableProperty] public partial string? Toast { get; set; }

    public PageViewModel? CurrentPage => SelectedNav?.Page;

    public bool HasProject => Session is not null;

    public bool IsStart => CurrentPage == Home;

    public bool IsOverview => CurrentPage is OverviewPageViewModel;

    public bool ShowRail => HasProject || !IsStart;

    public string WindowTitle => Session is null ? "Packwright" : $"{Session.DisplayName}{(Session.IsDirty ? " •" : string.Empty)} – Packwright";

    public string ProjectState => Session is null ? string.Empty
        : Session.IsDirty ? (Session.FilePath is null ? "Not saved yet" : "Unsaved changes")
        : "All changes saved";

    public bool HasPackageItems => NavItems.Any(n => n.Group == NavGroup.Package);

    public IEnumerable<NavItem> StartItems => VisibleItems.Where(n => n.Group == NavGroup.Start);

    public IEnumerable<NavItem> PackageItems => VisibleItems.Where(n => n.Group == NavGroup.Package);

    public IEnumerable<NavItem> OutputItems => VisibleItems.Where(n => n.Group == NavGroup.Output);

    public IEnumerable<NavItem> ToolItems => VisibleItems.Where(n => n.Group == NavGroup.Tools);

    /// <summary>Package pages offer the switch between essential and advanced settings.</summary>
    public bool ShowsAdvancedToggle => SelectedNav?.Group is NavGroup.Package or NavGroup.Output;

    partial void OnSelectedNavChanged(NavItem? oldValue, NavItem? newValue)
    {
        oldValue?.Page.OnHidden();

        OnPropertyChanged(nameof(CurrentPage));
        OnPropertyChanged(nameof(IsStart));
        OnPropertyChanged(nameof(IsOverview));
        OnPropertyChanged(nameof(ShowRail));
        OnPropertyChanged(nameof(ShowsAdvancedToggle));
        RefreshVisibility();
        if (Session is { } session && newValue?.Page is FilesPageViewModel or OverviewPageViewModel or BuildPageViewModel)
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

    partial void OnSessionChanged(ProjectSession? oldValue, ProjectSession? newValue)
    {
        oldValue?.CancelSourceCheck();
        if (newValue is null)
        {
            StatusText = string.Empty;
        }

        OnPropertyChanged(nameof(HasProject));
        OnPropertyChanged(nameof(ShowRail));
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(ProjectState));
    }

    // ------------------------------------------------------------------ navigation

    private void RebuildNavigation()
    {
        DisposeSessionPages();
        NavItems.Clear();
        NavItems.Add(new NavItem(Home, NavGroup.Start));
        if (Session is { } s)
        {
            var installer = new InstallerPageViewModel(this, s);
            var intune = new IntunePageViewModel(this, s);
            var build = new BuildPageViewModel(this, s, installer);
            _buildPage = build;
            build.PropertyChanged += OnBuildPagePropertyChanged;
            NavItems.Add(new NavItem(new OverviewPageViewModel(this, s, build, intune), NavGroup.Package));
            NavItems.Add(new NavItem(installer, NavGroup.Package));
            NavItems.Add(new NavItem(new ApplicationPageViewModel(s), NavGroup.Package, IssueArea.Application) { AdvancedOnly = true });
            NavItems.Add(new NavItem(new FilesPageViewModel(this, s), NavGroup.Package, IssueArea.Files) { AdvancedOnly = true });
            NavItems.Add(new NavItem(new FlowPageViewModel(this, s, DeploymentType.Install), NavGroup.Package, IssueArea.Install) { AdvancedOnly = true });
            NavItems.Add(new NavItem(new FlowPageViewModel(this, s, DeploymentType.Uninstall), NavGroup.Package, IssueArea.Uninstall) { AdvancedOnly = true });
            NavItems.Add(new NavItem(new FlowPageViewModel(this, s, DeploymentType.Repair), NavGroup.Package, IssueArea.Repair) { AdvancedOnly = true });
            NavItems.Add(new NavItem(new ExperiencePageViewModel(this, s), NavGroup.Package, IssueArea.Experience));
            NavItems.Add(new NavItem(new DetectionPageViewModel(this, s), NavGroup.Package, IssueArea.Detection));
            NavItems.Add(new NavItem(intune, NavGroup.Package, IssueArea.Intune) { AdvancedOnly = true });
            NavItems.Add(new NavItem(build, NavGroup.Output));
            NavItems.Add(new NavItem(new ScriptPageViewModel(this, s), NavGroup.Output, IssueArea.Script) { AdvancedOnly = true });
        }

        NavItems.Add(new NavItem(SettingsPage, NavGroup.Tools));
        RaiseNavigationChanged();
    }

    private void RaiseNavigationChanged()
    {
        OnPropertyChanged(nameof(StartItems));
        OnPropertyChanged(nameof(HasPackageItems));
        OnPropertyChanged(nameof(PackageItems));
        OnPropertyChanged(nameof(OutputItems));
        OnPropertyChanged(nameof(ToolItems));
    }

    /// <summary>
    /// The pages in the rail. Pages most packages never need, such as Files and Repair, show with advanced settings,
    /// or when they have a problem to fix.
    /// </summary>
    private IEnumerable<NavItem> VisibleItems => NavItems.Where(n => !n.AdvancedOnly || Ui.ShowAdvanced || n.HasErrors || n == SelectedNav);

    private string _visibleSignature = string.Empty;

    /// <summary>Updates the rail when a page appears or disappears from it.</summary>
    private void RefreshVisibility()
    {
        var signature = string.Join(',', VisibleItems.Select(n => n.Title));
        if (signature != _visibleSignature)
        {
            _visibleSignature = signature;
            RaiseNavigationChanged();
        }
    }

    /// <summary>Opens an editor or a section of the build page from Overview.</summary>
    public void GoToSection(string key)
    {
        PageViewModel? page = key switch
        {
            "toolkit" => SettingsPage,
            "installer" => NavItems.Select(n => n.Page).OfType<InstallerPageViewModel>().FirstOrDefault(),
            "files" => NavItems.Select(n => n.Page).OfType<FilesPageViewModel>().FirstOrDefault(),
            "application" => NavItems.Select(n => n.Page).OfType<ApplicationPageViewModel>().FirstOrDefault(),
            "install" => NavItems.Select(n => n.Page).OfType<FlowPageViewModel>().FirstOrDefault(f => f.Type == DeploymentType.Install),
            "uninstall" => NavItems.Select(n => n.Page).OfType<FlowPageViewModel>().FirstOrDefault(f => f.Type == DeploymentType.Uninstall),
            "experience" => NavItems.Select(n => n.Page).OfType<ExperiencePageViewModel>().FirstOrDefault(),
            "detection" => NavItems.Select(n => n.Page).OfType<DetectionPageViewModel>().FirstOrDefault(),
            "intune" => NavItems.Select(n => n.Page).OfType<IntunePageViewModel>().FirstOrDefault(),
            "build" or "test" or "progress" or "warnings" => NavItems.Select(n => n.Page).OfType<BuildPageViewModel>().FirstOrDefault(),
            _ => null,
        };
        if (page is null)
        {
            return;
        }

        Navigate(page);
        if (page is BuildPageViewModel build && key != "warnings")
        {
            build.Focus(key);
        }
    }

    /// <summary>
    /// Records a build or test in the project. The project file is updated straight away when it
    /// has no other unsaved changes.
    /// </summary>
    public void RecordStatus(ProjectSession s, Action<ProjectStatus> update)
    {
        if (Session != s)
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

    public void Navigate<T>()
        where T : PageViewModel
    {
        if (NavItems.FirstOrDefault(n => n.Page is T) is { } item)
        {
            SelectedNav = item;
        }
    }

    public void Navigate(PageViewModel page)
    {
        if (NavItems.FirstOrDefault(n => n.Page == page) is { } item)
        {
            SelectedNav = item;
        }
    }

    /// <summary>Opens the page where a problem can be fixed, selecting the step when there is one.</summary>
    public void GoTo(ValidationIssue issue)
    {
        var item = (issue.Area == IssueArea.Toolkit
                ? NavItems.FirstOrDefault(n => n.Page == SettingsPage)
                : NavItems.FirstOrDefault(n => n.Area == issue.Area))
            ?? NavItems.FirstOrDefault(n => n.Page is BuildPageViewModel);
        if (item is null)
        {
            return;
        }

        SelectedNav = item;
        if (issue.Step is not null && item.Page is FlowPageViewModel flow)
        {
            flow.Select(issue.Step);
        }
        else if (item.Page is FilesPageViewModel files && issue.Target is PackageFile file)
        {
            files.SelectedFile = files.Files.FirstOrDefault(f => f.File == file);
        }
        else if (item.Page is DetectionPageViewModel detection && issue.Target is DetectionRule rule)
        {
            detection.SelectedRule = detection.Rules.FirstOrDefault(r => r.Rule == rule);
        }
    }

    /// <summary>
    /// Rebuilds one deployment page after steps were added from elsewhere, such as from test results, without
    /// leaving the page the user is on.
    /// </summary>
    public void ReloadFlowPage(DeploymentType type)
    {
        if (Session is not { } s)
        {
            return;
        }

        var index = NavItems.ToList().FindIndex(n => n.Page is FlowPageViewModel f && f.Type == type);
        if (index >= 0)
        {
            var old = NavItems[index];
            var wasSelected = SelectedNav == old;
            old.Page.Dispose();
            var replacement = new NavItem(new FlowPageViewModel(this, s, type), old.Group, old.Area) { AdvancedOnly = old.AdvancedOnly };
            NavItems[index] = replacement;
            if (wasSelected)
            {
                SelectedNav = replacement;
            }

            RaiseNavigationChanged();
        }

        s.Refresh(force: true);
        UpdateBadges();
    }

    /// <summary>Recreates the pages after a change made outside them, keeping the current page.</summary>
    public void RefreshPagesAfterBulkChange()
    {
        var current = SelectedNav?.Page.GetType();
        var currentTitle = SelectedNav?.Page.Title;
        RebuildNavigation();
        SelectedNav = NavItems.FirstOrDefault(n => n.Page.GetType() == current && n.Page.Title == currentTitle) ?? NavItems[0];
        Session?.Refresh(force: true);
        UpdateBadges();
    }

    public void ShowToast(string message)
    {
        Toast = message;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // ------------------------------------------------------------------ session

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
        if (Session != session)
        {
            return false;
        }

        if (ProjectFingerprint.TracksSources(session.Project.Status.LastBuildFingerprint))
        {
            if (!await session.CheckSourcesAsync(full) || Session != session)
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

    public void RefreshSession(bool force = false)
    {
        if (Session is not { } s)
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
            if (item.Area is { } area)
            {
                item.ErrorCount = s.Issues.Count(i => i.Area == area && i.Severity == IssueSeverity.Error);
                item.WarningCount = s.Issues.Count(i => i.Area == area && i.Severity == IssueSeverity.Warning);
            }
            else if (item.Page is BuildPageViewModel)
            {
                item.ErrorCount = s.ErrorCount;
            }
        }

        RefreshVisibility();
        RefreshStatus(s, NavItems.Select(n => n.Page).OfType<BuildPageViewModel>().FirstOrDefault());
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(ProjectState));
    }

    private void RefreshStatus(ProjectSession s, BuildPageViewModel? build)
    {
        var status = build?.IsBuilding == true ? "Building package…"
            : s.ErrorCount > 0 ? $"{Plural(s.ErrorCount, "problem")} to fix"
            : build?.Installer.IsCheckingInstaller == true ? "Checking installer…"
            : s.Workflow?.Stage == WorkflowStage.ReadyToBuild && !SettingsPage.HasToolkits ? "Toolkit needed"
            : build is { IsBuiltForCurrentVersion: true } && (!build.HasPublishFiles || !build.HasSandboxFiles) ? "Rebuild needed"
            : s.Workflow?.StageTitle ?? string.Empty;
        StatusText = s.WarningCount == 0 ? status : $"{status}, {Plural(s.WarningCount, "warning")}";
    }

    private static string Plural(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    public async Task<bool> OpenSessionAsync(PackageProject project, string? path, IEnumerable<Guid>? stepsToReview = null)
    {
        if (!await ConfirmDiscardAsync())
        {
            return false;
        }

        OpenSession(project, path, stepsToReview);
        Navigate<OverviewPageViewModel>();
        return true;
    }

    /// <summary>Replaces the open project without asking.</summary>
    public void OpenSession(PackageProject project, string? path, IEnumerable<Guid>? stepsToReview = null)
    {
        Session = new ProjectSession(project, path);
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

    public void ApplyInstallerUpdate(InstallerUpdate update)
    {
        Session = Session!.WithChanges(update.Updated);
        RebuildNavigation();
        Navigate<OverviewPageViewModel>();
        NavItems.Select(n => n.Page).OfType<InstallerPageViewModel>().Single().StartChecks();
        ShowToast("Installer updated. Review the package before saving.");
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
            return true;
        }

        var choice = await Dialogs.AskAsync("Save changes?", $"{s.DisplayName} has changes that haven't been saved.", "Save", "Don't save", "Cancel");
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

    [RelayCommand]
    private async Task NewFromInstaller()
    {
        var path = await Dialogs.OpenFileAsync("Choose an installer", FileTypes.Installers, FileTypes.AllFiles);
        if (path is not null)
        {
            await Home.OpenDroppedAsync(path);
        }
    }

    public async Task CreateFromInstallerAsync(string path)
    {
        try
        {
            var project = await Task.Run(() => ProjectFactory.CreateFromInstaller(path, Settings.Author, Settings.Company));
            project.Toolkit.Version = SettingsPage.DefaultToolkit?.Version ?? string.Empty;
            if (await OpenSessionAsync(project, null))
            {
                NavItems.Select(n => n.Page).OfType<InstallerPageViewModel>().FirstOrDefault()?.StartChecks();
            }
        }
        catch (Exception ex)
        {
            await Dialogs.AskAsync("Couldn't read the installer", $"{Path.GetFileName(path)}: {ex.Message}", "OK");
        }
    }

    [RelayCommand]
    private async Task OpenProject()
    {
        var path = await Dialogs.OpenFileAsync("Open a Packwright project", FileTypes.Projects);
        if (path is not null)
        {
            await OpenProjectAsync(path);
        }
    }

    public async Task OpenProjectAsync(string path)
    {
        try
        {
            // Opening the current project from Recent may save it in this dialog.
            if (await ConfirmDiscardAsync())
            {
                OpenSession(ProjectSerializer.Load(path), path);
                Navigate<OverviewPageViewModel>();
            }
        }
        catch (Exception ex)
        {
            await Dialogs.AskAsync("Couldn't open the project", $"{Path.GetFileName(path)}: {ex.Message}", "OK");
        }
    }

    [RelayCommand]
    private async Task ImportPackage()
    {
        var path = await Dialogs.OpenFileAsync("Choose Invoke-AppDeployToolkit.ps1 or Deploy-Application.ps1", FileTypes.Scripts);
        if (path is not null)
        {
            await ImportPackageAsync(path);
        }
    }

    public async Task ImportPackageAsync(string path)
    {
        try
        {
            var result = await Task.Run(() => Directory.Exists(path) ? ScriptImporter.ImportFolder(path) : ScriptImporter.ImportFile(path));
            if (!result.Success)
            {
                var reason = result.Messages.FirstOrDefault()?.Message ?? "The script couldn't be read.";
                await Dialogs.AskAsync("Couldn't import the package", reason, "OK");
                return;
            }

            result.Project.App.ScriptAuthor = string.IsNullOrWhiteSpace(result.Project.App.ScriptAuthor) ? Settings.Author : result.Project.App.ScriptAuthor;
            if (await OpenSessionAsync(result.Project, null, result.StepsToReview))
            {
                Navigate<FlowPageViewModel>();
                if (CurrentPage is FlowPageViewModel flow)
                {
                    flow.ImportSummary = new ImportSummaryViewModel(result);
                }

                ShowToast($"Imported {result.StepCount} steps from a PSAppDeployToolkit {(result.Format == ScriptFormat.V3 ? "3" : "4")} package.");
            }
        }
        catch (Exception ex)
        {
            await Dialogs.AskAsync("Couldn't import the package", ex.Message, "OK");
        }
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
            return await SaveAsAsync();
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

        var suggested = PackageBuilder.SafeFileName(string.IsNullOrWhiteSpace(s.Project.App.DisplayTitle) ? "Package" : s.Project.App.DisplayTitle) + ProjectSerializer.Extension;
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

    private string? TrySave(ProjectSession session, string path)
    {
        try
        {
            session.Save(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            session.Refresh(force: true);
            return $"Your changes are still open. Check the folder or use Save As to choose another location.\n\n{ex.Message}";
        }

        Settings.AddRecentProject(path);
        Home.RefreshRecent();
        return null;
    }

    [RelayCommand]
    private async Task CloseProject()
    {
        if (!await ConfirmDiscardAsync())
        {
            return;
        }

        Session = null;
        RebuildNavigation();
        SelectedNav = NavItems[0];
    }
}
