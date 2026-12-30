using Packwright.Core.Models;
using Packwright.Core.Workflow;

namespace Packwright.App.ViewModels;

/// <summary>Names every ticked remediation, and what publishing does to it, before anything is sent to Intune.</summary>
public sealed class PublishSelectedDialogViewModel : DialogViewModel
{
    internal PublishSelectedDialogViewModel(IReadOnlyList<PublishSelectedItem> items, IReadOnlyList<string> leftOut)
    {
        Items = items;
        LeftOutText = leftOut.Count == 0 ? string.Empty
            : $"Left out, as an earlier version of Packwright made the scripts: {string.Join(", ", leftOut)}. Build or export these again, then publish them.";
        var updates = items.Count(i => !i.IsNew);
        Intro = string.Join(" ", new[]
        {
            "One PowerShell window opens. Sign in there once as an Intune administrator.",
            updates < items.Count ? "New remediations aren't assigned to anyone." : string.Empty,
            updates > 0 ? "Updated ones keep their assignments, so devices run the new scripts at their next check. One that isn't in the tenant you sign in to is added as new." : string.Empty,
        }.Where(t => t.Length > 0));
        ConfirmLabel = $"Publish {items.Count}";
    }

    public override string Title => $"Publish {PackageWorkflow.Plural(Items.Count, "remediation")} to Intune?";

    public string Intro { get; }

    public IReadOnlyList<PublishSelectedItem> Items { get; }

    public string LeftOutText { get; }

    public bool HasLeftOut => LeftOutText.Length > 0;
}

/// <summary>One ticked remediation in the question before publishing.</summary>
public sealed class PublishSelectedItem
{
    internal PublishSelectedItem(string name, string details, IEnumerable<PublishedRemediation> published)
    {
        Name = name;
        Details = details;
        var updates = PublishingSettings.LatestPerTenant(published);
        IsNew = updates.Count == 0;
        Effect = IsNew ? "Adds a new remediation." : string.Join(Environment.NewLine, updates.Select(u =>
            $"Updates {(string.IsNullOrWhiteSpace(u.DisplayName) ? name : u.DisplayName)}, published {u.PublishedAt.ToLocalTime():d MMM yyyy 'at' HH:mm}"
            + $" (ID {u.ScriptId}{(updates.Count > 1 && u.TenantId.Length > 0 ? $", tenant {u.TenantId}" : string.Empty)})."));
    }

    public string Name { get; }

    public string Details { get; }

    public bool IsNew { get; }

    public string Action => IsNew ? "New" : "Update";

    public string ActionTone => IsNew ? "Success" : "Accent";

    /// <summary>What happens in Intune, naming the remediation that's updated in each tenant.</summary>
    public string Effect { get; }
}
