using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.Core;

/// <summary>A project's source file or folder, and the full path it had when it was looked at.</summary>
public sealed record SourceLocation(PackageFile File, string Path);

/// <summary>Finds the other sources of a project that moved together with one somebody located.</summary>
public static class SourceRelocation
{
    /// <summary>Where the project's sources are now. Take it before the search, which can run while the project is edited.</summary>
    public static IReadOnlyList<SourceLocation> Capture(PackageProject project) =>
        project.Files.Select(f => new SourceLocation(f, project.ResolvePath(f.SourcePath))).ToList();

    /// <summary>
    /// The missing sources that are where they'd be if they moved together with <paramref name="located"/>. A source that
    /// is still there, or a file with other installer details than the original, is never included.
    /// </summary>
    public static IReadOnlyList<SourceLocation> FindMoved(IReadOnlyList<SourceLocation> sources, PackageFile located, string newPath)
    {
        if (sources.FirstOrDefault(s => s.File == located) is not { } origin
            || !Path.IsPathFullyQualified(origin.Path) || !Path.IsPathFullyQualified(newPath))
        {
            return [];
        }

        var (oldRoot, newRoot) = Roots(origin.Path, newPath);
        if (Same(oldRoot, newRoot))
        {
            return [];
        }

        var moved = new List<SourceLocation>();
        foreach (var source in sources)
        {
            if (source.File != located && Below(oldRoot, source.Path) is { } relative
                && !source.File.ExistsAt(source.Path)
                && Path.Combine(newRoot, relative) is var candidate && IsOriginal(source.File, candidate))
            {
                moved.Add(source with { Path = candidate });
            }
        }

        return moved;
    }

    private static bool IsOriginal(PackageFile file, string path)
    {
        try
        {
            return ProjectValidator.CheckRelocation(file, path) is null;
        }
        catch (Exception)
        {
            // Whatever is wrong with it, it stays missing, and locating it by hand says why.
            return false;
        }
    }

    /// <summary>What's left of both paths without the folders and name they share at the end.</summary>
    private static (string Old, string New) Roots(string oldPath, string newPath)
    {
        var (before, after) = (Trimmed(oldPath), Trimmed(newPath));
        while (Path.GetDirectoryName(before) is { Length: > 0 } beforeParent && Path.GetDirectoryName(after) is { Length: > 0 } afterParent
            && Same(Path.GetFileName(before), Path.GetFileName(after)))
        {
            (before, after) = (beforeParent, afterParent);
        }

        return (before, after);
    }

    private static string? Below(string root, string path)
    {
        if (!Path.IsPathFullyQualified(path))
        {
            return null;
        }

        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        var full = Trimmed(path);
        return full.Length > prefix.Length && full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? full[prefix.Length..] : null;
    }

    private static string Trimmed(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
