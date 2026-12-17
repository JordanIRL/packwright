using System.Text.Json;
using System.Text.Json.Serialization;

namespace Packwright.App.Services;

/// <summary>Per-user preferences, stored as JSON next to the toolkit library.</summary>
public sealed class AppSettings
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public string Author { get; set; } = string.Empty;

    public string Company { get; set; } = string.Empty;

    /// <summary>System, Light or Dark.</summary>
    public string Theme { get; set; } = "System";

    public string DefaultToolkitVersion { get; set; } = string.Empty;

    /// <summary>Lists release candidates and other pre-release toolkits when checking GitHub.</summary>
    public bool IncludePrereleaseToolkits { get; set; }

    public List<string> RecentProjects { get; set; } = [];

    /// <summary>Shows every setting instead of the essentials.</summary>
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
        var targetFolder = string.IsNullOrWhiteSpace(folder) ? Folder : folder;
        var path = Path.Combine(targetFolder, "settings.json");
        try
        {
            if (File.Exists(path))
            {
                var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Options) ?? new AppSettings();
                settings.StorageFolder = targetFolder;
                settings.Author ??= string.Empty;
                settings.Company ??= string.Empty;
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
