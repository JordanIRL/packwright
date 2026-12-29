using System.Text.RegularExpressions;
using Packwright.Core.Generation;
using Packwright.Core.Models;

namespace Packwright.Core.Packaging;

/// <summary>Files that are signed together, because the same people or devices run them.</summary>
public enum SigningGroup
{
    DeploymentScript,
    Extensions,
    SettingsFiles,
    DetectionScript,
    Remediation,
    PublishScripts,
}

/// <summary>One file to sign.</summary>
/// <param name="Path">Relative to the output folder, or to the folder a remediation is exported to.</param>
public sealed record SigningFile(SigningGroup Group, string Path)
{
    /// <summary>Intune takes these scripts as they are and limits their size.</summary>
    public bool HasIntuneLimit => Group is SigningGroup.DetectionScript or SigningGroup.Remediation;
}

/// <summary>
/// Works out exactly which files a build or export signs. Only files Packwright writes are here, and extension modules
/// that have no signature. Installers, support files and the toolkit's own module are never signed.
/// </summary>
public static partial class SigningPlan
{
    private const string Package = "Package";
    private const string Intune = "Intune";

    private static readonly string[] ScriptExtensions = [".ps1", ".psm1", ".psd1", ".ps1xml"];

    // The same test as the deployment script uses to find modules to load.
    [GeneratedRegex(@"PSAppDeployToolkit\..+$", RegexOptions.IgnoreCase)]
    private static partial Regex ExtensionFolder();

    public static bool Includes(PackageProject project, SigningGroup group) => project.Signing.Enabled && group switch
    {
        SigningGroup.DeploymentScript => !project.RemediationOnly,
        SigningGroup.Extensions => !project.RemediationOnly && project.Signing.Extensions,
        SigningGroup.SettingsFiles => !project.RemediationOnly && project.Signing.SettingsFiles,
        SigningGroup.DetectionScript => !project.RemediationOnly && project.Signing.DetectionScript,
        SigningGroup.Remediation => project.RemediationOnly || project.Signing.Remediation,
        SigningGroup.PublishScripts => project.Signing.PublishScripts,
        _ => false,
    };

    /// <summary>The files to sign in a prepared build, whose folders are laid out as in the output folder.</summary>
    internal static IReadOnlyList<SigningFile> InBuild(PackageProject project, string root)
    {
        var package = Path.Combine(root, Package);
        return [.. All(package, ExtensionFolders(package), _ => false, File.Exists(Path.Combine(root, Intune, DetectionTestGenerator.DetectionScriptFileName)))
            .Where(f => Includes(project, f.Group))];
    }

    /// <summary>The files to sign in the folder of an exported remediation.</summary>
    internal static IReadOnlyList<SigningFile> InExport(PackageProject project) =>
        [.. Remediation(string.Empty).Where(f => Includes(project, f.Group))];

    /// <summary>
    /// The files the next build could sign, by group, whether or not the group is chosen. Without a toolkit or for a
    /// remediation on its own, the list has only what's certain.
    /// </summary>
    public static IReadOnlyList<SigningFile> Expected(PackageProject project, string? toolkitPath, string? extensionLibraryRoot = null)
    {
        if (project.RemediationOnly)
        {
            return [.. Remediation(string.Empty)];
        }

        var folders = ExtensionFolders(toolkitPath);
        foreach (var entry in project.Toolkit.Extensions.Where(e => !string.IsNullOrWhiteSpace(e)))
        {
            if (ExtensionLibrary.ResolvePath(entry, project.ProjectDirectory, extensionLibraryRoot) is { } folder)
            {
                var trimmedFolder = Path.TrimEndingDirectorySeparator(folder);
                folders[Path.GetFileName(trimmedFolder)] = trimmedFolder;
            }
        }

        // Editing a settings file drops the signature it came with. The other languages only change when a patch matches a key in the file.
        bool LosesSignature(string file)
        {
            if (toolkitPath is null)
            {
                return true;
            }

            var relative = Path.GetRelativePath(toolkitPath, file);
            var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (segments.Length < 3 || !string.Equals(segments[0], "Strings", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var text = File.ReadAllText(file);
            return Psd1Patcher.HasMatchingPatch(text, Psd1Patcher.LocalizedStringsPatches(text, project));
        }

        return [.. All(toolkitPath, folders, LosesSignature, DetectionScriptGenerator.ForProject(project) is not null)];
    }

    private static IEnumerable<SigningFile> All(string? template, SortedDictionary<string, string> extensions, Func<string, bool> losesSignature, bool hasDetectionScript)
    {
        yield return new(SigningGroup.DeploymentScript, Path.Combine(Package, IntuneArtifacts.ScriptFile));

        foreach (var (name, folder) in extensions)
        {
            foreach (var file in Files(folder).Where(f => ScriptExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase) && !IsSigned(f)))
            {
                yield return new(SigningGroup.Extensions, Path.Combine(Package, name, Path.GetRelativePath(folder, file)));
            }
        }

        if (template is not null)
        {
            var settings = Files(Path.Combine(template, "Config")).Concat(Files(Path.Combine(template, "Strings")));
            foreach (var file in settings.Where(f => string.Equals(Path.GetExtension(f), ".psd1", StringComparison.OrdinalIgnoreCase) && (!IsSigned(f) || losesSignature(f))))
            {
                yield return new(SigningGroup.SettingsFiles, Path.Combine(Package, Path.GetRelativePath(template, file)));
            }
        }

        if (hasDetectionScript)
        {
            yield return new(SigningGroup.DetectionScript, Path.Combine(Intune, DetectionTestGenerator.DetectionScriptFileName));
        }

        yield return new(SigningGroup.PublishScripts, Path.Combine(Intune, IntunePublisher.ScriptName));
        foreach (var file in Remediation(RemovalRemediation.FolderName))
        {
            yield return file;
        }
    }

    private static IEnumerable<SigningFile> Remediation(string folder) =>
    [
        new(SigningGroup.Remediation, Path.Combine(folder, RemovalRemediation.DetectionFile)),
        new(SigningGroup.Remediation, Path.Combine(folder, RemovalRemediation.RemediationFile)),
        new(SigningGroup.PublishScripts, Path.Combine(folder, RemovalRemediation.PublishFile)),
    ];

    private static SortedDictionary<string, string> ExtensionFolders(string? template)
    {
        var folders = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (template is not null && Directory.Exists(template))
        {
            foreach (var folder in Directory.GetDirectories(template).Where(d => ExtensionFolder().IsMatch(Path.GetFileName(d))))
            {
                folders[Path.GetFileName(folder)] = folder;
            }
        }

        return folders;
    }

    /// <summary>Every file under a folder, leaving out linked folders as copying a toolkit does.</summary>
    private static IEnumerable<string> Files(string folder) => !Directory.Exists(folder) ? [] :
        Directory.GetFiles(folder).Order(StringComparer.OrdinalIgnoreCase)
            .Concat(new DirectoryInfo(folder).GetDirectories()
                .Where(d => (d.Attributes & FileAttributes.ReparsePoint) == 0)
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .SelectMany(d => Files(d.FullName)));

    private static bool IsSigned(string file) => ScriptSigning.HasSignature(File.ReadAllText(file));
}