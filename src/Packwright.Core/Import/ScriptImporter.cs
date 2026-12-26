using System.Globalization;
using System.Management.Automation.Language;
using System.Text.RegularExpressions;
using Packwright.Core.Analysis;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Validation;

namespace Packwright.Core.Import;

/// <summary>
/// Turns an existing PSAppDeployToolkit package (v4 Invoke-AppDeployToolkit.ps1 or v3 Deploy-Application.ps1) into a project.
/// Recognised commands become editable steps; anything else is kept as PowerShell in a script step.
/// </summary>
public static partial class ScriptImporter
{
    public const string V4ScriptName = "Invoke-AppDeployToolkit.ps1";
    public const string V3ScriptName = "Deploy-Application.ps1";

    private static readonly string[] PlaceholderFiles = [".gitkeep", "Add-Setup-Files-Here.txt", "Add-Supporting-Files-Here.txt"];

    // SHA-256 of the artwork that ships with PSADT v4 templates (4.1 and 4.2), so only custom branding is carried over.
    private static readonly string[] DefaultAppIconSha256s =
    [
        "76188486017bcb8594d23ccc6309c655361941b603122d523975d9d44b3dbff8", // 4.1.x
        "5e5191f4986aa0e72a03635680e78b5e035f04c23ca4a72f9dd3aaf29686a29b", // 4.2.x
    ];

    private static readonly string[] DefaultBannerSha256s =
    [
        "bcb556d5310a924083869bf79172f2d95a6a3efac6dd4c9dbeebc8c7e46b63f3", // 4.1.x
        "7a74b0018868596ef40343b5dc5a56ba09b025693253a37e18ab7be6beebdd3b", // 4.2.x
    ];

    /// <summary>Finds the deployment script in a package folder.</summary>
    public static string? FindScript(string folder)
    {
        foreach (var name in new[] { V4ScriptName, V3ScriptName })
        {
            var path = Path.Combine(folder, name);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    /// <summary>Imports a whole package folder: the script, Files, SupportFiles, branding and toolkit settings.</summary>
    public static ImportResult ImportFolder(string folder)
    {
        var script = FindScript(folder) ?? throw new FileNotFoundException($"No {V4ScriptName} or {V3ScriptName} was found in {folder}.");
        return ImportFile(script);
    }

    /// <summary>Imports a deployment script. Files next to it (Files, SupportFiles, Config, Assets) are picked up when present.</summary>
    public static ImportResult ImportFile(string scriptPath)
    {
        var text = TextFiles.Read(scriptPath);
        var result = ImportText(text, Path.GetDirectoryName(Path.GetFullPath(scriptPath)));
        result.ScriptPath = scriptPath;
        return result;
    }

    /// <summary>Imports script text. When <paramref name="packageFolder"/> is given, the package's files are added too.</summary>
    public static ImportResult ImportText(string script, string? packageFolder = null)
    {
        var project = ProjectFactory.CreateEmpty();
        project.Install.Pre.Clear();
        project.Install.Main.Clear();
        project.Install.Post.Clear();
        var result = new ImportResult(project);

        if (packageFolder is not null)
        {
            AddPackageFiles(project, packageFolder);
        }

        // What the package runs in comes later. PowerShell 7 in a step is pointed out there, once the step can be changed.
        var parsed = ScriptSyntax.Parse(script);
        if (parsed.Errors.Count > 0)
        {
            foreach (var e in parsed.Errors.Take(5))
            {
                result.Add(IssueSeverity.Error, $"The script has a syntax error: {e.Message}", e.Extent.StartLineNumber);
            }

            return result;
        }

        var importer = new Importer(script, parsed.Tree, parsed.Tokens, result, packageFolder);
        importer.Run();
        if (Packaging.ScriptSigning.HasSignature(script))
        {
            result.Add(IssueSeverity.Info, "The script was signed. To sign the new package too, choose a certificate under Build & test → Script signing.");
        }

        if (packageFolder is not null && result.Format == ScriptFormat.V4)
        {
            ImportToolkitSettings(project, packageFolder, result);
        }

        if (result.Success)
        {
            CompleteFromInstallers(project, packageFolder);
        }

        return result;
    }

    public static ScriptFormat DetectFormat(ScriptBlockAst ast)
    {
        if (ast.Find(a => a is FunctionDefinitionAst f && f.Name.Equals("Install-ADTDeployment", StringComparison.OrdinalIgnoreCase), true) is not null
            || FindSessionHashtable(ast) is not null)
        {
            return ScriptFormat.V4;
        }

        if (FindV3DeploymentIf(ast) is not null)
        {
            return ScriptFormat.V3;
        }

        return ScriptFormat.Unknown;
    }

    internal static HashtableAst? FindSessionHashtable(Ast ast) =>
        ast.FindAll(a => a is AssignmentStatementAst, true)
            .Cast<AssignmentStatementAst>()
            .Where(a => a.Left is VariableExpressionAst v && v.VariablePath.UserPath.Equals("adtSession", StringComparison.OrdinalIgnoreCase))
            .Select(a => PureExpression(a.Right) as HashtableAst)
            .FirstOrDefault(h => h is not null);

    internal static IfStatementAst? FindV3DeploymentIf(Ast ast) =>
        ast.FindAll(a => a is IfStatementAst, true)
            .Cast<IfStatementAst>()
            .FirstOrDefault(i => i.Clauses.Count >= 2 && V3InstallCondition().IsMatch(i.Clauses[0].Item1.Extent.Text));

    [GeneratedRegex(@"\$deploymentType\s+-i?ne\s+['""]Uninstall['""]", RegexOptions.IgnoreCase)]
    private static partial Regex V3InstallCondition();

    internal static ExpressionAst? PureExpression(StatementAst? statement) => statement switch
    {
        PipelineAst p => p.GetPureExpression(),
        CommandExpressionAst c => c.Expression,
        _ => null,
    };

    // ------------------------------------------------------------------ package folder

    private static void AddPackageFiles(PackageProject project, string folder)
    {
        foreach (var (name, kind) in new[] { ("Files", PackageFolder.Files), ("SupportFiles", PackageFolder.SupportFiles) })
        {
            var dir = Path.Combine(folder, name);
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (var entry in Directory.EnumerateFileSystemEntries(dir).Order(StringComparer.OrdinalIgnoreCase))
            {
                var entryName = Path.GetFileName(entry);
                if (PlaceholderFiles.Contains(entryName, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                var file = new PackageFile { SourcePath = entry, Folder = kind, IsDirectory = Directory.Exists(entry) };
                if (!file.IsDirectory && kind == PackageFolder.Files && IsInstallerFile(entry))
                {
                    try
                    {
                        file.Analysis = InstallerAnalyzer.Analyze(entry);
                    }
                    catch (Exception)
                    {
                        // Unreadable installers are still packaged; they just aren't described.
                    }
                }

                project.Files.Add(file);
            }
        }
    }

    private static bool IsInstallerFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".msi" or ".exe" or ".msp" or ".msix" or ".msixbundle" or ".appx" or ".appxbundle";

    private static void ImportToolkitSettings(PackageProject project, string folder, ImportResult result)
    {
        var t = project.Toolkit;
        var config = Path.Combine(folder, "Config", "config.psd1");
        if (File.Exists(config))
        {
            var data = Psd1Reader.Read(TextFiles.Read(config));
            string? Str(string path) => Psd1Reader.GetString(data, path);
            bool? Bool(string path) => Psd1Reader.GetBool(data, path);
            int? Int(string path) => Psd1Reader.Get(data, path) is long n && n is >= int.MinValue and <= int.MaxValue ? (int)n : null;

            if (Str("Toolkit.CompanyName") is { Length: > 0 } company && company != "PSAppDeployToolkit")
            {
                t.CompanyName = company;
            }

            if (Str("Toolkit.LogPath") is { Length: > 0 } logPath
                && !ToolkitOptions.IsDefaultLogPath(logPath)
                && !logPath.Equals("$envWinDir\\Logs\\Software", StringComparison.OrdinalIgnoreCase)
                && !logPath.Equals("$env:SystemRoot\\Logs\\Software", StringComparison.OrdinalIgnoreCase))
            {
                t.LogPath = logPath;
            }

            if (Str("Toolkit.LogPathNoAdminRights") is { Length: > 0 } logPathNoAdmin
                && !logPathNoAdmin.Equals("$envProgramData\\Logs\\Software", StringComparison.OrdinalIgnoreCase)
                && !logPathNoAdmin.Equals("$env:ProgramData\\Logs\\Software", StringComparison.OrdinalIgnoreCase))
            {
                t.LogPathNoAdminRights = logPathNoAdmin;
            }

            t.LogToHierarchy = Bool("Toolkit.LogToHierarchy") ?? false;
            t.LogToSubfolder = !t.LogToHierarchy && (Bool("Toolkit.LogToSubfolder") ?? false);
            t.CompressLogs = Bool("Toolkit.CompressLogs") ?? false;
            t.LogDebugMessage = Bool("Toolkit.LogDebugMessage") ?? false;
            if (Str("Toolkit.LogStyle") is { Length: > 0 } logStyle && !logStyle.Equals("CMTrace", StringComparison.OrdinalIgnoreCase))
            {
                t.LogStyle = logStyle;
            }

            if (Bool("Toolkit.LogAppend") == false)
            {
                t.LogAppend = false;
            }

            if (Int("Toolkit.LogMaxHistory") is > 0 and not 10 and var maxHistory)
            {
                t.LogMaxHistory = maxHistory;
            }

            if (Int("Toolkit.LogMaxSize") is > 0 and not 10 and var maxSize)
            {
                t.LogMaxSizeMB = maxSize;
            }

            if (Int("Toolkit.LogMaxHierarchy") is > 0 and not 3 and var maxHierarchy)
            {
                t.LogMaxHierarchy = maxHierarchy;
            }

            if (Str("Toolkit.FileCopyMode") is { Length: > 0 } copyMode && !copyMode.Equals("Native", StringComparison.OrdinalIgnoreCase))
            {
                t.FileCopyMode = copyMode;
            }

            t.PathsBasedOnSystemContext = Bool("Toolkit.PathsBasedOnSystemContext") ?? false;

            const string defaultMsiParams = "REBOOT=ReallySuppress /QN";
            if (Str("MSI.InstallParams") is { Length: > 0 } msiInstall && !msiInstall.Equals(defaultMsiParams, StringComparison.OrdinalIgnoreCase))
            {
                t.MsiInstallParams = msiInstall;
            }

            if (Str("MSI.SilentParams") is { Length: > 0 } msiSilent && !msiSilent.Equals(defaultMsiParams, StringComparison.OrdinalIgnoreCase))
            {
                t.MsiSilentParams = msiSilent;
            }

            if (Str("MSI.UninstallParams") is { Length: > 0 } msiUninstall && !msiUninstall.Equals(defaultMsiParams, StringComparison.OrdinalIgnoreCase))
            {
                t.MsiUninstallParams = msiUninstall;
            }

            if (Str("MSI.LoggingOptions") is { Length: > 0 } msiLogOpts && !msiLogOpts.Equals("/L*V", StringComparison.OrdinalIgnoreCase))
            {
                t.MsiLoggingOptions = msiLogOpts;
            }

            if (Str("MSI.LogPath") is { Length: > 0 } msiLogPath)
            {
                t.MsiLogPath = msiLogPath;
            }

            if (Str("MSI.LogPathNoAdminRights") is { Length: > 0 } msiLogPathNoAdmin)
            {
                t.MsiLogPathNoAdminRights = msiLogPathNoAdmin;
            }

            if (Int("MSI.MutexWaitTime") is > 0 and not 600 and var mutexWait)
            {
                t.MsiMutexWaitTimeSeconds = mutexWait;
            }

            if (Str("Toolkit.CachePath") is { Length: > 0 } cachePath
                && !cachePath.Equals("$envProgramData\\SoftwareCache", StringComparison.OrdinalIgnoreCase)
                && !cachePath.Equals("$env:ProgramData\\SoftwareCache", StringComparison.OrdinalIgnoreCase))
            {
                t.CachePath = cachePath;
            }

            if (Str("Toolkit.CachePathNoAdminRights") is { Length: > 0 } cacheNoAdmin
                && !cacheNoAdmin.Equals("$envLocalAppData\\SoftwareCache", StringComparison.OrdinalIgnoreCase)
                && !cacheNoAdmin.Equals("$env:LocalAppData\\SoftwareCache", StringComparison.OrdinalIgnoreCase))
            {
                t.CachePathNoAdminRights = cacheNoAdmin;
            }

            if (Str("Toolkit.TempPath") is { Length: > 0 } tempPath
                && !tempPath.Equals("$envTemp", StringComparison.OrdinalIgnoreCase)
                && !tempPath.Equals("$env:Temp", StringComparison.OrdinalIgnoreCase))
            {
                t.TempPath = tempPath;
            }

            if (Str("Toolkit.TempPathNoAdminRights") is { Length: > 0 } tempNoAdmin
                && !tempNoAdmin.Equals("$envTemp", StringComparison.OrdinalIgnoreCase)
                && !tempNoAdmin.Equals("$env:Temp", StringComparison.OrdinalIgnoreCase))
            {
                t.TempPathNoAdminRights = tempNoAdmin;
            }

            if (Str("Toolkit.RegPath") is { Length: > 0 } regPath && !regPath.Equals("HKLM:\\SOFTWARE", StringComparison.OrdinalIgnoreCase))
            {
                t.RegPath = regPath;
            }

            if (Str("Toolkit.RegPathNoAdminRights") is { Length: > 0 } regNoAdmin && !regNoAdmin.Equals("HKCU:\\SOFTWARE", StringComparison.OrdinalIgnoreCase))
            {
                t.RegPathNoAdminRights = regNoAdmin;
            }

            t.BalloonNotifications = Bool("UI.BalloonNotifications") ?? true;
            if (Str("UI.DialogStyle") is { Length: > 0 } style)
            {
                t.DialogStyle = style;
            }

            if (FormatImportedAccent(Psd1Reader.Get(data, "UI.FluentAccentColor")) is { Length: > 0 } accentHex)
            {
                t.FluentAccentColor = accentHex;
            }

            if (FormatImportedAccent(Psd1Reader.Get(data, "UI.FluentAccentColorDark")) is { Length: > 0 } darkHex
                && !string.Equals(darkHex, t.FluentAccentColor, StringComparison.OrdinalIgnoreCase))
            {
                t.FluentAccentColorDark = darkHex;
            }

            if (Str("UI.LanguageOverride") is { Length: > 0 } language)
            {
                t.LanguageOverride = language;
            }

            if (Int("UI.DefaultTimeout") is > 0 and not 3300 and var timeout)
            {
                t.DialogTimeoutSeconds = timeout;
            }

            if (Int("UI.DefaultExitCode") is not null and not 1618 and var defaultExit)
            {
                t.DefaultExitCode = defaultExit;
            }

            if (Int("UI.DeferExitCode") is not null and not 1602 and var deferExit)
            {
                t.DeferExitCode = deferExit;
            }

            if (Int("UI.PromptToSaveTimeout") is > 0 and not 120 and var saveTimeout)
            {
                t.PromptToSaveTimeoutSeconds = saveTimeout;
            }

            if (Int("UI.DefaultPromptPersistInterval") is > 0 and not 60 and var promptPersist)
            {
                t.PromptPersistIntervalSeconds = promptPersist;
            }

            if (Int("UI.RestartPromptPersistInterval") is > 0 and not 600 and var restartPersist)
            {
                t.RestartPromptPersistIntervalSeconds = restartPersist;
            }

            var logo = CustomAsset(folder, Str("Assets.Logo"), DefaultAppIconSha256s);
            var logoDark = CustomAsset(folder, Str("Assets.LogoDark"), DefaultAppIconSha256s);
            if (AppIcon.IsSupportedPath(logo))
            {
                project.App.IconPath = logo;
                if (AppIcon.IsSupportedPath(logoDark) && !string.Equals(logoDark, logo, StringComparison.OrdinalIgnoreCase))
                {
                    project.App.DarkIconPath = logoDark;
                }
            }
            else if (AppIcon.IsSupportedPath(logoDark))
            {
                project.App.IconPath = logoDark;
            }
            else if (logo.Length > 0 || logoDark.Length > 0)
            {
                var unsupported = logo.Length > 0 ? logo : logoDark;
                result.Add(IssueSeverity.Warning, $"Skipped custom logo {Path.GetFileName(unsupported)}: Packwright app icons must be PNG or JPG.");
            }

            var taskbarIcon = CustomAsset(folder, Str("Assets.TaskbarIcon"), DefaultAppIconSha256s);
            if (AppIcon.IsSupportedTaskbarIconPath(taskbarIcon))
            {
                project.App.TaskbarIconPath = taskbarIcon;
            }
            else if (taskbarIcon.Length > 0)
            {
                result.Add(IssueSeverity.Warning, $"Skipped custom taskbar icon {Path.GetFileName(taskbarIcon)}: Packwright taskbar icons must be PNG, JPG or ICO.");
            }

            t.BannerPath = CustomAsset(folder, Str("Assets.Banner"), DefaultBannerSha256s);
        }

        var strings = Path.Combine(folder, "Strings", "strings.psd1");
        if (File.Exists(strings))
        {
            var data = Psd1Reader.Read(TextFiles.Read(strings));
            if (Psd1Reader.GetString(data, "CloseAppsPrompt.CustomMessage") is { Length: > 0 } message)
            {
                project.Experience.WelcomeCustomMessage = message;
            }

            if (Psd1Reader.GetString(data, "CloseAppsPrompt.Fluent.DialogMessage.Install") is { Length: > 0 } closeMsg
                && !IsDefaultWording(closeMsg, Psd1Patcher.DefaultWelcomeCloseMessage, "Please save your work before continuing as the following applications will be closed automatically."))
            {
                project.Experience.Wording.WelcomeCloseMessage = closeMsg;
            }

            if (Psd1Reader.GetString(data, "CloseAppsPrompt.Fluent.DialogMessageNoProcesses.Install") is { Length: > 0 } noProcMsg
                && !IsDefaultWording(noProcMsg, Psd1Patcher.DefaultWelcomeNoProcessesMessage(DeploymentType.Install), "Please select Install to continue with the installation."))
            {
                project.Experience.Wording.WelcomeNoProcessesMessage = noProcMsg;
            }

            if (Psd1Reader.GetString(data, "RestartPrompt.Message.Install") is { Length: > 0 } restartMsg
                && !IsDefaultWording(restartMsg, Psd1Patcher.DefaultRestartMessage(DeploymentType.Install), "In order for the installation to complete, you must restart your computer."))
            {
                project.Experience.Wording.RestartMessage = restartMsg;
            }

            if (Psd1Reader.GetString(data, "BlockExecutionText.Message.Install") is { Length: > 0 } blockMsg
                && !IsDefaultWording(blockMsg, Psd1Patcher.DefaultBlockExecutionMessage(DeploymentType.Install), "Launching this application has been temporarily blocked so that an installation operation can complete."))
            {
                project.Experience.Wording.BlockExecutionMessage = blockMsg;
            }
        }

        foreach (var extDir in Directory.EnumerateDirectories(folder, "PSAppDeployToolkit.*", SearchOption.TopDirectoryOnly).Order(StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(extDir);
            if (!ExtensionLibrary.IsValidName(name) || ExtensionLibrary.ValidateFolder(extDir) is not null)
            {
                continue;
            }

            var isDefaultExtensions = string.Equals(name, "PSAppDeployToolkit.Extensions", StringComparison.OrdinalIgnoreCase);
            if (isDefaultExtensions && !HasCustomExtensionContent(extDir))
            {
                continue;
            }

            t.Extensions.Add(extDir);
        }
    }

    /// <summary>
    /// True when the default <c>PSAppDeployToolkit.Extensions</c> folder contains user-authored code:
    /// any .ps1 files (for example under Public\ or Private\), any non-wildcard FunctionsToExport entry
    /// in its .psd1, or any function definition parsed from its .psm1 (ignoring comments and placeholder stubs).
    /// </summary>
    private static bool HasCustomExtensionContent(string extDir)
    {
        try
        {
            if (Directory.EnumerateFiles(extDir, "*.ps1", SearchOption.AllDirectories)
                .Any(f => !PlaceholderFiles.Contains(Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)))
            {
                return true;
            }

            foreach (var psd1 in Directory.EnumerateFiles(extDir, "*.psd1", SearchOption.TopDirectoryOnly))
            {
                var data = Psd1Reader.Read(TextFiles.Read(psd1));
                var exports = Psd1Reader.Get(data, "FunctionsToExport");
                if (exports is string single && !string.IsNullOrWhiteSpace(single) && single.Trim() != "*")
                {
                    return true;
                }

                if (exports is object?[] list && list.OfType<string>().Any(s => !string.IsNullOrWhiteSpace(s) && s.Trim() != "*"))
                {
                    return true;
                }
            }

            foreach (var psm1 in Directory.EnumerateFiles(extDir, "*.psm1", SearchOption.TopDirectoryOnly))
            {
                var ast = ScriptSyntax.Parse(TextFiles.Read(psm1)).Tree;
                var functions = ast.FindAll(a => a is FunctionDefinitionAst, searchNestedScriptBlocks: true)
                    .Cast<FunctionDefinitionAst>()
                    .ToList();
                if (functions.Count > 0)
                {
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return false;
    }

    private static bool IsDefaultWording(string actual, params string[] defaults) =>
        defaults.Any(d => string.Equals(actual.Trim(), d.Trim(), StringComparison.OrdinalIgnoreCase));

    private static string CustomAsset(string folder, string? configured, IReadOnlyList<string> defaultHashes)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return string.Empty;
        }

        var relative = configured.Trim().Replace('\\', Path.DirectorySeparatorChar);
        string path;
        try
        {
            path = Path.GetFullPath(Path.Combine(folder, "Config", relative));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Empty;
        }

        if (!File.Exists(path))
        {
            return string.Empty;
        }

        try
        {
            using var stream = File.OpenRead(path);
            var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
            return defaultHashes.Contains(hash, StringComparer.OrdinalIgnoreCase) ? string.Empty : path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private static string FormatImportedAccent(object? raw)
    {
        if (raw is long l)
        {
            var u = (uint)l;
            var alpha = u >> 24;
            return alpha is 0 or 0xFF
                ? "#" + (u & 0xFFFFFF).ToString("X6", CultureInfo.InvariantCulture)
                : "#" + u.ToString("X8", CultureInfo.InvariantCulture);
        }

        var text = (raw?.ToString() ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return string.Empty;
        }

        var hex = text.StartsWith('#') ? text[1..]
            : text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..]
            : null;
        if (hex is not null && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed))
        {
            if (hex.Length == 6 || (hex.Length == 8 && (parsed >> 24) == 0xFF))
            {
                return "#" + (parsed & 0xFFFFFF).ToString("X6", CultureInfo.InvariantCulture);
            }

            if (hex.Length == 8)
            {
                return "#" + parsed.ToString("X8", CultureInfo.InvariantCulture);
            }
        }

        return text;
    }

    /// <summary>Fills in empty details and detection from the main installer once the steps are known.</summary>
    private static void CompleteFromInstallers(PackageProject project, string? packageFolder = null)
    {
        var installerSteps = project.Install.Main.Where(s => s.Type is "msi" or "msi-user" or "exe" or "exe-user" or "msix-install").ToList();
        var installers = new List<InstallerAnalysis>();
        foreach (var step in installerSteps)
        {
            var rawPath = step.Get("FilePath").Length > 0 ? step.Get("FilePath") : step.Get("PackagePath");
            var fileName = Path.GetFileName(rawPath.Replace('\\', '/'));
            var file = project.Files.FirstOrDefault(f => f.Analysis is not null && InstallerSwitches.IsSameFile(rawPath, f))
                ?? project.Files.FirstOrDefault(f => f.Analysis is not null && f.FileName.Equals(fileName, StringComparison.OrdinalIgnoreCase));
            var analysis = file?.Analysis ?? TryAnalyzeSubfolderInstaller(packageFolder, rawPath);
            if (analysis is null)
            {
                continue;
            }

            installers.Add(analysis);
            if (installers.Count > 1)
            {
                continue;
            }

            var app = project.App;
            if (string.IsNullOrWhiteSpace(app.Name) && !string.IsNullOrWhiteSpace(analysis.BestName))
            {
                var vendor = ProjectFactory.CleanVendor(analysis.BestPublisher);
                app.Vendor = string.IsNullOrWhiteSpace(app.Vendor) ? vendor : app.Vendor;
                app.Name = ProjectFactory.CleanProductName(analysis.BestName, vendor, analysis.BestVersion);
            }

            if (string.IsNullOrWhiteSpace(app.Version))
            {
                app.Version = analysis.BestVersion;
            }

            if (project.Detection.Rules.Count == 0)
            {
                ProjectFactory.AddDefaultDetection(project, analysis);
            }
        }

        // The first installer can be for a runtime or another app this one needs, whose icon would be wrong.
        var name = project.App.Name.Trim();
        bool IsApp(InstallerAnalysis a) => name.Length > 0 && a.BestName.Length > 0 && (a.BestName.Contains(name, StringComparison.OrdinalIgnoreCase) || name.Contains(a.BestName, StringComparison.OrdinalIgnoreCase));
        var own = installers.FirstOrDefault(IsApp)
            ?? (installers.Where(a => !InstalledAppNames.IsPrerequisite(a.BestName)).DistinctBy(a => a.FileName, StringComparer.OrdinalIgnoreCase).ToList() is [var only] ? only : null);
        if (own is not null)
        {
            ProjectFactory.TakeIcon(project, own);
        }
    }

    private static InstallerAnalysis? TryAnalyzeSubfolderInstaller(string? packageFolder, string rawPath)
    {
        if (string.IsNullOrWhiteSpace(packageFolder) || string.IsNullOrWhiteSpace(rawPath) || rawPath.Contains('$'))
        {
            return null;
        }

        try
        {
            var filesDir = Path.GetFullPath(Path.Combine(packageFolder, "Files"));
            var relative = rawPath.Trim().Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            var candidate = Path.GetFullPath(Path.Combine(filesDir, relative));
            if (!candidate.StartsWith(filesDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(candidate)
                || !IsInstallerFile(candidate))
            {
                return null;
            }

            return InstallerAnalyzer.Analyze(candidate);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
