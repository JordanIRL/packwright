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

namespace Packwright.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly DispatcherTimer _timer;

    public MainWindowViewModel(IDialogs dialogs, AppSettings settings, ToolkitLibrary toolkits)
    {
        Dialogs = dialogs;
        Settings = settings;
        Toolkits = toolkits;
        Home = new HomeViewModel(this);
        LogsPage = new LogsPageViewModel(this);
        SettingsPage = new SettingsPageViewModel(this);
        RebuildNavigation();
        SelectedNav = NavItems[0];

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        _timer.Tick += (_, _) => RefreshSession();
        _timer.Start();
    }

    public IDialogs Dialogs { get; }

    public AppSettings Settings { get; }

    public ToolkitLibrary Toolkits { get; }

    public HomeViewModel Home { get; }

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

    public IEnumerable<NavItem> StartItems => NavItems.Where(n => n.Group == NavGroup.Start);

    public IEnumerable<NavItem> PackageItems => NavItems.Where(n => n.Group == NavGroup.Package);

    public IEnumerable<NavItem> OutputItems => NavItems.Where(n => n.Group == NavGroup.Output);

    public IEnumerable<NavItem> ToolItems => NavItems.Where(n => n.Group == NavGroup.Tools);

    partial void OnSelectedNavChanged(NavItem? oldValue, NavItem? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.IsSelected = false;
        }

        if (newValue is not null)
        {
            newValue.IsSelected = true;
        }

        OnPropertyChanged(nameof(CurrentPage));
        var value = newValue;
        value?.Page.OnShown();
    }

    partial void OnSessionChanged(ProjectSession? value)
    {
        OnPropertyChanged(nameof(HasProject));
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(ProjectState));
    }

    // ------------------------------------------------------------------ navigation

    private void RebuildNavigation()
    {
        NavItems.Clear();
        NavItems.Add(new NavItem(Home, NavGroup.Start));
        if (Session is { } s)
        {
            NavItems.Add(new NavItem(new ApplicationPageViewModel(this, s), NavGroup.Package, IssueArea.Application));
            NavItems.Add(new NavItem(new FilesPageViewModel(this, s), NavGroup.Package, IssueArea.Files));
            NavItems.Add(new NavItem(new ExperiencePageViewModel(this, s), NavGroup.Package, IssueArea.Experience));
            NavItems.Add(new NavItem(new FlowPageViewModel(this, s, DeploymentType.Install), NavGroup.Package, IssueArea.Install));
            NavItems.Add(new NavItem(new FlowPageViewModel(this, s, DeploymentType.Uninstall), NavGroup.Package, IssueArea.Uninstall));
            NavItems.Add(new NavItem(new FlowPageViewModel(this, s, DeploymentType.Repair), NavGroup.Package, IssueArea.Repair));
            NavItems.Add(new NavItem(new DetectionPageViewModel(this, s), NavGroup.Package, IssueArea.Detection));
            NavItems.Add(new NavItem(new IntunePageViewModel(this, s), NavGroup.Package, IssueArea.Intune));
            NavItems.Add(new NavItem(new ScriptPageViewModel(this, s), NavGroup.Output, IssueArea.Script));
            NavItems.Add(new NavItem(new BuildPageViewModel(this, s), NavGroup.Output));
        }

        NavItems.Add(new NavItem(LogsPage, NavGroup.Tools));
        NavItems.Add(new NavItem(SettingsPage, NavGroup.Tools));
        OnPropertyChanged(nameof(StartItems));
        OnPropertyChanged(nameof(HasPackageItems));
        OnPropertyChanged(nameof(PackageItems));
        OnPropertyChanged(nameof(OutputItems));
        OnPropertyChanged(nameof(ToolItems));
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
        DispatcherTimer.RunOnce(() =>
        {
            if (Toast == message)
            {
                Toast = null;
            }
        }, TimeSpan.FromSeconds(4));
    }

    // ------------------------------------------------------------------ session

    private void RefreshSession()
    {
        if (Session is not { } s)
        {
            return;
        }

        var wasDirty = s.IsDirty;
        if (s.Refresh())
        {
            UpdateBadges();
            CurrentPage?.OnProjectChanged();
        }

        if (wasDirty != s.IsDirty)
        {
            OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(ProjectState));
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

        StatusText = s.ErrorCount == 0 && s.WarningCount == 0
            ? "Ready to build"
            : $"{Plural(s.ErrorCount, "problem")} to fix, {Plural(s.WarningCount, "warning")}";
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
        Navigate<FlowPageViewModel>();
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
                Navigate<ApplicationPageViewModel>();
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

        s.Save(s.FilePath);
        Settings.AddRecentProject(s.FilePath);
        Home.RefreshRecent();
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(ProjectState));
        ShowToast($"Saved {Path.GetFileName(s.FilePath)}.");
        return true;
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

        s.Save(path);
        Settings.AddRecentProject(path);
        Home.RefreshRecent();
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(ProjectState));
        ShowToast($"Saved {Path.GetFileName(path)}.");
        return true;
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
