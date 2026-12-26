using Packwright.Core.Validation;

namespace Packwright.App.ViewModels;

/// <summary>A problem found in the project, ready to show in a list.</summary>
public sealed record ValidationIssueView(ValidationIssue Issue)
{
    public string Message => Issue.Message;

    public bool IsError => Issue.Severity == IssueSeverity.Error;

    public bool IsWarning => Issue.Severity == IssueSeverity.Warning;

    public string Icon => IsError ? "circle-x" : IsWarning ? "triangle-alert" : "info";

    /// <summary>What the button beside the issue says. It makes the change when Packwright can, or else opens the place to fix it.</summary>
    public string ActionLabel => Issue.Fix?.Label ?? "Fix";

    public string ActionName => $"{ActionLabel}: {Message}";

    public string AreaName => Issue.Area switch
    {
        IssueArea.Application => "Application",
        IssueArea.Files => "Files",
        IssueArea.Experience => "User experience",
        IssueArea.Install => "Install",
        IssueArea.Uninstall => "Uninstall",
        IssueArea.Repair => "Repair",
        IssueArea.Upgrade => "Upgrade",
        IssueArea.Detection => "Detection",
        IssueArea.Intune => "Intune",
        IssueArea.Toolkit => "Toolkit",
        IssueArea.Signing => "Script signing",
        _ => "Script",
    };

    public static IReadOnlyList<ValidationIssueView> From(IEnumerable<ValidationIssue> issues) => issues.Select(i => new ValidationIssueView(i)).ToList();
}
