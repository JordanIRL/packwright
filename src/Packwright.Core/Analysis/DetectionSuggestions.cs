using System.Text.RegularExpressions;
using Packwright.Core.Generation;
using Packwright.Core.Models;

namespace Packwright.Core.Analysis;

/// <summary>An MSI product code Packwright found for the app, and where it came from.</summary>
/// <param name="FromCatalogue">The version is the winget catalogue's, which may differ from the one Windows Installer records.</param>
public sealed record MsiProductCandidate(string ProductCode, string ProductName, string ProductVersion, string Source, bool IsPacked, bool FromCatalogue = false)
{
    public string Title => string.IsNullOrWhiteSpace(ProductVersion) || ProductName.Contains(ProductVersion, StringComparison.OrdinalIgnoreCase)
        ? ProductName
        : $"{ProductName} {ProductVersion}";
}

/// <summary>A detection rule filled in from what Packwright knows about the app.</summary>
public sealed class DetectionFill
{
    public required DetectionRule Rule { get; init; }

    /// <summary>Where the details came from, in plain words. Empty when nothing was found.</summary>
    public string Source { get; init; } = string.Empty;

    /// <summary>Something to check before relying on the rule, such as a guessed folder.</summary>
    public string Caution { get; init; } = string.Empty;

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

    [GeneratedRegex(@"visual c\+\+|vc_?redist|vcruntime|\.net (desktop )?runtime|windowsdesktop-runtime|webview2|directx|sql server.*(local ?db|express)|redistributable", RegexOptions.IgnoreCase)]
    private static partial Regex SharedRuntime();

    [GeneratedRegex(@"^[A-Za-z]:\\Users\\(?!Public(?:\\|$)|Default(?:\\|$))[^\\]+\\AppData\\Local(?<rest>\\.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex UserLocalAppData();

    [GeneratedRegex(@"^[A-Za-z]:\\Users\\(?!Public(?:\\|$)|Default(?:\\|$))[^\\]+\\AppData\\Roaming(?<rest>\\.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex UserRoamingAppData();

    [GeneratedRegex(@"^[A-Za-z]:\\Users\\(?!Public(?:\\|$)|Default(?:\\|$))[^\\]+(?<rest>\\.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex UserProfileFolder();

    /// <summary>The detection method that suits the project's installer best.</summary>
    public static DetectionKind Recommended(PackageProject project) => Recommended(project, InstallerSwitches.MainInstaller(project));

    private static DetectionKind Recommended(PackageProject project, PackageFile? installer)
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

        if (a.InstalledApp is { WindowsInstaller: true } seen && IsProductCode(seen.ProductCode))
        {
            return DetectionKind.Msi;
        }

        if (a.Winget is { Found: true, HasMsiProductCode: true })
        {
            return DetectionKind.Msi;
        }

        return DetectionKind.UninstallEntry;
    }

    /// <summary>A rule of <paramref name="kind"/> with its details filled in from what Packwright knows about the app.</summary>
    public static DetectionFill Create(PackageProject project, DetectionKind kind) => Create(project, kind, InstallerSwitches.MainInstaller(project));

    public static DetectionFill Create(PackageProject project, DetectionKind kind, PackageFile? installer) => kind switch
    {
        DetectionKind.Msi => Msi(project, installer),
        DetectionKind.UninstallEntry => UninstallEntry(project, installer),
        DetectionKind.File => FileRule(project, installer),
        DetectionKind.Registry => RegistryRule(project, installer),
        _ => ScriptRule(project, installer),
    };

    /// <summary>The rule for the recommended method, or null when nothing is known that a rule could be built from.</summary>
    public static DetectionFill? Default(PackageProject project, PackageFile? installer)
    {
        if (installer?.Analysis is not { } a || a.Kind is not (InstallerKind.Msi or InstallerKind.Msix or InstallerKind.Exe))
        {
            return null;
        }

        var fill = Create(project, Recommended(project, installer), installer);
        return fill.IsFilled ? fill : null;
    }

    /// <summary>True when the project has one detection rule and it's still the one Packwright filled in.</summary>
    public static bool HasDefaultRule(PackageProject project) =>
        project.Detection.Rules is [var only] && Default(project, InstallerSwitches.MainInstaller(project)) is { Rule: var original }
        && SameTarget(original, only)
        && only.PublisherFilter == original.PublisherFilter && only.MinimumVersion == original.MinimumVersion
        && only.CheckProductVersion == original.CheckProductVersion && only.ProductVersion == original.ProductVersion
        && only.Operator == original.Operator && only.RunAs32Bit == original.RunAs32Bit
        && only.EnforceSignatureCheck == original.EnforceSignatureCheck;

    /// <summary>
    /// After Packwright learns more about the app, such as from the winget catalogue, replaces a detection rule nobody
    /// changed with a better one. Returns the new rule's fill, or null when the rule stays.
    /// </summary>
    public static DetectionFill? Improve(PackageProject project, bool wasDefault)
    {
        if (!wasDefault || project.Detection.Rules is not [var only] || Default(project, InstallerSwitches.MainInstaller(project)) is not { } fill || SameTarget(fill.Rule, only))
        {
            return null;
        }

        project.Detection.Rules[0] = fill.Rule;
        return fill;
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

        var files = project.Files.Where(f => f.Analysis is { Kind: InstallerKind.Msi }).OrderByDescending(f => f == installer).ToList();
        if (installer?.Analysis is { Kind: InstallerKind.Msi } && !files.Contains(installer))
        {
            files.Insert(0, installer);
        }

        foreach (var file in files)
        {
            var a = file.Analysis!;
            var sourceName = string.IsNullOrWhiteSpace(file.FileName) ? a.FileName : file.FileName;
            Add(new(a.ProductCode, a.ProductName, a.ProductVersion, $"Read from {sourceName}.", false));
        }

        if (installer?.Analysis is not { } main)
        {
            return list;
        }

        if (main.InstalledApp is { WindowsInstaller: true } seen)
        {
            Add(new(seen.ProductCode, seen.DisplayName, seen.DisplayVersion, $"The Windows Sandbox check saw {installer.FileName} install it as {seen.DisplayName}.", false));
        }

        if (main.Winget is { Found: true, HasMsiProductCode: true } w)
        {
            var name = string.IsNullOrWhiteSpace(w.DisplayName) ? project.App.DisplayTitle : w.DisplayName;
            Add(new(w.ProductCode, name, w.Version, $"From the winget catalogue's entry for {w.Id} {w.Version}.", false, FromCatalogue: true));
        }

        if (main.Options?.Msis is { Count: > 0 } packed)
        {
            var words = Words($"{project.App.Vendor} {project.App.Name}");
            foreach (var msi in packed
                .Where(m => !SharedRuntime().IsMatch(m.ProductName))
                .OrderByDescending(m => Score(m.ProductName, words))
                .ThenBy(m => m.ProductName.Length))
            {
                Add(new(msi.ProductCode, string.IsNullOrWhiteSpace(msi.ProductName) ? msi.File : msi.ProductName, msi.ProductVersion,
                    $"Read from {msi.File}, which is packed inside {installer.FileName}.", true));
            }
        }

        return list;
    }

    // ------------------------------------------------------------------ the methods

    private static DetectionFill Msi(PackageProject project, PackageFile? installer)
    {
        var candidates = MsiCandidates(project, installer);
        if (candidates.FirstOrDefault() is { } best)
        {
            // Detect this version or later, so a device that already has a newer build isn't sent this one again,
            // and an older build with the same product code is still upgraded.
            var checksVersion = Version.TryParse(best.ProductVersion.Trim(), out _);
            return new DetectionFill
            {
                Rule = new DetectionRule
                {
                    Kind = DetectionKind.Msi,
                    ProductCode = best.ProductCode,
                    CheckProductVersion = checksVersion,
                    ProductVersion = best.ProductVersion.Trim(),
                    Operator = ComparisonOperator.GreaterThanOrEqual,
                },
                Source = best.Source,
                Caution = best.IsPacked
                    ? $"{installer?.FileName} carries this MSI, but it may be one part of the app rather than the app itself. Check that {best.Title} is the name the app has in Installed apps."
                    : best.FromCatalogue && checksVersion
                        ? $"The version is the winget catalogue's. If Installed apps shows a different version for {best.Title}, use that one."
                        : string.Empty,
            };
        }

        var rule = new DetectionRule { Kind = DetectionKind.Msi, Operator = ComparisonOperator.GreaterThanOrEqual };
        var problem = installer?.Analysis switch
        {
            null => "There's no installer to read a product code from. Add the installer, or type the product code.",
            { Kind: InstallerKind.Exe, Options: null } => $"{installer.FileName} isn't an MSI. Packwright is looking inside it for an MSI it carries.",
            { Kind: InstallerKind.Exe } => $"{installer.FileName} isn't an MSI, and Packwright found no MSI inside it or in the winget catalogue, so there's no product code to fill in. Installed apps entry finds apps that EXE installers add by their name instead.",
            { Kind: InstallerKind.Msix } => "MSIX apps have no MSI product code. Use a custom script, which Packwright fills in for MSIX.",
            _ => $"{installer.FileName} has no MSI product code. Type it, or choose another way to find the app.",
        };
        return new DetectionFill { Rule = rule, Problem = problem };
    }

    private static DetectionFill UninstallEntry(PackageProject project, PackageFile? installer)
    {
        var app = project.App;
        var a = installer?.Analysis;
        var rule = new DetectionRule
        {
            Kind = DetectionKind.UninstallEntry,
            Operator = ComparisonOperator.GreaterThanOrEqual,
            MinimumVersion = FirstNonEmpty(app.Version, a?.BestVersion),
        };

        if (a?.InstalledApp is { DisplayName.Length: > 0 } seen)
        {
            rule.DisplayName = WildcardName(seen.DisplayName, seen.DisplayVersion);
            rule.MinimumVersion = FirstNonEmpty(seen.DisplayVersion, app.Version, a.BestVersion);
            rule.PublisherFilter = seen.Publisher;
            return new DetectionFill { Rule = rule, Source = $"The name the Windows Sandbox check saw {installer!.FileName} add to Installed apps." };
        }

        if (a?.Winget is { Found: true, DisplayName.Length: > 0 } w)
        {
            rule.DisplayName = WildcardName(w.DisplayName, w.Version);
            return new DetectionFill { Rule = rule, Source = $"The name the winget catalogue gives for {w.Id} in Installed apps." };
        }

        if (a is not null && a.Kind is InstallerKind.Msi or InstallerKind.Exe && !string.IsNullOrWhiteSpace(a.BestName))
        {
            rule.DisplayName = ProjectFactory.CleanProductName(a.BestName, string.Empty, a.BestVersion) + "*";
            return new DetectionFill
            {
                Rule = rule,
                Source = $"The product name in {installer!.FileName}.",
                Caution = a.Kind == InstallerKind.Exe ? "Apps sometimes show a slightly different name in Installed apps than their installer has. The * matches anything after it." : string.Empty,
            };
        }

        if (!string.IsNullOrWhiteSpace(app.Name))
        {
            rule.DisplayName = $"{app.Vendor} {app.Name}*".Trim();
            return new DetectionFill { Rule = rule, Source = "The app's vendor and name.", Caution = "Check the name the app shows in Installed apps on a PC where it's installed." };
        }

        return new DetectionFill { Rule = rule, Problem = "Type the name the app shows in Installed apps." };
    }

    private static DetectionFill FileRule(PackageProject project, PackageFile? installer)
    {
        var app = project.App;
        if (installer?.Analysis?.InstalledApp is { InstallLocation.Length: > 0 } seen
            && SplitFolder(seen.InstallLocation) is var (folder, item)
            && folder.Length > 0 && item.Length > 0)
        {
            return new DetectionFill
            {
                Rule = new DetectionRule { Kind = DetectionKind.File, Path = folder, Item = item, FileType = FileDetectionType.Exists },
                Source = $"The folder the Windows Sandbox check saw {installer.FileName} install to.",
            };
        }

        var name = string.IsNullOrWhiteSpace(app.Name) ? "App" : app.Name.Trim();
        var guess = string.IsNullOrWhiteSpace(app.Vendor) ? "%ProgramFiles%" : $@"%ProgramFiles%\{app.Vendor.Trim()}";
        return new DetectionFill
        {
            Rule = new DetectionRule { Kind = DetectionKind.File, Path = guess, Item = name, FileType = FileDetectionType.Exists },
            Source = "Where apps usually install, from the app's vendor and name.",
            Caution = "This is a guess. Check the folder on a PC where the app is installed, and name the app's main file to check its version.",
        };
    }

    private static DetectionFill RegistryRule(PackageProject project, PackageFile? installer)
    {
        var app = project.App;
        var a = installer?.Analysis;
        var version = FirstNonEmpty(app.Version, a?.BestVersion);
        DetectionFill Uninstall(string key, string source, string displayVersion, bool use32BitView = false)
        {
            // The probe reports PSPath including the hive and view. Catalogue entries
            // and older reports may only have the name below Uninstall.
            var target = RegistryTarget.Parse(key);
            if (!target.IsValid)
            {
                target = RegistryTarget.Parse(UninstallKey + key, is32Bit: use32BitView);
            }

            var numeric = Regex.IsMatch(displayVersion, @"^\d+(\.\d+){1,3}$");
            return new DetectionFill
            {
                Rule = new DetectionRule
                {
                    Kind = DetectionKind.Registry,
                    Path = target.EditorPath,
                    Item = displayVersion.Length > 0 ? "DisplayVersion" : string.Empty,
                    RegistryType = displayVersion.Length == 0 ? RegistryDetectionType.Exists
                        : numeric ? RegistryDetectionType.Version : RegistryDetectionType.String,
                    Operator = numeric ? ComparisonOperator.GreaterThanOrEqual : ComparisonOperator.Equal,
                    Value = displayVersion,
                },
                Source = source,
            };
        }

        if (a?.InstalledApp is { Key.Length: > 0 } seen)
        {
            return Uninstall(seen.Key, $"The Installed apps entry the Windows Sandbox check saw {installer!.FileName} add.", seen.DisplayVersion.Trim());
        }

        if (a is { Kind: InstallerKind.Msi } && IsProductCode(a.ProductCode))
        {
            return Uninstall(Normalise(a.ProductCode), $"The Installed apps entry Windows Installer adds for {installer!.FileName}.", version,
                use32BitView: string.Equals(a.Architecture, "x86", StringComparison.OrdinalIgnoreCase));
        }

        if (a?.Winget is { Found: true, ProductCode.Length: > 0 } w)
        {
            return Uninstall(w.ProductCode, $"The Installed apps entry the winget catalogue gives for {w.Id}.", version);
        }

        var key = string.Join('\\', new[] { app.Vendor, app.Name }.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).DefaultIfEmpty("App"));
        return new DetectionFill
        {
            Rule = new DetectionRule { Kind = DetectionKind.Registry, Path = $@"HKEY_LOCAL_MACHINE\SOFTWARE\{key}", RegistryType = RegistryDetectionType.Exists },
            Source = "Where apps often keep their settings, from the app's vendor and name.",
            Caution = "This is a guess. Check the key in the registry on a PC where the app is installed.",
        };
    }

    private static DetectionFill ScriptRule(PackageProject project, PackageFile? installer)
    {
        if (installer?.Analysis is { Kind: InstallerKind.Msix } a)
        {
            return new DetectionFill
            {
                Rule = new DetectionRule { Kind = DetectionKind.Script, Script = DetectionScriptGenerator.MsixScript(a.PackageIdentityName, a.ProductVersion) },
                Source = $"Checks for the MSIX package in {installer.FileName}.",
            };
        }

        var entry = UninstallEntry(project, installer).Rule;
        var name = string.IsNullOrWhiteSpace(entry.DisplayName) ? "App name*" : entry.DisplayName;

        // Like the other methods, the starting point finds this version or later.
        var version = Version.TryParse(entry.MinimumVersion.Trim(), out _) ? entry.MinimumVersion.Trim() : string.Empty;
        var matchParts = new List<string> { $"$_.DisplayName -like {Ps.SingleQuote(Ps.LikePattern(name))}" };
        if (!string.IsNullOrWhiteSpace(entry.PublisherFilter))
        {
            matchParts.Add($"$_.Publisher -like {Ps.SingleQuote(Ps.LikePattern(entry.PublisherFilter.Trim()))}");
        }

        if (version.Length > 0)
        {
            matchParts.Add("($v = ($_.DisplayVersion -replace '^(\\d+)$', '$1.0') -as [System.Version]) -and [System.Version]::new($v.Major, $v.Minor, [Math]::Max(0, $v.Build), [Math]::Max(0, $v.Revision)) -ge $requiredVersion");
        }

        var match = string.Join(" -and ", matchParts);
        var lines = new List<string> { "# Write something and exit with 0 when the app is installed. Write nothing when it isn't." };
        if (version.Length > 0)
        {
            lines.Add($"$requiredVersion = [System.Version]{Ps.SingleQuote(version)}");
            lines.Add("$requiredVersion = [System.Version]::new($requiredVersion.Major, $requiredVersion.Minor, [Math]::Max(0, $requiredVersion.Build), [Math]::Max(0, $requiredVersion.Revision))");
        }

        var keys = string.Equals(project.Intune.InstallExperience, "user", StringComparison.OrdinalIgnoreCase)
            ? "'HKCU:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\*', 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\*', 'HKLM:\\SOFTWARE\\WOW6432Node\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\*'"
            : "'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\*', 'HKLM:\\SOFTWARE\\WOW6432Node\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\*'";
        lines.AddRange(
        [
            $"$keys = {keys}",
            $"$app = Get-ItemProperty -Path $keys -ErrorAction SilentlyContinue | Where-Object {{ {match} }} | Select-Object -First 1",
            "if ($app) {",
            "    Write-Output \"Found $($app.DisplayName) $($app.DisplayVersion)\"",
            "}",
            string.Empty,
        ]);
        var script = string.Join("\r\n", lines);
        return new DetectionFill
        {
            Rule = new DetectionRule { Kind = DetectionKind.Script, Script = script },
            Source = "A starting point that looks for the app by name in Installed apps. Change it to check what you need.",
        };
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
            DetectionKind.File or DetectionKind.Registry => Same(a.Path, b.Path) && Same(a.Item, b.Item),
            _ => Same(a.Script, b.Script),
        };
    }

    public static bool IsProductCode(string? value) => !string.IsNullOrWhiteSpace(value) && Guid.TryParse(value.Trim(), out _);

    private static string Normalise(string code) => Guid.TryParse(code.Trim(), out var g) ? g.ToString("B").ToUpperInvariant() : code.Trim();

    private static bool SameCode(string a, string b) => string.Equals(Normalise(a), Normalise(b), StringComparison.OrdinalIgnoreCase);

    private static string FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? string.Empty;

    private static HashSet<string> Words(string text) =>
        Regex.Split(text.ToLowerInvariant(), @"[^a-z0-9]+").Where(w => w.Length > 1).ToHashSet();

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
        if (UserLocalAppData().Match(parent) is { Success: true } local)
        {
            return ("%LocalAppData%" + local.Groups["rest"].Value, item);
        }

        if (UserRoamingAppData().Match(parent) is { Success: true } roaming)
        {
            return ("%AppData%" + roaming.Groups["rest"].Value, item);
        }

        if (UserProfileFolder().Match(parent) is { Success: true } profile)
        {
            return ("%UserProfile%" + profile.Groups["rest"].Value, item);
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
