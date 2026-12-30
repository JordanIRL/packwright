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

    /// <summary>Optional central dark-mode PNG/JPG logo used when the project has no app-specific icons.</summary>
    public string? DefaultDarkLogoPath { get; init; }

    /// <summary>Optional central taskbar/tray icon (PNG/JPG/ICO) used when the project has none.</summary>
    public string? DefaultTaskbarIconPath { get; init; }

    /// <summary>Optional central PSADT extensions library root. Defaults to <see cref="ExtensionLibrary.DefaultRoot"/>.</summary>
    public string? ExtensionLibraryRoot { get; init; }

    /// <summary>Signs the scripts when the project asks for it.</summary>
    public IScriptSigner Signer { get; init; } = new WindowsScriptSigner();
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

    /// <summary>The files that were signed, relative to the output folder.</summary>
    public IReadOnlyList<string> SignedFiles { get; internal set; } = [];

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
                && (ContainsPath(result.PackagePath, source.Trim()) || (directory && ContainsPath(source.Trim(), result.PackagePath))))
            {
                throw new InvalidOperationException($"The package output overlaps {source.Trim()}. Choose an output folder separate from your source files.");
            }
        }

        CheckSource(toolkit.Path, directory: true);
        CheckSource(project.FilePath);
        var hasOwnLightIcon = project.App.HasIcon;
        var effectiveIcon = project.App.UsesInstallerIcon ? null
            : hasOwnLightIcon ? project.ResolvePath(project.App.IconPath)
            : options.DefaultLogoPath;
        var effectiveDarkIcon = !string.IsNullOrWhiteSpace(project.App.DarkIconPath)
            ? project.ResolvePath(project.App.DarkIconPath)
            : (!hasOwnLightIcon ? options.DefaultDarkLogoPath : null);
        var effectiveTaskbarIcon = !string.IsNullOrWhiteSpace(project.App.TaskbarIconPath)
            ? project.ResolvePath(project.App.TaskbarIconPath)
            : options.DefaultTaskbarIconPath;
        CheckSource(effectiveIcon);
        CheckSource(effectiveDarkIcon);
        CheckSource(project.ResolvePath(project.Toolkit.BannerPath));
        CheckSource(effectiveTaskbarIcon);
        var resolvedExtensions = new List<(string SourcePath, string Name)>();
        var seenExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in project.Toolkit.Extensions.Where(e => !string.IsNullOrWhiteSpace(e)))
        {
            var extPath = ExtensionLibrary.ResolvePath(entry, project.ProjectDirectory, options.ExtensionLibraryRoot);
            if (extPath is null)
            {
                throw new DirectoryNotFoundException($"Can't find PSADT extension '{entry}'. Check Overview → Extensions or Settings.");
            }

            if (ExtensionLibrary.ValidateFolder(extPath) is { } extError)
            {
                throw new InvalidOperationException($"PSADT extension '{entry}' isn't valid: {extError}");
            }

            var normalizedExtPath = Path.TrimEndingDirectorySeparator(extPath);
            var extName = Path.GetFileName(normalizedExtPath);
            if (!seenExtensions.Add(extName))
            {
                throw new InvalidOperationException($"PSADT extension '{extName}' is added more than once. Remove the duplicate under Overview → Extensions.");
            }

            CheckSource(normalizedExtPath, directory: true);
            resolvedExtensions.Add((normalizedExtPath, extName));
        }
        foreach (var rule in RegistryTarget.Markers(project, DeploymentType.Install))
        {
            if (RegistryTarget.CheckMarker(project, rule) is { } problem)
            {
                throw new InvalidOperationException(problem);
            }
        }

        var seenTargets = new HashSet<(PackageFolder, string)>();
        var fileTargets = new List<(PackageFolder Folder, string Target, PackageFile File)>();
        foreach (var file in project.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsValidTarget(file))
            {
                throw new InvalidOperationException($"Choose a relative destination inside {file.Folder} for {file.FileName} under Package files.");
            }

            var normalizedTarget = NormalizeRelativeTarget(file);
            if (!seenTargets.Add((file.Folder, normalizedTarget.ToLowerInvariant())))
            {
                throw new InvalidOperationException($"{file.RelativeTarget} is added more than once to {file.Folder}. Remove the duplicate under Package files.");
            }

            var source = project.ResolvePath(file.SourcePath);
            CheckSource(source, file.IsDirectory);
            if (!file.ExistsAt(source))
            {
                throw new FileNotFoundException($"Can't find {file.FileName} at {source}. Locate it under Package files and build again.", source);
            }

            fileTargets.Add((file.Folder, normalizedTarget, file));
        }

        foreach (var item in fileTargets)
        {
            var blockingFile = fileTargets.FirstOrDefault(other => !other.File.IsDirectory
                && other.Folder == item.Folder
                && item.Target.StartsWith(other.Target + "\\", StringComparison.OrdinalIgnoreCase));
            if (blockingFile.File is not null)
            {
                throw new InvalidOperationException($"{item.File.RelativeTarget} can't be placed inside {blockingFile.File.RelativeTarget} because {blockingFile.File.FileName} is a file, not a folder.");
            }
        }

        // Say so now rather than after preparing a large package that can't be put in place.
        if (PackageInUseException.IsInUse(output))
        {
            throw new PackageInUseException();
        }

        var certificate = project.Signing.Enabled ? ScriptSigning.FindCertificate(project.Signing, options.Signer) : null;

        ct.ThrowIfCancellationRequested();
        Report($"Using PSAppDeployToolkit {toolkit.Version} from {toolkit.Path}");
        using var staging = new BuildStaging(output);
        var packageDir = staging.Package;
        var intuneDir = staging.Intune;

        ToolkitLibrary.CopyDirectory(toolkit.Path, packageDir, ct: ct);
        Report("Copied toolkit template");

        // Generated script.
        var script = ScriptGenerator.Generate(project, new ScriptGeneratorOptions { ToolkitVersion = toolkit.Version });
        await File.WriteAllTextAsync(Path.Combine(packageDir, IntuneArtifacts.ScriptFile), script, new UTF8Encoding(true), ct).ConfigureAwait(false);
        Report("Wrote Invoke-AppDeployToolkit.ps1");

        var catalog = PsadtCommandCatalog.ForToolkit(toolkit.Path);
        if (catalog.IsFromToolkit)
        {
            CheckToolkitCompatibility(project, catalog, result);
        }

        // Keep the staged paths in the same order as PackageSources.Capture. Reading the
        // copies means a source replaced mid-build can't be mistaken for what we packaged.
        var staged = new List<PackageSource>();
        var items = project.Files.Select(f => (File: f, Source: project.ResolvePath(f.SourcePath),
            Target: Path.Combine(packageDir, f.Folder.ToString(), f.RelativeTarget.Replace('\\', Path.DirectorySeparatorChar)))).ToList();
        foreach (var (file, source, target) in items)
        {
            // When something else goes into a folder, or the folder into another one, the copy can hold more than its own
            // source. Then the source itself is read.
            bool IsInside(string path, string folder) => path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            var isShared = file.IsDirectory && items.Any(i => IsInside(i.Target, target) || (i.File.IsDirectory && IsInside(target, i.Target)));
            staged.Add(new(isShared ? source : target, file.IsDirectory));
        }

        // Folders go first, so a file added to one replaces the file of that name in it, in whichever order they were added.
        foreach (var (file, source, target) in items.OrderByDescending(i => i.File.IsDirectory).ThenBy(i => i.File.IsDirectory ? i.Target.Length : 0))
        {
            ct.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (file.IsDirectory)
            {
                ToolkitLibrary.CopyDirectory(source, target, ct: ct);
                Report($"Copied folder {file.FileName} to {file.Folder}");
            }
            else
            {
                FileTree.Copy(source, target);
                Report($"Copied {file.FileName} to {file.Folder}");
            }
        }

        // App logos (light, optional dark, optional Classic banner, optional 4.2+ taskbar icon) and PSADT extensions.
        // Slot order must match PackageSources.Capture exactly.
        var assetNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var optionalAssetNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var stagedIcon = CopyAppIcon(project, options.DefaultLogoPath, packageDir, assetNames, result);
        staged.Add(new(stagedIcon));
        if (stagedIcon is not null)
        {
            Report(project.App.UsesInstallerIcon ? "Added the installer's icon for dialogs and Company Portal"
                : project.App.HasIcon ? "Added app icon for dialogs and Company Portal"
                : "Added default logo from Settings for dialogs and Company Portal");
        }

        var stagedDarkIcon = CopyDarkLogo(project, options.DefaultDarkLogoPath, packageDir, assetNames, result);
        staged.Add(new(stagedDarkIcon));
        if (stagedDarkIcon is not null)
        {
            Report(string.IsNullOrWhiteSpace(project.App.DarkIconPath)
                ? "Added default dark mode logo from Settings"
                : "Added dark mode logo");
        }

        staged.Add(new(CopyAsset(project, project.Toolkit.BannerPath, "Banner", packageDir, assetNames, result)));

        var stagedTaskbarIcon = CopyTaskbarIcon(project, options.DefaultTaskbarIconPath, packageDir, optionalAssetNames, result);
        staged.Add(new(stagedTaskbarIcon));
        if (stagedTaskbarIcon is not null)
        {
            Report(string.IsNullOrWhiteSpace(project.App.TaskbarIconPath)
                ? "Added default taskbar icon from Settings"
                : "Added taskbar icon");
        }

        foreach (var (extSource, extName) in resolvedExtensions)
        {
            ct.ThrowIfCancellationRequested();
            var targetDir = Path.Combine(packageDir, extName);
            if (Directory.Exists(targetDir))
            {
                FileTree.Delete(targetDir);
            }

            ToolkitLibrary.CopyDirectory(extSource, targetDir, ct: ct);
            staged.Add(new(targetDir, IsDirectory: true));
            Report($"Added extension {extName}");
        }

        // Configuration and strings.
        var configFile = FindFile(packageDir, "Config", "config.psd1");
        var configPatches = Psd1Patcher.ConfigPatches(project.Toolkit, assetNames);
        var optionalConfigPatches = Psd1Patcher.OptionalConfigPatches(project.Toolkit, optionalAssetNames);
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

                var localizedPatches = Psd1Patcher.LocalizedStringsPatches(File.ReadAllText(localized), project);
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

        var intunewinName = SafeFileName($"{project.App.VendorAndName} {project.App.Version}".Trim()) is { Length: > 0 } safe
            ? safe.Replace(' ', '_') + ".intunewin"
            : "Invoke-AppDeployToolkit.intunewin";

        // Write every script before signing, so one round signs them all and a failure stops the build before the slow part.
        await File.WriteAllTextAsync(Path.Combine(intuneDir, IntunePublisher.ScriptName), IntuneArtifacts.PublishScript(project, intunewinName, detectionFile, iconFile, result.BuildId), new UTF8Encoding(true), ct).ConfigureAwait(false);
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

        SignedFiles? signed = null;
        if (certificate is not null)
        {
            Report($"Signing scripts with {certificate.Name}...");
            signed = ScriptSigning.Sign(staging.Root, SigningPlan.InBuild(project, staging.Root), certificate, project.Signing, options.Signer, ct);
            result.SignedFiles = [.. signed.Files.Select(f => f.Path)];
            foreach (var file in result.SignedFiles)
            {
                Report($"Signed {file}");
            }

            Report($"Checked {(result.SignedFiles.Count == 1 ? "1 signature" : $"{result.SignedFiles.Count} signatures")} by {certificate.Name} ({certificate.Thumbprint}){(project.Signing.TimestampServer.Length > 0 ? $", with timestamps from {project.Signing.TimestampServer}" : string.Empty)}");
        }

        Report("Creating .intunewin package...");
        var created = await IntuneWinPacker.CreateAsync(packageDir, IntuneArtifacts.SetupFile, intuneDir, IntuneArtifacts.DisplayName(project), ct).ConfigureAwait(false);
        var archivePath = Path.Combine(intuneDir, intunewinName);
        if (!string.Equals(created, archivePath, StringComparison.OrdinalIgnoreCase))
        {
            File.Move(created, archivePath, overwrite: true);
        }

        result.IntuneWinFile = Path.Combine(result.IntunePath, intunewinName);
        var packageMac = Convert.ToBase64String(IntuneWinPacker.ReadMetadata(archivePath).Encryption.Mac);
        var archiveBytes = new FileInfo(archivePath).Length;
        Report($"Created {intunewinName} ({archiveBytes / 1024.0 / 1024.0:0.0} MB)");
        if (IntuneArtifacts.SizeProblem(archiveBytes) is { } sizeProblem)
        {
            result.Warnings.Add(sizeProblem);
        }

        var definition = IntuneArtifacts.AppDefinitionJson(project, intunewinName, detectionFile, result.BuildId, packageMac, iconFile);
        await File.WriteAllTextAsync(Path.Combine(intuneDir, "IntuneApp.json"), definition, new UTF8Encoding(false), ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(intuneDir, "README.txt"), IntuneReadme(project, intunewinName, detectionFile), new UTF8Encoding(false), ct).ConfigureAwait(false);
        Report("Wrote Intune publish script and app definition");

        SandboxConfig.WriteFiles(project, result.PackagePath, staging.Sandbox, result.SandboxPath, result.BuildId);
        if (detectionFile is not null)
        {
            // Test the file that Intune gets, with its signature.
            File.Copy(Path.Combine(intuneDir, detectionFile), Path.Combine(staging.Sandbox, DetectionTestGenerator.DetectionScriptFileName), overwrite: true);
        }

        Report("Wrote Windows Sandbox test files");

        // The archive took a while to write. It has to hold the files that were signed and checked.
        signed?.EnsureUnchanged();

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
        if (!Enum.IsDefined(file.Folder) || string.IsNullOrWhiteSpace(file.FileName)
            || target.StartsWith('\\') || target.StartsWith('/') || target.Contains(':'))
        {
            return false;
        }

        var invalidChars = Path.GetInvalidFileNameChars();
        foreach (var part in target.Split('\\', '/'))
        {
            if (part.Length == 0 || string.IsNullOrWhiteSpace(part)
                || part.Trim() is "." or ".."
                || part.EndsWith('.') || part.EndsWith(' ')
                || part.IndexOfAny(invalidChars) >= 0
                || IsReservedDeviceName(part))
            {
                return false;
            }
        }

        return true;
    }

    internal static string NormalizeRelativeTarget(PackageFile file) =>
        string.Join('\\', file.RelativeTarget.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries));

    private static bool ContainsPath(string folder, string path)
    {
        var relative = Path.GetRelativePath(folder, path);
        return !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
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
        sb.AppendLine($"Log folder:        {project.Toolkit.EffectiveLogPath}");
        sb.AppendLine();
        sb.AppendLine("Return codes:");
        foreach (var rc in project.Intune.ReturnCodes)
        {
            sb.AppendLine($"  {rc.Code,-6} {rc.Type}{(string.IsNullOrWhiteSpace(rc.Note) ? string.Empty : "  (" + rc.Note + ")")}");
        }

        sb.AppendLine();
        sb.AppendLine(project.Detection.Rules.Count > 1 ? "Detection (all rules must match):" : "Detection:");
        foreach (var rule in project.Detection.Rules)
        {
            sb.AppendLine($"  {rule.Summary}");
        }

        if (detectionFile is not null)
        {
            sb.AppendLine($"  Script: {detectionFile}");
        }

        sb.AppendLine();
        var requirements = project.Detection.Requirements;
        sb.AppendLine($"Requirements: {RequirementSettings.ArchitectureName(requirements.Architecture)}, {RequirementSettings.MinimumWindows} or later");
        sb.AppendLine($"  {IntuneArtifacts.WindowsBuildScriptName} checks for build {RequirementSettings.MinimumWindowsBuild} or later during deployment.");
        void Minimum(string label, int? value, string units = "")
        {
            if (value is > 0)
            {
                sb.AppendLine($"  {label}: {value}{units}");
            }
        }

        Minimum("Free disk space", requirements.MinimumFreeDiskSpaceMB, " MB");
        Minimum("Memory", requirements.MinimumMemoryMB, " MB");
        Minimum("Processors", requirements.MinimumProcessors);
        Minimum("CPU speed", requirements.MinimumCpuSpeedMHz, " MHz");
        sb.AppendLine();
        sb.AppendLine("Publish a new, unassigned Win32 app from this folder");
        sb.AppendLine($@"  .\{IntunePublisher.ScriptName}");
        sb.AppendLine(GraphSignIn.Readme(IntuneArtifacts.AppPermission, project.Intune.ScopeTags));
        sb.AppendLine("To supersede a previous app, add -SupersedeAppId <app ID>. Add -CopyAssignments only to deploy to its groups.");
        sb.AppendLine($"Check {IntunePublisher.ResultName} for the app ID and review assignments in Intune.");
        return sb.ToString();
    }

    private static void CheckToolkitCompatibility(PackageProject project, PsadtCommandCatalog catalog, BuildResult result)
    {
        var hasProcesses = project.Experience.ProcessesToClose.Any(p => !string.IsNullOrWhiteSpace(p.Name));
        foreach (var type in Enum.GetValues<DeploymentType>())
        {
            var welcome = project.Experience.GetWelcome(type);
            if (welcome.Mode != WelcomeMode.Never && !(welcome.Mode == WelcomeMode.WhenAppsToClose && !hasProcesses))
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
            var (dialogParams, silentParams) = ScriptGenerator.RestartPromptParameters(project.Experience.RestartPrompt, catalog.ToolkitVersion);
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
            else if ((def?.Emit is null || def.BuildParameters is not null) && StepEmitter.GetInvocation(step) is { } call)
            {
                var check = catalog.Check(call.Command, call.Parameters.Select(p => p.Name));
                if (!check.IsValid)
                {
                    result.Warnings.Add($"PSAppDeployToolkit {catalog.ToolkitVersion} ({type} / {phase}): {check.Message}");
                }
            }

            if (step.Condition.IsActive && StepCondition.MinToolkitVersion(step.Condition.Kind) is { } condMin
                && !ToolkitLibrary.MeetsMinimumVersion(catalog.ToolkitVersion, condMin))
            {
                result.Warnings.Add($"PSAppDeployToolkit {catalog.ToolkitVersion} ({type} / {phase}): condition \"{step.Condition.Describe()}\" requires PSAppDeployToolkit {condMin} or later.");
            }
        }
    }

    private static string? CopyAppIcon(PackageProject project, string? defaultLogoPath, string packageDir, Dictionary<string, string> names, BuildResult result)
    {
        var assets = Path.Combine(packageDir, "Assets");
        if (project.App.UsesInstallerIcon)
        {
            Directory.CreateDirectory(assets);
            var written = Path.Combine(assets, AppIcon.InstallerIconName);
            File.WriteAllBytes(written, project.App.InstallerIcon!);
            names["Logo"] = AppIcon.InstallerIconName;
            names["LogoDark"] = AppIcon.InstallerIconName;
            return written;
        }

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

        Directory.CreateDirectory(assets);
        var name = "Logo" + Path.GetExtension(source).ToLowerInvariant();
        var destination = Path.Combine(assets, name);
        FileTree.Copy(source, destination);
        names["Logo"] = name;
        names["LogoDark"] = name;
        return destination;
    }

    private static string? CopyDarkLogo(PackageProject project, string? defaultDarkLogoPath, string packageDir, Dictionary<string, string> names, BuildResult result)
    {
        var hasOwnDark = !string.IsNullOrWhiteSpace(project.App.DarkIconPath);
        var hasOwnLight = project.App.HasIcon;
        var path = hasOwnDark ? project.App.DarkIconPath : (!hasOwnLight ? (defaultDarkLogoPath ?? string.Empty) : string.Empty);
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var source = (hasOwnDark ? project.ResolvePath(path) : path).Trim();
        if (!AppIcon.IsSupportedPath(source))
        {
            result.Warnings.Add(hasOwnDark
                ? $"Dark mode logo {path.Trim()} must be a PNG or JPG image."
                : $"Default dark mode logo {path.Trim()} in Settings must be a PNG or JPG image.");
            return null;
        }

        if (!File.Exists(source))
        {
            result.Warnings.Add(hasOwnDark
                ? $"Dark mode logo {path.Trim()} wasn't found."
                : $"Default dark mode logo {path.Trim()} from Settings wasn't found.");
            return null;
        }

        var assets = Path.Combine(packageDir, "Assets");
        Directory.CreateDirectory(assets);
        var name = "LogoDark" + Path.GetExtension(source).ToLowerInvariant();
        var destination = Path.Combine(assets, name);
        FileTree.Copy(source, destination);
        names["LogoDark"] = name;
        return destination;
    }

    private static string? CopyTaskbarIcon(PackageProject project, string? defaultTaskbarIconPath, string packageDir, Dictionary<string, string> optionalNames, BuildResult result)
    {
        var hasOwn = !string.IsNullOrWhiteSpace(project.App.TaskbarIconPath);
        var path = hasOwn ? project.App.TaskbarIconPath : (defaultTaskbarIconPath ?? string.Empty);
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var source = (hasOwn ? project.ResolvePath(path) : path).Trim();
        if (!AppIcon.IsSupportedTaskbarIconPath(source))
        {
            result.Warnings.Add(hasOwn
                ? $"Taskbar icon {path.Trim()} must be a PNG, JPG or ICO image."
                : $"Default taskbar icon {path.Trim()} in Settings must be a PNG, JPG or ICO image.");
            return null;
        }

        if (!File.Exists(source))
        {
            result.Warnings.Add(hasOwn
                ? $"Taskbar icon {path.Trim()} wasn't found."
                : $"Default taskbar icon {path.Trim()} from Settings wasn't found.");
            return null;
        }

        var assets = Path.Combine(packageDir, "Assets");
        Directory.CreateDirectory(assets);
        var name = "TaskbarIcon" + Path.GetExtension(source).ToLowerInvariant();
        var destination = Path.Combine(assets, name);
        FileTree.Copy(source, destination);
        optionalNames["TaskbarIcon"] = name;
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
        FileTree.Copy(source, Path.Combine(assets, name));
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

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM\u00B9", "COM\u00B2", "COM\u00B3",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3",
    };

    internal static bool IsReservedDeviceName(string name)
    {
        var dot = name.IndexOf('.');
        var stem = (dot >= 0 ? name[..dot] : name).Trim();
        return stem.Length > 0 && ReservedDeviceNames.Contains(stem);
    }

    [GeneratedRegex(@"[^\w\-\. ]")]
    private static partial Regex UnsafeChars();

    public static string SafeFileName(string value)
    {
        var cleaned = UnsafeChars().Replace(value ?? string.Empty, string.Empty).Trim().TrimEnd('.', ' ');
        if (cleaned.Length == 0)
        {
            return string.Empty;
        }

        return IsReservedDeviceName(cleaned) ? "_" + cleaned : cleaned;
    }
}
