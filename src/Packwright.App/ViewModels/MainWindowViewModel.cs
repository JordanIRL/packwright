using System.Collections.ObjectModel;
using Avalonia.Threading;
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

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly DispatcherTimer _timer;

    public MainWindowViewModel(IDialogs dialogs, AppSettings settings, ToolkitLibrary toolkits)
    {
        Dialogs = dialogs;
        Settings = settings;
        Toolkits = toolkits;
        UiPreferences.Current.Attach(settings);
        Home = new HomeViewModel(this);
        AppsPage = new AppsPageViewModel(this);
        LogsPage = new LogsPageViewModel(this);
        SettingsPage = new SettingsPageViewModel(this);
        SettingsPage.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsPage.HasToolkits))
            {
                UpdateBadges();
            }
        };
        RebuildNavigation();
        SelectedNav = NavItems[0];
        Ui.PropertyChanged += (_, e) =>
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
            CurrentPage?.OnAdvancedChanged();
        };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        var ticks = 0;
        _timer.Tick += (_, _) =>
        {
            RefreshSession();
            if (++ticks % 6 == 0 && Session is { } session)
            {
                _ = VerifySourcesAsync(session, full: false);
            }
        };
        _timer.Start();
    }

    public IDialogs Dialogs { get; }

    public AppSettings Settings { get; }

    public ToolkitLibrary Toolkits { get; }

    public HomeViewModel Home { get; }

    public AppsPageViewModel AppsPage { get; }

    public UiPreferences Ui => UiPreferences.Current;

    public LogsPageViewModel LogsPage { get; }

    public SettingsPageViewModel SettingsPage { get; }

    public ObservableCollection<NavItem> NavItems { get; } = [];

    [ObservableProperty] public partial NavItem? SelectedNav { get; set; }

    [ObservableProperty] public partial ProjectSession? Session { get; set; }

    [ObservableProperty] public partial string StatusText { get; set; } = string.Empty;

    /// <summary>Shown briefly at the bottom of the window after an action.</summary>
    [ObservableProperty] public partial string? Toast { get; set; }

    public PageViewModel? CurrentPage => SelectedNav?.Page;

    public bool HasProject => Session is not null;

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
    public bool ShowsAdvancedToggle => SelectedNav?.Group is NavGroup.Package or NavGroup.Output && CurrentPage is not OverviewPageViewModel;

    partial void OnSelectedNavChanged(NavItem? oldValue, NavItem? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.IsSelected = false;
            oldValue.Page.OnHidden();
        }

        if (newValue is not null)
        {
            newValue.IsSelected = true;
        }

        OnPropertyChanged(nameof(CurrentPage));
        OnPropertyChanged(nameof(NextItem));
        OnPropertyChanged(nameof(HasNextItem));
        OnPropertyChanged(nameof(NextTitle));
        OnPropertyChanged(nameof(ShowsAdvancedToggle));
        RefreshVisibility();
        if (Session is { } session && newValue?.Page is FilesPageViewModel or OverviewPageViewModel or BuildPageViewModel)
        {
            // Files can move outside Packwright without changing the project snapshot.
            RefreshSession(force: true);
            if (ProjectFingerprint.TracksSources(session.Project.Status.LastBuildFingerprint))
            {
                _ = VerifySourcesAsync(session);
            }
        }

        var value = newValue;
        value?.Page.OnShown();
    }

    partial void OnSessionChanged(ProjectSession? oldValue, ProjectSession? newValue)
    {
        oldValue?.CancelSourceCheck();
        OnPropertyChanged(nameof(HasProject));
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(ProjectState));
    }

    // ------------------------------------------------------------------ navigation

    private void RebuildNavigation()
    {
        NavItems.Clear();
        NavItems.Add(new NavItem(Home, NavGroup.Start));
        NavItems.Add(new NavItem(AppsPage, NavGroup.Start));
        if (Session is { } s)
        {
            NavItems.Add(new NavItem(new OverviewPageViewModel(this, s), NavGroup.Package));
            NavItems.Add(new NavItem(new InstallerPageViewModel(this, s), NavGroup.Package));
            NavItems.Add(new NavItem(new ApplicationPageViewModel(this, s), NavGroup.Package, IssueArea.Application));
            NavItems.Add(new NavItem(new FilesPageViewModel(this, s), NavGroup.Package, IssueArea.Files) { AdvancedOnly = true });
            NavItems.Add(new NavItem(new FlowPageViewModel(this, s, DeploymentType.Install), NavGroup.Package, IssueArea.Install));
            NavItems.Add(new NavItem(new FlowPageViewModel(this, s, DeploymentType.Uninstall), NavGroup.Package, IssueArea.Uninstall));
            NavItems.Add(new NavItem(new FlowPageViewModel(this, s, DeploymentType.Repair), NavGroup.Package, IssueArea.Repair) { AdvancedOnly = true });
            NavItems.Add(new NavItem(new ExperiencePageViewModel(this, s), NavGroup.Package, IssueArea.Experience));
            NavItems.Add(new NavItem(new DetectionPageViewModel(this, s), NavGroup.Package, IssueArea.Detection));
            NavItems.Add(new NavItem(new IntunePageViewModel(this, s), NavGroup.Package, IssueArea.Intune));
            NavItems.Add(new NavItem(new BuildPageViewModel(this, s), NavGroup.Output));
            NavItems.Add(new NavItem(new ScriptPageViewModel(this, s), NavGroup.Output, IssueArea.Script) { AdvancedOnly = true });
        }

        NavItems.Add(new NavItem(LogsPage, NavGroup.Tools));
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
        OnPropertyChanged(nameof(NextItem));
        OnPropertyChanged(nameof(HasNextItem));
        OnPropertyChanged(nameof(NextTitle));
    }

    /// <summary>The page after the current one in the package workflow, for the Next button.</summary>
    public NavItem? NextItem
    {
        get
        {
            var flow = VisibleItems.Where(n => n.Group is NavGroup.Package or NavGroup.Output).ToList();
            var index = SelectedNav is null ? -1 : flow.IndexOf(SelectedNav);
            return index < 0 || index + 1 >= flow.Count ? null : flow[index + 1];
        }
    }

    public bool HasNextItem => NextItem is not null && CurrentPage is not OverviewPageViewModel;

    public string NextTitle => NextItem is { } next ? $"Next: {next.Title}" : string.Empty;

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

    [RelayCommand]
    private void GoNext()
    {
        if (NextItem is { } next)
        {
            SelectedNav = next;
        }
    }

    /// <summary>Opens the page for a step of the packaging guide.</summary>
    public void GoToGuideStep(GuideStep step)
    {
        if (step.Issue is { } problem)
        {
            GoTo(problem);
            return;
        }

        var key = step.Key;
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
            "build" or "test" or "publish" => NavItems.Select(n => n.Page).OfType<BuildPageViewModel>().FirstOrDefault(),
            _ => null,
        };
        if (page is null)
        {
            return;
        }

        Navigate(page);
        if (page is BuildPageViewModel build)
        {
            build.Focus(key);
        }
    }

    /// <summary>
    /// Records a build, test or publish in the project. The project file is updated straight away when it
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
                _ = Dialogs.AskAsync("Couldn't save the package status", error, "OK");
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
        var item = NavItems.FirstOrDefault(n => n.Area == issue.Area)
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

    /// <summary>Recreates the pages after a change made outside them, keeping the current page.</summary>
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
            NavItems[index] = new NavItem(new FlowPageViewModel(this, s, type), old.Group, old.Area) { AdvancedOnly = old.AdvancedOnly };
            RaiseNavigationChanged();
        }

        s.Refresh(force: true);
        UpdateBadges();
    }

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
        DispatcherTimer.RunOnce(() =>
        {
            if (Toast == message)
            {
                Toast = null;
            }
        }, TimeSpan.FromSeconds(4));
    }

    // ------------------------------------------------------------------ session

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
        var status = s.ErrorCount > 0 ? $"{Plural(s.ErrorCount, "problem")} to fix"
            : s.Workflow?.Stage == WorkflowStage.ReadyToBuild && !SettingsPage.HasToolkits ? "Toolkit needed"
            : s.Workflow?.StageTitle ?? string.Empty;
        StatusText = s.WarningCount == 0 ? status : $"{status}, {Plural(s.WarningCount, "warning")}";
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(ProjectState));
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
    private async Task NewEmptyProject()
    {
        var project = ProjectFactory.CreateEmpty(Settings.Author, Settings.Company);
        if (await OpenSessionAsync(project, null))
        {
            Navigate<ApplicationPageViewModel>();
        }
    }

    [RelayCommand]
    private async Task NewFromInstaller()
    {
        var path = await Dialogs.OpenFileAsync("Choose an installer", Services.Dialogs.Installers, Services.Dialogs.AllFiles);
        if (path is not null)
        {
            await CreateFromInstallerAsync(path);
        }
    }

    public async Task CreateFromInstallerAsync(string path)
    {
        try
        {
            var project = await Task.Run(() => ProjectFactory.CreateFromInstaller(path, Settings.Author, Settings.Company));
            if (await OpenSessionAsync(project, null))
            {
                Navigate<OverviewPageViewModel>();
                NavItems.Select(n => n.Page).OfType<InstallerPageViewModel>().FirstOrDefault()?.StartChecks();
                var analysis = project.Files.FirstOrDefault()?.Analysis;
                ShowToast(analysis is null ? $"Added {Path.GetFileName(path)}." : $"Recognised {analysis.FrameworkDisplayName}. Steps and detection are filled in.");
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
        var path = await Dialogs.OpenFileAsync("Open a Packwright project", Services.Dialogs.Projects);
        if (path is not null)
        {
            await OpenProjectAsync(path);
        }
    }

    public async Task OpenProjectAsync(string path)
    {
        try
        {
            var project = ProjectSerializer.Load(path);
            await OpenSessionAsync(project, path);
        }
        catch (Exception ex)
        {
            await Dialogs.AskAsync("Couldn't open the project", $"{Path.GetFileName(path)}: {ex.Message}", "OK");
        }
    }

    [RelayCommand]
    private async Task ImportPackage()
    {
        var path = await Dialogs.OpenFileAsync("Choose Invoke-AppDeployToolkit.ps1 or Deploy-Application.ps1", Services.Dialogs.Scripts);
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
                Home.LastImport = new ImportSummaryViewModel(result);
                Navigate<FlowPageViewModel>();
                if (CurrentPage is FlowPageViewModel flow)
                {
                    flow.ImportSummary = Home.LastImport;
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
        var path = await Dialogs.SaveFileAsync("Save project", suggested, ProjectSerializer.Extension.TrimStart('.'), Services.Dialogs.Projects);
        if (path is null)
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
