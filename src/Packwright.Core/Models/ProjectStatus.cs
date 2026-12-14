using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using Packwright.Core.Serialization;

namespace Packwright.Core.Models;

/// <summary>Where a package is in the packaging workflow: built, tested and published, and for which version of the project.</summary>
public partial class ProjectStatus : ObservableObject
{
    [ObservableProperty] public partial DateTimeOffset? LastBuilt { get; set; }

    /// <summary>Fingerprint of the project when it was last built.</summary>
    [ObservableProperty] public partial string LastBuildFingerprint { get; set; } = string.Empty;

    [ObservableProperty] public partial string LastBuildOutput { get; set; } = string.Empty;

    [ObservableProperty] public partial TestSummary? LastTest { get; set; }

    [ObservableProperty] public partial DateTimeOffset? Published { get; set; }

    /// <summary>Fingerprint of the project that was published.</summary>
    [ObservableProperty] public partial string PublishedFingerprint { get; set; } = string.Empty;
}

/// <summary>The outcome of the latest package test.</summary>
public sealed class TestSummary
{
    public string Scenario { get; set; } = string.Empty;
    public DateTimeOffset Finished { get; set; }
    public int Passed { get; set; }
    public int Warnings { get; set; }
    public int Failed { get; set; }

    /// <summary>Fingerprint of the build that was tested.</summary>
    public string Fingerprint { get; set; } = string.Empty;
}

public static class ProjectFingerprint
{
    /// <summary>
    /// A hash of everything that changes the built package. The workflow status, notes and what Packwright read from
    /// installers are left out, and file paths count as full paths, so saving the project or reading an installer
    /// again doesn't make a build look out of date.
    /// </summary>
    public static string Compute(PackageProject project)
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

        return Hash(node);
    }

    /// <summary>The fingerprint as Packwright 0.9 worked it out, so packages built with it still count as built.</summary>
    public static string ComputeLegacy(PackageProject project) => Hash(Parse(project));

    /// <summary>Tells whether stored fingerprints match the project, working each fingerprint out once.</summary>
    public static Func<string?, bool> Matcher(PackageProject project)
    {
        var current = Compute(project);
        string? legacy = null;
        return stored => !string.IsNullOrEmpty(stored) && (stored == current || stored == (legacy ??= ComputeLegacy(project)));
    }

    private static JsonObject Parse(PackageProject project)
    {
        var node = JsonNode.Parse(ProjectSerializer.Serialize(project))!.AsObject();
        node.Remove("status");
        node.Remove("notes");
        return node;
    }

    private static string Hash(JsonObject node) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(node.ToJsonString())), 0, 12);
}
