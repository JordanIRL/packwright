using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Packwright.Core.Models;

public enum DetectionKind
{
    /// <summary>MSI product code (optionally with a version check).</summary>
    Msi,

    /// <summary>A file or folder on disk.</summary>
    File,

    /// <summary>A registry key or value.</summary>
    Registry,

    /// <summary>A generated script that looks for the app in the Windows "Installed apps" (Uninstall) registry keys.</summary>
    UninstallEntry,

    /// <summary>A custom PowerShell detection script.</summary>
    Script,
}

public enum FileDetectionType
{
    Exists,
    DoesNotExist,
    Version,
    Size,
    DateModified,
    DateCreated,
}

public enum RegistryDetectionType
{
    Exists,
    DoesNotExist,
    String,
    Integer,
    Version,
}

public enum ComparisonOperator
{
    Equal,
    NotEqual,
    GreaterThanOrEqual,
    GreaterThan,
    LessThanOrEqual,
    LessThan,
}

public partial class DetectionRule : ObservableObject
{
    [ObservableProperty] public partial DetectionKind Kind { get; set; } = DetectionKind.Msi;

    // MSI
    [ObservableProperty] public partial string ProductCode { get; set; } = string.Empty;
    [ObservableProperty] public partial bool CheckProductVersion { get; set; }
    [ObservableProperty] public partial string ProductVersion { get; set; } = string.Empty;

    // File / Registry shared
    [ObservableProperty] public partial string Path { get; set; } = string.Empty;
    [ObservableProperty] public partial string Item { get; set; } = string.Empty;
    [ObservableProperty] public partial bool Check32BitOn64System { get; set; }
    [ObservableProperty] public partial FileDetectionType FileType { get; set; } = FileDetectionType.Exists;
    [ObservableProperty] public partial RegistryDetectionType RegistryType { get; set; } = RegistryDetectionType.Exists;
    /// <summary>Present only when the package owns this custom registry entry. Stable across package upgrades.</summary>
    [ObservableProperty] public partial Guid? RegistryMarkerId { get; set; }
    [ObservableProperty] public partial ComparisonOperator Operator { get; set; } = ComparisonOperator.GreaterThanOrEqual;
    [ObservableProperty] public partial string Value { get; set; } = string.Empty;

    // Uninstall entry
    [ObservableProperty] public partial string DisplayName { get; set; } = string.Empty;
    [ObservableProperty] public partial string MinimumVersion { get; set; } = string.Empty;
    [ObservableProperty] public partial string PublisherFilter { get; set; } = string.Empty;

    // Script
    [ObservableProperty] public partial string Script { get; set; } = string.Empty;
    [ObservableProperty] public partial bool RunAs32Bit { get; set; }
    [ObservableProperty] public partial bool EnforceSignatureCheck { get; set; }

    [JsonIgnore]
    public bool IsScriptBased => Kind is DetectionKind.Script or DetectionKind.UninstallEntry;

    [JsonIgnore]
    public string Summary => Kind switch
    {
        DetectionKind.Msi => $"MSI product code {ProductCode}" + (CheckProductVersion && !string.IsNullOrWhiteSpace(ProductVersion) ? $" {OperatorText(Operator)} {ProductVersion}" : string.Empty),
        DetectionKind.File => FileType switch
        {
            FileDetectionType.Exists => $"{JoinPath(Path, Item)} exists",
            FileDetectionType.DoesNotExist => $"{JoinPath(Path, Item)} does not exist",
            _ => $"{JoinPath(Path, Item)} {FileType.ToString().ToLowerInvariant()} {OperatorText(Operator)} {Value}",
        },
        DetectionKind.Registry => RegistryType switch
        {
            RegistryDetectionType.Exists => $"{Path}{(string.IsNullOrWhiteSpace(Item) ? string.Empty : $" [{Item}]")} exists",
            RegistryDetectionType.DoesNotExist => $"{Path}{(string.IsNullOrWhiteSpace(Item) ? string.Empty : $" [{Item}]")} does not exist",
            _ => $"{Path} [{Item}] {OperatorText(Operator)} {Value}",
        },
        DetectionKind.UninstallEntry => $"Installed apps entry \"{DisplayName}\"" + (string.IsNullOrWhiteSpace(MinimumVersion) ? string.Empty : $", version {OperatorText(Operator)} {MinimumVersion}"),
        DetectionKind.Script => "Custom detection script",
        _ => Kind.ToString(),
    };

    public static string OperatorText(ComparisonOperator op) => op switch
    {
        ComparisonOperator.Equal => "=",
        ComparisonOperator.NotEqual => "≠",
        ComparisonOperator.GreaterThanOrEqual => "≥",
        ComparisonOperator.GreaterThan => ">",
        ComparisonOperator.LessThanOrEqual => "≤",
        ComparisonOperator.LessThan => "<",
        _ => op.ToString(),
    };

    private static string JoinPath(string folder, string item)
        => string.IsNullOrWhiteSpace(item) ? folder : folder.TrimEnd('\\') + "\\" + item;

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is not (nameof(Summary) or nameof(IsScriptBased)))
        {
            base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Summary)));
            if (e.PropertyName == nameof(Kind))
            {
                base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(IsScriptBased)));
            }
        }
    }
}

public partial class DetectionSettings : ObservableObject
{
    [ObservableProperty] public partial ObservableCollection<DetectionRule> Rules { get; set; } = [];
    [ObservableProperty] public partial RequirementSettings Requirements { get; set; } = new();
}

public partial class RequirementSettings : ObservableObject
{
    /// <summary>x64, x86, arm64, x64x86 or AllWithARM64.</summary>
    [ObservableProperty] public partial string Architecture { get; set; } = "x64";

    /// <summary>Minimum Windows release, such as W11_25H2.</summary>
    [ObservableProperty] public partial string MinimumWindowsRelease { get; set; } = DefaultWindowsRelease;

    [ObservableProperty] public partial int? MinimumFreeDiskSpaceMB { get; set; }
    [ObservableProperty] public partial int? MinimumMemoryMB { get; set; }
    [ObservableProperty] public partial int? MinimumProcessors { get; set; }
    [ObservableProperty] public partial int? MinimumCpuSpeedMHz { get; set; }

    public static readonly string[] Architectures = ["x64", "x86", "arm64", "x64x86", "AllWithARM64"];

    public const string DefaultWindowsRelease = "W11_25H2";

    /// <summary>The releases offered for new packages, oldest first. Packages saved with an older one keep it.</summary>
    public static readonly string[] WindowsReleases = ["W11_24H2", "W11_25H2", "W11_26H2"];

    /// <summary>Such as "Windows 11 25H2" for W11_25H2.</summary>
    public static string WindowsReleaseTitle(string release) => release.Replace("W10_", "Windows 10 ").Replace("W11_", "Windows 11 ");

    /// <summary>Windows 10 releases before 21H2, which Intune stores by their number alone.</summary>
    private static readonly string[] NumberedWindows10Releases = ["1607", "1703", "1709", "1803", "1809", "1903", "1909", "2004", "21H1"];

    /// <summary>The newest release Intune takes as a minimum Windows release. It refuses later ones, such as Windows11_25H2.</summary>
    public const string NewestIntuneWindowsRelease = "W11_23H2";

    /// <summary>The build number of each release newer than Intune takes, as Windows writes it in CurrentBuild.</summary>
    private static readonly Dictionary<string, int> BuildsNewerThanIntune = new(StringComparer.Ordinal)
    {
        ["W11_24H2"] = 26100,
        ["W11_25H2"] = 26200,
        ["W11_26H2"] = 26300,
    };

    /// <summary>
    /// The Windows build a device needs for a release that Intune doesn't take as a minimum, such as 26200 for
    /// W11_25H2, or null when Intune takes the release itself.
    /// </summary>
    public static int? RequiredWindowsBuild(string release) => BuildsNewerThanIntune.TryGetValue(release, out var build) ? build : null;

    /// <summary>
    /// The minimum release Intune is given, such as Windows11_22H2 for W11_22H2 and 2H20 for W10_20H2. A release
    /// newer than Intune takes is given as Windows11_23H2, and <see cref="RequiredWindowsBuild"/> says which build to require.
    /// </summary>
    public static string GraphWindowsRelease(string release)
    {
        if (RequiredWindowsBuild(release) is not null)
        {
            release = NewestIntuneWindowsRelease;
        }

        if (!release.StartsWith("W10_", StringComparison.Ordinal))
        {
            return release.StartsWith("W11_", StringComparison.Ordinal) ? "Windows11_" + release[4..] : release;
        }

        var number = release[4..];
        return number == "20H2" ? "2H20" : NumberedWindows10Releases.Contains(number, StringComparer.Ordinal) ? number : "Windows10_" + number;
    }
}

/// <summary>What Intune accepts in a detection rule.</summary>
public static class DetectionRules
{
    /// <summary>The rule compares a registry string, which Intune can only test for equal or not equal.</summary>
    public static bool ComparesText(DetectionRule rule) => rule.Kind == DetectionKind.Registry && rule.RegistryType == RegistryDetectionType.String;

    public static bool IsTextOperator(ComparisonOperator op) => op is ComparisonOperator.Equal or ComparisonOperator.NotEqual;

    /// <summary>Changes a comparison Intune doesn't offer for the rule to "equals".</summary>
    public static void FitOperator(DetectionRule rule)
    {
        if (ComparesText(rule) && !IsTextOperator(rule.Operator))
        {
            rule.Operator = ComparisonOperator.Equal;
        }
    }
}
