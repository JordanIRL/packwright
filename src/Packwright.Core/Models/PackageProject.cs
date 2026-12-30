using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Packwright.Core.Models;

/// <summary>
/// The root document of a Packwright project. Everything needed to regenerate a PSAppDeployToolkit
/// package (script, configuration, files, detection and Intune metadata) lives here.
/// </summary>
public partial class PackageProject : ObservableObject
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    /// <summary>True when the project only creates removal remediation scripts rather than a full Intune package.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    [ObservableProperty]
    public partial bool RemediationOnly { get; set; }

    [ObservableProperty]
    public partial AppInfo App { get; set; } = new();

    [ObservableProperty]
    public partial ObservableCollection<PackageFile> Files { get; set; } = [];

    [ObservableProperty]
    public partial UserExperience Experience { get; set; } = new();

    [ObservableProperty]
    public partial DeploymentFlow Install { get; set; } = new();

    [ObservableProperty]
    public partial DeploymentFlow Uninstall { get; set; } = new();

    [ObservableProperty]
    public partial DeploymentFlow Repair { get; set; } = new();

    /// <summary>What the install does with other versions of the app, and with apps this one replaces.</summary>
    [ObservableProperty]
    public partial UpgradeSettings Upgrade { get; set; } = new();

    [ObservableProperty]
    public partial DetectionSettings Detection { get; set; } = new();

    [ObservableProperty]
    public partial IntuneSettings Intune { get; set; } = new();

    [ObservableProperty]
    public partial ToolkitOptions Toolkit { get; set; } = new();

    /// <summary>Whether builds sign the scripts Packwright writes, and with which certificate.</summary>
    [ObservableProperty]
    public partial SigningSettings Signing { get; set; } = new();

    [ObservableProperty]
    public partial string Notes { get; set; } = string.Empty;

    /// <summary>Where the package is in the workflow: built and tested.</summary>
    [ObservableProperty]
    public partial ProjectStatus Status { get; set; } = new();

    /// <summary>How new versions are published to Intune, and the apps already published from this project.</summary>
    [ObservableProperty]
    public partial PublishingSettings Publishing { get; set; } = new();

    /// <summary>Full path of the project file on disk. Not serialized.</summary>
    [JsonIgnore]
    public string? FilePath { get; set; }

    /// <summary>The SHA-256 of the project file as it was last read or written here. Null when that isn't known. Not serialized.</summary>
    [JsonIgnore]
    public string? FileHash { get; set; }

    [JsonIgnore]
    public string? ProjectDirectory => FilePath is null ? null : Path.GetDirectoryName(FilePath);

    public DeploymentFlow GetFlow(DeploymentType type) => type switch
    {
        DeploymentType.Install => Install,
        DeploymentType.Uninstall => Uninstall,
        DeploymentType.Repair => Repair,
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    public IEnumerable<(DeploymentType Type, Phase Phase, Step Step)> AllSteps()
    {
        foreach (var type in Enum.GetValues<DeploymentType>())
        {
            var flow = GetFlow(type);
            foreach (var phase in Enum.GetValues<Phase>())
            {
                foreach (var step in flow.Get(phase))
                {
                    yield return (type, phase, step);
                }
            }
        }
    }

    /// <summary>Resolves a path stored in the project (relative to the project folder) to an absolute path.</summary>
    public string ResolvePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        var trimmed = path.Trim();
        if (Path.IsPathRooted(trimmed))
        {
            return Path.IsPathFullyQualified(trimmed) ? TryGetFullPath(trimmed) : trimmed;
        }

        if (ProjectDirectory is null)
        {
            return trimmed;
        }

        return TryGetFullPath(Path.Combine(ProjectDirectory, trimmed));
    }

    private static string TryGetFullPath(string candidate)
    {
        try
        {
            return Path.GetFullPath(candidate);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return candidate;
        }
    }
}

public enum DeploymentType
{
    Install,
    Uninstall,
    Repair,
}

public enum Phase
{
    Pre,
    Main,
    Post,
}

public partial class AppInfo : ObservableObject
{
    [ObservableProperty] public partial string Vendor { get; set; } = string.Empty;
    [ObservableProperty] public partial string Name { get; set; } = string.Empty;
    [ObservableProperty] public partial string Version { get; set; } = string.Empty;
    /// <summary>x64, arm64 or Neutral. Packages are for 64-bit Windows only, so an x86 app is packaged as x64.</summary>
    [ObservableProperty] public partial string Architecture { get; set; } = "x64";

    partial void OnArchitectureChanged(string value)
    {
        var normalized = value?.Trim() switch
        {
            var v when string.Equals(v, "arm64", StringComparison.OrdinalIgnoreCase) => "arm64",
            var v when string.Equals(v, "Neutral", StringComparison.OrdinalIgnoreCase) => "Neutral",
            _ => "x64",
        };
        if (!string.Equals(value, normalized, StringComparison.Ordinal))
        {
            Architecture = normalized;
        }
    }

    [ObservableProperty] public partial string Language { get; set; } = "EN";
    [ObservableProperty] public partial string Revision { get; set; } = "01";
    [ObservableProperty] public partial string ScriptVersion { get; set; } = "1.0.0";
    [ObservableProperty] public partial DateTime ScriptDate { get; set; } = DateTime.Today;
    [ObservableProperty] public partial string ScriptAuthor { get; set; } = string.Empty;
    [ObservableProperty] public partial string InstallName { get; set; } = string.Empty;
    [ObservableProperty] public partial string InstallTitle { get; set; } = string.Empty;
    [ObservableProperty] public partial string SuccessExitCodes { get; set; } = "0";
    [ObservableProperty] public partial string RebootExitCodes { get; set; } = "1641, 3010";
    [ObservableProperty] public partial bool RequireAdmin { get; set; } = true;
    [ObservableProperty] public partial string Description { get; set; } = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIcon), nameof(UsesInstallerIcon))]
    public partial string IconPath { get; set; } = string.Empty;

    /// <summary>
    /// The app's icon as Packwright found it in the installer, as a PNG. It's kept here so the project doesn't need another
    /// file. An image of the project's own, in <see cref="IconPath"/>, replaces it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIcon), nameof(UsesInstallerIcon))]
    public partial byte[]? InstallerIcon { get; set; }

    [ObservableProperty] public partial string DarkIconPath { get; set; } = string.Empty;
    [ObservableProperty] public partial string TaskbarIconPath { get; set; } = string.Empty;

    [JsonIgnore]
    public string DisplayTitle => string.Join(' ', new[] { VendorAndName, Version }.Where(s => !string.IsNullOrWhiteSpace(s)));

    /// <summary>True when the app has an icon: an image of its own or the one from its installer.</summary>
    [JsonIgnore]
    public bool HasIcon => UsesInstallerIcon || !string.IsNullOrWhiteSpace(IconPath);

    [JsonIgnore]
    public bool UsesInstallerIcon => string.IsNullOrWhiteSpace(IconPath) && InstallerIcon is { Length: > 0 };

    partial void OnIconPathChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            InstallerIcon = null;
        }
    }

    /// <summary>The app's name after its vendor, unless the name starts with that already, as Zoom Workplace does.</summary>
    [JsonIgnore]
    public string VendorAndName => Name.Trim() is { Length: > 0 } name && Vendor.Trim() is { Length: > 0 } vendor
        && (name.Equals(vendor, StringComparison.OrdinalIgnoreCase) || name.StartsWith(vendor + " ", StringComparison.OrdinalIgnoreCase))
            ? name
            : string.Join(' ', new[] { Vendor, Name }.Where(s => !string.IsNullOrWhiteSpace(s)));

    /// <summary>The app's own name, such as "Citrix Workspace", used in Intune and as the default dialog title.</summary>
    [JsonIgnore]
    public string DefaultInstallTitle => !string.IsNullOrWhiteSpace(Name) ? Name.Trim() : Vendor.Trim();

    /// <summary>The app's name and version without the publisher, such as "Citrix Workspace 26.10.0".</summary>
    [JsonIgnore]
    public string NameWithVersion => DefaultInstallTitle is { Length: > 0 } name
        ? (string.IsNullOrWhiteSpace(Version) ? name : $"{name} {Version.Trim()}")
        : string.Empty;

    /// <summary>The title shown in deployment dialogs: the custom title when set, otherwise <see cref="DefaultInstallTitle"/>.</summary>
    [JsonIgnore]
    public string EffectiveInstallTitle => !string.IsNullOrWhiteSpace(InstallTitle) ? InstallTitle.Trim() : DefaultInstallTitle;

    partial void OnVendorChanged(string value)
    {
        OnPropertyChanged(nameof(DisplayTitle));
        OnPropertyChanged(nameof(DefaultInstallTitle));
        OnPropertyChanged(nameof(NameWithVersion));
        OnPropertyChanged(nameof(EffectiveInstallTitle));
    }

    partial void OnNameChanged(string value)
    {
        OnPropertyChanged(nameof(DisplayTitle));
        OnPropertyChanged(nameof(DefaultInstallTitle));
        OnPropertyChanged(nameof(NameWithVersion));
        OnPropertyChanged(nameof(EffectiveInstallTitle));
    }

    partial void OnVersionChanged(string value)
    {
        OnPropertyChanged(nameof(DisplayTitle));
        OnPropertyChanged(nameof(NameWithVersion));
    }

    partial void OnInstallTitleChanged(string value) => OnPropertyChanged(nameof(EffectiveInstallTitle));
}

public enum PackageFolder
{
    Files,
    SupportFiles,
}

/// <summary>A file or folder that is copied into the package when it is built.</summary>
public partial class PackageFile : ObservableObject
{
    /// <summary>Source path, absolute or relative to the project file.</summary>
    [ObservableProperty] public partial string SourcePath { get; set; } = string.Empty;

    /// <summary>Which toolkit folder receives the item.</summary>
    [ObservableProperty] public partial PackageFolder Folder { get; set; } = PackageFolder.Files;

    /// <summary>Optional sub-folder inside the toolkit folder.</summary>
    [ObservableProperty] public partial string SubFolder { get; set; } = string.Empty;

    [ObservableProperty] public partial bool IsDirectory { get; set; }

    /// <summary>Metadata read from the installer when it was added. Null for plain files.</summary>
    [ObservableProperty] public partial InstallerAnalysis? Analysis { get; set; }

    [JsonIgnore]
    public string FileName => Path.GetFileName(SourcePath.TrimEnd('/', '\\'));

    public bool ExistsAt(string path) => IsDirectory ? Directory.Exists(path) : File.Exists(path);

    /// <summary>The path of the item relative to its toolkit folder, as PSADT functions expect it.</summary>
    [JsonIgnore]
    public string RelativeTarget => string.IsNullOrWhiteSpace(SubFolder) ? FileName : Path.Combine(SubFolder, FileName).Replace('/', '\\');

    partial void OnSourcePathChanged(string value)
    {
        OnPropertyChanged(nameof(FileName));
        OnPropertyChanged(nameof(RelativeTarget));
    }

    partial void OnSubFolderChanged(string value) => OnPropertyChanged(nameof(RelativeTarget));
}

public partial class DeploymentFlow : ObservableObject
{
    [JsonIgnore]
    public int EnabledStepCount => Pre.Concat(Main).Concat(Post).Count(s => s.Enabled);

    [ObservableProperty] public partial ObservableCollection<Step> Pre { get; set; } = [];
    [ObservableProperty] public partial ObservableCollection<Step> Main { get; set; } = [];
    [ObservableProperty] public partial ObservableCollection<Step> Post { get; set; } = [];

    public ObservableCollection<Step> Get(Phase phase) => phase switch
    {
        Phase.Pre => Pre,
        Phase.Main => Main,
        Phase.Post => Post,
        _ => throw new ArgumentOutOfRangeException(nameof(phase)),
    };
}
