using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Models;

namespace Packwright.Core.Packaging;

public sealed class BuildOptions
{
    /// <summary>Template folder of the toolkit to package.</summary>
    public required string ToolkitPath { get; init; }

    /// <summary>Folder that receives Package, Intune, Sandbox and Remediation sub-folders.</summary>
    public required string OutputPath { get; init; }

    /// <summary>Optional central PNG/JPG logo used when the project has no app-specific icon.</summary>
    public string? DefaultLogoPath { get; init; }
}

public sealed class BuildResult
{
    public Guid BuildId { get; } = Guid.NewGuid();
    public string SourceHash { get; internal set; } = string.Empty;
    public string Fingerprint { get; internal set; } = string.Empty;
    public string PackagePath { get; set; } = string.Empty;
    public string IntunePath { get; set; } = string.Empty;
    public string IntuneWinFile { get; set; } = string.Empty;
    public string SandboxPath { get; set; } = string.Empty;

    /// <summary>The removal remediation's folder.</summary>
    public string RemediationPath { get; set; } = string.Empty;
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
        result.PackagePath = Path.Combine(output, "Package");
        result.IntunePath = Path.Combine(output, "Intune");
        result.SandboxPath = Path.Combine(output, "Sandbox");
        result.RemediationPath = Path.Combine(output, RemovalRemediation.FolderName);

        // The Package directory is replaced on every build. Never use it as a source
        // or recursively copy a source folder into itself.
        void CheckSource(string? source, bool directory = false)
        {
            if (!string.IsNullOrWhiteSpace(source)
                && (ContainsPath(result.PackagePath, source) || (directory && ContainsPath(source, result.PackagePath))))
            {
                throw new InvalidOperationException($"The package output overlaps {source}. Choose an output folder separate from your source files.");
            }
        }

        CheckSource(toolkit.Path, directory: true);
        CheckSource(project.FilePath);
        var effectiveIcon = !string.IsNullOrWhiteSpace(project.App.IconPath)
            ? project.ResolvePath(project.App.IconPath)
            : options.DefaultLogoPath;
        CheckSource(effectiveIcon);
        CheckSource(project.ResolvePath(project.Toolkit.BannerPath));
        foreach (var rule in RegistryTarget.Markers(project, DeploymentType.Install))
        {
            if (RegistryTarget.CheckMarker(project, rule) is { } problem)
            {
                throw new InvalidOperationException(problem);
            }
        }

        foreach (var file in project.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsValidTarget(file))
            {
                throw new InvalidOperationException($"Choose a relative destination inside {file.Folder} for {file.FileName} on the Files page.");
            }

            var source = project.ResolvePath(file.SourcePath);
            CheckSource(source, file.IsDirectory);
            if (!file.ExistsAt(source))
            {
                throw new FileNotFoundException($"Can't find {file.FileName} at {source}. Locate it on the Files page and build again.", source);
            }
        }

        ct.ThrowIfCancellationRequested();
        Report($"Using PSAppDeployToolkit {toolkit.Version} from {toolkit.Path}");
        using var staging = new BuildStaging(output);
        var packageDir = staging.Package;
        var intuneDir = staging.Intune;

        ToolkitLibrary.CopyDirectory(toolkit.Path, packageDir, ct: ct);
        Report("Copied toolkit template");

        // Generated script.
        var script = ScriptGenerator.Generate(project, new ScriptGeneratorOptions { ToolkitVersion = toolkit.Version });
        await File.WriteAllTextAsync(Path.Combine(packageDir, "Invoke-AppDeployToolkit.ps1"), script, new UTF8Encoding(true), ct).ConfigureAwait(false);
        Report("Wrote Invoke-AppDeployToolkit.ps1");

        var catalog = PsadtCommandCatalog.ForToolkit(toolkit.Path);
        if (catalog.IsFromToolkit)
        {
            CheckToolkitCompatibility(project, catalog, result);
        }

        // Keep the staged paths in the same order as PackageSources.Capture. Reading the
        // copies means a source replaced mid-build can't be mistaken for what we packaged.
        var staged = new List<PackageSource>();
        foreach (var file in project.Files)
        {
            ct.ThrowIfCancellationRequested();
            var source = project.ResolvePath(file.SourcePath);
            var target = Path.Combine(packageDir, file.Folder.ToString(), file.RelativeTarget.Replace('\\', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            staged.Add(new(target, file.IsDirectory));
            if (file.IsDirectory)
            {
                ToolkitLibrary.CopyDirectory(source, target, ct: ct);
                Report($"Copied folder {file.FileName} to {file.Folder}");
            }
            else
            {
                File.Copy(source, target, overwrite: true);
                Report($"Copied {file.FileName} to {file.Folder}");
            }
        }

        // App icon (used for both light and dark toolkit dialogs and Company Portal) and optional Classic banner.
        var assetNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var stagedIcon = CopyAppIcon(project, options.DefaultLogoPath, packageDir, assetNames, result);
        staged.Add(new(stagedIcon));
        if (stagedIcon is not null)
        {
            Report(string.IsNullOrWhiteSpace(project.App.IconPath)
                ? "Added default logo from Settings for dialogs and Company Portal"
                : "Added app icon for dialogs and Company Portal");
        }

        staged.Add(new(CopyAsset(project, project.Toolkit.BannerPath, "Banner", packageDir, assetNames, result)));

        // Configuration and strings.
        var configFile = FindFile(packageDir, "Config", "config.psd1");
        var configPatches = Psd1Patcher.ConfigPatches(project.Toolkit, assetNames);
        var optionalConfigPatches = Psd1Patcher.OptionalConfigPatches(project.Toolkit);
        if (configFile is not null && (configPatches.Count > 0 || optionalConfigPatches.Count > 0))
        {
            var combined = new Dictionary<string, string>(configPatches, StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in optionalConfigPatches)
            {
                combined.TryAdd(key, value);
            }

            var missing = Psd1Patcher.PatchFile(configFile, combined);
            foreach (var key in missing)
            {
                if (configPatches.ContainsKey(key))
                {
                    result.Warnings.Add($"config.psd1 has no setting {key}; it wasn't changed.");
                }
            }

            var appliedCount = combined.Count - missing.Count;
            if (appliedCount > 0)
            {
                Report($"Updated config.psd1 ({appliedCount} setting(s))");
            }
        }

        var stringsFile = FindFile(packageDir, "Strings", "strings.psd1");
        var stringPatches = Psd1Patcher.StringsPatches(project);
        if (stringsFile is not null && stringPatches.Count > 0)
        {
            foreach (var missing in Psd1Patcher.PatchFile(stringsFile, stringPatches))
            {
                result.Warnings.Add($"strings.psd1 has no entry {missing}; it wasn't changed.");
            }

            var stringsDir = Path.Combine(packageDir, "Strings");
            foreach (var localeDir in Directory.EnumerateDirectories(stringsDir))
            {
                var localized = Directory.EnumerateFiles(localeDir, "*.psd1")
                    .FirstOrDefault(f => string.Equals(Path.GetFileName(f), "strings.psd1", StringComparison.OrdinalIgnoreCase));
                if (localized is null)
                {
                    continue;
                }

                var localizedPatches = Psd1Patcher.LocalizedSubtitlePatches(File.ReadAllText(localized), project);
                if (localizedPatches.Count > 0)
                {
                    Psd1Patcher.PatchFile(localized, localizedPatches);
                }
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
        if (stagedIcon is not null)
        {
            iconFile = "Icon" + Path.GetExtension(stagedIcon).ToLowerInvariant();
            File.Copy(stagedIcon, Path.Combine(intuneDir, iconFile), overwrite: true);
        }

        Report("Checking package file contents");
        result.SourceHash = PackageSources.Compute(staged, ct);
        result.Fingerprint = ProjectFingerprint.Compute(project, result.SourceHash);

        var intunewinName = SafeFileName($"{project.App.Vendor} {project.App.Name} {project.App.Version}".Trim()) is { Length: > 0 } safe
            ? safe.Replace(' ', '_') + ".intunewin"
            : "Invoke-AppDeployToolkit.intunewin";

        Report("Creating .intunewin package...");
        var created = await CreateIntuneWinAsync(packageDir, intuneDir, IntuneArtifacts.DisplayName(project), ct).ConfigureAwait(false);
        var archivePath = Path.Combine(intuneDir, intunewinName);
        if (!string.Equals(created, archivePath, StringComparison.OrdinalIgnoreCase))
        {
            File.Move(created, archivePath, overwrite: true);
        }

        result.IntuneWinFile = Path.Combine(result.IntunePath, intunewinName);
        var packageMac = Convert.ToBase64String(IntuneWinPacker.ReadMetadata(archivePath).Encryption.Mac);
        Report($"Created {intunewinName} ({new FileInfo(archivePath).Length / 1024.0 / 1024.0:0.0} MB)");

        await File.WriteAllTextAsync(Path.Combine(intuneDir, "Publish-IntuneApp.ps1"), IntuneArtifacts.PublishScript(project, intunewinName, detectionFile, iconFile), new UTF8Encoding(true), ct).ConfigureAwait(false);
        var definition = IntuneArtifacts.AppDefinitionJson(project, intunewinName, detectionFile, result.BuildId, packageMac, iconFile);
        await File.WriteAllTextAsync(Path.Combine(intuneDir, "IntuneApp.json"), definition, new UTF8Encoding(false), ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(intuneDir, "README.txt"), IntuneReadme(project, intunewinName, detectionFile), new UTF8Encoding(false), ct).ConfigureAwait(false);
        Report("Wrote Intune publish script and app definition");

        SandboxConfig.WriteFiles(project, result.PackagePath, staging.Sandbox, result.SandboxPath, result.BuildId);
        Report("Wrote Windows Sandbox test files");

        var plan = RemovalPlan.For(project, RemovalPlan.LatestTest(result.SandboxPath, project));
        RemovalRemediation.WriteTo(staging.Remediation, project, plan);
        if (plan.CanFind)
        {
            Report(plan.Test is null ? "Wrote the removal remediation for all versions" : "Wrote the removal remediation for all versions with cleanup from the latest full lifecycle test");
        }
        else
        {
            result.Warnings.Add(RemovalPlan.CantFindMessage);
        }

        // Once the first rename starts, finish the swap or roll back as a unit.
        ct.ThrowIfCancellationRequested();
        staging.Commit();

        // The new build replaces the app's earlier archives and test results. A failure here can't undo the build.
        try
        {
            var cleaned = OutputCleanup.Clean(project, result.IntunePath, result.SandboxPath, intunewinName, result.BuildId);
            if (cleaned > 0)
            {
                Report(cleaned == 1 ? "Removed 1 earlier archive or test result" : $"Removed {cleaned} earlier archives and test results");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result.Warnings.Add($"Couldn't remove earlier archives and test results: {ex.Message}");
        }

        sw.Stop();
        result.Duration = sw.Elapsed;
        Report($"Build finished in {sw.Elapsed.TotalSeconds:0.0} s");
        return result;
    }

    private sealed record DetectionReference(string? Type, string? ScriptFile);
    private sealed record PublishFiles(Guid? BuildId, string? PackageFile, string? PackageMac, string? IconFile, DetectionReference?[]? DetectionRules);

    public static bool HasPublishFiles(string intuneDir, Guid? buildId) => FindPublishArchive(intuneDir, buildId) is not null;

    /// <summary>
    /// Locate the archive named in the app definition and check required publish files.
    /// The per-archive MAC in Detection.xml identifies the build without rereading the whole archive.
    /// </summary>
    public static string? FindPublishArchive(string intuneDir, Guid? buildId)
    {
        try
        {
            var folder = Path.GetFullPath(intuneDir);
            bool Exists(string? file) => !string.IsNullOrWhiteSpace(file) && !file.AsSpan().ContainsAny('/', '\\', ':')
                && File.Exists(Path.Combine(folder, file));

            using var stream = File.OpenRead(Path.Combine(folder, "IntuneApp.json"));
            var files = JsonSerializer.Deserialize<PublishFiles>(stream, JsonSerializerOptions.Web);
            if (files?.PackageFile is not { } name || !name.EndsWith(".intunewin", StringComparison.OrdinalIgnoreCase)
                || files.BuildId != buildId || !Exists(name) || !Exists("Publish-IntuneApp.ps1")
                || (files.IconFile is not null && !Exists(files.IconFile))
                || files.DetectionRules?.Any(rule => rule is null || (rule.Type == "script" && !Exists(rule.ScriptFile))) == true)
            {
                return null;
            }

            var archive = Path.Combine(folder, name);
            if (buildId is not null && (string.IsNullOrEmpty(files.PackageMac)
                || files.PackageMac != Convert.ToBase64String(IntuneWinPacker.ReadMetadata(archive).Encryption.Mac)))
            {
                return null;
            }

            return archive;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or InvalidDataException or System.Xml.XmlException or FormatException or OverflowException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Package targets are relative Windows paths, separated by either slash.</summary>
    public static bool IsValidTarget(PackageFile file)
    {
        var target = file.RelativeTarget;
        return Enum.IsDefined(file.Folder) && file.FileName is not ("" or "." or "..")
            && !target.StartsWith('\\') && !target.StartsWith('/') && !target.Contains(':')
            && !target.Split('\\', '/').Any(part => part.Trim() == "..");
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
        sb.AppendLine($"Install behaviour: {project.Intune.InstallExperience}");
        sb.AppendLine($"Restart behaviour: {project.Intune.RestartBehavior}");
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
        sb.AppendLine($"Requirements: {project.Detection.Requirements.Architecture}, {RequirementSettings.MinimumWindows} or later");
        sb.AppendLine();
        sb.AppendLine("Publish with: .\\Publish-IntuneApp.ps1");
        sb.AppendLine("Sign in as an Intune administrator in the Windows sign-in window. It needs no app registration or tenant ID.");
        return sb.ToString();
    }

    private static void CheckToolkitCompatibility(PackageProject project, PsadtCommandCatalog catalog, BuildResult result)
    {
        foreach (var type in Enum.GetValues<DeploymentType>())
        {
            var welcome = project.Experience.GetWelcome(type);
            if (welcome.Mode != WelcomeMode.Never)
            {
                var parameters = ScriptGenerator.WelcomeParameters(project, type).Select(p => p.Name);
                var check = catalog.Check("Show-ADTInstallationWelcome", parameters);
                if (!check.IsValid)
                {
                    result.Warnings.Add($"PSAppDeployToolkit {catalog.ToolkitVersion}: {type} welcome dialog: {check.Message}");
                }
            }
        }

        if (project.Experience.RestartPrompt.Enabled)
        {
            var (dialogParams, silentParams) = ScriptGenerator.RestartPromptParameters(project.Experience.RestartPrompt);
            foreach (var callParams in new[] { silentParams is null || dialogParams.Count > 0 ? dialogParams : null, silentParams }.Where(p => p is not null))
            {
                var check = catalog.Check("Show-ADTInstallationRestartPrompt", callParams!.Select(p => p.Name));
                if (!check.IsValid)
                {
                    result.Warnings.Add($"PSAppDeployToolkit {catalog.ToolkitVersion}: restart prompt: {check.Message}");
                    break;
                }
            }
        }

        foreach (var (type, phase, step) in project.AllSteps().Where(s => s.Step.Enabled))
        {
            var def = StepCatalog.Find(step.Type);
            if (def?.MinToolkitVersion is not null && !ToolkitLibrary.MeetsMinimumVersion(catalog.ToolkitVersion, def.MinToolkitVersion))
            {
                result.Warnings.Add($"PSAppDeployToolkit {catalog.ToolkitVersion} ({type} / {phase}): \"{def.Title}\" requires PSAppDeployToolkit {def.MinToolkitVersion} or later.");
            }
            else if (def?.Emit is null && StepEmitter.GetInvocation(step) is { } call)
            {
                var check = catalog.Check(call.Command, call.Parameters.Select(p => p.Name));
                if (!check.IsValid)
                {
                    result.Warnings.Add($"PSAppDeployToolkit {catalog.ToolkitVersion} ({type} / {phase}): {check.Message}");
                }
            }
        }
    }

    private static string? CopyAppIcon(PackageProject project, string? defaultLogoPath, string packageDir, Dictionary<string, string> names, BuildResult result)
    {
        var hasOwnIcon = !string.IsNullOrWhiteSpace(project.App.IconPath);
        var path = hasOwnIcon ? project.App.IconPath : (defaultLogoPath ?? string.Empty);
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var source = (hasOwnIcon ? project.ResolvePath(path) : path).Trim();
        if (!AppIcon.IsSupportedPath(source))
        {
            result.Warnings.Add(hasOwnIcon
                ? $"App icon {path.Trim()} must be a PNG or JPG image."
                : $"Default logo {path.Trim()} in Settings must be a PNG or JPG image.");
            return null;
        }

        if (!File.Exists(source))
        {
            result.Warnings.Add(hasOwnIcon
                ? $"App icon {path.Trim()} wasn't found."
                : $"Default logo {path.Trim()} from Settings wasn't found.");
            return null;
        }

        var assets = Path.Combine(packageDir, "Assets");
        Directory.CreateDirectory(assets);
        var name = "Logo" + Path.GetExtension(source).ToLowerInvariant();
        var destination = Path.Combine(assets, name);
        File.Copy(source, destination, overwrite: true);
        names["Logo"] = name;
        names["LogoDark"] = name;
        return destination;
    }

    private static string? CopyAsset(PackageProject project, string path, string key, string packageDir, Dictionary<string, string> names, BuildResult result)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var source = project.ResolvePath(path).Trim();
        if (!File.Exists(source))
        {
            result.Warnings.Add($"Branding image {path.Trim()} wasn't found.");
            return null;
        }

        var assets = Path.Combine(packageDir, "Assets");
        Directory.CreateDirectory(assets);
        var name = $"{key}{Path.GetExtension(source).ToLowerInvariant()}";
        File.Copy(source, Path.Combine(assets, name), overwrite: true);
        names[key] = name;
        return Path.Combine(assets, name);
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
