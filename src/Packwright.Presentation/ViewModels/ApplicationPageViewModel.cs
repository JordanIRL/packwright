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
    }

    public override void Dispose() => App.PropertyChanged -= OnAppPropertyChanged;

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

    public override void OnShown() => AppIcon.Refresh();

    public override void OnProjectChanged()
    {
        AppIcon.Refresh();
        OnPropertyChanged(nameof(DefaultTitle));
        OnPropertyChanged(nameof(ArchitectureDisplay));
    }
}
