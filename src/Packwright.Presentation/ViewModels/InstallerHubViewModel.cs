using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.App.ViewModels;

/// <summary>Sub-tabs inside the Installer &amp; files hub.</summary>
public enum InstallerHubTab
{
    Installer,
    Files,
}

/// <summary>Brings installer switch discovery and package files into one workspace hub.</summary>
public sealed partial class InstallerHubViewModel : PageViewModel
{
    private readonly ProjectSession _session;

    public InstallerHubViewModel(MainWindowViewModel main, ProjectSession session)
    {
        _session = session;
        Installer = new InstallerPageViewModel(main, session);
        Files = new FilesPageViewModel(main, session);
        Files.PropertyChanged += OnFilesPropertyChanged;
        _session.PropertyChanged += OnSessionPropertyChanged;
    }

    public override string Title => "Installer & files";

    public override string Subtitle => "Review the installer, silent options and supporting package files.";

    public override string Icon => "scan-search";

    public InstallerPageViewModel Installer { get; }

    public FilesPageViewModel Files { get; }

    [ObservableProperty] public partial InstallerHubTab SelectedTab { get; set; } = InstallerHubTab.Installer;

    public bool IsInstallerTab => SelectedTab == InstallerHubTab.Installer;

    public bool IsFilesTab => SelectedTab == InstallerHubTab.Files;

    public string FilesTabLabel => $"Package files ({Files.Files.Count})";

    public bool FilesHaveErrors => _session.Issues.Any(i => i.Area == IssueArea.Files && i.Severity == IssueSeverity.Error);

    public bool FilesHaveWarningsOnly => !FilesHaveErrors
        && _session.Issues.Any(i => i.Area == IssueArea.Files && i.Severity == IssueSeverity.Warning);

    partial void OnSelectedTabChanged(InstallerHubTab oldValue, InstallerHubTab newValue)
    {
        if (oldValue == InstallerHubTab.Installer)
        {
            Installer.OnHidden();
        }
        else
        {
            Files.OnHidden();
        }

        OnPropertyChanged(nameof(IsInstallerTab));
        OnPropertyChanged(nameof(IsFilesTab));

        if (newValue == InstallerHubTab.Installer)
        {
            Installer.OnShown();
        }
        else
        {
            Files.OnShown();
        }
    }

    public void SelectInstaller() => SelectedTab = InstallerHubTab.Installer;

    public void SelectFiles(PackageFile? target = null)
    {
        SelectedTab = InstallerHubTab.Files;
        if (target is not null)
        {
            Files.SelectedFile = Files.Files.FirstOrDefault(f => f.File == target);
        }
    }

    public override void OnShown()
    {
        if (SelectedTab == InstallerHubTab.Installer)
        {
            Installer.OnShown();
        }
        else
        {
            Files.OnShown();
        }

        RefreshTabMeta();
    }

    public override void OnHidden()
    {
        Installer.OnHidden();
        Files.OnHidden();
    }

    public override void OnAdvancedChanged()
    {
        Installer.OnAdvancedChanged();
        Files.OnAdvancedChanged();
    }

    public override void OnProjectChanged()
    {
        Installer.OnProjectChanged();
        Files.OnProjectChanged();
        RefreshTabMeta();
    }

    public override void Dispose()
    {
        Files.PropertyChanged -= OnFilesPropertyChanged;
        _session.PropertyChanged -= OnSessionPropertyChanged;
        Installer.Dispose();
        Files.Dispose();
    }

    private void OnFilesPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(FilesPageViewModel.ItemCount) or nameof(FilesPageViewModel.HasMissing))
        {
            RefreshTabMeta();
        }
    }

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProjectSession.Workflow))
        {
            RefreshTabMeta();
        }
    }

    private void RefreshTabMeta()
    {
        OnPropertyChanged(nameof(FilesTabLabel));
        OnPropertyChanged(nameof(FilesHaveErrors));
        OnPropertyChanged(nameof(FilesHaveWarningsOnly));
    }
}
