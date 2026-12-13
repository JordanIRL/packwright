using System.Text.Json;
using System.Text.Json.Serialization;
using Packwright.Core.Models;

namespace Packwright.Core.Serialization;

/// <summary>Reads and writes .pwproj files (indented JSON).</summary>
public static class ProjectSerializer
{
    public const string Extension = ".pwproj";

    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        IgnoreReadOnlyProperties = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    public static string Serialize(PackageProject project) => JsonSerializer.Serialize(project, Options);

    public static PackageProject Deserialize(string json)
    {
        var project = JsonSerializer.Deserialize<PackageProject>(json, Options) ?? new PackageProject();
        if (project.SchemaVersion > PackageProject.CurrentSchemaVersion)
        {
            throw new NotSupportedException($"This project was saved by a newer version of Packwright (schema {project.SchemaVersion}).");
        }

        return project;
    }

    public static PackageProject Load(string path)
    {
        var project = Deserialize(File.ReadAllText(path));
        project.FilePath = Path.GetFullPath(path);
        return project;
    }

    /// <summary>Saves the project. Files inside the project folder are stored with relative paths.</summary>
    public static void Save(PackageProject project, string path)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);

        // Paths are resolved against the folder the project was in before, so saving to another folder keeps them
        // pointing at the same files.
        var sources = project.Files.Select(f => project.ResolvePath(f.SourcePath)).ToList();
        project.FilePath = full;
        for (var i = 0; i < project.Files.Count; i++)
        {
            project.Files[i].SourcePath = MakeRelative(dir, sources[i]);
        }

        var tmp = full + ".tmp";
        File.WriteAllText(tmp, Serialize(project));
        File.Move(tmp, full, overwrite: true);
    }

    public static string MakeRelative(string baseDir, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
        {
            return path;
        }

        var relative = Path.GetRelativePath(baseDir, path);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? path : relative;
    }
}
