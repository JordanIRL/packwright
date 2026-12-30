using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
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

    /// <summary>Takes every detail of <paramref name="other"/>, so pages that show this rule keep showing it.</summary>
    public void CopyFrom(DetectionRule other)
    {
        Kind = other.Kind;
        ProductCode = other.ProductCode;
        ProductVersion = other.ProductVersion;
        CheckProductVersion = other.CheckProductVersion;
        Path = other.Path;
        Item = other.Item;
        Check32BitOn64System = other.Check32BitOn64System;
        FileType = other.FileType;
        RegistryType = other.RegistryType;
        RegistryMarkerId = other.RegistryMarkerId;
        Operator = other.Operator;
        Value = other.Value;
        DisplayName = other.DisplayName;
        MinimumVersion = other.MinimumVersion;
        PublisherFilter = other.PublisherFilter;
        Script = other.Script;
        RunAs32Bit = other.RunAs32Bit;
        EnforceSignatureCheck = other.EnforceSignatureCheck;
    }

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
    /// <summary>
    /// One of <see cref="Architectures"/>, as Intune takes it. Packages are for 64-bit Windows only, so a 32-bit choice saved
    /// by an earlier version opens as x64.
    /// </summary>
    [ObservableProperty] public partial string Architecture { get; set; } = "x64";

    partial void OnArchitectureChanged(string value)
    {
        var match = Array.Find(Architectures, a => string.Equals(a, value?.Replace(" ", string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase)) ?? "x64";
        if (!string.Equals(value, match, StringComparison.Ordinal))
        {
            Architecture = match;
        }
    }

    [ObservableProperty] public partial int? MinimumFreeDiskSpaceMB { get; set; }
    [ObservableProperty] public partial int? MinimumMemoryMB { get; set; }
    [ObservableProperty] public partial int? MinimumProcessors { get; set; }
    [ObservableProperty] public partial int? MinimumCpuSpeedMHz { get; set; }

    public static readonly string[] Architectures = ["x64", "arm64", "x64,arm64"];

    /// <summary>An architecture as people read it, such as "x64 and ARM64".</summary>
    public static string ArchitectureName(string architecture) => architecture switch
    {
        "arm64" => "ARM64",
        "x64,arm64" => "x64 and ARM64",
        _ => architecture,
    };

    /// <summary>The Windows every package needs.</summary>
    public const string MinimumWindows = "Windows 11 24H2";

    /// <summary>The build number of Windows 11 24H2, as Windows writes it in CurrentBuild.</summary>
    public const int MinimumWindowsBuild = 26100;

    /// <summary>
    /// The minimum release Intune is given. Intune refuses releases after Windows 11 23H2, so the publish script gives
    /// it this one and adds a requirement script that checks for <see cref="MinimumWindowsBuild"/>.
    /// </summary>
    public const string IntuneWindowsRelease = "Windows11_23H2";
}

/// <summary>What Intune accepts in a detection rule.</summary>
public static class DetectionRules
{
    /// <summary>The rule compares a registry string, which Intune can only test for equal or not equal.</summary>
    public static bool ComparesText(DetectionRule rule) => rule.Kind == DetectionKind.Registry && rule.RegistryType == RegistryDetectionType.String;

    public static bool IsTextOperator(ComparisonOperator op) => op is ComparisonOperator.Equal or ComparisonOperator.NotEqual;

    /// <summary>True for two to four numbers separated by dots, which Intune compares as a version.</summary>
    public static bool IsVersion(string? value)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        return Regex.IsMatch(trimmed, @"^[0-9]+(\.[0-9]+){1,3}$") && Version.TryParse(trimmed, out _);
    }

    /// <summary>True for a version an Installed apps rule accepts: the same, or one whole number.</summary>
    public static bool IsEntryVersion(string? value)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        return trimmed.Contains('.') ? IsVersion(trimmed) : int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }

    /// <summary>
    /// The version without the zeros at its end, down to two numbers. An EXE often says 3.0.24.0 for an app Windows lists
    /// as 3.0.24. The shorter version counts as older, so a rule for 3.0.24.0 or later would miss the app.
    /// </summary>
    public static string WithoutTrailingZeros(string version)
    {
        var trimmed = version.Trim();
        if (!IsVersion(trimmed))
        {
            return trimmed;
        }

        var parts = trimmed.Split('.');
        var count = parts.Length;
        while (count > 2 && parts[count - 1].All(c => c == '0'))
        {
            count--;
        }

        return string.Join('.', parts.Take(count));
    }

    /// <summary>
    /// Makes a registry rule compare an Installed apps entry's DisplayVersion: this version or later when it's a version,
    /// the same text when it isn't, and only that the key exists when there is none.
    /// </summary>
    public static void CompareDisplayVersion(DetectionRule rule, string version)
    {
        var value = version.Trim();
        var numeric = IsVersion(value);
        rule.Item = value.Length > 0 ? RegistryTarget.DisplayVersion : string.Empty;
        rule.RegistryType = value.Length == 0 ? RegistryDetectionType.Exists
            : numeric ? RegistryDetectionType.Version : RegistryDetectionType.String;
        rule.Operator = numeric ? ComparisonOperator.GreaterThanOrEqual : ComparisonOperator.Equal;
        rule.Value = value;
    }

    /// <summary>
    /// Names a 32-bit location in the rule's path, such as %ProgramFiles(x86)% or HKLM\SOFTWARE\WOW6432Node, in place of
    /// the "32-bit locations on 64-bit Windows" setting, which packages for 64-bit Windows don't offer. A registry key
    /// outside HKLM\SOFTWARE, which has no WOW6432Node path, keeps the setting.
    /// </summary>
    public static void Use64BitPaths(DetectionRule rule)
    {
        if (!rule.Check32BitOn64System)
        {
            return;
        }

        if (rule.Kind == DetectionKind.File)
        {
            var path = Regex.Replace(rule.Path, "%(ProgramFiles|CommonProgramFiles)%", "%$1(x86)%", RegexOptions.IgnoreCase);
            rule.Path = Regex.Replace(path, @"\\System32(?=\\|$)", @"\SysWOW64", RegexOptions.IgnoreCase);
            if (Regex.IsMatch(rule.Path.Trim().TrimEnd('\\'), @"^(?:%(?:WinDir|SystemRoot)%|[A-Za-z]:\\Windows)$", RegexOptions.IgnoreCase))
            {
                rule.Item = Regex.Replace(rule.Item, @"^System32(?=\\|$)", "SysWOW64", RegexOptions.IgnoreCase);
            }

            rule.Check32BitOn64System = false;
        }
        else if (rule.Kind == DetectionKind.Registry && RegistryTarget.For(rule) is var target && target.EditorPath != target.Path)
        {
            rule.Path = target.EditorPath;
            rule.Check32BitOn64System = false;
        }
    }

    /// <summary>Changes a comparison Intune doesn't offer for the rule to "equals".</summary>
    public static void FitOperator(DetectionRule rule)
    {
        if (ComparesText(rule) && !IsTextOperator(rule.Operator))
        {
            rule.Operator = ComparisonOperator.Equal;
        }
    }
}
