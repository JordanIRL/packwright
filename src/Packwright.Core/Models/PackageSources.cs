using System.Security.Cryptography;
using System.Text;
using Packwright.Core.Packaging;

namespace Packwright.Core.Models;

/// <summary>One input copied to a package: a path, or content the project holds itself. Neither is an unused branding slot.</summary>
public readonly record struct PackageSource(string? Path, bool IsDirectory = false, bool Optional = false, byte[]? Content = null);

public static class PackageSources
{
    /// <summary>Capture paths on the caller's thread before reading files in the background.</summary>
    public static PackageSource[] Capture(
        PackageProject project,
        string? defaultLogoPath = null,
        string? defaultDarkLogoPath = null,
        string? defaultTaskbarIconPath = null,
        string? extensionLibraryRoot = null)
    {
        PackageSource Image(string? path, bool projectRelative, Func<string?, bool>? validator = null) =>
            new(string.IsNullOrWhiteSpace(path) || (validator is not null && !validator(path))
                ? null
                : (projectRelative ? project.ResolvePath(path) : path.Trim()), Optional: true);

        var hasOwnLightIcon = project.App.HasIcon;
        var hasOwnDarkIcon = !string.IsNullOrWhiteSpace(project.App.DarkIconPath);
        var hasOwnTaskbarIcon = !string.IsNullOrWhiteSpace(project.App.TaskbarIconPath);
        var effectiveIcon = hasOwnLightIcon ? project.App.IconPath : (defaultLogoPath ?? string.Empty);
        var effectiveDarkIcon = hasOwnDarkIcon
            ? project.App.DarkIconPath
            : (!hasOwnLightIcon ? (defaultDarkLogoPath ?? string.Empty) : string.Empty);
        var effectiveTaskbarIcon = hasOwnTaskbarIcon
            ? project.App.TaskbarIconPath
            : (defaultTaskbarIconPath ?? string.Empty);

        var extensions = project.Toolkit.Extensions
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => new PackageSource(ExtensionLibrary.ResolvePath(e, project.ProjectDirectory, extensionLibraryRoot), IsDirectory: true));

        return [
            .. project.Files.Select(f => new PackageSource(project.ResolvePath(f.SourcePath), f.IsDirectory)),
            project.App.UsesInstallerIcon ? new(null, Content: project.App.InstallerIcon) : Image(effectiveIcon, hasOwnLightIcon, AppIcon.IsSupportedPath),
            Image(effectiveDarkIcon, hasOwnDarkIcon, AppIcon.IsSupportedPath),
            Image(project.Toolkit.BannerPath, projectRelative: true),
            Image(effectiveTaskbarIcon, hasOwnTaskbarIcon, AppIcon.IsSupportedTaskbarIconPath),
            .. extensions,
        ];
    }

    /// <summary>
    /// Hash inputs in package order. Only names inside a directory matter here, so the hash of
    /// staged copies can be compared with the originals even when a branding image was renamed.
    /// </summary>
    public static string Compute(IEnumerable<PackageSource> sources, CancellationToken ct = default, bool metadataOnly = false)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = metadataOnly ? [] : new byte[128 * 1024];

        void Append(string value) => hash.AppendData(Encoding.UTF8.GetBytes(value + "\0"));

        void AddFile(string path)
        {
            if (metadataOnly)
            {
                var info = new FileInfo(path);
                Append($"{info.Length}/{info.LastWriteTimeUtc.Ticks}");
                return;
            }

            using var input = File.OpenRead(path);
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int count;
            while ((count = input.Read(buffer)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                digest.AppendData(buffer, 0, count);
            }

            hash.AppendData(digest.GetHashAndReset());
        }

        void AddDirectory(string path)
        {
            foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                if (entry is DirectoryInfo subDir)
                {
                    if ((subDir.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    Append("dir/" + subDir.Name);
                    AddDirectory(subDir.FullName);
                }
                else
                {
                    Append("file/" + entry.Name);
                    AddFile(entry.FullName);
                }
            }

            Append("end");
        }

        foreach (var source in sources)
        {
            ct.ThrowIfCancellationRequested();
            if (source.Content is { } content)
            {
                // The same as for a file with this content, so it matches the copy in the package.
                Append("file");
                hash.AppendData(SHA256.HashData(content));
            }
            else if (source.Path is null || (source.Optional && !(source.IsDirectory ? Directory.Exists(source.Path) : File.Exists(source.Path))))
            {
                Append("none");
            }
            else if (source.IsDirectory)
            {
                Append("dir");
                AddDirectory(source.Path);
            }
            else
            {
                Append("file");
                AddFile(source.Path);
            }
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>A missing or locked source must never make the last build appear current.</summary>
    public static string TryCompute(PackageSource[] sources, bool metadataOnly = false, CancellationToken ct = default)
    {
        try
        {
            return Compute(sources, ct, metadataOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return string.Empty;
        }
    }
}
