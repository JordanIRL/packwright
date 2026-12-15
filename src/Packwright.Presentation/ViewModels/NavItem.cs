using CommunityToolkit.Mvvm.ComponentModel;
using Packwright.Core.Validation;

namespace Packwright.App.ViewModels;

public enum NavGroup
{
    Start,
    Package,
    Output,
    Tools,
}

/// <summary>An entry in the navigation rail.</summary>
public sealed partial class NavItem(PageViewModel page, NavGroup group, IssueArea? area = null) : ObservableObject
{
    public PageViewModel Page { get; } = page;

    public NavGroup Group { get; } = group;

    public IssueArea? Area { get; } = area;

    /// <summary>Shown only when advanced settings are on.</summary>
    public bool AdvancedOnly { get; init; }

    public string Title => Page.Title;

    public string Icon => Page.Icon;

    [ObservableProperty] public partial bool IsSelected { get; set; }

    [ObservableProperty] public partial int ErrorCount { get; set; }

    [ObservableProperty] public partial int WarningCount { get; set; }

    public bool HasErrors => ErrorCount > 0;

    public bool HasWarningsOnly => ErrorCount == 0 && WarningCount > 0;

    partial void OnErrorCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasErrors));
        OnPropertyChanged(nameof(HasWarningsOnly));
    }

    partial void OnWarningCountChanged(int value) => OnPropertyChanged(nameof(HasWarningsOnly));
}
