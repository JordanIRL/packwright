using System.Text.RegularExpressions;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Models;
using Packwright.Core.Packaging;

namespace Packwright.Core.Generation;

/// <summary>One way the removal remediation recognises the app in Installed apps.</summary>
/// <param name="Pattern">A regular expression the entry's display name must match, ignoring case.</param>
/// <param name="Label">The rule as people read it, for example "named like Contoso Agent*".</param>
/// <param name="Publisher">A regular expression an entry's publisher must match when it has one. Empty for any publisher.</param>
/// <param name="Type">MSI or EXE to match only that kind of entry. Empty for both.</param>
/// <param name="Arguments">Arguments that replace the EXE uninstaller's own, as the package's uninstall step uses them. Null keeps the uninstaller's.</param>
/// <param name="AdditionalArguments">Arguments added after the uninstaller's.</param>
public sealed record RemovalNameRule(string Pattern, string Label, string Publisher, string Type, string? Arguments, string AdditionalArguments);

/// <summary>What the removal remediation deletes after the uninstall, as the cleanup step lists it.</summary>
public sealed class RemovalCleanup
{
    public List<string> Folders { get; } = [];
    public List<string> Files { get; } = [];
    public List<string> RegistryKeys { get; } = [];

    /// <summary>Files or folders relative to each user's profile folder.</summary>
    public List<string> ProfilePaths { get; } = [];

    /// <summary>Keys relative to each user's registry, such as Software\Contoso.</summary>
    public List<string> UserKeys { get; } = [];

    public List<string> EmptyFolders { get; } = [];
    public List<string> EmptyKeys { get; } = [];
    public List<string> Services { get; } = [];
    public List<string> Tasks { get; } = [];

    public int MachineCount => Folders.Count + Files.Count + RegistryKeys.Count + Services.Count + Tasks.Count;

    public int UserCount => ProfilePaths.Count + UserKeys.Count;

    public bool IsEmpty => MachineCount + UserCount + EmptyFolders.Count + EmptyKeys.Count == 0;
}

/// <summary>
/// How the removal remediation finds the app and what it removes. Everything comes from the package itself: the
/// Installed apps entries its uninstall removes and the silent switches it uses, its detection, the MSI's upgrade
/// code, the apps it asks to close and the cleanup its uninstall runs, together with what the latest full lifecycle
/// test in Windows Sandbox saw the install add and the uninstall leave behind.
/// </summary>
public sealed partial class RemovalPlan
{
    /// <summary>Toolkit variables the remediation script defines, so cleanup paths written for the toolkit work there too.</summary>
    public static readonly IReadOnlyDictionary<string, string> PathVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["envProgramFiles"] = "[System.Environment]::GetFolderPath('ProgramFiles')",
        ["envProgramFilesX86"] = "[System.Environment]::GetFolderPath('ProgramFilesX86')",
        ["envCommonProgramFiles"] = "[System.Environment]::GetFolderPath('CommonProgramFiles')",
        ["envCommonProgramFilesX86"] = "[System.Environment]::GetFolderPath('CommonProgramFilesX86')",
        ["envProgramData"] = "[System.Environment]::GetFolderPath('CommonApplicationData')",
        ["envCommonDesktop"] = "[System.Environment]::GetFolderPath('CommonDesktopDirectory')",
        ["envCommonStartMenu"] = "[System.Environment]::GetFolderPath('CommonStartMenu')",
        ["envCommonStartMenuPrograms"] = "[System.Environment]::GetFolderPath('CommonPrograms')",
        ["envAllUsersProfile"] = "$env:ALLUSERSPROFILE",
        ["envPublic"] = "$env:PUBLIC",
        ["envSystemDrive"] = "$env:SystemDrive",
        ["envSystemRoot"] = "$env:SystemRoot",
        ["envWinDir"] = "$env:WINDIR",
    };

    private string Vendor { get; init; } = string.Empty;

    internal string BundleFile { get; private init; } = string.Empty;

    public string AppName { get; private init; } = string.Empty;

    public RemovalScope Scope { get; private init; }

    /// <summary>True when Remediate.ps1 schedules a delayed IME restart after verified removal.</summary>
    public bool RestartIntuneAfterRemoval { get; private init; } = true;

    public List<RemovalNameRule> Names { get; } = [];

    public List<string> ProductCodes { get; } = [];

    /// <summary>MSI upgrade codes in the packed form Windows Installer uses in the registry.</summary>
    public List<string> UpgradeCodes { get; } = [];

    /// <summary>Process names without .exe, closed before the uninstall.</summary>
    public List<string> Processes { get; } = [];

    public RemovalCleanup Cleanup { get; } = new();

    /// <summary>The full lifecycle test the plan uses, if any.</summary>
    public TestReport? Test { get; private init; }

    /// <summary>Cleanup items that use toolkit variables a script outside the toolkit doesn't have.</summary>
    public List<string> LeftOut { get; } = [];

    public const string CantFindMessage = "The removal scripts are disabled because Packwright cannot identify the app. Add an Installed apps name or MSI product code to Uninstall or Detection and rebuild.";

    /// <summary>True when the remediation has something to look for.</summary>
    public bool CanFind => Names.Count > 0 || ProductCodes.Count > 0 || UpgradeCodes.Count > 0;

    /// <summary>The remediation as Intune lists it.</summary>
    public string DisplayName => Scope == RemovalScope.Everywhere ? $"Remove {AppName}" : $"Remove {AppName} installed by users";

    public string Description => Scope == RemovalScope.Everywhere
        ? $"Silently uninstalls all matching versions of {AppName} from user profiles and the whole PC, including copies installed by Intune."
        : $"Silently uninstalls all matching versions of {AppName} from user profiles. Copies installed for the whole PC stay.";

    /// <summary>The plan for <paramref name="project"/>, adding what <paramref name="test"/> found when there is one.</summary>
    public static RemovalPlan For(PackageProject project, TestReport? test = null)
    {
        var installer = InstallerSwitches.MainInstaller(project)?.Analysis;
        var vendorName = string.IsNullOrWhiteSpace(project.App.Vendor) ? installer?.BestPublisher ?? string.Empty : project.App.Vendor;
        var plan = new RemovalPlan
        {
            AppName = AppNameOf(project),
            Vendor = ProjectFactory.CleanVendor(vendorName),
            BundleFile = installer is { Framework: InstallerFramework.WixBurn } ? Path.GetFileName(installer.FileName) : "",
            Scope = project.Intune.RemovalScope,
            RestartIntuneAfterRemoval = project.Intune.RestartIntuneAfterRemoval,
            Test = test,
        };
        var vendor = PublisherPattern(vendorName);

        // The package's own uninstall: the apps it removes, with the switches it uses, and its cleanup.
        foreach (var (type, _, step) in project.AllSteps())
        {
            if (type == DeploymentType.Uninstall && step.Enabled)
            {
                plan.AddStep(step, vendor, installer, project.App.Version);
            }
        }

        // Detection finds the installed app too.
        foreach (var rule in project.Detection.Rules)
        {
            if (rule.Kind == DetectionKind.UninstallEntry && !string.IsNullOrWhiteSpace(rule.DisplayName))
            {
                var name = rule.DisplayName.Trim();
                var publisher = string.IsNullOrWhiteSpace(rule.PublisherFilter) ? vendor : WildcardToRegex(rule.PublisherFilter.Trim());
                plan.AddDisplayName(name, "Detection", publisher, string.Empty, plan.ArgumentsFor(name), rule.MinimumVersion, project.App.Version);
            }
            else if (rule.Kind == DetectionKind.Msi)
            {
                plan.AddProductCode(rule.ProductCode);
            }
        }

        // Include releases with different product codes, including a selected MSI inside an EXE.
        if (installer is { Kind: InstallerKind.Msi })
        {
            plan.AddProductCode(installer.ProductCode);
            plan.AddMsi(installer.ProductName, installer.ProductVersion, installer.Manufacturer, installer.UpgradeCode, vendor);
        }
        else if (installer?.InstalledApp is { } seen)
        {
            if (seen.WindowsInstaller)
            {
                plan.AddProductCode(seen.ProductCode);
            }

            var publisher = PublisherPattern(seen.Publisher) is { Length: > 0 } maker ? maker : vendor;
            plan.AddDisplayName(seen.DisplayName, "Exact", publisher, seen.WindowsInstaller ? "MSI" : "EXE",
                plan.ArgumentsFor(seen.DisplayName), seen.DisplayVersion);
        }

        // What the latest full lifecycle test saw: the entries the install added and the uninstall removed, other apps
        // the install added that are still there afterwards, and what was left behind.
        if (test is not null)
        {
            var leftovers = LeftoverAnalysis.Analyze(test, project.App.Name, project.App.Vendor);
            foreach (var app in leftovers.RemovedApps)
            {
                if (app.Msi == true)
                {
                    plan.AddProductCode(app.Key);
                }

                var publisher = PublisherPattern(app.Publisher) is { Length: > 0 } maker ? maker : vendor;
                plan.AddDisplayName(app.Name, "Exact", publisher, app.Msi switch { true => "MSI", false => "EXE", _ => string.Empty },
                    plan.ArgumentsFor(app.Name), app.Version, project.App.Version);
            }

            foreach (var group in leftovers.Groups.Where(g => g.Kind is LeftoverGroupKind.LeftBehind or LeftoverGroupKind.StillInstalled))
            {
                foreach (var step in group.Fix)
                {
                    var observed = test.Apps.FirstOrDefault(a => a.Name == step.Get("Name"));
                    plan.AddStep(step, PublisherPattern(observed?.Publisher), installer, observed?.Version ?? project.App.Version);
                }
            }
        }

        foreach (var msi in installer?.Options?.Msis ?? [])
        {
            if (Guid.TryParse(msi.ProductCode, out var code) && plan.ProductCodes.Contains(code.ToString("B"), StringComparer.OrdinalIgnoreCase))
            {
                plan.AddMsi(msi.ProductName, msi.ProductVersion, msi.Manufacturer, msi.UpgradeCode, vendor);
            }
        }

        foreach (var process in project.Experience.ProcessesToClose)
        {
            var name = process.Name.Trim();
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                name = name[..^4];
            }

            if (name.Length > 0 && !plan.Processes.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                plan.Processes.Add(name);
            }
        }

        return plan;
    }

    /// <summary>The newest finished full lifecycle test in <paramref name="sandboxDir"/> that uninstalled the package.</summary>
    public static TestReport? LatestTest(string? sandboxDir, PackageProject project)
    {
        if (string.IsNullOrWhiteSpace(sandboxDir))
        {
            return null;
        }

        // A shared output folder can hold reports for other apps. Never inherit their removal rules.
        return TestReport.ReadAll(sandboxDir)
            .Where(r => r.IsFinished && r.ScenarioValue == TestScenario.Lifecycle && r.Checks.Any(c => c.Id == "uninstall-apps"))
            .Where(r => IsSameApp(r.AppName, project))
            .MaxBy(r => r.Finished);
    }

    /// <summary>True when a test report's app name is this app's, in any version.</summary>
    public static bool IsSameApp(string? reportName, PackageProject project)
    {
        var title = string.Join(' ', new[] { project.App.Vendor, project.App.Name }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return !string.IsNullOrWhiteSpace(reportName) && title.Length > 0
            && (reportName.Equals(project.App.DisplayTitle, StringComparison.OrdinalIgnoreCase)
                || reportName.Equals(title, StringComparison.OrdinalIgnoreCase)
                || (reportName.StartsWith(title + " ", StringComparison.OrdinalIgnoreCase) && Version.TryParse(reportName[(title.Length + 1)..], out _)));
    }

    /// <summary>What the remediation looks for and removes, one line each, for the Intune page and the README.</summary>
    public IReadOnlyList<string> Summary()
    {
        var lines = new List<string>();
        if (Names.Count > 0)
        {
            lines.Add("Installed apps entries " + StepCatalog.JoinWords(Names.Select(n => n.Label).Distinct(StringComparer.OrdinalIgnoreCase).ToList()));
        }

        var codes = ProductCodes.Count;
        if (codes > 0 || UpgradeCodes.Count > 0)
        {
            var parts = new List<string>();
            if (codes > 0)
            {
                parts.Add(codes == 1 ? $"the product code {ProductCodes[0]}" : $"{codes} product codes");
            }

            if (UpgradeCodes.Count > 0)
            {
                parts.Add("a matching MSI upgrade code");
            }

            lines.Add("Windows Installer products with " + string.Join(" or ", parts));
            if (Names.Count == 0 && UpgradeCodes.Count == 0)
            {
                lines.Add("Only these product codes are known. Add an Installed apps name to find releases with other codes");
            }
        }

        if (Processes.Count > 0)
        {
            lines.Add("Closes " + StepCatalog.JoinWords(Processes.Select(p => p + ".exe").ToList()) + " first");
        }

        var cleanup = new List<string>();
        void Count(int n, string one, string many)
        {
            if (n > 0)
            {
                cleanup.Add(n == 1 ? $"1 {one}" : $"{n} {many}");
            }
        }

        if (Scope == RemovalScope.Everywhere)
        {
            Count(Cleanup.Folders.Count, "folder", "folders");
            Count(Cleanup.Files.Count, "file", "files");
            Count(Cleanup.RegistryKeys.Count, "registry key", "registry keys");
            Count(Cleanup.Services.Count, "service", "services");
            Count(Cleanup.Tasks.Count, "scheduled task", "scheduled tasks");
        }

        Count(Cleanup.UserCount, "item in each user's profile", "items in each user's profile");
        if (cleanup.Count > 0)
        {
            lines.Add("Then deletes what the uninstall leaves behind: " + StepCatalog.JoinWords(cleanup));
        }

        if (Scope == RemovalScope.InstalledByUsers)
        {
            lines.Add("For a copy in someone's profile, also deletes its folder, shortcuts and startup entry if the uninstall left them");
        }
        else if (BundleFile.Length > 0)
        {
            lines.Add("Removes each PC-wide installer's Package Cache folder only if it is empty");
        }

        if (RestartIntuneAfterRemoval)
        {
            lines.Add("Schedules a delayed Intune check-in (IME service restart) after verified removal so required apps reinstall sooner");
        }

        return lines;
    }

    // ------------------------------------------------------------------ building

    private void AddStep(Step step, string vendor, InstallerAnalysis? installer, string version)
    {
        switch (step.Type)
        {
            case "uninstall-app":
            {
                var type = step.Get("ApplicationType") is "MSI" or "EXE" ? step.Get("ApplicationType") : string.Empty;
                var arguments = step.Has("ArgumentList") ? step.Get("ArgumentList").Trim() : null;
                var additional = step.Get("AdditionalArgumentList").Trim();
                var match = step.Get("NameMatch");
                foreach (var name in Ps.SplitList(step.Get("Name")))
                {
                    AddDisplayName(name, match, vendor, type, (arguments, additional), version, installer?.BestVersion);

                    // ProjectFactory strips "Installer" or "Setup" from a suggested step name. A bundle can
                    // register the original name. Keep both identities with the same silent switches.
                    if (match.Length == 0 && installer is { Kind: InstallerKind.Exe, ProductName.Length: > 0 }
                        && name.Equals(ProjectFactory.CleanProductName(installer.ProductName, string.Empty, installer.BestVersion), StringComparison.OrdinalIgnoreCase))
                    {
                        AddDisplayName(installer.ProductName, match, vendor, type, (arguments, additional), installer.BestVersion);
                    }
                }

                foreach (var code in Ps.SplitList(step.Get("ProductCode")))
                {
                    AddProductCode(code);
                }

                break;
            }

            case "msi" when step.Get("Action") == "Uninstall":
                if (step.Has("ProductCode"))
                {
                    AddProductCode(step.Get("ProductCode"));
                }
                else if (installer is { Kind: InstallerKind.Msi })
                {
                    AddProductCode(installer.ProductCode);
                }

                break;

            case "remove-leftovers":
                AddCleanup(step);
                break;
        }
    }

    private void AddMsi(string name, string version, string manufacturer, string upgradeCode, string vendor)
    {
        if (Guid.TryParse(upgradeCode, out var upgrade))
        {
            var packed = PackGuid(upgrade);
            if (!UpgradeCodes.Contains(packed))
            {
                UpgradeCodes.Add(packed);
            }
        }

        var publisher = PublisherPattern(manufacturer) is { Length: > 0 } maker ? maker : vendor;
        AddDisplayName(name, "Exact", publisher, "MSI", (null, string.Empty), version);
    }

    /// <summary>The switches the package's uninstall uses for an app with this name, so the remediation runs what the test checked.</summary>
    private (string? Arguments, string Additional) ArgumentsFor(string name)
    {
        var sample = name.Replace("*", string.Empty, StringComparison.Ordinal).Trim();
        foreach (var rule in Names)
        {
            if (rule.Type != "MSI" && (rule.Arguments is not null || rule.AdditionalArguments.Length > 0) && Matches(rule.Pattern, sample))
            {
                return (rule.Arguments, rule.AdditionalArguments);
            }
        }

        return (null, string.Empty);
    }

    private void AddProductCode(string? code)
    {
        if (Guid.TryParse(code?.Trim(), out var guid))
        {
            var text = guid.ToString("B").ToUpperInvariant();
            if (!ProductCodes.Contains(text, StringComparer.OrdinalIgnoreCase))
            {
                ProductCodes.Add(text);
            }
        }
    }

    private void AddCleanup(Step step)
    {
        void Add(string key, List<string> target, Func<string, string?>? convert = null)
        {
            foreach (var raw in Ps.SplitList(step.Get(key)))
            {
                var item = convert is null ? raw : convert(raw);
                if (item is null)
                {
                    continue;
                }

                // A Sandbox GUID identifies the tested bundle. The script uses each installed bundle's
                // own cache directory instead, and only after the uninstaller has emptied it.
                if (key is "Folders" or "Files" or "EmptyFolders" && PackageCachePath().IsMatch(item.Trim().Trim('"', '\'').Replace('/', '\\')))
                {
                    continue;
                }

                // Removing an Installed apps entry would conceal a failed or unrelated installation.
                if (key is "RegistryKeys" or "UserKeys" or "EmptyKeys" && UninstallRegistration().IsMatch(item.Replace('/', '\\')))
                {
                    continue;
                }

                if (!UsesKnownVariables(item))
                {
                    if (!LeftOut.Contains(item, StringComparer.OrdinalIgnoreCase))
                    {
                        LeftOut.Add(item);
                    }

                    continue;
                }

                if (!target.Contains(item, StringComparer.OrdinalIgnoreCase))
                {
                    target.Add(item);
                }
            }
        }

        Add("Folders", Cleanup.Folders);
        Add("Files", Cleanup.Files);
        Add("RegistryKeys", Cleanup.RegistryKeys, StepEmitter.NormalizeRegistryProviderPath);
        Add("ProfilePaths", Cleanup.ProfilePaths, p => p.Trim().TrimStart('\\'));
        Add("UserKeys", Cleanup.UserKeys, UserKeyPath);
        Add("EmptyFolders", Cleanup.EmptyFolders);
        Add("EmptyKeys", Cleanup.EmptyKeys, StepEmitter.NormalizeRegistryProviderPath);
        Add("Services", Cleanup.Services);
        Add("Tasks", Cleanup.Tasks, t => t.Trim().TrimEnd('\\') is { Length: > 0 } clean ? (clean.StartsWith('\\') ? clean : "\\" + clean) : null);
    }

    /// <summary>HKCU\Software\Contoso, HKCU:\Software\Contoso, Registry::HKEY_CURRENT_USER\Software\Contoso and Software\Contoso all become Software\Contoso.</summary>
    private static string? UserKeyPath(string key)
    {
        var trimmed = key.Trim();
        foreach (var prefix in new[] { @"Computer\", @"Microsoft.PowerShell.Core\", "Registry::" })
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[prefix.Length..];
            }
        }

        foreach (var prefix in new[] { "HKEY_CURRENT_USER\\", "HKCU:\\", "HKCU\\" })
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var rest = trimmed[prefix.Length..].Trim('\\');
                return rest.Length > 0 ? rest : null;
            }
        }

        foreach (var otherHive in new[] { "HKEY_LOCAL_MACHINE\\", "HKLM:\\", "HKLM\\", "HKEY_CLASSES_ROOT\\", "HKCR:\\", "HKCR\\", "HKEY_USERS\\", "HKU:\\", "HKU\\" })
        {
            if (trimmed.StartsWith(otherHive, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        var relative = trimmed.Trim('\\');
        return relative.Length > 0 && !relative.Contains(':') ? relative : null;
    }

    private static bool UsesKnownVariables(string item)
    {
        foreach (Match match in VariableName().Matches(item))
        {
            if (!PathVariables.ContainsKey(match.Groups[1].Value))
            {
                return false;
            }
        }

        return !item.Contains("$(", StringComparison.Ordinal) && !item.Contains("${", StringComparison.Ordinal);
    }

    private static bool Matches(string pattern, string text)
    {
        try
        {
            return Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>A name short enough to match unrelated apps, such as "App", isn't used.</summary>
    private static bool Meaningful(string name) => name.Count(char.IsLetterOrDigit) >= 3;

    // ------------------------------------------------------------------ names

    private static string AppNameOf(PackageProject project)
    {
        var name = IntuneArtifacts.DisplayName(project);
        return string.IsNullOrWhiteSpace(name) ? "the app" : name;
    }

    private const string Release = @"(?:[\s_-]+\(?|\()(?:v(?:ersion)?\.?\s*)?(?<number>\d+(?:\.\d+)*)\)?";
    private const string Architecture = @"\s*\(?(?:x86|x64|amd64|arm64|(?:32|64)[ -]?bit)(?:\s+[a-z]{2,3}-[a-z]{2,4})?\)?";

    [GeneratedRegex(Release + @"(?=$|[\s_(*?-]|\.[*?])", RegexOptions.IgnoreCase)]
    private static partial Regex ReleaseInName();

    [GeneratedRegex(Architecture + "$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingArchitecture();

    // A standalone number can be a product name (Microsoft 365) or a short release (2610 for 26.10).
    private static bool IsRelease(string number, string?[] versions) => number.Contains('.')
        || versions.Any(v => number == v?.Trim() || (Version.TryParse(v, out var version)
            && (number == $"{version.Major}" || number == $"{version.Major}{version.Minor:D2}")));

    private void AddDisplayName(string displayName, string match, string publisher, string type,
        (string? Arguments, string Additional) arguments, params string?[] versions)
    {
        var name = displayName.Trim();
        if (!Meaningful(name))
        {
            return;
        }

        var (pattern, label) = DisplayNamePattern(name, match, versions);
        if (!Names.Any(n => n.Pattern.Equals(pattern, StringComparison.OrdinalIgnoreCase)
            && n.Publisher.Equals(publisher, StringComparison.OrdinalIgnoreCase)
            && (n.Type.Length == 0 || n.Type == type || match == "Detection")))
        {
            Names.Add(new RemovalNameRule(pattern, label, publisher, type, type == "MSI" ? null : arguments.Arguments, arguments.Additional));
        }
    }

    /// <summary>Vary the release in a display name without turning "Agent 2.4" into a match for "Agent Viewer".</summary>
    private (string Pattern, string Label) DisplayNamePattern(string name, string match, string?[] versions)
    {
        if (match == "Regex")
        {
            return (name, $"matching {name}");
        }

        var release = ReleaseInName().Matches(name).LastOrDefault(m => IsRelease(m.Groups["number"].Value, versions));
        // Packwright's suggested detection wildcard accounts for version suffixes. It is too broad
        // for removal, as "Agent*" also covers "Agent Helper". Preserve explicit custom patterns.
        var wildcard = match is "Wildcard" or "Detection";
        if (match == "Detection" && release is null && name.EndsWith('*') && !name[..^1].Contains('*') && !name.Contains('?'))
        {
            name = name[..^1].TrimEnd();
        }

        var contains = match == "Contains";
        if (release is null && contains)
        {
            return (Escape(name), $"with {name} in the name");
        }

        if (release is null && wildcard && (name.Contains('*') || name.Contains('?')))
        {
            return (WildcardToRegex(name), $"named like {name}");
        }

        var stem = TrailingArchitecture().Replace(release is null ? name : name[..release.Index], "");
        if (!Meaningful(stem))
        {
            return ("^" + Escape(name) + "$", $"named {name}");
        }

        // A trailing wildcard on the version (2.4.*) must not widen the product name.
        // Keep edition text such as "Pro" if it follows the version.
        var suffix = release is null ? "" : name[(release.Index + release.Length)..];
        var arch = suffix.Length == 0 || (wildcard && suffix is "*" or ".*")
            || TrailingArchitecture().Match(suffix) is { Success: true, Index: 0 };
        string Part(string text) => wildcard ? WildcardPart(text) : Escape(text);
        var end = arch ? $"(?:{Architecture})?" : Part(suffix);
        var start = contains ? "" : "^";
        if (match is "" or "Detection" && Vendor.Length > 0 && !stem.StartsWith(Vendor + " ", StringComparison.OrdinalIgnoreCase))
        {
            start += $"(?:{Escape(Vendor)} +)?";
        }

        // Some installers display the architecture first, or mark per-user installations explicitly.
        var version = $"(?:{Release}|{Architecture}{Release})?";
        return ($"{start}{Part(stem)}{version}{end}(?: +\\((?:User|Machine|System|All Users)\\))?$", $"named {stem}" + (arch ? "" : suffix));
    }

    /// <summary>Allow legal forms of the same publisher, never a partial match on a single company word.</summary>
    public static string PublisherPattern(string? company)
    {
        var name = ProjectFactory.CleanVendor(company ?? string.Empty);
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        const string legalForm = @"(?:[\s,]+(?:Inc(?:orporated)?|Corp(?:oration)?|L(?:td|imited)|LLC|GmbH|AG|AB|Co|S\.?A|B\.?V)\.?){0,2}";
        return $@"^\s*{Escape(name)}{legalForm}\s*$";
    }

    /// <summary>A wildcard pattern (* and ?) as an anchored regular expression.</summary>
    public static string WildcardToRegex(string wildcard) => "^" + WildcardPart(wildcard.Trim()) + "$";

    private static string WildcardPart(string text) =>
        Escape(text).Replace("\\*", ".*", StringComparison.Ordinal).Replace("\\?", ".", StringComparison.Ordinal);

    /// <summary>Text as a regular expression that matches it literally. Spaces stay as they are, so the pattern stays readable.</summary>
    private static string Escape(string text) => Regex.Escape(text).Replace("\\ ", " ", StringComparison.Ordinal);

    /// <summary>A GUID in the form Windows Installer keeps under Installer\UpgradeCodes and Installer\Products.</summary>
    public static string PackGuid(Guid guid)
    {
        var hex = guid.ToString("N").ToUpperInvariant();
        return new string(PackOrder.Select(i => hex[i]).ToArray());
    }

    /// <summary>Reversing each part of a GUID is its own inverse, so the same order packs and unpacks.</summary>
    internal static readonly int[] PackOrder =
        [7, 6, 5, 4, 3, 2, 1, 0, 11, 10, 9, 8, 15, 14, 13, 12, 17, 16, 19, 18, 21, 20, 23, 22, 25, 24, 27, 26, 29, 28, 31, 30];

    [GeneratedRegex(@"\$([A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex VariableName();

    [GeneratedRegex(@"^(?:\$env:?(?:ProgramData|AllUsersProfile)|%(?:ProgramData|AllUsersProfile)%|(?:[A-Z]:|\$env:?SystemDrive|%SystemDrive%)\\+ProgramData)\\+Package Cache(?:\\|$)", RegexOptions.IgnoreCase)]
    private static partial Regex PackageCachePath();

    [GeneratedRegex(@"\\Microsoft\\Windows\\CurrentVersion\\Uninstall(?:\\|$)", RegexOptions.IgnoreCase)]
    private static partial Regex UninstallRegistration();
}
