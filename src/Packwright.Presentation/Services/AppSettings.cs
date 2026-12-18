using System.Text.Json;
using System.Text.Json.Serialization;
using Packwright.Core.Models;

namespace Packwright.App.Services;

/// <summary>Per-user preferences, stored as JSON next to the toolkit library.</summary>
public sealed class AppSettings
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public string Author { get; set; } = string.Empty;

    public string Company { get; set; } = string.Empty;

    /// <summary>Central PNG/JPG fallback logo used when a package has no app-specific icon.</summary>
    public string DefaultLogoPath { get; set; } = string.Empty;

    /// <summary>Central dark-mode PNG/JPG fallback logo used when a package has no app-specific icons.</summary>
    public string DefaultDarkLogoPath { get; set; } = string.Empty;

    /// <summary>Central taskbar/tray icon (PNG/JPG/ICO) fallback used for PSADT 4.2+ packages.</summary>
    public string DefaultTaskbarIconPath { get; set; } = string.Empty;

    /// <summary>Central PSADT extension names from the library automatically included in new packages.</summary>
    public List<string> DefaultExtensions { get; set; } = [];

    /// <summary>Default Fluent accent colour (0xAARRGGBB or #RRGGBB) for new packages.</summary>
    public string DefaultAccentColor { get; set; } = string.Empty;

    /// <summary>Optional dark-mode accent colour (PSADT 4.2+) for new packages.</summary>
    public string DefaultAccentColorDark { get; set; } = string.Empty;

    /// <summary>Default dialog language override for new packages. Empty matches Windows.</summary>
    public string DefaultLanguage { get; set; } = string.Empty;

    /// <summary>Default welcome prompt preset for new packages (Quiet, AskToClose, AllowDefer, AlwaysAsk).</summary>
    public string DefaultExperiencePreset { get; set; } = string.Empty;

    /// <summary>Default toolkit log folder for new packages. Empty uses Intune's diagnostics folder.</summary>
    public string DefaultLogPath { get; set; } = string.Empty;

    /// <summary>Default log organisation for new packages: Flat, Subfolder or Hierarchy.</summary>
    public string DefaultLogLayout { get; set; } = "Flat";

    /// <summary>Default log style: empty/CMTrace or Legacy.</summary>
    public string DefaultLogStyle { get; set; } = string.Empty;

    /// <summary>Default file copy engine for new packages: empty/Native or Robocopy.</summary>
    public string DefaultFileCopyMode { get; set; } = string.Empty;

    public bool DefaultCompressLogs { get; set; }

    public bool DefaultLogDebugMessage { get; set; }

    public bool DefaultBalloonNotifications { get; set; } = true;

    /// <summary>
    /// Keeps the latest removal remediation of every app here, one folder per app. Empty keeps none. The app's own
    /// settings start with <see cref="DefaultRemediationsFolder"/>.
    /// </summary>
    public string? RemediationsFolder { get; set; }

    public static string DefaultRemediationsFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Packwright", "Remediations");

    /// <summary>The remediations folder in use, or null when none is kept.</summary>
    [JsonIgnore]
    public string? RemediationsRoot => string.IsNullOrWhiteSpace(RemediationsFolder) ? null : RemediationsFolder.Trim();

    /// <summary>Applies user defaults from Settings to a newly created package.</summary>
    public void ApplyToNewPackage(PackageProject project)
    {
        if (!string.IsNullOrWhiteSpace(Author))
        {
            project.App.ScriptAuthor = Author.Trim();
        }

        if (Enum.TryParse<ExperiencePreset>(DefaultExperiencePreset, ignoreCase: true, out var preset))
        {
            ExperiencePresets.Apply(project.Experience.InstallWelcome, preset);
        }

        ApplyBrandingAndToolkitDefaults(project);
    }

    /// <summary>Applies central organisation, branding, logging, copy and extension defaults to any open package.</summary>
    public void ApplyBrandingAndToolkitDefaults(PackageProject project)
    {
        if (!string.IsNullOrWhiteSpace(Company))
        {
            project.Toolkit.CompanyName = Company.Trim();
        }

        project.Toolkit.DialogStyle = "Fluent";

        if (!string.IsNullOrWhiteSpace(DefaultAccentColor))
        {
            project.Toolkit.FluentAccentColor = DefaultAccentColor.Trim();
        }

        if (!string.IsNullOrWhiteSpace(DefaultAccentColorDark))
        {
            project.Toolkit.FluentAccentColorDark = DefaultAccentColorDark.Trim();
        }

        if (!string.IsNullOrWhiteSpace(DefaultLanguage))
        {
            project.Toolkit.LanguageOverride = DefaultLanguage.Trim();
        }

        if (!string.IsNullOrWhiteSpace(DefaultLogPath))
        {
            project.Toolkit.LogPath = DefaultLogPath.Trim();
        }

        if (string.Equals(DefaultLogLayout, "Hierarchy", StringComparison.OrdinalIgnoreCase))
        {
            project.Toolkit.LogToHierarchy = true;
            project.Toolkit.LogToSubfolder = false;
        }
        else if (string.Equals(DefaultLogLayout, "Subfolder", StringComparison.OrdinalIgnoreCase))
        {
            project.Toolkit.LogToSubfolder = true;
            project.Toolkit.LogToHierarchy = false;
        }
        else
        {
            project.Toolkit.LogToHierarchy = false;
            project.Toolkit.LogToSubfolder = false;
        }

        project.Toolkit.LogStyle = string.Equals(DefaultLogStyle, "Legacy", StringComparison.OrdinalIgnoreCase)
            ? "Legacy"
            : string.Empty;

        project.Toolkit.FileCopyMode = string.Equals(DefaultFileCopyMode, "Robocopy", StringComparison.OrdinalIgnoreCase)
            ? "Robocopy"
            : string.Empty;

        project.Toolkit.CompressLogs = DefaultCompressLogs;
        project.Toolkit.LogDebugMessage = DefaultLogDebugMessage;
        project.Toolkit.BalloonNotifications = DefaultBalloonNotifications;

        foreach (var ext in DefaultExtensions.Where(e => !string.IsNullOrWhiteSpace(e)))
        {
            if (!project.Toolkit.Extensions.Any(existing => string.Equals(existing, ext, StringComparison.OrdinalIgnoreCase)))
            {
                project.Toolkit.Extensions.Add(ext);
            }
        }
    }

    /// <summary>System, Light or Dark.</summary>
    public string Theme { get; set; } = "System";

    public string DefaultToolkitVersion { get; set; } = string.Empty;

    /// <summary>Lists release candidates and other pre-release toolkits when checking GitHub.</summary>
    public bool IncludePrereleaseToolkits { get; set; }

    public List<string> RecentProjects { get; set; } = [];

    /// <summary>Retained for compatibility with earlier settings files.</summary>
    public bool ShowAdvanced { get; set; }

    [JsonIgnore]
    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packwright");

    [JsonIgnore]
    public string StorageFolder { get; set; } = Folder;

    [JsonIgnore]
    public bool PersistChanges { get; init; } = true;

    private string FilePath => Path.Combine(StorageFolder, "settings.json");

    public static AppSettings Load(string? folder = null)
    {
        var settings = LoadFrom(string.IsNullOrWhiteSpace(folder) ? Folder : folder);

        // Only the app's own settings start with a remediations folder, so tests never write to Documents.
        if (string.IsNullOrWhiteSpace(folder))
        {
            settings.RemediationsFolder ??= DefaultRemediationsFolder;
        }

        return settings;
    }

    private static AppSettings LoadFrom(string targetFolder)
    {
        var path = Path.Combine(targetFolder, "settings.json");
        try
        {
            if (File.Exists(path))
            {
                var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Options) ?? new AppSettings();
                settings.StorageFolder = targetFolder;
                settings.Author ??= string.Empty;
                settings.Company ??= string.Empty;
                settings.DefaultLogoPath ??= string.Empty;
                settings.DefaultDarkLogoPath ??= string.Empty;
                settings.DefaultTaskbarIconPath ??= string.Empty;
                settings.DefaultExtensions ??= [];
                settings.DefaultAccentColor ??= string.Empty;
                settings.DefaultAccentColorDark ??= string.Empty;
                settings.DefaultLanguage ??= string.Empty;
                settings.DefaultExperiencePreset ??= string.Empty;
                settings.DefaultLogPath ??= string.Empty;
                settings.DefaultLogLayout ??= "Flat";
                settings.DefaultLogStyle ??= string.Empty;
                settings.DefaultFileCopyMode ??= string.Empty;
                settings.Theme ??= "System";
                settings.DefaultToolkitVersion ??= string.Empty;
                settings.RecentProjects ??= [];
                return settings;
            }
        }
        catch (Exception)
        {
            // A damaged settings file falls back to defaults.
        }

        return new AppSettings { StorageFolder = targetFolder };
    }

    public void Save()
    {
        if (!PersistChanges)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(StorageFolder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Options));
        }
        catch (Exception)
        {
            // Settings are a convenience; failing to save them must not interrupt work.
        }
    }

    public void AddRecentProject(string path)
    {
        RecentProjects.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        RecentProjects.Insert(0, path);
        if (RecentProjects.Count > 12)
        {
            RecentProjects.RemoveRange(12, RecentProjects.Count - 12);
        }

        Save();
    }
}
