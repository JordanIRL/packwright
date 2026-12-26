using System.Text.RegularExpressions;
using Packwright.Core.Analysis;
using Packwright.Core.Models;

namespace Packwright.Core.Generation;

/// <summary>How an upgrade rule recognises one app on a device, and which versions of it the rule is for.</summary>
public sealed class UpgradeRule
{
    /// <summary>The app as people read it, such as "Contoso Agent".</summary>
    public string Label { get; init; } = string.Empty;

    /// <summary>True for the app in this package, false for another app it replaces.</summary>
    public bool IsApp { get; init; }

    /// <summary>A regular expression for the name in Installed apps, in any version. Empty when only codes identify it.</summary>
    public string NamePattern { get; init; } = string.Empty;

    /// <summary>The publisher as people read it.</summary>
    public string Publisher { get; init; } = string.Empty;

    /// <summary>A regular expression for the publisher. Empty when it isn't known.</summary>
    public string PublisherPattern { get; init; } = string.Empty;

    /// <summary>The app's own key under Uninstall, when its installer writes no publisher there.</summary>
    public string EntryKey { get; init; } = string.Empty;

    public IReadOnlyList<string> UpgradeCodes { get; init; } = [];

    public IReadOnlyList<string> ProductCodes { get; init; } = [];

    /// <summary>The oldest version the rule is for. Empty for no limit.</summary>
    public string From { get; init; } = string.Empty;

    /// <summary>The rule is for versions before this one. For the app itself it's the version being installed.</summary>
    public string Below { get; init; } = string.Empty;

    /// <summary>Arguments for an EXE uninstaller, in place of its own.</summary>
    public string Arguments { get; init; } = string.Empty;

    public string AdditionalArguments { get; init; } = string.Empty;

    public bool WaitForChildProcesses { get; init; }

    public LegacyApp? Source { get; init; }

    /// <summary>True when a name and publisher, or an MSI code, say which app this is.</summary>
    public bool CanIdentify => UpgradeCodes.Count > 0 || ProductCodes.Count > 0 || (NamePattern.Length > 0 && PublisherPattern.Length > 0);

    /// <summary>True for an app with this name and publisher. An app without a publisher never matches by name.</summary>
    public bool Matches(string? name, string? publisher) =>
        NamePattern.Length > 0 && PublisherPattern.Length > 0
        && IsMatch(NamePattern, name) && IsMatch(PublisherPattern, publisher);

    public bool HasProductCode(string? code) => Guid.TryParse(code?.Trim(), out var guid) && ProductCodes.Any(c => Guid.TryParse(c, out var own) && own == guid);

    internal static bool IsMatch(string pattern, string? text)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(text)
                && Regex.IsMatch(text.Trim(), pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}

/// <summary>One thing the package does to another version or app, ready to show before anyone builds it.</summary>
public sealed record UpgradeAction(string Title, string Publisher, string Identity, string Versions, IReadOnlyList<string> Commands)
{
    public string CommandText => string.Join(Environment.NewLine, Commands);
}

/// <summary>
/// What the package's upgrade rules look for on a device and do about it. The deployment script, the checks before a
/// build, the Upgrade page and the upgrade test all use this plan, so they agree on what counts as the same app.
/// </summary>
public sealed class UpgradePlan
{
    /// <summary>Exit code when a newer version is installed and the package is set to stop.</summary>
    public const int NewerVersionExitCode = 69001;

    /// <summary>Exit code when an installed app can't be told apart, or its version can't be read. Nothing was changed.</summary>
    public const int UnclearExitCode = 69002;

    /// <summary>Exit code when an older version or a replaced app is still installed after its uninstall.</summary>
    public const int RemovalExitCode = 69003;

    private UpgradePlan()
    {
    }

    public OlderVersionAction Older { get; private init; }

    public NewerVersionAction Newer { get; private init; }

    /// <summary>The app in this package. Always known, even when no rule uses it.</summary>
    public UpgradeRule App { get; private init; } = new();

    public IReadOnlyList<UpgradeRule> LegacyApps { get; private init; } = [];

    /// <summary>Windows replaces an older MSIX package itself, and a patch has no version of its own to compare.</summary>
    public bool InstallerKindHandlesVersions { get; private init; }

    /// <summary>
    /// True when nothing says yet which version Installed apps shows for this installer, so the version of the installer
    /// itself is used. An EXE can register a shorter or a different one.
    /// </summary>
    public bool VersionIsAssumed { get; private init; }

    public bool ChecksVersions => Older != OlderVersionAction.Installer || Newer != NewerVersionAction.Installer;

    public bool IsActive => ChecksVersions || LegacyApps.Count > 0;

    /// <summary>True when the package uninstalls something before it installs.</summary>
    public bool RemovesApps => Older == OlderVersionAction.Remove || LegacyApps.Count > 0;

    /// <summary>The rules the script checks, with the app itself first.</summary>
    public IEnumerable<UpgradeRule> Rules => ChecksVersions ? LegacyApps.Prepend(App) : LegacyApps;

    public static UpgradePlan For(PackageProject project)
    {
        var settings = project.Upgrade;
        var installer = InstallerSwitches.MainInstaller(project);
        return new UpgradePlan
        {
            Older = settings.Older,
            Newer = settings.Newer,
            App = AppRule(project, installer),
            LegacyApps = settings.LegacyApps.Select(LegacyRule).ToList(),
            InstallerKindHandlesVersions = installer?.Analysis?.Kind is InstallerKind.Msix or InstallerKind.Msp,
            VersionIsAssumed = installer?.Analysis is { Kind: InstallerKind.Exe } exe && DetectionSuggestions.ShownVersion(exe).Length == 0,
        };
    }

    private static UpgradeRule AppRule(PackageProject project, PackageFile? installer)
    {
        var analysis = installer?.Analysis;
        var known = KnownInstallers.FindFor(project, analysis);
        var entry = DetectionSuggestions.Create(project, DetectionKind.UninstallEntry, installer).Rule;

        // Someone may have corrected the name on Detection. A wildcard inside it would match other apps too. Only a version
        // can take the place of the one Packwright puts there.
        var name = entry.DisplayName;
        var match = RemovalPlan.HasVersionInside(name) ? RemovalPlan.VersionInside : "Detection";

        // The name can end with more than the version, as in 3.34.12 'Prizren'. The uninstall step says
        // where the version is and what comes after it.
        if (analysis is { Kind: InstallerKind.Exe, InstalledApp: null } && ProjectFactory.UninstallName(analysis.EntryName, analysis.BestVersion).Name is var stepName
            && stepName.Contains(InstalledAppNames.VersionWildcard, StringComparison.Ordinal)
            && (InstalledAppNames.WithoutWildcards(stepName) + " ").StartsWith(InstalledAppNames.WithoutWildcards(name) + " ", StringComparison.OrdinalIgnoreCase))
        {
            (name, match) = (stepName, RemovalPlan.VersionInside);
        }

        if (project.Detection.Rules.FirstOrDefault(r => r.Kind == DetectionKind.UninstallEntry) is { } detected
            && detected.DisplayName.Trim() is { Length: > 0 } corrected && corrected != entry.DisplayName && !HasWildcard(corrected.TrimEnd('*')))
        {
            name = corrected;
            match = "Detection";
        }

        string[] publishers = [entry.PublisherFilter.Trim('*', ' '), analysis?.BestPublisher ?? string.Empty, project.App.Vendor, .. known?.Publishers ?? []];
        var version = DetectionScriptGenerator.ReadVersion(entry.MinimumVersion);
        var vendor = ProjectFactory.CleanVendor(project.App.Vendor);
        var patterns = new[] { name }.Concat(known?.Names ?? [])
            .Select(n => RemovalPlan.ProductPattern(vendor, n.Trim(), n == name ? match : "Detection", project.App.Version, analysis?.BestVersion, version))
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // The pattern reads versions such as 2.4.1. One with more to it, as in GIMP 2.10.36-1, has to be found as well, and
        // so does another version of it.
        if (analysis is { Kind: InstallerKind.Exe, InstalledApp: null } && patterns.Count > 0
            && RemovalPlan.OwnNamePattern(analysis.EntryName, analysis.BestVersion) is { Pattern.Length: > 0 } own
            && (own.IsJava || !patterns.Any(p => UpgradeRule.IsMatch(p, analysis.EntryName) && UpgradeRule.IsMatch(p, own.AnotherVersion))))
        {
            if (own.IsJava)
            {
                patterns.Clear();
            }

            patterns.Add(own.Pattern);
        }

        var uninstall = InstallerSwitches.UninstallStep(project);
        return new UpgradeRule
        {
            IsApp = true,
            Label = InstalledAppNames.WithoutWildcards(name) is { Length: > 0 } label ? label : project.App.DefaultInstallTitle,
            NamePattern = patterns.Count > 1 ? $"(?:{string.Join("|", patterns)})" : patterns.FirstOrDefault() ?? string.Empty,
            Publisher = publishers.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p))?.Trim() ?? string.Empty,
            PublisherPattern = RemovalPlan.PublisherPattern(publishers),
            EntryKey = RemovalPlan.KeyWithoutPublisher(analysis),
            UpgradeCodes = UpgradeCodesOf(project, analysis),
            Below = version,
            Arguments = uninstall is not null ? uninstall.Get("ArgumentList").Trim()
                : analysis is { Entry.RegistersForAccount: true } ? analysis.SilentUninstallArgs : string.Empty,
            AdditionalArguments = uninstall?.Get("AdditionalArgumentList").Trim() ?? string.Empty,
            WaitForChildProcesses = uninstall?.GetBool("WaitForChildProcesses") == true,
        };
    }

    /// <summary>The upgrade code of the MSI, or of the MSI inside an EXE that detection looks for.</summary>
    private static List<string> UpgradeCodesOf(PackageProject project, InstallerAnalysis? analysis)
    {
        var codes = analysis?.Kind == InstallerKind.Msi
            ? [analysis.UpgradeCode]
            : (analysis?.Options?.Msis ?? [])
                .Where(m => project.Detection.Rules.Any(r => r.Kind == DetectionKind.Msi && SameCode(r.ProductCode, m.ProductCode)))
                .Select(m => m.UpgradeCode);
        return codes.Select(Code).Where(c => c.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static UpgradeRule LegacyRule(LegacyApp app)
    {
        var name = app.Name.Trim();
        var code = Code(app.ProductCode);
        return new UpgradeRule
        {
            Label = name.Length > 0 ? name : code.Length > 0 ? code : "another app",

            // A code says exactly which app it is. A name with it is only for people to read.
            NamePattern = code.Length > 0 || HasWildcard(name) ? string.Empty
                : RemovalPlan.ProductPattern(ProjectFactory.CleanVendor(app.Publisher), name, string.Empty, app.BelowVersion, app.FromVersion),
            Publisher = app.Publisher.Trim(),
            PublisherPattern = RemovalPlan.PublisherPattern(app.Publisher),
            ProductCodes = code.Length > 0 ? [code] : [],
            From = DetectionScriptGenerator.ReadVersion(app.FromVersion),
            Below = DetectionScriptGenerator.ReadVersion(app.BelowVersion),
            Arguments = app.Arguments.Trim(),
            Source = app,
        };
    }

    /// <summary>The app that both Intune and this package would uninstall first. Null when only one of them does.</summary>
    public static string? RemovedByIntune(PackageProject project) =>
        project.Upgrade.RemovesApps ? Validation.UpgradeChecks.RemovedByIntuneToo(project, For(project)).Select(r => r.Name).FirstOrDefault() : null;

    /// <summary>What the package will do, for the Upgrade page. Empty while the installer handles every version.</summary>
    public IReadOnlyList<UpgradeAction> Actions()
    {
        var actions = new List<UpgradeAction>();
        if (Newer != NewerVersionAction.Installer)
        {
            var skip = Newer == NewerVersionAction.Skip;
            actions.Add(new(
                skip ? $"Leave a newer {App.Label} alone and finish" : $"Stop when a newer {App.Label} is installed",
                PublisherText(App), IdentityText(App), $"Newer than {VersionText(App.Below)}",
                [skip ? "Close-ADTSession -ExitCode 0" : $"Close-ADTSession -ExitCode {NewerVersionExitCode}"]));
        }

        if (Older == OlderVersionAction.Remove)
        {
            actions.Add(new($"Uninstall an older {App.Label} first", PublisherText(App), IdentityText(App),
                $"Older than {VersionText(App.Below)}", RemovalCommands(App)));
        }

        // A row someone hasn't finished yet says so itself.
        actions.AddRange(LegacyApps.Where(rule => rule.CanIdentify).Select(rule => new UpgradeAction($"Uninstall {rule.Label} first", PublisherText(rule), IdentityText(rule),
            BoundsText(rule), RemovalCommands(rule))));
        return actions;
    }

    private static string VersionText(string version) => version.Length > 0 ? version : "this version, which isn't known";

    private static string PublisherText(UpgradeRule rule) => rule.Publisher.Length > 0 ? rule.Publisher
        : rule.UpgradeCodes.Count + rule.ProductCodes.Count > 0 ? "Any, as the MSI code identifies it" : "Not known";

    private static string IdentityText(UpgradeRule rule)
    {
        var parts = new List<string>();
        if (rule.UpgradeCodes.Count > 0)
        {
            parts.Add($"MSI upgrade code {string.Join(", ", rule.UpgradeCodes)}");
        }

        if (rule.ProductCodes.Count > 0)
        {
            parts.Add($"MSI product code {string.Join(", ", rule.ProductCodes)}");
        }

        if (rule.NamePattern.Length > 0)
        {
            parts.Add($"{(parts.Count > 0 ? "named" : "Named")} {rule.Label} in Installed apps, in any version");
        }

        return parts.Count > 0 ? string.Join(", or ", parts) : "Not known";
    }

    private static string BoundsText(UpgradeRule rule) => (rule.From.Length > 0, rule.Below.Length > 0) switch
    {
        (true, true) => $"{rule.From} or later, but older than {rule.Below}",
        (true, false) => $"{rule.From} or later",
        (false, true) => $"Older than {rule.Below}",
        _ => "Any version",
    };

    /// <summary>What runs for each kind of copy found. The code or path comes from the copy on the device.</summary>
    private static List<string> RemovalCommands(UpgradeRule rule)
    {
        var commands = new List<string> { "MSI copy: msiexec.exe /x {its product code} /qn" };
        if (rule.ProductCodes.Count > 0)
        {
            return [$"msiexec.exe /x {rule.ProductCodes[0]} /qn"];
        }

        var arguments = $"{rule.Arguments} {rule.AdditionalArguments}".Trim();
        commands.Add(arguments.Length > 0 ? $"EXE copy: its own uninstaller {arguments}" : "EXE copy: its own uninstaller, with the arguments it registered");
        return commands;
    }

    private static bool HasWildcard(string name) => name.Contains('*') || name.Contains('?');

    private static string Code(string? code) => Guid.TryParse(code?.Trim(), out var guid) ? guid.ToString("B").ToUpperInvariant() : string.Empty;

    private static bool SameCode(string a, string b) => Code(a) is { Length: > 0 } code && code == Code(b);

    /// <summary>
    /// Compares two versions as the script does, reading 5.2 from "v5.2 (x64)" and counting missing numbers as zero.
    /// Null when either can't be read.
    /// </summary>
    public static int? Compare(string? a, string? b) =>
        Parse(a) is { } left && Parse(b) is { } right ? left.CompareTo(right) : null;

    private static Version? Parse(string? text)
    {
        var parts = DetectionScriptGenerator.ReadVersion(text ?? string.Empty).Split('.', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? null : Version.Parse(string.Join('.', parts.Concat(Enumerable.Repeat("0", 4 - parts.Length))));
    }
}
