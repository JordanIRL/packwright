using CommunityToolkit.Mvvm.ComponentModel;
using Packwright.Core.Models;

namespace Packwright.App.ViewModels;

public sealed partial class ApplicationPageViewModel(MainWindowViewModel main, ProjectSession session) : PageViewModel
{
    public override string Title => "Application";

    public override string Subtitle => "Name, version and the details the toolkit shows and logs.";

    public override string Icon => "package";

    public ProjectSession Session { get; } = session;

    public AppInfo App => Session.Project.App;

    public ToolkitOptions Toolkit => Session.Project.Toolkit;

    public PackageProject Project => Session.Project;

    public IReadOnlyList<string> Architectures { get; } = ["x64", "x86", "arm64", "Neutral"];

    public DateTime? ScriptDate
    {
        get => App.ScriptDate;
        set
        {
            if (value is { } v)
            {
                App.ScriptDate = v.Date;
                OnPropertyChanged();
            }
        }
    }

    public string DefaultTitle => string.IsNullOrWhiteSpace(App.DisplayTitle) ? "Vendor Name Version" : App.DisplayTitle;

    public MainWindowViewModel Main { get; } = main;

    public override void OnProjectChanged() => OnPropertyChanged(nameof(DefaultTitle));
}
