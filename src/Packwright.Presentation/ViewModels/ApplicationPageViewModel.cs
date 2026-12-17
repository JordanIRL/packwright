using System.ComponentModel;
using Packwright.Core.Models;

namespace Packwright.App.ViewModels;

public sealed partial class ApplicationPageViewModel : PageViewModel
{
    public ApplicationPageViewModel(ProjectSession session, AppIconViewModel appIcon)
    {
        Session = session;
        AppIcon = appIcon;
        App.PropertyChanged += OnAppPropertyChanged;
        Toolkit.PropertyChanged += OnToolkitPropertyChanged;
    }

    public override void Dispose()
    {
        App.PropertyChanged -= OnAppPropertyChanged;
        Toolkit.PropertyChanged -= OnToolkitPropertyChanged;
    }

    private void OnAppPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppInfo.Name) or nameof(AppInfo.Vendor) or nameof(AppInfo.DefaultInstallTitle))
        {
            OnPropertyChanged(nameof(DefaultTitle));
        }
        else if (e.PropertyName == nameof(AppInfo.Architecture))
        {
            OnPropertyChanged(nameof(ArchitectureDisplay));
        }
    }

    private void OnToolkitPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ToolkitOptions.LogToSubfolder) or nameof(ToolkitOptions.LogToHierarchy))
        {
            OnPropertyChanged(nameof(SelectedLogLayout));
        }
        else if (e.PropertyName == nameof(ToolkitOptions.FileCopyMode))
        {
            OnPropertyChanged(nameof(SelectedFileCopyMode));
        }
        else if (e.PropertyName == nameof(ToolkitOptions.PathsBasedOnSystemContext))
        {
            OnPropertyChanged(nameof(ShowSystemContextOption));
        }
    }

    public override string Title => "Application";

    public override string Subtitle => "Name, version and the details the toolkit shows and logs.";

    public override string Icon => "sliders-horizontal";

    public ProjectSession Session { get; }

    public AppIconViewModel AppIcon { get; }

    public AppInfo App => Session.Project.App;

    public ToolkitOptions Toolkit => Session.Project.Toolkit;

    public PackageProject Project => Session.Project;

    public string ArchitectureDisplay => App.Architecture switch
    {
        "arm64" => "64-bit (ARM64)",
        "Neutral" => "64-bit (Neutral)",
        _ => "64-bit (x64)",
    };

    public string DefaultTitle => string.IsNullOrWhiteSpace(App.DefaultInstallTitle) ? "App name" : App.DefaultInstallTitle;

    public IReadOnlyList<ChoiceItem> LogLayouts { get; } =
    [
        new("Flat", "Single folder (toolkit default)"),
        new("Subfolder", "Subfolder per app"),
        new("Hierarchy", "Publisher\\App\\Version folders"),
    ];

    public ChoiceItem SelectedLogLayout
    {
        get => Toolkit.LogToHierarchy ? LogLayouts[2] : Toolkit.LogToSubfolder ? LogLayouts[1] : LogLayouts[0];
        set
        {
            if (value is null)
            {
                return;
            }

            var hierarchy = value.Value == "Hierarchy";
            var subfolder = value.Value == "Subfolder";
            if (Toolkit.LogToHierarchy != hierarchy || Toolkit.LogToSubfolder != subfolder)
            {
                Toolkit.LogToHierarchy = hierarchy;
                Toolkit.LogToSubfolder = subfolder;
                OnPropertyChanged();
            }
        }
    }

    public IReadOnlyList<ChoiceItem> FileCopyModes { get; } =
    [
        new(string.Empty, "Native (toolkit default)"),
        new("Robocopy", "Robocopy"),
    ];

    public ChoiceItem SelectedFileCopyMode
    {
        get => string.Equals(Toolkit.FileCopyMode, "Robocopy", StringComparison.OrdinalIgnoreCase) ? FileCopyModes[1] : FileCopyModes[0];
        set
        {
            if (value is not null && !string.Equals(Toolkit.FileCopyMode, value.Value, StringComparison.OrdinalIgnoreCase))
            {
                Toolkit.FileCopyMode = value.Value;
                OnPropertyChanged();
            }
        }
    }

    public bool ShowSystemContextOption => Session.SupportsToolkit42 || Toolkit.PathsBasedOnSystemContext;

    public override void OnShown()
    {
        AppIcon.Refresh();
        OnPropertyChanged(nameof(ShowSystemContextOption));
    }

    public override void OnProjectChanged()
    {
        AppIcon.Refresh();
        OnPropertyChanged(nameof(DefaultTitle));
        OnPropertyChanged(nameof(ArchitectureDisplay));
        OnPropertyChanged(nameof(SelectedLogLayout));
        OnPropertyChanged(nameof(SelectedFileCopyMode));
        OnPropertyChanged(nameof(ShowSystemContextOption));
    }
}
