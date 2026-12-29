using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Packwright.Core.Generation;
using Packwright.Core.Models;

namespace Packwright.Core.Analysis;

/// <summary>An MSI product code Packwright found for the app, and where it came from.</summary>
/// <param name="FromCatalogue">The version is the winget catalogue's, which may differ from the one Windows Installer records.</param>
public sealed record MsiProductCandidate(string ProductCode, string ProductName, string ProductVersion, string Source, bool FromCatalogue = false)
{
    /// <summary>The code belongs to another version of the app than the installer's.</summary>
    public bool IsOtherVersion { get; init; }

    /// <summary>What to check before relying on the code. Empty when it's the installer's own.</summary>
    public string Caution { get; init; } = string.Empty;

    /// <summary>What to check before relying on the version.</summary>
    public string VersionCaution { get; init; } = string.Empty;

    public string Title => string.IsNullOrWhiteSpace(ProductVersion) || ProductName.Contains(ProductVersion, StringComparison.OrdinalIgnoreCase)
        ? ProductName
        : $"{ProductName} {ProductVersion}";

    /// <summary>
    /// Makes an MSI rule find this product. It finds this version or later, so a device that already has a newer build
    /// isn't sent this one again, and an older build with the same product code is still upgraded. The version of a code
    /// for another release says nothing about this installer, so that one isn't checked. The catalogue may write zeros at
    /// the end that Windows Installer doesn't.
    /// </summary>
    public void ApplyTo(DetectionRule rule, string appVersion)
    {
        rule.ProductCode = ProductCode;
        rule.ProductVersion = IsOtherVersion ? appVersion.Trim() : FromCatalogue ? DetectionRules.WithoutTrailingZeros(ProductVersion) : ProductVersion.Trim();
        rule.CheckProductVersion = !IsOtherVersion && DetectionRules.IsVersion(rule.ProductVersion);
        rule.Operator = ComparisonOperator.GreaterThanOrEqual;
    }
}

/// <summary>A detection rule filled in from what Packwright knows about the app.</summary>
public sealed class DetectionFill
{
    public required DetectionRule Rule { get; init; }

    /// <summary>Where the details came from, in plain words. Empty when nothing was found.</summary>
    public string Source { get; init; } = string.Empty;

    /// <summary>Something to check before relying on what the rule looks for, such as a guessed folder.</summary>
    public string TargetCaution { get; init; } = string.Empty;

    /// <summary>Something to know about how the rule checks the version, such as that it can't.</summary>
    public string VersionCaution { get; init; } = string.Empty;

    /// <summary>Everything to check before relying on the rule.</summary>
    public string Caution => string.Join(' ', new[] { TargetCaution, VersionCaution }.Where(c => c.Length > 0));

    /// <summary>True when what the rule looks for is a guess, such as a folder named after the app.</summary>
    public bool IsGuess { get; init; }

    /// <summary>True when the winget catalogue gave the name, key, code or version.</summary>
    public bool FromCatalogue { get; init; }

    /// <summary>Why the rule couldn't be filled in, in plain words. Empty when it was.</summary>
    public string Problem { get; init; } = string.Empty;

    public bool IsFilled => Problem.Length == 0;
}

/// <summary>
/// Fills in detection rules from the installer, the winget catalogue, the files packed inside the installer and what a
/// Windows Sandbox check saw, so choosing how Intune finds the app never starts from an empty form.
/// </summary>
public static partial class DetectionSuggestions
{
    public const string UninstallKey = @"HKEY_LOCAL_MACHINE\" + RegistryTarget.Uninstall;

    private const string UserUninstallKey = @"HKEY_CURRENT_USER\" + RegistryTarget.Uninstall;

    /// <summary>
    /// The signed-in user's folder. Intune checks files as the System account, where %LocalAppData% is that account's own
    /// folder. Admins report that %username% gives the user's name, so rules use that, with a caution.
    /// </summary>
    private const string UserFolder = @"C:\Users\%username%";

    private const string UserFileCaution = "Intune can miss files in a user's profile. Installed apps entry is safer for an app installed for one user.";

    private const string NoVersion = "There's no version to check, so the rule finds any version.";

    private const string AnyVersion = "The rule finds any version.";

    private const string CheckVersionToo = "Fill it in again to check the version too.";

    private const string FileVersionDiffers = "The file's version can also differ from the app's.";

    /// <summary>
    /// Rules an installer update filled in from what the winget catalogue said about the old installer, with their details
    /// at that moment. The new installer's lookup may fill them in again while nobody changed them.
    /// </summary>
    private static readonly ConditionalWeakTable<DetectionRule, DetectionRule> KeptByUpdate = new();

    [GeneratedRegex(@"visual c\+\+|vc_?redist|vcruntime|\.net (desktop )?runtime|windowsdesktop-runtime|webview2|directx|sql server.*(local ?db|express)|redistributable", RegexOptions.IgnoreCase)]
    private static partial Regex SharedRuntime();

    /// <summary>A number such as 5.2, or 5_2 as some installers write it in a key.</summary>
    [GeneratedRegex(@"[0-9][._][0-9]")]
    private static partial Regex VersionNumber();

    [GeneratedRegex(@"^[A-Za-z]:\\Users\\(?!Public(?:\\|$)|Default(?:\\|$))[^\\]+(?<rest>\\.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex UserProfileFolder();

    /// <summary>The detection method that suits the project's installer best.</summary>
    public static DetectionKind Recommended(PackageProject project) => Recommended(InstallerSwitches.MainInstaller(project));

    private static DetectionKind Recommended(PackageFile? installer)
    {
        var a = installer?.Analysis;
        if (a is null)
        {
            return DetectionKind.UninstallEntry;
        }

        if (a.Kind == InstallerKind.Msix)
        {
            return DetectionKind.Script;
        }

        if (a.Kind == InstallerKind.Msi && IsProductCode(a.ProductCode))
        {
            return DetectionKind.Msi;
        }

        // A patch for one product only installs where that product code is.
        if (a is { Kind: InstallerKind.Msp, PatchTargets.Count: 1 } && DetectionRules.IsVersion(a.ProductVersion))
        {
            return DetectionKind.Msi;
        }

        if (a.InstalledApp is { WindowsInstaller: true } seen && IsProductCode(seen.ProductCode))
        {
            return DetectionKind.Msi;
        }

        if (a.Entry is { WindowsInstaller: true } declared && IsProductCode(declared.Key) && DetectionRules.IsVersion(ShownVersion(a)))
        {
            return DetectionKind.Msi;
        }

        // Product codes usually change with each version, so one for another version may never be on the device.
        if (a.Winget is { Found: true, HasMsiProductCode: true } w && WingetCatalog.IsForInstaller(w, a))
        {
            return DetectionKind.Msi;
        }

        // A built-in rule can check the exact key a test saw, without a script.
        return a is { Kind: InstallerKind.Exe, InstalledApp: { } entry } && KeyCaution(entry, a) is { Length: 0 } ? DetectionKind.Registry : DetectionKind.UninstallEntry;
    }

    /// <summary>
    /// The registry rule for the entry a Sandbox test saw the app add, when it suits the app better than the project's
    /// only rule. Null when the project already uses it, or combines rules someone chose.
    /// </summary>
    public static DetectionFill? BetterThanCurrent(PackageProject project) =>
        project.Detection.Rules.Count <= 1 && Recommended(project) == DetectionKind.Registry && Create(project, DetectionKind.Registry) is { IsFilled: true } fill
        && !project.Detection.Rules.Any(r => SameTarget(r, fill.Rule))
            ? fill
            : null;

    /// <summary>
    /// Why a rule for the exact key a Sandbox test saw could miss the app later. Empty when the key should stay the same,
    /// and null when the test didn't save where the key is.
    /// </summary>
    private static string? KeyCaution(InstalledAppRecord seen, InstallerAnalysis a)
    {
        var target = RegistryTarget.Parse(seen.Key);
        if (!target.IsUninstallEntry || !target.IsMachine || !DetectionRules.IsVersion(seen.DisplayVersion))
        {
            return null;
        }

        var key = target.ItemPath[RegistryTarget.Uninstall.Length..];
        return IsCodeKey(key) ? "The key is named after a product code, which usually changes with each version. A newer version then has another key, which this rule doesn't find. Installed apps entry finds both."
            : NamesVersion(key, seen.DisplayVersion, a.BestVersion)
                ? "The key names the version. A newer version then has another key, which this rule doesn't find. Installed apps entry finds both."
            : string.Empty;
    }

    /// <summary>
    /// True for an Installed apps key named after a product code or a bundle's code, which Windows writes in braces. A code
    /// without them, as Electron apps have, is made from the app's ID and stays the same.
    /// </summary>
    internal static bool IsCodeKey(string key) => key.Trim().StartsWith('{') && IsProductCode(key);

    /// <summary>True when a key or folder name has a version in it: any number such as 5.2, or one of <paramref name="versions"/>.</summary>
    internal static bool NamesVersion(string name, params string?[] versions) =>
        VersionNumber().IsMatch(name) || versions.Any(v => !string.IsNullOrWhiteSpace(v) && name.Contains(v.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>A rule of <paramref name="kind"/> with its details filled in from what Packwright knows about the app.</summary>
    public static DetectionFill Create(PackageProject project, DetectionKind kind) => Create(project, kind, InstallerSwitches.MainInstaller(project));

    public static DetectionFill Create(PackageProject project, DetectionKind kind, PackageFile? installer) => kind switch
    {
        DetectionKind.UninstallEntry when installer?.Analysis is { Kind: InstallerKind.Msix } => new DetectionFill
        {
            Rule = new DetectionRule { Kind = kind, Operator = ComparisonOperator.GreaterThanOrEqual },
            Problem = "Windows doesn't add MSIX apps to the registry's Installed apps entries, so this rule wouldn't find the app. Use a custom script, which Packwright fills in for MSIX.",
        },
        DetectionKind.File or DetectionKind.Registry when installer?.Analysis is { Kind: InstallerKind.Msix }
            && (kind == DetectionKind.File ? FileRule(project, installer) : RegistryRule(project, installer)) is var guess => new DetectionFill
        {
            Rule = guess.Rule,
            Source = guess.Source,
            TargetCaution = "This is a guess, and MSIX apps don't install there. Use a custom script, which Packwright fills in for MSIX.",
            VersionCaution = guess.VersionCaution,
            IsGuess = true,
        },
        DetectionKind.Msi => Msi(project, installer),
        DetectionKind.UninstallEntry => UninstallEntry(project, installer),
        DetectionKind.File => FileRule(project, installer),
        DetectionKind.Registry => RegistryRule(project, installer),
        _ => ScriptRule(project, installer),
    };

    /// <summary>The rule for the recommended method, or null when nothing is known that a rule could be built from.</summary>
    public static DetectionFill? Default(PackageProject project, PackageFile? installer)
    {
        // A patch only shows in the version of the app it updates, so without one a rule would find the unpatched app.
        if (installer?.Analysis is not { } a || a.Kind is not (InstallerKind.Msi or InstallerKind.Msix or InstallerKind.Exe or InstallerKind.Msp)
            || (a.Kind == InstallerKind.Msp && (a.ProductName.Length == 0 || a.ProductVersion.Length == 0)))
        {
            return null;
        }

        var fill = Create(project, Recommended(installer), installer);
        return fill.IsFilled ? fill : null;
    }

    /// <summary>
    /// What "Fill in again" gives for a rule: the same as <see cref="Create(PackageProject, DetectionKind)"/>, except that a
    /// product code someone picked for this version of the app stays.
    /// </summary>
    public static DetectionFill FillAgain(PackageProject project, DetectionRule rule) =>
        rule.Kind == DetectionKind.Msi && MsiCandidates(project).FirstOrDefault(c => !c.IsOtherVersion && SameCode(c.ProductCode, rule.ProductCode)) is { } used
            ? MsiFill(project, used)
            : Create(project, rule.Kind);

    /// <summary>
    /// True when the rule is still what Packwright fills in for its method. Zeros at the end of the version don't count, as
    /// earlier versions of Packwright left them on.
    /// </summary>
    public static bool IsFilledIn(PackageProject project, DetectionRule rule) =>
        (Create(project, rule.Kind) is { IsFilled: true } fill && SameRule(fill.Rule, rule, ignoreTrailingZeros: true)) || IsFilledInEarlier(project, rule);

    /// <summary>
    /// True for the rule an earlier release filled in. It got the name in other ways, so the same installer gives another
    /// one now.
    /// </summary>
    private static bool IsFilledInEarlier(PackageProject project, DetectionRule rule)
    {
        if (rule.Kind is not (DetectionKind.UninstallEntry or DetectionKind.Script) || InstallerSwitches.MainInstaller(project) is not { Analysis: { Reader: < InstallerAnalysis.CurrentReader, Kind: InstallerKind.Exe or InstallerKind.Msi } a } installer)
        {
            return false;
        }

        var current = UninstallEntry(project, installer).Rule;
        string[] names =
        [
            current.DisplayName,
            a.Reader == 0 ? ProjectFactory.EarlierProductName(a.EarlierName, a.EarlierVersion) + "*" : ProjectFactory.CleanProductName(a.BestName, string.Empty, a.BestVersion, a.Reader) + "*",
            .. a.Reader >= 2 ? [ProjectFactory.UninstallName(a.BestName, a.BestVersion, a.Reader).Name.TrimEnd('*') + "*"] : Array.Empty<string>(),
            .. a.InstalledApp is { DisplayName.Length: > 0 } seen ? [EarlierWildcard(seen.DisplayName, seen.DisplayVersion, a.Reader)] : Array.Empty<string>(),
            .. a.Entry is { DisplayName.Length: > 0 } declared ? [EarlierWildcard(declared.DisplayName, InstallerAnalysis.FirstNonEmpty(declared.DisplayVersion, a.BestVersion), a.Reader)] : Array.Empty<string>(),
            .. a.Winget is { DisplayName.Length: > 0 } w ? [EarlierWildcard(w.DisplayName, w.Version, a.Reader), EarlierWildcard(w.DisplayName, w.DisplayVersion, a.Reader)] : Array.Empty<string>(),
        ];
        string[] versions = [current.MinimumVersion, InstallerAnalysis.FirstNonEmpty(a.InstalledApp?.DisplayVersion, project.App.Version, a.EarlierVersion)];
        return (from name in names.Distinct(StringComparer.OrdinalIgnoreCase)
                from version in versions.Distinct(StringComparer.Ordinal)
                select new DetectionRule { Kind = DetectionKind.UninstallEntry, DisplayName = name, PublisherFilter = current.PublisherFilter, MinimumVersion = version, Operator = ComparisonOperator.GreaterThanOrEqual })
            .Any(earlier => SameRule(rule.Kind == DetectionKind.Script ? ScriptFor(project, earlier) : earlier, rule, ignoreTrailingZeros: true));
    }

    private static string EarlierWildcard(string name, string version, int reader) =>
        InstalledAppNames.DetectionName(name, version, reader) is var earlier && earlier.EndsWith('*') ? earlier : earlier + "*";

    /// <summary>True for a rule with nothing to look for yet, because Packwright had nothing to fill in.</summary>
    public static bool IsBlank(DetectionRule rule) => rule.Kind switch
    {
        DetectionKind.Msi => string.IsNullOrWhiteSpace(rule.ProductCode),
        DetectionKind.UninstallEntry => string.IsNullOrWhiteSpace(rule.DisplayName) && string.IsNullOrWhiteSpace(rule.PublisherFilter),
        _ => false,
    };

    /// <summary>Lets the lookup for a new installer fill in a rule that kept something from the old one.</summary>
    internal static void KeepForLookup(DetectionRule rule)
    {
        var copy = new DetectionRule();
        copy.CopyFrom(rule);
        KeptByUpdate.AddOrUpdate(rule, copy);
    }

    private static bool IsKept(DetectionRule rule) => KeptByUpdate.TryGetValue(rule, out var copy) && SameRule(copy, rule);

    /// <summary>True when the project has one detection rule and it's still the one Packwright filled in.</summary>
    public static bool HasDefaultRule(PackageProject project)
    {
        var installer = InstallerSwitches.MainInstaller(project);
        return project.Detection.Rules is [var only] && Default(project, installer) is { Rule: var original }
            && (SameRule(original, only, ignoreTrailingZeros: true) || SameRule(EarlierDefault(project, installer!.Analysis!, original), only)
                || (original.Kind == only.Kind && IsFilledInEarlier(project, only)));
    }

    /// <summary>
    /// The rule earlier versions of Packwright filled in for the same project. They took the version from the app details,
    /// and a product code from the winget catalogue even when it was for another version.
    /// </summary>
    private static DetectionRule EarlierDefault(PackageProject project, InstallerAnalysis a, DetectionRule current)
    {
        if (current.Kind == DetectionKind.UninstallEntry && a.Winget is { Found: true, HasMsiProductCode: true } w)
        {
            return new DetectionRule
            {
                Kind = DetectionKind.Msi,
                ProductCode = Normalise(w.ProductCode),
                ProductVersion = w.Version.Trim(),
                CheckProductVersion = Version.TryParse(w.Version.Trim(), out _),
                Operator = ComparisonOperator.GreaterThanOrEqual,
            };
        }

        return current.Kind != DetectionKind.UninstallEntry ? current : new DetectionRule
        {
            Kind = DetectionKind.UninstallEntry,
            DisplayName = current.DisplayName,
            PublisherFilter = current.PublisherFilter,
            MinimumVersion = InstallerAnalysis.FirstNonEmpty(a.InstalledApp?.DisplayVersion, project.App.Version, a.BestVersion),
            Operator = ComparisonOperator.GreaterThanOrEqual,
        };
    }

    /// <summary>
    /// After Packwright learns more about the app, such as from the winget catalogue, replaces a detection rule nobody
    /// changed with a better one. Returns the new rule's fill, or null when the rule stays.
    /// </summary>
    public static DetectionFill? Improve(PackageProject project, bool wasDefault)
    {
        if (!wasDefault || project.Detection.Rules is not [var only] || Default(project, InstallerSwitches.MainInstaller(project)) is not { } fill || SameRule(fill.Rule, only))
        {
            return null;
        }

        if (only.Kind == fill.Rule.Kind)
        {
            only.CopyFrom(fill.Rule);
        }
        else
        {
            project.Detection.Rules[0] = fill.Rule;
        }

        return fill;
    }

    /// <summary>The project's rules nobody changed after Packwright filled them in, or had nothing to fill in.</summary>
    public static IReadOnlyList<DetectionRule> FilledIn(PackageProject project) =>
        project.Detection.Rules.Where(r => IsBlank(r) || IsKept(r) || IsFilledIn(project, r)).ToList();

    /// <summary>
    /// Fills in <paramref name="untouched"/> rules again, each for the method someone chose, after Packwright learns more
    /// about the app. Returns the fill of the first rule that changed, or null when they all stay.
    /// </summary>
    public static DetectionFill? Refill(PackageProject project, IReadOnlyList<DetectionRule> untouched)
    {
        DetectionFill? first = null;
        foreach (var rule in untouched)
        {
            // What an update carried over from the old installer is better than anything the catalogue doesn't say.
            if (project.Detection.Rules.Contains(rule) && Create(project, rule.Kind) is { IsFilled: true } fill && (!SameRule(fill.Rule, rule) || IsOlderScript(rule, fill.Rule))
                && (!IsKept(rule) || (fill.FromCatalogue && !fill.IsGuess)))
            {
                rule.CopyFrom(fill.Rule);
                first ??= fill;
            }
        }

        return first;
    }

    /// <summary>True for a script Packwright wrote before it read versions such as "ad 9.8.6". It looks for the same app, but never finds it.</summary>
    private static bool IsOlderScript(DetectionRule rule, DetectionRule current)
    {
        static string Lines(string script) => script.ReplaceLineEndings("\n").TrimEnd();
        return rule.Kind == DetectionKind.Script && Lines(rule.Script) != Lines(current.Script);
    }

    /// <summary>
    /// What Packwright can say about where a rule's details came from and what to check, or null when someone else chose
    /// them. It describes the rule as it is, so what it says about the version goes when someone changes that.
    /// </summary>
    public static DetectionFill? Explain(PackageProject project, DetectionRule rule)
    {
        // The package creates a marker itself, so nothing about it is a guess.
        if (rule.RegistryMarkerId is not null)
        {
            return null;
        }

        var fill = rule.Kind == DetectionKind.Msi
            ? MsiCandidates(project).FirstOrDefault(c => SameCode(c.ProductCode, rule.ProductCode)) is { } used ? MsiFill(project, used) : null
            : Create(project, rule.Kind);
        if (fill is { IsFilled: true } && SameTarget(fill.Rule, rule))
        {
            return SameVersionCheck(fill.Rule, rule) ? fill : new DetectionFill
            {
                Rule = rule,
                Source = fill.Source,
                TargetCaution = fill.TargetCaution,
                VersionCaution = FindsAnyVersion(rule) ? $"{AnyVersion} {CheckVersionToo}" : Sentences(
                    rule.Operator == ComparisonOperator.Equal && ChecksVersion(rule) ? "The rule only finds this exact version, so a device with a newer one gets this app again." : string.Empty,
                    rule is { Kind: DetectionKind.File, FileType: FileDetectionType.Version } ? FileVersionDiffers : string.Empty),
                IsGuess = fill.IsGuess,
                FromCatalogue = fill.FromCatalogue,
            };
        }

        // Earlier versions of Packwright guessed the app's folder or key and only checked that it exists.
        var vendor = project.App.Vendor.Trim();
        if (rule is { Kind: DetectionKind.File, FileType: FileDetectionType.Exists }
            && string.Equals(rule.Path, vendor.Length == 0 ? "%ProgramFiles%" : $@"%ProgramFiles%\{vendor}", StringComparison.OrdinalIgnoreCase)
            && string.Equals(rule.Item, project.App.Name.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return new DetectionFill
            {
                Rule = rule,
                Source = "Where apps usually install, from the app's vendor and name.",
                TargetCaution = "The folder is a guess, and the rule finds any version. Fill it in again to check the version of the app's main file.",
                IsGuess = true,
            };
        }

        return rule is { Kind: DetectionKind.Registry, RegistryType: RegistryDetectionType.Exists }
            && SettingsKey(project, InstallerSwitches.MainInstaller(project)?.Analysis) is var settings && SameTarget(settings.Rule, rule)
            ? new DetectionFill { Rule = rule, Source = settings.Source, TargetCaution = settings.TargetCaution, VersionCaution = $"{AnyVersion} {CheckVersionToo}", IsGuess = true }
            : null;
    }

    /// <summary>
    /// Leaves the zeros at the end off a filled-in version when the rule finds this version or later, and puts them back for
    /// any other comparison, where 5.2 isn't 5.2.0. A version someone typed stays.
    /// </summary>
    public static void FitVersion(PackageProject project, DetectionRule rule)
    {
        var file = rule is { Kind: DetectionKind.File, FileType: FileDetectionType.Version };
        var registry = rule is { Kind: DetectionKind.Registry, RegistryMarkerId: null, RegistryType: RegistryDetectionType.Version or RegistryDetectionType.String };
        if (!file && !registry)
        {
            return;
        }

        var a = InstallerSwitches.MainInstaller(project)?.Analysis;
        var full = new[] { registry ? ShownVersion(a) : string.Empty, project.App.Version.Trim(), a?.BestVersion.Trim() ?? string.Empty }
            .FirstOrDefault(v => DetectionRules.IsVersion(v) && (rule.Value == v || rule.Value == DetectionRules.WithoutTrailingZeros(v)));
        if (full is not null)
        {
            rule.Value = rule.Operator == ComparisonOperator.GreaterThanOrEqual && rule.RegistryType != RegistryDetectionType.String
                ? DetectionRules.WithoutTrailingZeros(full)
                : full;
        }
    }

    /// <summary>True when the installer may carry an MSI that Packwright hasn't looked for yet.</summary>
    public static bool CanLookInside(PackageProject project) =>
        InstallerSwitches.MainInstaller(project) is { Analysis: { Kind: InstallerKind.Exe, Options: null } } f
        && File.Exists(project.ResolvePath(f.SourcePath));

    /// <summary>Every MSI product code Packwright found for the app, most trustworthy first.</summary>
    public static IReadOnlyList<MsiProductCandidate> MsiCandidates(PackageProject project) => MsiCandidates(project, InstallerSwitches.MainInstaller(project));

    private static List<MsiProductCandidate> MsiCandidates(PackageProject project, PackageFile? installer)
    {
        var list = new List<MsiProductCandidate>();
        void Add(MsiProductCandidate candidate)
        {
            if (IsProductCode(candidate.ProductCode) && !list.Any(c => SameCode(c.ProductCode, candidate.ProductCode)))
            {
                list.Add(candidate with { ProductCode = Normalise(candidate.ProductCode) });
            }
        }

        static string FileName(PackageFile file) => string.IsNullOrWhiteSpace(file.FileName) ? file.Analysis!.FileName : file.FileName;

        var main = installer?.Analysis;
        if (main is { Kind: InstallerKind.Msi })
        {
            Add(new(main.ProductCode, main.ProductName, main.ProductVersion, $"Read from {FileName(installer!)}."));
        }

        if (main is { Kind: InstallerKind.Msp, PatchTargets: { } targets })
        {
            foreach (var target in targets)
            {
                Add(new(target, main.ProductName, main.ProductVersion, $"The product {FileName(installer!)} updates, and the version it brings.")
                {
                    Caution = targets.Count > 1 ? $"The patch updates {targets.Count} products. Check which one your devices have." : string.Empty,
                    VersionCaution = DetectionRules.IsVersion(main.ProductVersion) ? string.Empty : "Enter the version the patch brings. The product code alone also finds the app without the patch.",
                });
            }
        }

        if (main?.InstalledApp is { WindowsInstaller: true } seen)
        {
            Add(new(seen.ProductCode, seen.DisplayName, seen.DisplayVersion, $"The Windows Sandbox check saw {installer!.FileName} install it as {seen.DisplayName}."));
        }

        if (main?.Entry is { WindowsInstaller: true } declared)
        {
            Add(new(declared.Key, declared.DisplayName, ShownVersion(main), $"The MSI {FileName(installer!)} installs, according to {declared.Source}."));
        }

        MsiProductCandidate? otherVersion = null;
        if (main?.Winget is { Found: true, HasMsiProductCode: true } w)
        {
            var name = string.IsNullOrWhiteSpace(w.DisplayName) ? project.App.DisplayTitle : w.DisplayName;
            var version = DetectionRules.IsVersion(w.DisplayVersion) ? w.DisplayVersion : w.Version;
            var listed = new MsiProductCandidate(w.ProductCode, name, version, $"From the winget catalogue's entry for {w.Id} {w.Version}.", FromCatalogue: true);
            if (WingetCatalog.IsForInstaller(w, main))
            {
                Add(listed with
                {
                    VersionCaution = DetectionRules.IsVersion(version)
                        ? $"The version is the winget catalogue's. If Installed apps shows a different version for {listed.Title}, use that one."
                        : string.Empty,
                });
            }
            else
            {
                otherVersion = listed with
                {
                    IsOtherVersion = true,
                    Caution = $"This product code is for version {w.Version}. Codes usually change with each version, so Intune may not find yours. Installed apps entry is safer.",
                };
            }
        }

        if (main?.Options?.Msis is { Count: > 0 } packed)
        {
            var words = Words($"{project.App.Vendor} {project.App.Name}");
            foreach (var msi in packed
                .Where(m => !SharedRuntime().IsMatch(m.ProductName))
                .OrderByDescending(m => Score(m.ProductName, words))
                .ThenBy(m => m.ProductName.Length))
            {
                var part = new MsiProductCandidate(msi.ProductCode, string.IsNullOrWhiteSpace(msi.ProductName) ? msi.File : msi.ProductName, msi.ProductVersion,
                    $"Read from {msi.File}, which is packed inside {installer!.FileName}.");
                Add(part with
                {
                    Caution = $"{installer.FileName} carries this MSI, but it may be one part of the app rather than the app itself. Check that {part.Title} is the name the app has in Installed apps.",
                });
            }
        }

        // Another MSI in the package is often something the app needs first.
        foreach (var file in project.Files.Where(f => f != installer && f.Analysis is { Kind: InstallerKind.Msi }))
        {
            var a = file.Analysis!;
            var other = new MsiProductCandidate(a.ProductCode, a.ProductName, a.ProductVersion, $"Read from {FileName(file)}.");
            Add(other with
            {
                Caution = installer is null ? string.Empty
                    : $"{FileName(file)} may be something the app needs rather than the app itself. Check that {other.Title} is the name the app has in Installed apps.",
            });
        }

        if (otherVersion is not null)
        {
            Add(otherVersion);
        }

        return list;
    }

    // ------------------------------------------------------------------ the methods

    private static DetectionFill Msi(PackageProject project, PackageFile? installer)
    {
        if (MsiCandidates(project, installer).FirstOrDefault() is { } best)
        {
            return MsiFill(project, best);
        }

        var rule = new DetectionRule { Kind = DetectionKind.Msi, Operator = ComparisonOperator.GreaterThanOrEqual };
        var problem = installer?.Analysis switch
        {
            null => "There's no installer to read a product code from. Add the installer, or type the product code.",
            { Kind: InstallerKind.Exe, Options: null } => $"{installer.FileName} isn't an MSI. Packwright is looking inside it for an MSI it carries.",
            { Kind: InstallerKind.Exe } exe => $"{installer.FileName} isn't an MSI, and Packwright found no MSI inside it{(exe.Winget is null ? string.Empty : " or in the winget catalogue")}, so there's no product code to fill in. Installed apps entry finds apps that EXE installers add by their name instead.",
            { Kind: InstallerKind.Msix } => "MSIX apps have no MSI product code. Use a custom script, which Packwright fills in for MSIX.",
            _ => $"{installer.FileName} has no MSI product code. Type it, or choose another way to find the app.",
        };
        return new DetectionFill { Rule = rule, Problem = problem };
    }

    private static DetectionFill MsiFill(PackageProject project, MsiProductCandidate candidate)
    {
        var rule = new DetectionRule { Kind = DetectionKind.Msi };
        candidate.ApplyTo(rule, project.App.Version);
        return new DetectionFill
        {
            Rule = rule,
            Source = candidate.Source,
            TargetCaution = candidate.Caution,
            VersionCaution = rule.CheckProductVersion || candidate.VersionCaution.Length > 0 ? candidate.VersionCaution : AnyVersion,
            IsGuess = candidate.Caution.Length > 0,
            FromCatalogue = candidate.FromCatalogue,
        };
    }

    private static DetectionFill UninstallEntry(PackageProject project, PackageFile? installer)
    {
        var app = project.App;
        var a = installer?.Analysis;
        var (minimum, version) = EntryVersion(project, a);
        var rule = new DetectionRule { Kind = DetectionKind.UninstallEntry, Operator = ComparisonOperator.GreaterThanOrEqual, MinimumVersion = minimum };

        if (a?.InstalledApp is { DisplayName.Length: > 0 } seen)
        {
            rule.DisplayName = WildcardName(seen.DisplayName, seen.DisplayVersion);
            rule.PublisherFilter = seen.Publisher;
            return new DetectionFill { Rule = rule, Source = $"The name the Windows Sandbox check saw {installer!.FileName} add to Installed apps.", VersionCaution = version };
        }

        if (a?.Entry is { DisplayName.Length: > 0 } declared)
        {
            rule.DisplayName = WildcardName(declared.DisplayName, InstallerAnalysis.FirstNonEmpty(declared.DisplayVersion, a.BestVersion));
            return new DetectionFill
            {
                Rule = rule,
                Source = $"The name {installer!.FileName} adds to Installed apps, according to {declared.Source}.",
                VersionCaution = version,
                FromCatalogue = ShowsCatalogueVersion(a),
            };
        }

        if (a?.Winget is { Found: true, DisplayName.Length: > 0 } w)
        {
            rule.DisplayName = WildcardName(w.DisplayName, w.Version);
            if (w.DisplayVersion.Length > 0 && rule.DisplayName == w.DisplayName.Trim() + "*")
            {
                rule.DisplayName = WildcardName(w.DisplayName, w.DisplayVersion);
            }

            return new DetectionFill { Rule = rule, Source = $"The name the winget catalogue gives for {w.Id} in Installed apps.", VersionCaution = version, FromCatalogue = true };
        }

        if (a is { Kind: InstallerKind.Msp, ProductName.Length: > 0 })
        {
            rule.DisplayName = WildcardName(a.ProductName, a.ProductVersion);
            return new DetectionFill
            {
                Rule = rule,
                Source = $"The app {installer!.FileName} updates, and the version it brings.",
                TargetCaution = "Check that Installed apps shows this version once the patch is installed.",
                VersionCaution = version,
            };
        }

        if (a is not null && a.Kind is InstallerKind.Msi or InstallerKind.Exe && !string.IsNullOrWhiteSpace(a.BestName))
        {
            // The uninstall step looks for the same name. "Contoso Tools*" isn't how "Contoso 2.4 Tools" starts.
            rule.DisplayName = ProjectFactory.UninstallName(a.BestName, a.BestVersion) is var (name, match) && match != "Exact"
                ? name.Replace(InstalledAppNames.VersionWildcard, "*", StringComparison.Ordinal).TrimEnd('*', ' ') + "*"
                : ProjectFactory.CleanProductName(a.BestName, string.Empty, a.BestVersion) + "*";
            return new DetectionFill
            {
                Rule = rule,
                Source = $"The product name in {installer!.FileName}.",
                TargetCaution = a.Kind == InstallerKind.Exe ? "Apps sometimes show a slightly different name in Installed apps than their installer has. The * matches anything after it." : string.Empty,
                VersionCaution = version,
                FromCatalogue = ShowsCatalogueVersion(a),
            };
        }

        if (!string.IsNullOrWhiteSpace(app.Name))
        {
            rule.DisplayName = $"{app.Vendor} {app.Name}*".Trim();
            return new DetectionFill
            {
                Rule = rule,
                Source = "The app's vendor and name.",
                TargetCaution = "Check the name the app shows in Installed apps on a PC where it's installed.",
                VersionCaution = version,
                FromCatalogue = ShowsCatalogueVersion(a),
            };
        }

        return new DetectionFill { Rule = rule, Problem = "Type the name the app shows in Installed apps." };
    }

    private static DetectionFill FileRule(PackageProject project, PackageFile? installer)
    {
        var app = project.App;
        var a = installer?.Analysis;
        if (a?.InstalledApp is { MainFile.Length: > 0 } program && SplitFolder(program.MainFile) is var (programFolder, programFile) && programFolder.Length > 0 && programFile.Length > 0)
        {
            var fileVersion = DetectionRules.WithoutTrailingZeros(program.MainFileVersion);
            var compares = DetectionRules.IsVersion(fileVersion) && fileVersion != "0.0";
            return new DetectionFill
            {
                Rule = new DetectionRule
                {
                    Kind = DetectionKind.File,
                    Path = programFolder,
                    Item = programFile,
                    FileType = compares ? FileDetectionType.Version : FileDetectionType.Exists,
                    Operator = ComparisonOperator.GreaterThanOrEqual,
                    Value = compares ? fileVersion : string.Empty,
                },
                Source = $"The app's main file, which the Windows Sandbox check saw {installer!.FileName} install.",
                TargetCaution = Sentences(
                    NamesVersion(programFolder, program.DisplayVersion) ? "The folder names the version. A newer version then has another folder, which this rule doesn't find." : string.Empty,
                    programFolder.StartsWith(UserFolder, StringComparison.OrdinalIgnoreCase) ? UserFileCaution : string.Empty),
                VersionCaution = compares ? string.Empty : NoVersion,
            };
        }

        if (a?.InstalledApp is { InstallLocation.Length: > 0 } seen
            && SplitFolder(seen.InstallLocation) is var (folder, item)
            && folder.Length > 0 && item.Length > 0)
        {
            return new DetectionFill
            {
                Rule = new DetectionRule { Kind = DetectionKind.File, Path = folder, Item = item, FileType = FileDetectionType.Exists },
                Source = $"The folder the Windows Sandbox check saw {installer!.FileName} install to.",
                TargetCaution = folder.StartsWith(UserFolder, StringComparison.OrdinalIgnoreCase) ? UserFileCaution : string.Empty,
                VersionCaution = "The rule finds any version. To check the version too, name the app's main file and choose File version.",
            };
        }

        // An empty folder left by an uninstall, or an older version, would pass a rule that only checks that something exists.
        var name = PathName(app.Name) is { Length: > 0 } clean ? clean : "App";
        var perUser = IsPerUser(project, a);
        var programs = a is { Kind: InstallerKind.Msi } && IsX86(a) ? "%ProgramFiles(x86)%" : "%ProgramFiles%";
        string[] folders = !perUser ? [programs, PathName(app.Vendor), name]
            : a?.Framework == InstallerFramework.Squirrel ? [UserFolder, "AppData", "Local", name]
            : [UserFolder, "AppData", "Local", "Programs", name];
        var appVersion = InstallerAnalysis.FirstNonEmpty(app.Version, a?.BestVersion);
        var version = DetectionRules.WithoutTrailingZeros(appVersion);
        var hasVersion = DetectionRules.IsVersion(version);
        return new DetectionFill
        {
            Rule = new DetectionRule
            {
                Kind = DetectionKind.File,
                Path = string.Join('\\', folders.Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)),
                Item = name + ".exe",
                FileType = hasVersion ? FileDetectionType.Version : FileDetectionType.Exists,
                Operator = ComparisonOperator.GreaterThanOrEqual,
                Value = hasVersion ? version : string.Empty,
            },
            Source = perUser ? "Where apps for one user usually install, from the app's name." : "Where apps usually install, from the app's vendor and name.",
            TargetCaution = Sentences($"The folder and file name are guesses. {FindOut(a, "them")}", perUser ? UserFileCaution : string.Empty),
            VersionCaution = hasVersion ? FileVersionDiffers : NotCompared(appVersion),
            IsGuess = true,
        };
    }

    private static DetectionFill RegistryRule(PackageProject project, PackageFile? installer)
    {
        var a = installer?.Analysis;
        var perUser = IsPerUser(project, a);
        DetectionFill Uninstall(string key, string source, string displayVersion, string note = NoVersion, string caution = "", bool use32BitView = false, bool isGuess = false, bool fromCatalogue = false)
        {
            // The probe reports PSPath including the hive and view. Catalogue entries
            // and older reports may only have the name below Uninstall.
            var target = RegistryTarget.Parse(key, use32BitView);
            if (!target.IsValid)
            {
                target = RegistryTarget.Parse((perUser ? UserUninstallKey : UninstallKey) + key, is32Bit: use32BitView);
            }

            var rule = new DetectionRule { Kind = DetectionKind.Registry, Path = target.EditorPath };
            DetectionRules.CompareDisplayVersion(rule, displayVersion);
            return new DetectionFill
            {
                Rule = rule,
                Source = source,
                TargetCaution = Sentences(caution,
                    !target.IsUser ? string.Empty
                    : InstallsAsUser(project) ? "This is in the signed-in user's part of the registry, so test it with a user install. Installed apps entry checks there too."
                    : "This is in one user's part of the registry, but the package installs as System. If the app installs for one user, change Install as to the signed-in user."),
                VersionCaution = rule.RegistryType switch
                {
                    RegistryDetectionType.Exists => note,
                    RegistryDetectionType.String => "Intune can only compare this version as text, so it won't find a later one.",
                    _ => string.Empty,
                },
                IsGuess = isGuess,
                FromCatalogue = fromCatalogue || ShowsCatalogueVersion(a),
            };
        }

        if (a?.InstalledApp is { Key.Length: > 0 } seen)
        {
            return Uninstall(seen.Key, $"The Installed apps entry the Windows Sandbox check saw {installer!.FileName} add.", seen.DisplayVersion, caution: KeyCaution(seen, a) ?? string.Empty);
        }

        // Text that isn't a version is only worth comparing when it's known to be what Installed apps shows.
        var version = ShownVersion(a);
        var note = NoVersion;
        if (version.Length == 0)
        {
            (version, note) = AppVersion(project, a);
            if (version.Length > 0 && !DetectionRules.IsVersion(version))
            {
                (version, note) = (string.Empty, NotCompared(version));
            }
        }

        version = DetectionRules.WithoutTrailingZeros(version);
        if (a is { Kind: InstallerKind.Msi } && IsProductCode(a.ProductCode))
        {
            return Uninstall(UninstallKey + Normalise(a.ProductCode), $"The Installed apps entry Windows Installer adds for {installer!.FileName}.", version, note,
                InstallsAsUser(project) ? "If the MSI installs for one user, its entry is under HKEY_CURRENT_USER instead. Installed apps entry checks both." : string.Empty, use32BitView: IsX86(a));
        }

        const string bothViews = @"A 32-bit app's entry is under SOFTWARE\WOW6432Node instead. Installed apps entry checks both places.";
        if (a?.Entry is { Key.Length: > 0, RegistersForAccount: true } own && !perUser)
        {
            return Uninstall(own.Key, $"The Installed apps entry {installer!.FileName} adds, according to {own.Source}.", version, note,
                "This installer registers the app for the account that runs it, which is System for this package, so the key isn't here. Installed apps entry is safer.", isGuess: true);
        }

        if (a?.Entry is { Key.Length: > 0 } declared)
        {
            return Uninstall(declared.Key, $"The Installed apps entry {installer!.FileName} adds, according to {declared.Source}.", version, note, Sentences(
                IsCodeKey(declared.Key) ? "The key is named after a code, which usually changes with each version. A newer version then has another key, which this rule doesn't find. Installed apps entry finds both."
                    : NamesVersion(declared.Key, a.BestVersion) ? "The key names the version. A newer version then has another key, which this rule doesn't find. Installed apps entry finds both." : string.Empty,
                perUser ? string.Empty : bothViews));
        }

        if (a?.Winget is { Found: true, ProductCode.Length: > 0 } w && (WingetCatalog.IsForInstaller(w, a) || !ChangesWithTheVersion(w)))
        {
            return Uninstall(w.ProductCode, $"The Installed apps entry the winget catalogue gives for {w.Id}.", version, note, perUser ? string.Empty : bothViews, fromCatalogue: true);
        }

        if (GuessedUninstallKey(a) is { } guess)
        {
            return Uninstall(guess, $"Where {a!.FrameworkDisplayName} installers usually add the app to Installed apps, from the product name.", version, note,
                $"The key's name is a guess. {FindOut(a, "it")} Until then, Installed apps entry is safer: it finds the app by its name{(perUser ? string.Empty : ", in the 64-bit and 32-bit registry")}.", isGuess: true);
        }

        return SettingsKey(project, a);
    }

    /// <summary>A guess at the key an app keeps its settings in, for installers whose Installed apps key can't be guessed.</summary>
    private static DetectionFill SettingsKey(PackageProject project, InstallerAnalysis? a)
    {
        var app = project.App;
        var names = new[] { app.Vendor, app.Name }.Select(v => v.Replace('\\', ' ').Trim()).Where(v => v.Length > 0).DefaultIfEmpty("App");
        return new DetectionFill
        {
            Rule = new DetectionRule
            {
                Kind = DetectionKind.Registry,
                Path = $@"{(IsPerUser(project, a) ? "HKEY_CURRENT_USER" : "HKEY_LOCAL_MACHINE")}\SOFTWARE\{string.Join('\\', names)}",
                RegistryType = RegistryDetectionType.Exists,
            },
            Source = "Where apps often keep their settings, from the app's vendor and name.",
            TargetCaution = $"The key is a guess. {FindOut(a, "it")} Until then, Installed apps entry is safer: it finds the app by its name.",
            VersionCaution = AnyVersion,
            IsGuess = true,
        };
    }

    private static DetectionFill ScriptRule(PackageProject project, PackageFile? installer)
    {
        if (installer?.Analysis is { Kind: InstallerKind.Msix } a)
        {
            return new DetectionFill
            {
                Rule = new DetectionRule { Kind = DetectionKind.Script, Script = DetectionScriptGenerator.MsixScript(a.PackageIdentityName, a.ProvisionedVersion) },
                Source = $"Checks for the MSIX package in {installer.FileName}.",
            };
        }

        // The same check as Installed apps entry, as a starting point to change. A blank name there matches every app.
        var fill = UninstallEntry(project, installer);
        var entry = fill.Rule;
        var caution = fill.TargetCaution;
        var version = fill.VersionCaution;
        if (string.IsNullOrWhiteSpace(entry.DisplayName))
        {
            entry.DisplayName = "App name*";
            caution = "Replace App name with the name the app shows in Installed apps.";
        }


        return new DetectionFill
        {
            Rule = ScriptFor(project, entry),
            Source = "A starting point that looks for the app by name and version in Installed apps. Change it to check what you need. After that, it no longer follows the app's details.",
            TargetCaution = caution,
            VersionCaution = version,
            FromCatalogue = fill.FromCatalogue,
        };
    }

    /// <summary>A custom script that makes the same check as an Installed apps rule.</summary>
    internal static DetectionRule ScriptFor(PackageProject project, DetectionRule entry) => new()
    {
        Kind = DetectionKind.Script,
        Script = DetectionScriptGenerator.UninstallEntryScript(entry, includeUserHive: InstallsAsUser(project)),
    };

    /// <summary>The version Installed apps is known to show for this installer. Empty when nothing says.</summary>
    internal static string ShownVersion(InstallerAnalysis? a) => a switch
    {
        null => string.Empty,
        { InstalledApp: { } seen } when !string.IsNullOrWhiteSpace(seen.DisplayVersion) => seen.DisplayVersion.Trim(),
        { Kind: InstallerKind.Msi } => a.ProductVersion.Trim(),
        { Entry: { } declared } when !string.IsNullOrWhiteSpace(declared.DisplayVersion) => declared.DisplayVersion.Trim(),
        { Winget: { } w } when WingetCatalog.IsForInstaller(w, a) => InstallerAnalysis.FirstNonEmpty(w.DisplayVersion, w.ExactFile ? w.Version : string.Empty),
        _ => string.Empty,
    };

    /// <summary>The oldest version an Installed apps rule accepts, and what to say about it. Empty when it can't check one.</summary>
    private static (string Version, string Note) EntryVersion(PackageProject project, InstallerAnalysis? a)
    {
        var shown = ShownVersion(a);
        var (version, note) = shown.Length > 0 ? (shown, string.Empty) : AppVersion(project, a);
        if (version.Length == 0 || DetectionRules.IsEntryVersion(version))
        {
            return (version, note);
        }

        // The script reads 5.2 from "v5.2 (x64)", so a rule for the installer's own 5.2.0.100 would never find the app.
        var read = DetectionScriptGenerator.ReadVersion(version);
        var start = shown.Length > 0 ? $"Installed apps shows {version} as the version" : $"The app's version is {version}";
        return (read, read.Length > 0 ? $"{start}, so the rule looks for {read} or later." : $"{start}, which can't be compared, so the rule finds any version.");
    }

    private static string NotCompared(string version) =>
        version.Length == 0 ? NoVersion : $"The app's version is {version}, which can't be compared, so the rule finds any version.";
    private static bool ShowsCatalogueVersion(InstallerAnalysis? a) => a is { Kind: InstallerKind.Exe, InstalledApp: null, Entry: null or { DisplayVersion.Length: 0 } } && ShownVersion(a).Length > 0;

    /// <summary>
    /// The app's version as Installed apps should show it, and what to say when it can't be told. The catalogue may know
    /// how Installed apps numbers another version of the app.
    /// </summary>
    private static (string Version, string Note) AppVersion(PackageProject project, InstallerAnalysis? a)
    {
        var version = InstallerAnalysis.FirstNonEmpty(project.App.Version, a?.BestVersion);
        if (version.Length == 0)
        {
            return (string.Empty, NoVersion);
        }

        if (a is not { Kind: InstallerKind.Exe, Winget: { Found: true, DisplayVersion.Length: > 0 } w })
        {
            return (version, string.Empty);
        }

        return NextShown(w.DisplayVersion, w.Version, version) is { } next
            ? (next, string.Empty)
            : (string.Empty, $"Installed apps shows {w.DisplayVersion.Trim()} for version {w.Version}, and what it shows for this one isn't known, so the rule finds any version.");
    }

    /// <summary>
    /// The version as Installed apps would show it, going by what it showed for another version of the app: where it showed
    /// 5.2 for 5.2.0.100, 5.3.0.7 becomes 5.3. Null when the app numbers the two differently, such as 16.0.1 for 2026.1.
    /// </summary>
    internal static string? NextShown(string shown, string itsVersion, string version)
    {
        static int[] Numbers(string text) => DetectionScriptGenerator.ReadVersion(text) is { Length: > 0 } read ? read.Split('.').Select(int.Parse).ToArray() : [];
        var next = version.Trim();
        if (shown.Trim().Length == 0)
        {
            return next;
        }

        int[] seen = Numbers(shown), whole = Numbers(itsVersion);
        if (seen.Length == 0 || whole.Length == 0)
        {
            return null;
        }

        var parts = next.Split('.');
        if (seen.Length < whole.Length && whole.Take(seen.Length).SequenceEqual(seen))
        {
            return DetectionRules.IsVersion(next) && parts.Length > seen.Length ? string.Join('.', parts.Take(seen.Length)) : next;
        }

        // Installed apps may also show more, such as 5.2.0.417 for 5.2.0. This version or later still finds that.
        var known = Numbers(DetectionRules.WithoutTrailingZeros(string.Join('.', whole)));
        return seen.Take(known.Length).SequenceEqual(known) ? next : null;
    }
    /// <summary>True when the catalogue's key names a version, so it's only right for that version.</summary>
    private static bool ChangesWithTheVersion(WingetFinding w) =>
        IsCodeKey(w.ProductCode) || NamesVersion(w.ProductCode, w.Version);

    /// <summary>
    /// The name an EXE installer probably gives its key under Uninstall. Null for the kinds that name it with a code, and
    /// for anything that isn't an EXE.
    /// </summary>
    private static string? GuessedUninstallKey(InstallerAnalysis? a)
    {
        if (a is not { Kind: InstallerKind.Exe } || a.Framework is InstallerFramework.None or InstallerFramework.Generic
            or InstallerFramework.ElectronNsis or InstallerFramework.WixBurn or InstallerFramework.InstallShield
            or InstallerFramework.InstallShieldMsi or InstallerFramework.AdvancedInstaller or InstallerFramework.Install4j)
        {
            return null;
        }

        var name = ProjectFactory.CleanProductName(a.BestName, string.Empty, a.BestVersion).Replace('\\', ' ').Trim();
        return name.Length == 0 ? null : a.Framework == InstallerFramework.InnoSetup ? name + "_is1" : name;
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>True when two rules look for the same thing, whatever their version checks.</summary>
    public static bool SameTarget(DetectionRule a, DetectionRule b)
    {
        static bool Same(string x, string y) => string.Equals(x.Trim(), y.Trim(), StringComparison.OrdinalIgnoreCase);
        return a.Kind == b.Kind && a.Kind switch
        {
            DetectionKind.Msi => IsProductCode(a.ProductCode) && SameCode(a.ProductCode, b.ProductCode),
            DetectionKind.UninstallEntry => Same(a.DisplayName, b.DisplayName),
            DetectionKind.File => Same(a.Path, b.Path) && Same(a.Item, b.Item),
            DetectionKind.Registry => Same(a.Path, b.Path) && (Same(a.Item, b.Item) || (IsAppsEntry(a) && IsAppsEntry(b))),
            _ => Same(DetectionScriptGenerator.Comparable(a.Script), DetectionScriptGenerator.Comparable(b.Script)),
        };
    }

    /// <summary>True when the rule checks an Installed apps entry, or the version in it.</summary>
    private static bool IsAppsEntry(DetectionRule rule) =>
        rule.Item.Trim() is var item && (item.Length == 0 || string.Equals(item, RegistryTarget.DisplayVersion, StringComparison.OrdinalIgnoreCase))
        && RegistryTarget.For(rule).IsUninstallEntry;

    /// <summary>True when the rule only checks that the app is there.</summary>
    internal static bool FindsAnyVersion(DetectionRule rule) => rule.Kind switch
    {
        DetectionKind.Msi => !rule.CheckProductVersion,
        DetectionKind.UninstallEntry => string.IsNullOrWhiteSpace(rule.MinimumVersion),
        DetectionKind.File => rule.FileType == FileDetectionType.Exists,
        DetectionKind.Registry => rule.RegistryType == RegistryDetectionType.Exists,
        _ => false,
    };

    private static bool ChecksVersion(DetectionRule rule) => rule.Kind switch
    {
        DetectionKind.File => rule.FileType == FileDetectionType.Version,
        DetectionKind.Registry => rule.RegistryType is RegistryDetectionType.Version or RegistryDetectionType.String,
        _ => !FindsAnyVersion(rule),
    };

    private static bool SameVersionCheck(DetectionRule a, DetectionRule b)
    {
        static bool Same(string x, string y) => DetectionRules.WithoutTrailingZeros(x) == DetectionRules.WithoutTrailingZeros(y);
        return (FindsAnyVersion(a) && FindsAnyVersion(b))
            || (a.CheckProductVersion == b.CheckProductVersion && Same(a.ProductVersion, b.ProductVersion) && a.FileType == b.FileType
                && a.RegistryType == b.RegistryType && a.Operator == b.Operator && Same(a.Value, b.Value) && Same(a.MinimumVersion, b.MinimumVersion));
    }

    /// <summary>True when two rules look for the same thing in the same way.</summary>
    public static bool SameRule(DetectionRule a, DetectionRule b, bool ignoreTrailingZeros = false)
    {
        bool SameVersion(string x, string y) => x == y || (ignoreTrailingZeros && DetectionRules.WithoutTrailingZeros(x) == DetectionRules.WithoutTrailingZeros(y));
        return SameTarget(a, b) && string.Equals(a.Item.Trim(), b.Item.Trim(), StringComparison.OrdinalIgnoreCase)
            && a.CheckProductVersion == b.CheckProductVersion && SameVersion(a.ProductVersion, b.ProductVersion)
            && a.Check32BitOn64System == b.Check32BitOn64System && a.FileType == b.FileType && a.RegistryType == b.RegistryType
            && a.RegistryMarkerId == b.RegistryMarkerId && a.Operator == b.Operator && SameVersion(a.Value, b.Value)
            && SameVersion(a.MinimumVersion, b.MinimumVersion) && a.PublisherFilter == b.PublisherFilter
            && a.RunAs32Bit == b.RunAs32Bit && a.EnforceSignatureCheck == b.EnforceSignatureCheck;
    }
    /// <summary>True when the package installs for one user. An MSI's own scope decides where it installs, so it isn't guessed.</summary>
    private static bool IsPerUser(PackageProject project, InstallerAnalysis? a) => a?.Kind != InstallerKind.Msi && InstallsAsUser(project);

    internal static bool InstallsAsUser(PackageProject project) =>
        string.Equals(project.Intune.InstallExperience?.Trim(), "user", StringComparison.OrdinalIgnoreCase);

    private static bool IsX86(InstallerAnalysis a) => string.Equals(a.Architecture, "x86", StringComparison.OrdinalIgnoreCase);

    /// <summary>The text as a file or folder name, without characters Windows, Intune's variables or the toolkit's would trip over.</summary>
    private static string PathName(string text) =>
        string.Concat(text.Where(c => c is not ('%' or '$') && !Path.GetInvalidFileNameChars().Contains(c))).Trim().TrimEnd('.', ' ');

    private static string Sentences(params string[] parts) => string.Join(' ', parts.Where(p => p.Length > 0));

    public static bool IsProductCode(string? value) => !string.IsNullOrWhiteSpace(value) && Guid.TryParse(value.Trim(), out _);

    private static string Normalise(string code) => Guid.TryParse(code.Trim(), out var g) ? g.ToString("B").ToUpperInvariant() : code.Trim();

    private static bool SameCode(string a, string b) => string.Equals(Normalise(a), Normalise(b), StringComparison.OrdinalIgnoreCase);

    private static HashSet<string> Words(string text) =>
        Regex.Split(text.ToLowerInvariant(), @"[^a-z0-9]+").Where(w => w.Length > 1).ToHashSet();

    /// <summary>How a person can replace a guess with the real value. The full test looks for it for EXE installers.</summary>
    private static string FindOut(InstallerAnalysis? a, string what) => a is { Kind: InstallerKind.Exe, InstalledApp: null }
        ? $"A full lifecycle test in Windows Sandbox can find {(what == "it" ? "the real one" : "the real ones")}, or check {what} on a PC where the app is installed."
        : $"Check {what} on a PC where the app is installed.";

    /// <summary>A number or a kind of processor in an app's name, which says nothing about which app it is.</summary>
    [GeneratedRegex(@"^(v?[0-9]+|x64|x86|amd64|arm64|win64|win32|bit)$")]
    private static partial Regex VersionWord();

    private static readonly HashSet<string> GeneralWords = ["app", "application", "for", "windows", "setup", "installer", "the", "and"];

    /// <summary>
    /// How well the name of an entry in Installed apps fits the app's. Higher is better. Zero when it only has the vendor's
    /// name in common, as the app's components and the vendor's other apps do too.
    /// </summary>
    internal static int NameScore(string name, string appName, string installerName, string vendor)
    {
        var words = Words(name);
        var company = Words(vendor);
        var own = Words(appName).Except(company).Except(GeneralWords).ToHashSet();
        if (own.Count > 0 && !words.Overlaps(own.Union(Words(installerName).Except(company).Except(GeneralWords))))
        {
            return 0;
        }

        // "Contoso Notes 2610 (x64)" is the app rather than "Contoso Notes Helper", so its version counts for less than a word.
        var known = Words($"{vendor} {appName} {installerName}");
        return words.Sum(w => known.Contains(w) ? 100 : VersionWord().IsMatch(w) ? -1 : -10);
    }

    private static int Score(string name, HashSet<string> words) => Words(name).Count(words.Contains) * 10 - Words(name).Count(w => !words.Contains(w));

    /// <summary>The name with its version replaced by a wildcard, so the rule keeps working after updates.</summary>
    private static string WildcardName(string displayName, string version) =>
        InstalledAppNames.DetectionName(displayName, version) is var name && name.EndsWith('*')
            ? name
            : name + "*";

    /// <summary>Splits an install folder into the folder above it, with environment variables, and its own name.</summary>
    private static (string Folder, string Item) SplitFolder(string location)
    {
        var path = location.Trim().Trim('"').Replace('/', '\\').TrimEnd('\\');
        var item = Path.GetFileName(path);
        var parent = path.Length > item.Length ? path[..(path.Length - item.Length)].TrimEnd('\\') : string.Empty;
        if (UserProfileFolder().Match(parent) is { Success: true } profile)
        {
            return (UserFolder + profile.Groups["rest"].Value, item);
        }

        (string Prefix, string Variable)[] known =
        [
            (@"C:\Program Files (x86)", "%ProgramFiles(x86)%"),
            (@"C:\Program Files", "%ProgramFiles%"),
            (@"C:\ProgramData", "%ProgramData%"),
            (@"C:\Windows", "%windir%"),
        ];
        foreach (var (prefix, variable) in known)
        {
            if (parent.Equals(prefix, StringComparison.OrdinalIgnoreCase) || parent.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase))
            {
                return (variable + parent[prefix.Length..], item);
            }
        }

        return (parent, item);
    }
}
