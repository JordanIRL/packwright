using System.Globalization;
using System.Management.Automation.Language;
using System.Text.RegularExpressions;
using Packwright.Core.Analysis;
using Packwright.Core.Models;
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
        var text = File.ReadAllText(scriptPath);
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

        var ast = Parser.ParseInput(script, out var tokens, out var errors);
        if (errors.Length > 0)
        {
            foreach (var e in errors.Take(5))
            {
                result.Add(IssueSeverity.Error, $"The script has a syntax error: {e.Message}", e.Extent.StartLineNumber);
            }

            return result;
        }

        var importer = new Importer(script, ast, tokens, result, packageFolder);
        importer.Run();

        if (packageFolder is not null && result.Format == ScriptFormat.V4)
        {
            ImportToolkitSettings(project, packageFolder, result);
        }

        if (result.Success)
        {
            CompleteFromInstallers(project);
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
            var data = Psd1Reader.Read(File.ReadAllText(config));
            string? Str(string path) => Psd1Reader.GetString(data, path);
            bool? Bool(string path) => Psd1Reader.GetBool(data, path);

            if (Str("Toolkit.CompanyName") is { Length: > 0 } company && company != "PSAppDeployToolkit")
            {
                t.CompanyName = company;
            }

            if (Str("Toolkit.LogPath") is { Length: > 0 } logPath
                && !logPath.Equals("$envWinDir\\Logs\\Software", StringComparison.OrdinalIgnoreCase)
                && !logPath.Equals("$env:SystemRoot\\Logs\\Software", StringComparison.OrdinalIgnoreCase))
            {
                t.LogPath = logPath;
            }

            t.LogToHierarchy = Bool("Toolkit.LogToHierarchy") ?? false;
            t.LogToSubfolder = !t.LogToHierarchy && (Bool("Toolkit.LogToSubfolder") ?? false);
            t.CompressLogs = Bool("Toolkit.CompressLogs") ?? false;
            t.LogDebugMessage = Bool("Toolkit.LogDebugMessage") ?? false;
            if (Str("Toolkit.FileCopyMode") is { Length: > 0 } copyMode && !copyMode.Equals("Native", StringComparison.OrdinalIgnoreCase))
            {
                t.FileCopyMode = copyMode;
            }

            t.PathsBasedOnSystemContext = Bool("Toolkit.PathsBasedOnSystemContext") ?? false;
            t.BalloonNotifications = Bool("UI.BalloonNotifications") ?? true;
            if (Str("UI.DialogStyle") is { Length: > 0 } style)
            {
                t.DialogStyle = style;
            }

            if (Psd1Reader.Get(data, "UI.FluentAccentColor") is { } accent and not "")
            {
                t.FluentAccentColor = accent is long l ? "#" + (l & 0xFFFFFF).ToString("X6", CultureInfo.InvariantCulture) : accent.ToString() ?? string.Empty;
            }

            if (Psd1Reader.Get(data, "UI.FluentAccentColorDark") is { } darkAccent and not "")
            {
                var darkHex = darkAccent is long dl ? "#" + (dl & 0xFFFFFF).ToString("X6", CultureInfo.InvariantCulture) : darkAccent.ToString() ?? string.Empty;
                if (!string.Equals(darkHex, t.FluentAccentColor, StringComparison.OrdinalIgnoreCase))
                {
                    t.FluentAccentColorDark = darkHex;
                }
            }

            if (Str("UI.LanguageOverride") is { Length: > 0 } language)
            {
                t.LanguageOverride = language;
            }

            if (Psd1Reader.Get(data, "UI.DefaultTimeout") is long timeout && timeout != 3300 && timeout is > 0 and <= int.MaxValue)
            {
                t.DialogTimeoutSeconds = (int)timeout;
            }

            var logo = CustomAsset(folder, Str("Assets.Logo"), DefaultAppIconSha256s);
            var logoDark = CustomAsset(folder, Str("Assets.LogoDark"), DefaultAppIconSha256s);
            if (AppIcon.IsSupportedPath(logo))
            {
                project.App.IconPath = logo;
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

            t.BannerPath = CustomAsset(folder, Str("Assets.Banner"), DefaultBannerSha256s);
        }

        var strings = Path.Combine(folder, "Strings", "strings.psd1");
        if (File.Exists(strings))
        {
            var data = Psd1Reader.Read(File.ReadAllText(strings));
            if (Psd1Reader.GetString(data, "CloseAppsPrompt.CustomMessage") is { Length: > 0 } message)
            {
                project.Experience.WelcomeCustomMessage = message;
            }
        }

        if (Directory.Exists(Path.Combine(folder, "PSAppDeployToolkit.Extensions"))
            && Directory.EnumerateFiles(Path.Combine(folder, "PSAppDeployToolkit.Extensions"), "*.psm1").Any(f =>
            {
                var text = File.ReadAllText(f);
                return text.Contains("function ", StringComparison.OrdinalIgnoreCase)
                    && Regex.Matches(text, @"^function\s", RegexOptions.Multiline | RegexOptions.IgnoreCase).Count > 2;
            }))
        {
            result.Add(IssueSeverity.Warning, "The package has custom functions in PSAppDeployToolkit.Extensions. Copy that folder into your toolkit template if the script uses them.");
        }
    }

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

        using var stream = File.OpenRead(path);
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
        return defaultHashes.Contains(hash, StringComparer.OrdinalIgnoreCase) ? string.Empty : path;
    }

    /// <summary>Fills in empty details and detection from the main installer once the steps are known.</summary>
    private static void CompleteFromInstallers(PackageProject project)
    {
        var installerSteps = project.Install.Main.Where(s => s.Type is "msi" or "exe" or "msix-install").ToList();
        foreach (var step in installerSteps)
        {
            var fileName = Path.GetFileName((step.Get("FilePath").Length > 0 ? step.Get("FilePath") : step.Get("PackagePath")).Replace('\\', '/'));
            var file = project.Files.FirstOrDefault(f => f.Analysis is not null && f.FileName.Equals(fileName, StringComparison.OrdinalIgnoreCase));
            if (file?.Analysis is not { } analysis)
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

            break;
        }
    }
}
