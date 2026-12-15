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

/// <summary>An entry in the navigation rail, aggregating validation issues across one or more areas.</summary>
public sealed partial class NavItem(PageViewModel page, NavGroup group, params IssueArea[] areas) : ObservableObject
{
    public PageViewModel Page { get; } = page;

    public NavGroup Group { get; } = group;

    public IReadOnlyList<IssueArea> Areas { get; } = areas;

    public IssueArea? Area => Areas.Count > 0 ? Areas[0] : null;

    /// <summary>Shown only when advanced settings are on (unused by the fixed 6-hub layout).</summary>
    public bool AdvancedOnly { get; init; }

    public string Title => Page.Title;

    public string Icon => Page.Icon;

    [ObservableProperty] public partial int ErrorCount { get; set; }

    [ObservableProperty] public partial int WarningCount { get; set; }

    public bool HasErrors => ErrorCount > 0;

    public bool HasWarningsOnly => ErrorCount == 0 && WarningCount > 0;

    public bool Covers(IssueArea area) => Areas.Contains(area);

    partial void OnErrorCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasErrors));
        OnPropertyChanged(nameof(HasWarningsOnly));
    }

    partial void OnWarningCountChanged(int value) => OnPropertyChanged(nameof(HasWarningsOnly));
}
