using System.Management.Automation.Language;
using System.Text.RegularExpressions;
using Packwright.Core.Validation;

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

    public static bool IsValidExtensionFolderName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var trimmed = name.Trim();
        return ExtensionNamePattern().IsMatch(trimmed)
            && !trimmed.EndsWith('.')
            && trimmed.IndexOfAny(['\\', '/', ':']) < 0
            && trimmed.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) < 0
            && !trimmed.Contains("..", StringComparison.Ordinal);
    }

    public static bool IsValidName(string name) => IsValidExtensionFolderName(name);

    private static bool HasMatchingModuleFile(string folder, string name) =>
        File.Exists(System.IO.Path.Combine(folder, name + ".psd1"))
        || File.Exists(System.IO.Path.Combine(folder, name + ".psm1"));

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

        return HasMatchingModuleFile(trimmed, name)
            ? null
            : $"The folder must contain {name}.psd1 or {name}.psm1.";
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
                return System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(central));
            }
        }

        var candidate = !System.IO.Path.IsPathRooted(trimmed) && !string.IsNullOrWhiteSpace(projectDirectory)
            ? System.IO.Path.Combine(projectDirectory, trimmed)
            : trimmed;
        return Directory.Exists(candidate) ? System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(candidate)) : null;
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

        if (!HasMatchingModuleFile(trimmed, name))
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

    /// <summary>
    /// Reads function names exported by a PSADT extension module folder without executing PowerShell.
    /// </summary>
    public static HashSet<string> GetExportedFunctions(string folder)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            return names;
        }

        var trimmed = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(folder));
        var name = System.IO.Path.GetFileName(trimmed);
        var scanScripts = true;
        var psd1 = System.IO.Path.Combine(trimmed, name + ".psd1");
        if (File.Exists(psd1))
        {
            try
            {
                var data = Import.Psd1Reader.Read(File.ReadAllText(psd1));
                if (data.TryGetValue("FunctionsToExport", out var rawExport))
                {
                    var exported = rawExport switch
                    {
                        string s => [s],
                        object?[] arr => arr.OfType<string>().ToArray(),
                        _ => [],
                    };
                    var hasWildcard = exported.Any(e => e.Contains('*') || e.Contains('?'));
                    if (!hasWildcard)
                    {
                        foreach (var fn in exported.Where(e => !string.IsNullOrWhiteSpace(e)))
                        {
                            names.Add(fn.Trim());
                        }

                        scanScripts = false;
                    }
                }
            }
            catch
            {
                // Fall back to scanning module scripts if manifest parsing fails.
            }
        }

        if (scanScripts)
        {
            CollectScriptFunctions(new DirectoryInfo(trimmed), names);
        }

        return names;
    }

    /// <summary>The commands of the extensions a project lists. Extensions that aren't there or can't be read add none.</summary>
    public static HashSet<string> ReadCommands(IEnumerable<string> extensions, string? projectDirectory, string? libraryRoot)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in extensions.Where(e => !string.IsNullOrWhiteSpace(e)))
        {
            try
            {
                if (ResolvePath(entry, projectDirectory, libraryRoot) is { } folder && ValidateFolder(folder) is null)
                {
                    names.UnionWith(GetExportedFunctions(folder));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Its commands may then be pointed out as unknown.
            }
        }

        return names;
    }

    private static void CollectScriptFunctions(DirectoryInfo directory, HashSet<string> names)
    {
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            if (entry is DirectoryInfo subDir)
            {
                if ((subDir.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                CollectScriptFunctions(subDir, names);
            }
            else if (entry is FileInfo file && (file.Extension.Equals(".psm1", StringComparison.OrdinalIgnoreCase)
                || file.Extension.Equals(".ps1", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    var ast = ScriptSyntax.Parse(File.ReadAllText(file.FullName)).Tree;
                    foreach (var fn in ast.FindAll(a => a is FunctionDefinitionAst, searchNestedScriptBlocks: true).Cast<FunctionDefinitionAst>())
                    {
                        if (!string.IsNullOrWhiteSpace(fn.Name))
                        {
                            names.Add(fn.Name);
                        }
                    }
                }
                catch
                {
                    // Skip unreadable script files.
                }
            }
        }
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
            ?? throw new InvalidOperationException("Choose a folder named PSAppDeployToolkit.<Name> containing <Name>.psd1 or <Name>.psm1.");

        var destination = System.IO.Path.Combine(Root, info.Name);
        if (!IsChildOfRoot(destination))
        {
            throw new InvalidDataException($"'{info.Name}' isn't a valid extension folder name.");
        }

        var fullSource = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(info.Path));
        var fullDestination = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(destination));
        if (string.Equals(fullSource, fullDestination, StringComparison.OrdinalIgnoreCase))
        {
            return info;
        }

        var relative = System.IO.Path.GetRelativePath(fullSource, fullDestination);
        if (!System.IO.Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The extension source folder contains the extension library destination.");
        }

        Directory.CreateDirectory(Root);
        var staged = System.IO.Path.Combine(Root, ".packwright-import-" + Guid.NewGuid().ToString("N"));
        string? backup = null;
        try
        {
            ToolkitLibrary.CopyDirectory(fullSource, staged);
            if (Directory.Exists(fullDestination))
            {
                backup = System.IO.Path.Combine(Root, ".packwright-backup-" + Guid.NewGuid().ToString("N"));
                Directory.Move(fullDestination, backup);
            }

            Directory.Move(staged, fullDestination);
            if (backup is not null)
            {
                TryDeleteDirectory(backup);
            }

            return Inspect(fullDestination)!;
        }
        catch
        {
            if (backup is not null && !Directory.Exists(fullDestination) && Directory.Exists(backup))
            {
                try
                {
                    Directory.Move(backup, fullDestination);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            TryDeleteDirectory(staged);
            throw;
        }
    }

    public void Remove(string name)
    {
        if (!IsValidExtensionFolderName(name))
        {
            throw new ArgumentException($"'{name}' isn't a valid PSADT extension name.", nameof(name));
        }

        var path = System.IO.Path.Combine(Root, name.Trim());
        if (!IsChildOfRoot(path))
        {
            throw new ArgumentException($"'{name}' resolves outside the extension library.", nameof(name));
        }

        if (Directory.Exists(path))
        {
            FileTree.Delete(path);
        }
    }

    private bool IsChildOfRoot(string path)
    {
        var root = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(Root)) + System.IO.Path.DirectorySeparatorChar;
        var full = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && full.Length > root.Length;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                FileTree.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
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
                return System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(central));
            }
        }

        var resolved = resolveProjectPath is not null ? resolveProjectPath(trimmed) : trimmed;
        return Directory.Exists(resolved) ? System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(resolved)) : null;
    }
}
