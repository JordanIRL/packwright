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

    public List<string> RecentProjects { get; set; } = [];

    public List<string> RecentLogs { get; set; } = [];

    /// <summary>Folders scanned for package projects on the Apps board.</summary>
    public List<string> PackageFolders { get; set; } = [];

    /// <summary>Shows every setting instead of the essentials.</summary>
    public bool ShowAdvanced { get; set; }

    [JsonIgnore]
    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packwright");

    [JsonIgnore]
    public static string FilePath => Path.Combine(Folder, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Options) ?? new AppSettings();
            }
        }
        catch (Exception)
        {
            // A damaged settings file falls back to defaults.
        }

        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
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

    public void AddRecentLog(string path)
    {
        RecentLogs.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        RecentLogs.Insert(0, path);
        if (RecentLogs.Count > 8)
        {
            RecentLogs.RemoveRange(8, RecentLogs.Count - 8);
        }

        Save();
    }
}
