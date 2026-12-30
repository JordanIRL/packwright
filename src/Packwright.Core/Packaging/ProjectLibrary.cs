using System.Text.Json;
using Packwright.Core.Models;
using Packwright.Core.Serialization;

namespace Packwright.Core.Packaging;

/// <summary>What a saved project's own record says about it, to list it among others.</summary>
/// <param name="Path">The full path of the project file.</param>
/// <param name="Modified">When the file was last written, in UTC.</param>
/// <param name="Size">The file's size in bytes. With <paramref name="Modified"/>, it tells whether the file has to be read again.</param>
public sealed record ProjectEntry(string Path, DateTime Modified, long Size)
{
    /// <summary>The app's name, or the file's when the project has none.</summary>
    public string Name { get; init; } = System.IO.Path.GetFileNameWithoutExtension(Path);

    public string Version { get; init; } = string.Empty;

    public string Publisher { get; init; } = string.Empty;

    /// <summary>True for a project that only makes a removal remediation, which has no build or test of its own.</summary>
    public bool RemediationOnly { get; init; }

    public DateTimeOffset? LastBuilt { get; init; }

    /// <summary>When the latest build was last tested. Null when it hasn't been, even if an earlier build was.</summary>
    public DateTimeOffset? LastTested { get; init; }

    public bool TestFailed { get; init; }

    /// <summary>When the project last published something, from whichever build.</summary>
    public DateTimeOffset? LastPublished { get; init; }

    /// <summary>True when what was published is the latest build, or the remediation for the scope the project has now.</summary>
    public bool IsPublished { get; init; }

    /// <summary>Why the file couldn't be read, in plain words. Empty when it could.</summary>
    public string Problem { get; init; } = string.Empty;

    public bool IsReadable => Problem.Length == 0;

    /// <summary>True when the latest build passed its test.</summary>
    public bool IsTested => LastTested is not null && !TestFailed;
}

/// <summary>The projects found in a folder, or why it couldn't be read.</summary>
public sealed record ProjectFolder(IReadOnlyList<ProjectEntry> Entries, string Problem = "");

/// <summary>Lists saved projects without opening them. It never writes to them, and doesn't get in the way of anyone who does.</summary>
public static class ProjectLibrary
{
    private const int ReadsAtOnce = 8;

    /// <summary>Reads the projects directly inside <paramref name="folder"/>. A file that can't be read is listed with the reason.</summary>
    /// <param name="known">Entries from last time. Those whose file hasn't changed aren't read again.</param>
    public static ProjectFolder List(string folder, IEnumerable<ProjectEntry>? known = null, CancellationToken ct = default)
    {
        try
        {
            if (!Path.IsPathFullyQualified(folder))
            {
                return new ProjectFolder([], "Enter the full path of the Projects folder in Settings.");
            }

            var directory = new DirectoryInfo(folder);
            if (!directory.Exists)
            {
                // The folder is made with the first project. A missing drive or share is another matter.
                return new ProjectFolder([], Directory.Exists(directory.Root.FullName) ? string.Empty
                    : $"Packwright can't reach {directory.Root.FullName}. Check that it's connected, then refresh.");
            }

            var earlier = ByPath(known);
            var options = new EnumerationOptions { IgnoreInaccessible = false };
            return new ProjectFolder(directory.EnumerateFiles("*" + ProjectSerializer.Extension, options).ToList()
                .AsParallel().WithDegreeOfParallelism(ReadsAtOnce).WithCancellation(ct)
                .Select(file => Read(file, earlier)).OfType<ProjectEntry>().ToList());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return new ProjectFolder([], $"Couldn't read the Projects folder: {ex.Message}");
        }
    }

    /// <summary>Reads projects by their paths, one after another. Those that aren't there any more are left out.</summary>
    public static IReadOnlyList<ProjectEntry> Read(IEnumerable<string> paths, IEnumerable<ProjectEntry>? known = null, CancellationToken ct = default)
    {
        var earlier = ByPath(known);
        var entries = new List<ProjectEntry>();
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (Read(new FileInfo(path), earlier) is { } entry)
                {
                    entries.Add(entry);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Not a path at all, so there's nothing to list.
            }
        }

        return entries;
    }

    /// <summary>The <paramref name="paths"/> that <see cref="List"/> doesn't find in <paramref name="folder"/>, each once.</summary>
    public static IReadOnlyList<string> Outside(string? folder, IEnumerable<string> paths)
    {
        var root = folder is null ? null : Normalize(folder);
        return paths.Select(Normalize).OfType<string>()
            .Where(p => root is null || !string.Equals(Path.GetDirectoryName(p), root, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(Path.GetExtension(p), ProjectSerializer.Extension, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string? Normalize(string path)
    {
        try
        {
            return Path.IsPathFullyQualified(path) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static Dictionary<string, ProjectEntry> ByPath(IEnumerable<ProjectEntry>? known) =>
        (known ?? []).DistinctBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(e => e.Path, StringComparer.OrdinalIgnoreCase);

    private static ProjectEntry? Read(FileInfo file, Dictionary<string, ProjectEntry> known)
    {
        ProjectEntry? entry = null;
        var text = string.Empty;
        try
        {
            if (!file.Exists)
            {
                return null;
            }

            entry = new ProjectEntry(file.FullName, file.LastWriteTimeUtc, file.Length);
            if (known.TryGetValue(entry.Path, out var same) && same.IsReadable && same.Modified == entry.Modified && same.Size == entry.Size)
            {
                return same;
            }

            // Someone else can save or move the project while it's read.
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            text = reader.ReadToEnd();
            return Describe(entry, ProjectSerializer.Deserialize(text));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (JsonException ex)
        {
            var where = ex.LineNumber is { } line ? $" at line {line + 1}" : string.Empty;
            return entry! with
            {
                Problem = ProjectSerializer.IsJson(text, out _) ? $"Packwright doesn't know the value{where}. A newer version may have saved it."
                    : $"The file is damaged or incomplete{where}.",
            };
        }
        catch (Exception ex)
        {
            // Any one file can hold something nobody thought of. The others are still worth listing.
            return (entry ?? new ProjectEntry(file.FullName, DateTime.MinValue, 0)) with { Problem = ex.Message };
        }
    }

    private static ProjectEntry Describe(ProjectEntry entry, PackageProject project)
    {
        var name = project.App.DefaultInstallTitle;
        entry = entry with
        {
            Name = name.Length > 0 ? name : entry.Name,
            Version = project.App.Version.Trim(),
            Publisher = project.App.Vendor.Trim(),
            RemediationOnly = project.RemediationOnly,
        };
        if (project.RemediationOnly)
        {
            var published = project.Publishing.PreviousRemediations(project.Intune.RemovalScope).FirstOrDefault();
            return entry with
            {
                LastPublished = (published ?? project.Publishing.Remediations.MaxBy(r => r.PublishedAt))?.PublishedAt,
                IsPublished = published is not null,
            };
        }

        // The same rules as the package's own pages: a test or an app in Intune counts for the build it was made from.
        var status = project.Status;
        var test = status.LastBuilt is not null && status.LastTest is { } t && t.BuildId == status.LastBuildId && t.Fingerprint.Length > 0
            && t.Fingerprint == status.LastBuildFingerprint && (t.Passed > 0 || t.Failed > 0) ? t : null;
        var current = status.LastBuildId is { } build ? project.Publishing.History.LastOrDefault(p => p.BuildId == build) : null;
        return entry with
        {
            LastBuilt = status.LastBuilt,
            LastTested = test?.Finished,
            TestFailed = test is { Failed: > 0 },
            LastPublished = (current ?? project.Publishing.History.MaxBy(p => p.PublishedAt))?.PublishedAt,
            IsPublished = current is not null,
        };
    }
}
