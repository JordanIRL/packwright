using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Packwright.Core.Generation;
using Packwright.Core.Models;

namespace Packwright.Core.Packaging;

public sealed class BuildOptions
{
    /// <summary>Template folder of the toolkit to package.</summary>
    public required string ToolkitPath { get; init; }

    /// <summary>Folder that receives Package, Intune and Sandbox sub-folders.</summary>
    public required string OutputPath { get; init; }

    public bool CreateIntuneWin { get; init; } = true;

    public bool CreateSandboxFiles { get; init; } = true;
}

public sealed class BuildResult
{
    public string PackagePath { get; set; } = string.Empty;
    public string IntunePath { get; set; } = string.Empty;
    public string? IntuneWinFile { get; set; }
    public string SandboxPath { get; set; } = string.Empty;
    public List<string> Log { get; } = [];
    public List<string> Warnings { get; } = [];
    public TimeSpan Duration { get; set; }
}

/// <summary>Builds the PSADT package folder, the .intunewin file and supporting files.</summary>
public static partial class PackageBuilder
{
    public static async Task<BuildResult> BuildAsync(PackageProject project, BuildOptions options, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var result = new BuildResult();
        void Report(string message)
        {
            result.Log.Add(message);
            progress?.Report(message);
        }

        var toolkit = ToolkitLibrary.Inspect(options.ToolkitPath)
            ?? throw new InvalidOperationException($"'{options.ToolkitPath}' isn't a PSAppDeployToolkit v4 template folder.");

        var output = Path.GetFullPath(options.OutputPath);
        var packageDir = Path.Combine(output, "Package");
        var intuneDir = Path.Combine(output, "Intune");
        var sandboxDir = Path.Combine(output, "Sandbox");
        result.PackagePath = packageDir;
        result.IntunePath = intuneDir;
        result.SandboxPath = sandboxDir;

        // The Package directory is replaced on every build. Never use it as a source
        // or recursively copy a source folder into itself.
        void CheckSource(string? source, bool directory = false)
        {
            if (!string.IsNullOrWhiteSpace(source)
                && (ContainsPath(packageDir, source) || (directory && ContainsPath(source, packageDir))))
            {
                throw new InvalidOperationException($"The package output overlaps {source}. Choose an output folder separate from your source files.");
            }
        }

        CheckSource(toolkit.Path, directory: true);
        CheckSource(project.FilePath);
        CheckSource(project.ResolvePath(project.Intune.IconPath));
        CheckSource(project.ResolvePath(project.Toolkit.LogoPath));
        CheckSource(project.ResolvePath(project.Toolkit.LogoDarkPath));
        CheckSource(project.ResolvePath(project.Toolkit.BannerPath));
        foreach (var file in project.Files)
        {
            ct.ThrowIfCancellationRequested();
            var source = project.ResolvePath(file.SourcePath);
            CheckSource(source, file.IsDirectory);
            if (!file.ExistsAt(source))
            {
                throw new FileNotFoundException($"Can't find {file.FileName} at {source}. Locate it on the Files page and build again.", source);
            }
        }

        ct.ThrowIfCancellationRequested();
        Report($"Using PSAppDeployToolkit {toolkit.Version} from {toolkit.Path}");
        if (Directory.Exists(packageDir))
        {
            Directory.Delete(packageDir, recursive: true);
        }

        ToolkitLibrary.CopyDirectory(toolkit.Path, packageDir);
        Report("Copied toolkit template");

        // Generated script.
        var version = toolkit.Version.Split('-')[0];
        var script = ScriptGenerator.Generate(project, new ScriptGeneratorOptions { ToolkitVersion = version });
        await File.WriteAllTextAsync(Path.Combine(packageDir, "Invoke-AppDeployToolkit.ps1"), script, new UTF8Encoding(true), ct).ConfigureAwait(false);
        Report("Wrote Invoke-AppDeployToolkit.ps1");

        // Package content.
        foreach (var file in project.Files)
        {
            ct.ThrowIfCancellationRequested();
            var source = project.ResolvePath(file.SourcePath);
            var folder = Path.Combine(packageDir, file.Folder.ToString());
            if (!string.IsNullOrWhiteSpace(file.SubFolder))
            {
                folder = Path.Combine(folder, file.SubFolder.Replace('\\', Path.DirectorySeparatorChar));
            }

            Directory.CreateDirectory(folder);
            if (file.IsDirectory)
            {
                ToolkitLibrary.CopyDirectory(source, Path.Combine(folder, Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar, '/'))));
                Report($"Copied folder {file.FileName} to {file.Folder}");
            }
            else
            {
                File.Copy(source, Path.Combine(folder, Path.GetFileName(source)), overwrite: true);
                Report($"Copied {file.FileName} to {file.Folder}");
            }
        }

        // Branding.
        var assetNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        CopyAsset(project, project.Toolkit.LogoPath, "Logo", packageDir, assetNames, result);
        CopyAsset(project, project.Toolkit.LogoDarkPath, "LogoDark", packageDir, assetNames, result);
        CopyAsset(project, project.Toolkit.BannerPath, "Banner", packageDir, assetNames, result);

        // Configuration and strings.
        var configFile = FindFile(packageDir, "Config", "config.psd1");
        var configPatches = Psd1Patcher.ConfigPatches(project.Toolkit, assetNames);
        if (configFile is not null && configPatches.Count > 0)
        {
            foreach (var missing in Psd1Patcher.PatchFile(configFile, configPatches))
            {
                result.Warnings.Add($"config.psd1 has no setting {missing}; it wasn't changed.");
            }

            Report($"Updated config.psd1 ({configPatches.Count} setting(s))");
        }

        var stringsFile = FindFile(packageDir, "Strings", "strings.psd1");
        var stringPatches = Psd1Patcher.StringsPatches(project.Experience);
        if (stringsFile is not null && stringPatches.Count > 0)
        {
            foreach (var missing in Psd1Patcher.PatchFile(stringsFile, stringPatches))
            {
                result.Warnings.Add($"strings.psd1 has no entry {missing}; it wasn't changed.");
            }

            Report("Updated strings.psd1");
        }

        // Intune files.
        Directory.CreateDirectory(intuneDir);
        var detectionScript = DetectionScriptGenerator.ForProject(project);
        string? detectionFile = null;
        if (detectionScript is not null)
        {
            detectionFile = "Detection.ps1";
            await File.WriteAllTextAsync(Path.Combine(intuneDir, detectionFile), detectionScript, new UTF8Encoding(true), ct).ConfigureAwait(false);
            Report("Wrote Intune detection script");
        }

        string? iconFile = null;
        var iconSource = !string.IsNullOrWhiteSpace(project.Intune.IconPath) ? project.ResolvePath(project.Intune.IconPath) : null;
        if (iconSource is not null && File.Exists(iconSource))
        {
            iconFile = "Icon" + Path.GetExtension(iconSource).ToLowerInvariant();
            File.Copy(iconSource, Path.Combine(intuneDir, iconFile), overwrite: true);
        }

        var intunewinName = SafeFileName($"{project.App.Vendor} {project.App.Name} {project.App.Version}".Trim()) is { Length: > 0 } safe
            ? safe.Replace(' ', '_') + ".intunewin"
            : "Invoke-AppDeployToolkit.intunewin";

        if (options.CreateIntuneWin)
        {
            Report("Creating .intunewin package...");
            var created = await CreateIntuneWinAsync(packageDir, intuneDir, IntuneArtifacts.DisplayName(project), ct).ConfigureAwait(false);
            var target = Path.Combine(intuneDir, intunewinName);
            if (!string.Equals(created, target, StringComparison.OrdinalIgnoreCase))
            {
                File.Move(created, target, overwrite: true);
            }

            result.IntuneWinFile = target;
            Report($"Created {intunewinName} ({new FileInfo(target).Length / 1024.0 / 1024.0:0.0} MB)");
        }

        await File.WriteAllTextAsync(Path.Combine(intuneDir, "Publish-IntuneApp.ps1"), IntuneArtifacts.PublishScript(project, intunewinName, detectionFile, iconFile), new UTF8Encoding(true), ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(intuneDir, "IntuneApp.json"), IntuneArtifacts.AppDefinitionJson(project, intunewinName, detectionFile), new UTF8Encoding(false), ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(intuneDir, "README.txt"), IntuneReadme(project, intunewinName, detectionFile), new UTF8Encoding(false), ct).ConfigureAwait(false);
        Report("Wrote Intune publish script and app definition");

        if (options.CreateSandboxFiles)
        {
            SandboxConfig.Write(project, packageDir, sandboxDir);
            Report("Wrote Windows Sandbox test files");
        }

        sw.Stop();
        result.Duration = sw.Elapsed;
        Report($"Build finished in {sw.Elapsed.TotalSeconds:0.0} s");
        return result;
    }

    private static bool ContainsPath(string folder, string path)
    {
        var relative = Path.GetRelativePath(folder, path);
        return !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    public static async Task<string> CreateIntuneWinAsync(string packageDir, string outputDir, string name, CancellationToken ct)
    {
        return await IntuneWinPacker.CreateAsync(packageDir, IntuneArtifacts.SetupFile, outputDir, name, ct).ConfigureAwait(false);
    }

    private static string IntuneReadme(PackageProject project, string intunewinName, string? detectionFile)
    {
        var sb = new StringBuilder();
        sb.AppendLine(IntuneArtifacts.DisplayName(project) + " " + project.App.Version);
        sb.AppendLine(new string('=', 60));
        sb.AppendLine();
        sb.AppendLine($"Package file:      {intunewinName}");
        sb.AppendLine($"Install command:   {IntuneArtifacts.InstallCommand(project)}");
        sb.AppendLine($"Uninstall command: {IntuneArtifacts.UninstallCommand(project)}");
        sb.AppendLine($"Install behavior:  {project.Intune.InstallExperience}");
        sb.AppendLine($"Restart behavior:  {project.Intune.RestartBehavior}");
        sb.AppendLine($"Max run time:      {project.Intune.MaxRuntimeMinutes} minutes");
        sb.AppendLine();
        sb.AppendLine("Return codes:");
        foreach (var rc in project.Intune.ReturnCodes)
        {
            sb.AppendLine($"  {rc.Code,-6} {rc.Type}{(string.IsNullOrWhiteSpace(rc.Note) ? string.Empty : "  (" + rc.Note + ")")}");
        }

        sb.AppendLine();
        sb.AppendLine("Detection:");
        foreach (var rule in project.Detection.Rules)
        {
            sb.AppendLine($"  {rule.Summary}");
        }

        if (detectionFile is not null)
        {
            sb.AppendLine($"  Script: {detectionFile}");
        }

        sb.AppendLine();
        sb.AppendLine($"Requirements: {project.Detection.Requirements.Architecture}, {project.Detection.Requirements.MinimumWindowsRelease} or later");
        sb.AppendLine();
        sb.AppendLine("Publish with: .\\Publish-IntuneApp.ps1 -TenantId <tenant> -ClientId <app registration id>");
        return sb.ToString();
    }

    private static void CopyAsset(PackageProject project, string path, string key, string packageDir, Dictionary<string, string> names, BuildResult result)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var source = project.ResolvePath(path);
        if (!File.Exists(source))
        {
            result.Warnings.Add($"Branding image {path} wasn't found.");
            return;
        }

        var assets = Path.Combine(packageDir, "Assets");
        Directory.CreateDirectory(assets);
        var name = $"{key}{Path.GetExtension(source).ToLowerInvariant()}";
        File.Copy(source, Path.Combine(assets, name), overwrite: true);
        names[key] = name;
    }

    private static string? FindFile(string root, string folder, string file)
    {
        var dir = Path.Combine(root, folder);
        if (!Directory.Exists(dir))
        {
            return null;
        }

        return Directory.EnumerateFiles(dir, "*.psd1").FirstOrDefault(f => string.Equals(Path.GetFileName(f), file, StringComparison.OrdinalIgnoreCase));
    }

    [GeneratedRegex(@"[^\w\-\. ]")]
    private static partial Regex UnsafeChars();

    public static string SafeFileName(string value) => UnsafeChars().Replace(value, string.Empty).Trim();
}
