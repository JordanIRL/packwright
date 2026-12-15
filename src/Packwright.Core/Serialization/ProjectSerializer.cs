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

        // Earlier projects omitted the user-only scope. Keep it when removal was already enabled.
        if (json.Contains("\"buildRemovalRemediation\"", StringComparison.Ordinal))
        {
            var root = JsonSerializer.Deserialize<JsonElement>(json, Options);
            if (root.TryGetProperty("intune", out var intune) && intune.ValueKind == JsonValueKind.Object
                && intune.TryGetProperty("buildRemovalRemediation", out var enabled) && enabled.ValueKind == JsonValueKind.True
                && !intune.TryGetProperty("removalScope", out _))
            {
                project.Intune.RemovalScope = RemovalScope.InstalledByUsers;
            }
        }

        // Older projects cached uncertain option guesses. Keep the actual step arguments intact.
        foreach (var file in project.Files)
        {
            file.Analysis?.Options?.Options.RemoveAll(o => o.IsUnconfirmedCodeOption);
        }

        // Early Sandbox suggestions prefixed a complete uninstall path a second time.
        // Only repair that specific shape, retaining the user's value and comparison.
        const string prefix = @"HKEY_LOCAL_MACHINE\" + RegistryTarget.Uninstall;
        foreach (var rule in project.Detection.Rules.Where(r => r.Kind == DetectionKind.Registry && r.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            var observed = RegistryTarget.Parse(rule.Path[prefix.Length..]);
            if ((observed.IsMachine || observed.IsUser) && observed.ItemPath.StartsWith(RegistryTarget.Uninstall, StringComparison.OrdinalIgnoreCase))
            {
                rule.Path = observed.Path;
                rule.Check32BitOn64System = observed.Is32Bit;
            }
        }

        // Packages are for 64-bit Windows only. A rule saved with the 32-bit setting names the 32-bit location instead.
        foreach (var rule in project.Detection.Rules)
        {
            DetectionRules.Use64BitPaths(rule);
        }

        return project;
    }

    public static PackageProject Load(string path)
    {
        var project = Deserialize(File.ReadAllText(path));
        project.FilePath = Path.GetFullPath(path);
        return project;
    }

    /// <summary>Take an independent copy while retaining the base for relative paths.</summary>
    public static PackageProject Snapshot(PackageProject project)
    {
        var copy = Deserialize(Serialize(project));
        copy.FilePath = project.FilePath;
        return copy;
    }

    /// <summary>Saves the project. Files inside the project folder are stored with relative paths.</summary>
    public static void Save(PackageProject project, string path)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);

        // Resolve against the old project directory. Keep the live objects (including the
        // paths bound to the UI) untouched until the new file is safely in place.
        string Rebase(string source) => MakeRelative(dir, project.ResolvePath(source));
        var saved = Snapshot(project);
        foreach (var file in saved.Files)
        {
            file.SourcePath = Rebase(file.SourcePath);
        }

        saved.Intune.IconPath = Rebase(saved.Intune.IconPath);
        saved.Toolkit.LogoPath = Rebase(saved.Toolkit.LogoPath);
        saved.Toolkit.LogoDarkPath = Rebase(saved.Toolkit.LogoDarkPath);
        saved.Toolkit.BannerPath = Rebase(saved.Toolkit.BannerPath);

        var tmp = Path.Combine(dir, Path.GetRandomFileName());
        var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write);
        try
        {
            using (stream)
            {
                JsonSerializer.Serialize(stream, saved, Options);
            }

            File.Move(tmp, full, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(tmp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Keep the original save error if the temporary file is locked.
            }

            throw;
        }

        project.FilePath = full;
        for (var i = 0; i < project.Files.Count; i++)
        {
            project.Files[i].SourcePath = saved.Files[i].SourcePath;
        }

        project.Intune.IconPath = saved.Intune.IconPath;
        project.Toolkit.LogoPath = saved.Toolkit.LogoPath;
        project.Toolkit.LogoDarkPath = saved.Toolkit.LogoDarkPath;
        project.Toolkit.BannerPath = saved.Toolkit.BannerPath;
    }

    public static string MakeRelative(string baseDir, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
        {
            return path;
        }

        var relative = Path.GetRelativePath(baseDir, path);
        return relative is "." or ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || Path.IsPathRooted(relative) ? path : relative;
    }
}
