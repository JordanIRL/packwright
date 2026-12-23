using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Packwright.Core.Models;

/// <summary>
/// How a new version is published next to the ones already in Intune, and which apps this project published.
/// None of it changes the package, so it never makes a build out of date.
/// </summary>
public partial class PublishingSettings : ObservableObject
{
    /// <summary>Link a new version to the last one published from this project, so it updates or replaces it.</summary>
    [ObservableProperty] public partial bool SupersedePrevious { get; set; } = true;

    /// <summary>Intune uninstalls the previous version first, instead of letting this installer update it.</summary>
    [ObservableProperty] public partial bool UninstallPrevious { get; set; }

    /// <summary>Give the new version the previous version's assignments, so it reaches the same groups.</summary>
    [ObservableProperty] public partial bool CopyAssignments { get; set; }

    /// <summary>The apps published from this project, oldest first.</summary>
    public ObservableCollection<PublishedApp> History { get; set; } = [];

    /// <summary>Publish a new removal remediation over the one published before, which keeps its assignments.</summary>
    [ObservableProperty] public partial bool UpdateRemediation { get; set; } = true;

    /// <summary>After a build or export that changes the remediation's scripts, update the one published before.</summary>
    [ObservableProperty] public partial bool UpdateRemediationAfterBuild { get; set; } = true;

    /// <summary>Each time the removal remediation was published from this project, oldest first.</summary>
    public ObservableCollection<PublishedRemediation> Remediations { get; set; } = [];

    /// <summary>The latest removal remediation published to each tenant, newest first.</summary>
    public IReadOnlyList<PublishedRemediation> PreviousRemediations() => LatestPerTenant(Remediations);

    /// <summary>The latest removal remediation published to each tenant for <paramref name="scope"/>, newest first.</summary>
    public IReadOnlyList<PublishedRemediation> PreviousRemediations(RemovalScope scope) =>
        LatestPerTenant(Remediations.Where(r => r.MatchesScope(scope)));

    /// <summary>The latest of <paramref name="published"/> in each tenant, newest first.</summary>
    public static IReadOnlyList<PublishedRemediation> LatestPerTenant(IEnumerable<PublishedRemediation> published) => (published ?? [])
        .Where(r => r is not null && !string.IsNullOrWhiteSpace(r.ScriptId))
        .GroupBy(r => (r.TenantId ?? string.Empty).Trim(), StringComparer.OrdinalIgnoreCase)
        .Select(g => g.OrderBy(r => r.PublishedAt).Last())
        .OrderByDescending(r => r.PublishedAt)
        .ToList();

    /// <summary>
    /// The latest app published to each tenant from another build. The publish script checks which of them is in
    /// the tenant it signs in to.
    /// </summary>
    public IReadOnlyList<PublishedApp> PreviousVersions(Guid? currentBuild) => History
        .Where(p => p is not null && !string.IsNullOrWhiteSpace(p.AppId) && (currentBuild is null || p.BuildId != currentBuild))
        .GroupBy(p => (p.TenantId ?? string.Empty).Trim(), StringComparer.OrdinalIgnoreCase)
        .Select(g => g.OrderBy(p => p.PublishedAt).Last())
        .OrderByDescending(p => p.PublishedAt)
        .ToList();
}

/// <summary>A removal remediation that this project published to Intune.</summary>
public sealed class PublishedRemediation
{
    public string TenantId { get; set; } = string.Empty;

    public string ScriptId { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public DateTimeOffset PublishedAt { get; set; }

    /// <summary>True when it replaced the scripts of the remediation published before, rather than adding one.</summary>
    public bool Updated { get; set; }

    /// <summary>A hash of the Detect.ps1 and Remediate.ps1 it published.</summary>
    public string ScriptsHash { get; set; } = string.Empty;

    /// <summary>Which removal scope was published ("Everywhere" or "InstalledByUsers"). Empty for older records.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string Scope { get; set; } = string.Empty;

    /// <summary>True when this publication belongs to <paramref name="scope"/>, using DisplayName for older records without Scope.</summary>
    public bool MatchesScope(RemovalScope scope)
    {
        if (!string.IsNullOrWhiteSpace(Scope))
        {
            return string.Equals(Scope, scope.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        if (string.IsNullOrWhiteSpace(DisplayName))
        {
            return true;
        }

        var userOnly = DisplayName.EndsWith(" installed by users", StringComparison.OrdinalIgnoreCase);
        return scope == RemovalScope.InstalledByUsers ? userOnly : !userOnly;
    }
}

/// <summary>An app in Intune that this project published.</summary>
public sealed class PublishedApp
{
    public string TenantId { get; set; } = string.Empty;

    public string AppId { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public string Version { get; set; } = string.Empty;

    public Guid? BuildId { get; set; }

    public DateTimeOffset PublishedAt { get; set; }

    /// <summary>The app this one updates or replaces, when it superseded one.</summary>
    public string SupersededAppId { get; set; } = string.Empty;

    public string SupersededDisplayName { get; set; } = string.Empty;

    public string SupersededVersion { get; set; } = string.Empty;

    /// <summary>update or replace, as Intune names them.</summary>
    public string SupersedenceType { get; set; } = string.Empty;

    public int AssignmentsCopied { get; set; }

    /// <summary>The name and version, such as "Contoso Agent 2.4.1".</summary>
    public string Title => string.IsNullOrWhiteSpace(Version) ? DisplayName : $"{DisplayName} {Version}".Trim();

    internal void SupersededTypeFix() => SupersedenceType ??= string.Empty;
}
