using System.Text.RegularExpressions;

namespace Packwright.Core.Packaging;

/// <summary>A PSAppDeployToolkit.* extension module folder stored centrally or attached to a project.</summary>
public sealed record ExtensionInfo(string Name, string Path, string Description);

/// <summary>
/// Manages shared PSAppDeployToolkit.* extension modules stored under LocalAppData\Packwright\Extensions.
/// </summary>
public sealed partial class ExtensionLibrary
{
    [GeneratedRegex(@"^PSAppDeployToolkit\..+$", RegexOptions.IgnoreCase)]
    private static partial Regex ExtensionNamePattern();

    public ExtensionLibrary(string? root = null)
    {
        Root = root ?? DefaultRoot;
        Directory.CreateDirectory(Root);
    }

    public static string DefaultRoot => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create),
        "Packwright",
        "Extensions");

    public string Root { get; }

    public static bool IsValidExtensionFolderName(string name) =>
        !string.IsNullOrWhiteSpace(name) && ExtensionNamePattern().IsMatch(name.Trim());

    public static bool IsValidName(string name) => IsValidExtensionFolderName(name);

    public static string? ValidateFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            return "The extension folder wasn't found.";
        }

        var trimmed = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(folder));
        var name = System.IO.Path.GetFileName(trimmed);
        if (!IsValidExtensionFolderName(name))
        {
            return "Extension folders must be named PSAppDeployToolkit.<Name>.";
        }

        var hasModule = File.Exists(System.IO.Path.Combine(trimmed, name + ".psd1"))
            || File.Exists(System.IO.Path.Combine(trimmed, name + ".psm1"))
            || Directory.EnumerateFiles(trimmed, "*.ps*1").Any();
        return hasModule ? null : "The folder must contain a .psd1 or .psm1 PowerShell module file.";
    }

    public static string? ResolvePath(string nameOrPath, string? projectDirectory = null, string? libraryRoot = null)
    {
        var trimmed = (nameOrPath ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        var root = string.IsNullOrWhiteSpace(libraryRoot) ? DefaultRoot : libraryRoot;
        if (!trimmed.Contains('\\') && !trimmed.Contains('/'))
        {
            var central = System.IO.Path.Combine(root, trimmed);
            if (Directory.Exists(central))
            {
                return central;
            }
        }

        var candidate = !System.IO.Path.IsPathRooted(trimmed) && !string.IsNullOrWhiteSpace(projectDirectory)
            ? System.IO.Path.Combine(projectDirectory, trimmed)
            : trimmed;
        return Directory.Exists(candidate) ? System.IO.Path.GetFullPath(candidate) : null;
    }

    public static ExtensionInfo? Inspect(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            return null;
        }

        var trimmed = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(folder));
        var name = System.IO.Path.GetFileName(trimmed);
        if (!IsValidExtensionFolderName(name))
        {
            return null;
        }

        var hasModule = File.Exists(System.IO.Path.Combine(trimmed, name + ".psd1"))
            || File.Exists(System.IO.Path.Combine(trimmed, name + ".psm1"))
            || Directory.EnumerateFiles(trimmed, "*.ps*1").Any();
        if (!hasModule)
        {
            return null;
        }

        var description = string.Empty;
        var psd1 = System.IO.Path.Combine(trimmed, name + ".psd1");
        if (File.Exists(psd1))
        {
            try
            {
                var data = Import.Psd1Reader.Read(File.ReadAllText(psd1));
                description = Import.Psd1Reader.GetString(data, "Description") ?? string.Empty;
            }
            catch
            {
                // Keep empty description when manifest can't be read.
            }
        }

        return new ExtensionInfo(name, trimmed, description);
    }

    public IReadOnlyList<ExtensionInfo> List()
    {
        if (!Directory.Exists(Root))
        {
            return [];
        }

        return Directory.EnumerateDirectories(Root)
            .Select(Inspect)
            .Where(info => info is not null)
            .Cast<ExtensionInfo>()
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public ExtensionInfo ImportFolder(string sourceFolder)
    {
        var info = Inspect(sourceFolder)
            ?? throw new InvalidOperationException("Choose a folder named PSAppDeployToolkit.<Name> containing a .psd1 or .psm1 module file.");

        var destination = System.IO.Path.Combine(Root, info.Name);
        if (Directory.Exists(destination))
        {
            Directory.Delete(destination, recursive: true);
        }

        ToolkitLibrary.CopyDirectory(info.Path, destination);
        return Inspect(destination)!;
    }

    public void Remove(string name)
    {
        var path = System.IO.Path.Combine(Root, name);
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    /// <summary>Resolves either a central extension name (e.g. PSAppDeployToolkit.Custom) or a folder path.</summary>
    public string? Resolve(string nameOrPath, Func<string, string>? resolveProjectPath = null)
    {
        var trimmed = (nameOrPath ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        if (!trimmed.Contains('\\') && !trimmed.Contains('/'))
        {
            var central = System.IO.Path.Combine(Root, trimmed);
            if (Directory.Exists(central))
            {
                return central;
            }
        }

        var resolved = resolveProjectPath is not null ? resolveProjectPath(trimmed) : trimmed;
        return Directory.Exists(resolved) ? System.IO.Path.GetFullPath(resolved) : null;
    }
}
