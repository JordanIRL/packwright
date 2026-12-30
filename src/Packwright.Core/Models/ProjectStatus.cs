using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using Packwright.Core.Serialization;

namespace Packwright.Core.Models;

/// <summary>Where a package is in the packaging workflow: built and tested, and for which version of the project.</summary>
public partial class ProjectStatus : ObservableObject
{
    [ObservableProperty] public partial DateTimeOffset? LastBuilt { get; set; }

    /// <summary>Fingerprint of the project when it was last built.</summary>
    [ObservableProperty] public partial string LastBuildFingerprint { get; set; } = string.Empty;

    /// <summary>Identifies one build, even when the exact same inputs are built twice.</summary>
    [ObservableProperty] public partial Guid? LastBuildId { get; set; }

    [ObservableProperty] public partial string LastBuildOutput { get; set; } = string.Empty;

    [ObservableProperty] public partial TestSummary? LastTest { get; set; }

    /// <summary>The built package of an earlier version, chosen to test an upgrade from. It never goes into this package.</summary>
    [ObservableProperty] public partial string PreviousPackage { get; set; } = string.Empty;

    /// <summary>The latest upgrade test. Kept apart from <see cref="LastTest"/>, as it says nothing about a clean install.</summary>
    [ObservableProperty] public partial UpgradeTestSummary? LastUpgradeTest { get; set; }
}

/// <summary>The outcome of the latest package test.</summary>
public sealed class TestSummary
{
    public Guid? BuildId { get; set; }
    public string Scenario { get; set; } = string.Empty;
    public DateTimeOffset Finished { get; set; }
    public int Passed { get; set; }
    public int Warnings { get; set; }
    public int Failed { get; set; }

    /// <summary>Fingerprint of the build that was tested.</summary>
    public string Fingerprint { get; set; } = string.Empty;
}

/// <summary>The outcome of the latest upgrade test, and the two packages it used.</summary>
public sealed class UpgradeTestSummary
{
    public Guid? BuildId { get; set; }

    /// <summary>The name and version of the package that was installed first.</summary>
    public string Previous { get; set; } = string.Empty;

    /// <summary>Identifies the files of the package that was installed first.</summary>
    public string PreviousFingerprint { get; set; } = string.Empty;

    /// <summary>The name and version of the package that was installed over it.</summary>
    public string Target { get; set; } = string.Empty;

    public DateTimeOffset Finished { get; set; }
    public int Passed { get; set; }
    public int Warnings { get; set; }
    public int Failed { get; set; }
}

public static class ProjectFingerprint
{
    /// <summary>Combine project settings with the contents of the inputs, or their staged copies during a build.</summary>
    public static string Compute(PackageProject project, string? sourceHash = null) =>
        SettingsHash(project) + ":" + (sourceHash ?? PackageSources.TryCompute(PackageSources.Capture(project)));

    public static bool TracksSources(string? fingerprint) => fingerprint?.Contains(':') == true;

    /// <summary>True when the last build used the settings the project has now. Its source files may have changed since.</summary>
    public static bool BuiltWithCurrentSettings(PackageProject project) =>
        TracksSources(project.Status.LastBuildFingerprint)
        && project.Status.LastBuildFingerprint.StartsWith(Compute(project, sourceHash: string.Empty), StringComparison.Ordinal);

    // Saving a project can make absolute paths relative. Reading installer details again
    // also changes the document. Neither changes the package.
    private static string SettingsHash(PackageProject project, bool normalizeImages = true)
    {
        var node = Parse(project);
        if (node["files"] is JsonArray files)
        {
            for (var i = 0; i < files.Count && i < project.Files.Count; i++)
            {
                if (files[i] is JsonObject file)
                {
                    file.Remove("analysis");
                    file["sourcePath"] = project.ResolvePath(project.Files[i].SourcePath).Replace('\\', '/');
                }
            }
        }

        if (normalizeImages)
        {
            string Resolve(string source) => string.IsNullOrWhiteSpace(source) ? string.Empty : project.ResolvePath(source).Replace('\\', '/');
            node["app"]!["iconPath"] = Resolve(project.App.IconPath);
            node["app"]!["darkIconPath"] = Resolve(project.App.DarkIconPath);
            node["app"]!["taskbarIconPath"] = Resolve(project.App.TaskbarIconPath);
            node["toolkit"]!["bannerPath"] = Resolve(project.Toolkit.BannerPath);
            if (node["toolkit"]?["extensions"] is JsonArray exts)
            {
                for (var i = 0; i < exts.Count && i < project.Toolkit.Extensions.Count; i++)
                {
                    var raw = project.Toolkit.Extensions[i].Trim();
                    exts[i] = raw.Contains('\\') || raw.Contains('/')
                        ? Resolve(Path.TrimEndingDirectorySeparator(raw))
                        : raw;
                }
            }
        }

        return Hash(node);
    }

    /// <summary>The fingerprint as Packwright 0.9 worked it out, so packages built with it still count as built.</summary>
    public static string ComputeLegacy(PackageProject project) => Hash(Parse(project));

    public static bool Matches(PackageProject project, string? stored, string? sourceHash = null)
    {
        if (string.IsNullOrEmpty(stored))
        {
            return false;
        }

        if (TracksSources(stored))
        {
            var current = Compute(project, sourceHash);
            return !current.EndsWith(':') && stored == current;
        }

        // Older versions only recorded settings. Keep their history until the next build.
        return stored == SettingsHash(project, normalizeImages: false) || stored == ComputeLegacy(project);
    }

    private static JsonObject Parse(PackageProject project)
    {
        var node = JsonNode.Parse(ProjectSerializer.Serialize(project))!.AsObject();
        node.Remove("status");
        node.Remove("notes");
        node.Remove("publishing");

        // Which catalogue entry the app is doesn't change the package either.
        foreach (var file in node["files"] as JsonArray ?? [])
        {
            if (file?["analysis"] is JsonObject analysis)
            {
                analysis.Remove("wingetId");
                analysis.Remove("wingetVersion");
            }
        }

        // Upgrade rules that do nothing leave the package as it was, so builds from before they existed still count.
        if (!project.Upgrade.IsActive)
        {
            node.Remove("upgrade");
        }

        // The same goes for signing that is turned off, whatever else was chosen for it.
        if (!project.Signing.Enabled)
        {
            node.Remove("signing");
        }

        // Match existing build hashes when the retired Company Portal overrides were empty.
        // A project with custom overrides will need to rebuild using its application details.
        var intune = node["intune"]!.AsObject();
        intune.Insert(0, "displayName", "");
        intune.Insert(1, "description", "");
        intune.Insert(2, "publisher", "");
        return node;
    }

    private static string Hash(JsonObject node) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(node.ToJsonString())), 0, 12);
}
