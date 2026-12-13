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
    /// <summary>A hash of everything that changes the built package. The workflow status itself is left out.</summary>
    public static string Compute(PackageProject project)
    {
        var node = JsonNode.Parse(ProjectSerializer.Serialize(project))!.AsObject();
        node.Remove("status");
        node.Remove("notes");
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(node.ToJsonString()));
        return Convert.ToHexString(bytes, 0, 12);
    }
}
