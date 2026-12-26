using System.Management.Automation.Language;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Packwright.Core.Analysis;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.Core.Packaging;

/// <summary>What an upgrade test should find, going by the two packages and the upgrade rules.</summary>
public enum UpgradeExpectation
{
    /// <summary>An older version makes way for this one.</summary>
    Upgrade,

    /// <summary>The same version is installed again.</summary>
    Reinstall,

    /// <summary>A newer version stays, and the package finishes successfully.</summary>
    Keep,

    /// <summary>A newer version stays, and the package reports an error.</summary>
    Stop,

    /// <summary>A newer version is there, and no rule says what to do, so the installer decides.</summary>
    Installer,

    /// <summary>The previous package doesn't give a version that can be compared.</summary>
    Unknown,

    /// <summary>Another app, which an upgrade rule removes.</summary>
    RemoveLegacy,

    /// <summary>Another app, which no rule mentions, so it stays.</summary>
    SideBySide,
}

/// <summary>A built package chosen to be installed first in an upgrade test. Only read, never copied or changed.</summary>
public sealed class PreviousPackage
{
    private PreviousPackage()
    {
    }

    /// <summary>The folder that holds Invoke-AppDeployToolkit.exe.</summary>
    public string Folder { get; private init; } = string.Empty;

    public string Vendor { get; private init; } = string.Empty;

    public string Name { get; private init; } = string.Empty;

    public string Version { get; private init; } = string.Empty;

    /// <summary>The build's ID, when Packwright built the package and its Sandbox folder is still beside it.</summary>
    public Guid? BuildId { get; private init; }

    /// <summary>The Sandbox folder of the build, with the detection test for the package. Null for other packages.</summary>
    public string? SandboxFolder { get; private init; }

    /// <summary>The MSI files in the package, for apps that changed their name but kept their upgrade code.</summary>
    public IReadOnlyList<InstallerAnalysis> Msis { get; private init; } = [];

    /// <summary>Identifies the deployment script and the names and sizes of the package's files.</summary>
    public string Fingerprint { get; private init; } = string.Empty;

    public string Title => Version.Length > 0 ? $"{Name} {Version}" : Name;

    /// <summary>
    /// Reads the package in <paramref name="folder"/>, which can be the package itself or the output folder of a build.
    /// Throws <see cref="InvalidOperationException"/> with the reason when there's no package to use.
    /// </summary>
    public static PreviousPackage Read(string folder)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder.Trim()));
        var package = new[] { root, Path.Combine(root, "Package") }.FirstOrDefault(f => File.Exists(Path.Combine(f, IntuneArtifacts.SetupFile)));
        if (package is null)
        {
            throw new InvalidOperationException(Directory.Exists(root)
                ? $"There's no built package in {root}. Choose the output folder of an earlier build, or the folder that holds {IntuneArtifacts.SetupFile}."
                : $"The previous package isn't at {root} any more. Choose it again.");
        }

        var script = Path.Combine(package, "Invoke-AppDeployToolkit.ps1");
        if (!File.Exists(script))
        {
            throw new InvalidOperationException($"The package in {package} has no Invoke-AppDeployToolkit.ps1, so it can't be installed.");
        }

        try
        {
            var details = ReadDetails(script);
            var name = details.GetValueOrDefault("AppName", string.Empty);
            var fallbackName = string.Equals(Path.GetFileName(root), "Package", StringComparison.OrdinalIgnoreCase)
                && Path.GetDirectoryName(root) is { } parent && Path.GetFileName(parent) is { Length: > 0 } parentName
                    ? parentName
                    : Path.GetFileName(root);
            var sandbox = Path.Combine(Path.GetDirectoryName(package) ?? package, "Sandbox");
            var hasTest = File.Exists(Path.Combine(sandbox, "Test-Detection.ps1")) && File.Exists(Path.Combine(sandbox, "test-config.json"));
            return new PreviousPackage
            {
                Folder = package,
                Vendor = details.GetValueOrDefault("AppVendor", string.Empty),
                Name = name.Length > 0 ? name : fallbackName,
                Version = details.GetValueOrDefault("AppVersion", string.Empty),
                BuildId = hasTest ? ReadBuildId(sandbox) : null,
                SandboxFolder = hasTest ? sandbox : null,
                Msis = ReadMsis(Path.Combine(package, "Files")),
                Fingerprint = Fingerprinted(package, script),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Couldn't read the package in {package}: {ex.Message}", ex);
        }
    }

    private static readonly EnumerationOptions SafeEnumeration = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    /// <summary>A package rarely holds more than a few. One that can't be read doesn't stop the test.</summary>
    private static List<InstallerAnalysis> ReadMsis(string files) => !Directory.Exists(files) ? []
        : Directory.EnumerateFiles(files, "*.msi", SafeEnumeration)
            .Take(20)
            .Select(TryAnalyzeMsi)
            .OfType<InstallerAnalysis>()
            .Where(a => a.Kind == InstallerKind.Msi)
            .ToList();

    private static InstallerAnalysis? TryAnalyzeMsi(string path)
    {
        try
        {
            return InstallerAnalyzer.Analyze(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The plain text values of $adtSession. The script is only parsed, never run.</summary>
    private static Dictionary<string, string> ReadDetails(string script)
    {
        var details = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var session = ScriptSyntax.Parse(File.ReadAllText(script), remember: false).Tree
            .FindAll(a => a is AssignmentStatementAst { Left: VariableExpressionAst { VariablePath.UserPath: "adtSession" } }, searchNestedScriptBlocks: false)
            .Cast<AssignmentStatementAst>()
            .Select(a => a.Right.Find(x => x is HashtableAst, searchNestedScriptBlocks: false) as HashtableAst)
            .FirstOrDefault(h => h is not null);
        foreach (var (key, value) in session?.KeyValuePairs ?? [])
        {
            if (key is StringConstantExpressionAst name && value is PipelineAst { PipelineElements: [CommandExpressionAst { Expression: StringConstantExpressionAst text }] })
            {
                details[ScriptSyntax.Restore(name.Value)] = ScriptSyntax.Restore(text.Value).Trim();
            }
        }

        return details;
    }

    private static Guid? ReadBuildId(string sandbox)
    {
        try
        {
            using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(sandbox, "test-config.json")));
            return config.RootElement.ValueKind == JsonValueKind.Object && config.RootElement.TryGetProperty("buildId", out var id)
                && id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var guid) ? guid : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Fingerprinted(string package, string script)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(File.ReadAllBytes(script));
        foreach (var file in new DirectoryInfo(package).EnumerateFiles("*", SafeEnumeration).OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase))
        {
            hash.AppendData(Encoding.UTF8.GetBytes($"{Path.GetRelativePath(package, file.FullName).ToUpperInvariant()}|{file.Length}\n"));
        }

        return Convert.ToHexString(hash.GetHashAndReset(), 0, 12);
    }
}

/// <summary>
/// Prepares the test of an upgrade in Windows Sandbox: the previous package is installed first and the built one over it.
/// The previous package is shared from where it is and read-only, so it never becomes part of the build.
/// </summary>
public static class UpgradeTest
{
    public const string RunnerFileName = "Run-UpgradeTest.ps1";

    public const string ConfigFileName = "upgrade-config.json";

    /// <summary>The folder with the detection test and settings of the previous package. It holds no installer.</summary>
    public const string PreviousFolderName = "Previous";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>Why <paramref name="previous"/> can't be tested against the build in <paramref name="output"/>. Null when it can.</summary>
    public static string? Problem(PackageProject project, PreviousPackage previous, string? output)
    {
        static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + Path.DirectorySeparatorChar;
        static bool Inside(string path, string folder) => Full(path).StartsWith(Full(folder), StringComparison.OrdinalIgnoreCase);

        if ((!string.IsNullOrWhiteSpace(output) && Inside(previous.Folder, Path.Combine(output, "Package")))
            || (previous.BuildId is { } id && id == project.Status.LastBuildId))
        {
            return "That's the package you're testing. Choose a package of an earlier version, from another output folder.";
        }

        var source = project.Files.FirstOrDefault(f => f.IsDirectory && Path.IsPathFullyQualified(project.ResolvePath(f.SourcePath))
            && Inside(previous.Folder, project.ResolvePath(f.SourcePath)));
        return source is null ? null
            : $"That package is inside {source.FileName}, which this package copies, so it would end up in the new .intunewin. Move it somewhere else first.";
    }

    /// <summary>What should happen when this package is installed on a device that has <paramref name="previous"/>.</summary>
    public static UpgradeExpectation Expect(PackageProject project, PreviousPackage previous) => Expect(project, UpgradePlan.For(project), previous).Expected;

    private static (UpgradeExpectation Expected, UpgradeRule Identity) Expect(PackageProject project, UpgradePlan plan, PreviousPackage previous)
    {
        if (!IsSameApp(project, plan, previous))
        {
            var rule = plan.LegacyApps.FirstOrDefault(r => Names(previous).Any(n => r.Matches(n, previous.Vendor))
                && (r.From.Length == 0 || UpgradePlan.Compare(previous.Version, r.From) >= 0)
                && (r.Below.Length == 0 || UpgradePlan.Compare(previous.Version, r.Below) < 0))
                ?? plan.LegacyApps.FirstOrDefault(r => previous.Msis.Any(m => r.HasProductCode(m.ProductCode)) || r.ProductCodes.Any(c => Mentions(previous, c)));
            return rule is null ? (UpgradeExpectation.SideBySide, new UpgradeRule()) : (UpgradeExpectation.RemoveLegacy, rule);
        }

        // Both packages number the app the way their installers do, so compare those rather than what Installed apps shows.
        var version = project.App.Version.Trim() is { Length: > 0 } own ? own : plan.App.Below;
        return (UpgradePlan.Compare(previous.Version, version) switch
        {
            null => UpgradeExpectation.Unknown,
            < 0 => UpgradeExpectation.Upgrade,
            0 => UpgradeExpectation.Reinstall,
            _ => plan.Newer switch
            {
                NewerVersionAction.Skip => UpgradeExpectation.Keep,
                NewerVersionAction.Stop => UpgradeExpectation.Stop,
                _ => UpgradeExpectation.Installer,
            },
        }, plan.App);
    }

    private static bool IsSameApp(PackageProject project, UpgradePlan plan, PreviousPackage previous)
    {
        static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
        return (Same(previous.Name, project.App.Name) && Same(ProjectFactory.CleanVendor(previous.Vendor), ProjectFactory.CleanVendor(project.App.Vendor)))
            || Names(previous).Any(n => plan.App.Matches(n, previous.Vendor))
            || previous.Msis.Any(m => m.UpgradeCode.Length > 0 && plan.App.UpgradeCodes.Contains(m.UpgradeCode, StringComparer.OrdinalIgnoreCase));
    }

    private static string[] Names(PreviousPackage previous) => [previous.Name, $"{previous.Vendor} {previous.Name}".Trim(), previous.Title];

    /// <summary>A package's own script names the product code it uninstalls.</summary>
    private static bool Mentions(PreviousPackage previous, string code)
    {
        try
        {
            return File.ReadAllText(Path.Combine(previous.Folder, "Invoke-AppDeployToolkit.ps1")).Contains(code.Trim('{', '}'), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>What the test should show, in one sentence, before anyone starts it.</summary>
    public static string Describe(PackageProject project, PreviousPackage previous)
    {
        var app = project.App.NameWithVersion;
        return Expect(project, previous) switch
        {
            UpgradeExpectation.Upgrade => project.Upgrade.Older == OlderVersionAction.Remove
                ? $"The package should uninstall {previous.Title}, then install {app}."
                : $"The installer should replace {previous.Title} with {app}.",
            UpgradeExpectation.Reinstall => $"Both packages are for version {previous.Version}, so the app should simply be installed again.",
            UpgradeExpectation.Keep => $"{previous.Title} is newer, so the package should leave it alone and finish successfully.",
            UpgradeExpectation.Stop => $"{previous.Title} is newer, so the package should leave it alone and stop with exit code {UpgradePlan.NewerVersionExitCode}.",
            UpgradeExpectation.Installer => $"{previous.Title} is newer, and no rule says what to do. The test shows what the installer does.",
            UpgradeExpectation.RemoveLegacy => $"The package should uninstall {previous.Title}, then install {app}.",
            UpgradeExpectation.SideBySide => $"{previous.Title} is another app that no rule mentions, so it should stay installed.",
            _ => $"The version of {previous.Title} can't be compared with {app}. The test shows what happens.",
        };
    }

    /// <summary>
    /// Writes the test's files into <paramref name="sandboxDir"/> and returns its launcher. Only the previous package's
    /// detection test and settings are copied there. Throws <see cref="InvalidOperationException"/> when the two packages
    /// can't be tested together.
    /// </summary>
    public static string Prepare(PackageProject project, string previousFolder, string packageDir, string sandboxDir)
    {
        var previous = PreviousPackage.Read(previousFolder);
        if (Problem(project, previous, Path.GetDirectoryName(Path.GetFullPath(packageDir))) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        var plan = UpgradePlan.For(project);
        var (expected, identity) = Expect(project, plan, previous);
        Directory.CreateDirectory(sandboxDir);
        WritePrevious(previous, Path.Combine(sandboxDir, PreviousFolderName));
        var config = new
        {
            expected = expected.ToString(),
            stopExitCode = UpgradePlan.NewerVersionExitCode,
            exitCodes = new Dictionary<string, string>
            {
                [$"{UpgradePlan.NewerVersionExitCode}"] = "The package stopped because a newer version is installed.",
                [$"{UpgradePlan.UnclearExitCode}"] = "The package stopped because it couldn't tell an installed app apart or read its version. The toolkit log names it.",
                [$"{UpgradePlan.RemovalExitCode}"] = "The package stopped because an app it had to uninstall was still there. The toolkit log names it.",
            },
            previous = new TestInput { App = previous.Title, Version = previous.Version, BuildId = previous.BuildId, Fingerprint = previous.Fingerprint, Folder = previous.Folder },
            target = new TestInput
            {
                App = project.App.NameWithVersion,
                Version = plan.App.Below,
                BuildId = project.Status.LastBuildId,
                Fingerprint = project.Status.LastBuildFingerprint,
                Folder = Path.GetFullPath(packageDir),
            },
            identity = new { name = identity.NamePattern, publisher = identity.PublisherPattern, upgradeCodes = identity.UpgradeCodes, productCodes = identity.ProductCodes },
        };
        File.WriteAllText(Path.Combine(sandboxDir, ConfigFileName), JsonSerializer.Serialize(config, JsonOptions), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(sandboxDir, RunnerFileName), UpgradeRunner.Script, new UTF8Encoding(true));
        var launcher = Path.Combine(sandboxDir, SandboxConfig.FileName(TestScenario.Upgrade));
        File.WriteAllText(launcher, SandboxConfig.UpgradeWsb(packageDir, sandboxDir, previous.Folder), new UTF8Encoding(false));
        return launcher;
    }

    private static void WritePrevious(PreviousPackage previous, string folder)
    {
        Directory.CreateDirectory(folder);
        string[] names = ["test-config.json", "Test-Detection.ps1", DetectionTestGenerator.DetectionScriptFileName];
        foreach (var name in names)
        {
            var target = Path.Combine(folder, name);
            if (previous.SandboxFolder is { } source && File.Exists(Path.Combine(source, name)))
            {
                FileTree.Copy(Path.Combine(source, name), target);
            }
            else
            {
                FileTree.DeleteFile(target);
            }
        }

        if (previous.SandboxFolder is null)
        {
            var unknown = new PackageProject();
            unknown.App.Name = previous.Name;
            unknown.App.Version = previous.Version;
            File.WriteAllText(Path.Combine(folder, names[0]), SandboxConfig.TestConfigJson(unknown), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(folder, names[1]), AnyNewEntry, new UTF8Encoding(true));
        }
    }

    /// <summary>For a package without a detection test of its own: a new entry in Installed apps has to do.</summary>
    private const string AnyNewEntry = """
        # The previous package has no detection test, so the test looks for a new entry in Installed apps.
        function Test-PackwrightDetection
        {
            $new = @(Get-UninstallEntries | Where-Object { -not $_.hidden -and $cleanKeys -notcontains $_.key })
            $detail = if ($new.Count -gt 0) { "Found $(($new | ForEach-Object { "$($_.name) $($_.version)".Trim() }) -join ', ')." } else { 'Nothing new was found.' }
            [pscustomobject]@{ detected = ($new.Count -gt 0); rules = @([pscustomobject]@{ rule = 'A new entry in Installed apps'; passed = ($new.Count -gt 0); detail = $detail }) }
        }
        """;
}
