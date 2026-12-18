using System.Collections.ObjectModel;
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

    /// <summary>
    /// The latest app published to each tenant from another build. The publish script checks which of them is in
    /// the tenant it signs in to.
    /// </summary>
    public IReadOnlyList<PublishedApp> PreviousVersions(Guid? currentBuild) => History
        .Where(p => p.AppId.Length > 0 && (currentBuild is null || p.BuildId != currentBuild))
        .GroupBy(p => p.TenantId, StringComparer.OrdinalIgnoreCase)
        .Select(g => g.OrderBy(p => p.PublishedAt).Last())
        .OrderByDescending(p => p.PublishedAt)
        .ToList();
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
}
