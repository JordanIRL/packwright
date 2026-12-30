using System.Text.RegularExpressions;
using Packwright.Core.Analysis;
using Packwright.Core.Models;
using Packwright.Core.Packaging;

namespace Packwright.Core.Generation;

/// <summary>One way the removal remediation recognises the app in Installed apps.</summary>
/// <param name="Pattern">A regular expression the entry's display name must match, ignoring case.</param>
/// <param name="Label">The rule as people read it, for example "named like Contoso Agent*".</param>
/// <param name="Publisher">A regular expression an entry's publisher must match when it has one. Empty for any publisher.</param>
/// <param name="Type">MSI or EXE to match only that kind of entry. Empty for both.</param>
/// <param name="Arguments">Arguments that replace or augment the EXE uninstaller's own, as the package's uninstall step uses them. Null keeps the uninstaller's.</param>
/// <param name="AdditionalArguments">Arguments added after the uninstaller's.</param>
/// <param name="MsiAdditionalArguments">Arguments added to msiexec when uninstalling an MSI copy.</param>
/// <param name="OtherArguments">Arguments for the app's other installers, when several with different switches share the rule. The script picks the set that suits each copy.</param>
public sealed record RemovalNameRule(string Pattern, string Label, string Publisher, string Type, string? Arguments, string AdditionalArguments, string MsiAdditionalArguments = "",
    IReadOnlyList<string>? OtherArguments = null);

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
    public List<string> EmptyProfilePaths { get; } = [];
    public List<string> EmptyUserKeys { get; } = [];

    /// <summary>Keys that go with their values unless another key is in them.</summary>
    public List<string> ChildlessKeys { get; } = [];
    public List<string> ChildlessUserKeys { get; } = [];
    public List<string> Services { get; } = [];
    public List<string> Tasks { get; } = [];

    public int UserCount => ProfilePaths.Count + UserKeys.Count;
}

/// <summary>
/// How the removal remediation finds the app and what it removes. Everything comes from the package itself: the
/// Installed apps entries its uninstall removes and the silent switches it uses, its detection, the MSI's upgrade
/// code, MSIX package identities, the apps it asks to close and the cleanup its uninstall runs, together with what
/// the latest full lifecycle test in Windows Sandbox saw the install add and the uninstall leave behind.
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

    private static readonly (string Prefix, string Variable)[] EnvPathNormalisations =
    [
        ("${env:ProgramFiles(x86)}", "$envProgramFilesX86"),
        ("%ProgramFiles(x86)%", "$envProgramFilesX86"),
        ("${env:ProgramW6432}", "$envProgramFiles"),
        ("$env:ProgramW6432", "$envProgramFiles"),
        ("%ProgramW6432%", "$envProgramFiles"),
        ("${env:ProgramFiles}", "$envProgramFiles"),
        ("$env:ProgramFiles", "$envProgramFiles"),
        ("%ProgramFiles%", "$envProgramFiles"),
        ("${env:CommonProgramFiles(x86)}", "$envCommonProgramFilesX86"),
        ("%CommonProgramFiles(x86)%", "$envCommonProgramFilesX86"),
        ("${env:CommonProgramW6432}", "$envCommonProgramFiles"),
        ("$env:CommonProgramW6432", "$envCommonProgramFiles"),
        ("%CommonProgramW6432%", "$envCommonProgramFiles"),
        ("${env:CommonProgramFiles}", "$envCommonProgramFiles"),
        ("$env:CommonProgramFiles", "$envCommonProgramFiles"),
        ("%CommonProgramFiles%", "$envCommonProgramFiles"),
        ("${env:ProgramData}", "$envProgramData"),
        ("$env:ProgramData", "$envProgramData"),
        ("%ProgramData%", "$envProgramData"),
        ("${env:ALLUSERSPROFILE}", "$envAllUsersProfile"),
        ("$env:ALLUSERSPROFILE", "$envAllUsersProfile"),
        ("%ALLUSERSPROFILE%", "$envAllUsersProfile"),
        ("${env:PUBLIC}", "$envPublic"),
        ("$env:PUBLIC", "$envPublic"),
        ("%PUBLIC%", "$envPublic"),
        ("${env:SystemDrive}", "$envSystemDrive"),
        ("$env:SystemDrive", "$envSystemDrive"),
        ("%SystemDrive%", "$envSystemDrive"),
        ("${env:SystemRoot}", "$envSystemRoot"),
        ("$env:SystemRoot", "$envSystemRoot"),
        ("%SystemRoot%", "$envSystemRoot"),
        ("${env:WINDIR}", "$envWinDir"),
        ("$env:WINDIR", "$envWinDir"),
        ("%WINDIR%", "$envWinDir"),
    ];

    private static readonly (string Prefix, string ProfileRelativePrefix)[] ProfileEnvPathNormalisations =
    [
        ("${env:APPDATA}", @"AppData\Roaming"),
        ("$env:APPDATA", @"AppData\Roaming"),
        ("%APPDATA%", @"AppData\Roaming"),
        ("$envAppData", @"AppData\Roaming"),
        ("${env:LOCALAPPDATA}", @"AppData\Local"),
        ("$env:LOCALAPPDATA", @"AppData\Local"),
        ("%LOCALAPPDATA%", @"AppData\Local"),
        ("$envLocalAppData", @"AppData\Local"),
        ("${env:USERPROFILE}", string.Empty),
        ("$env:USERPROFILE", string.Empty),
        ("%USERPROFILE%", string.Empty),
        ("$envUserProfile", string.Empty),
    ];

    private static readonly HashSet<string> GenericProductWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "app", "apps", "application", "assistant", "backup", "browser", "client", "cloud", "command", "configure",
        "connect", "console", "control", "desktop", "drive", "driver", "editor", "engine", "extension", "for",
        "games", "helper", "installer", "launcher", "mail", "manager", "meetings", "monitor", "password", "player",
        "plugin", "reader", "remote", "rooms", "runtime", "security", "server", "service", "setup", "studio",
        "suite", "support", "sync", "system", "tool", "toolkit", "tools", "update", "updater", "viewer", "vpn",
        "windows", "workplace", "workspace", "agent",
    };

    private static bool IsGenericProductName(string text) =>
        text.Split([' ', '|', '-', '(', ')'], StringSplitOptions.RemoveEmptyEntries)
            .All(w => GenericProductWords.Contains(w) || w.All(c => char.IsDigit(c) || c == '.'));

    private static readonly HashSet<string> ProductNoiseWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "app", "apps", "application", "setup", "installer", "install", "for", "windows", "win", "win64",
        "win32", "x64", "x86", "amd64", "arm64", "64", "32", "bit", "edition", "the", "and", "version",
        "full", "offline", "web", "online", "client",
    };

    private string Vendor { get; init; } = string.Empty;

    /// <summary>The app's own publisher without its legal form. Empty when nothing says it. A plug-in's publisher is only in the plug-in's rule.</summary>
    public string Publisher { get; private init; } = string.Empty;

    /// <summary>
    /// The product codes and packed upgrade codes that the app's own installers have. The plan can also remove plug-ins and
    /// other apps by their codes, which say nothing about which app this is.
    /// </summary>
    internal List<string> OwnCodes { get; } = [];

    /// <summary>The package names of the app's own MSIX installers.</summary>
    internal List<string> OwnMsixPackages { get; } = [];

    /// <summary>File names of the app's WiX bundles, which Windows keeps in the Package Cache.</summary>
    internal List<string> BundleFiles { get; } = [];

    /// <summary>The app's own keys under Uninstall, for its installers that write no publisher there.</summary>
    public List<string> EntryKeys { get; } = [];

    public string AppName { get; private init; } = string.Empty;

    public RemovalScope Scope { get; private init; }

    /// <summary>True when Remediate.ps1 schedules a delayed IME restart after verified removal.</summary>
    public bool RestartIntuneAfterRemoval { get; private init; }

    public List<RemovalNameRule> Names { get; } = [];

    public List<string> ProductCodes { get; } = [];

    /// <summary>MSI upgrade codes in the packed form Windows Installer uses in the registry.</summary>
    public List<string> UpgradeCodes { get; } = [];

    /// <summary>MSIX / AppX package identity names removed via Get-AppxPackage / Remove-AppxProvisionedPackage.</summary>
    public List<string> MsixPackages { get; } = [];

    /// <summary>Known Intune Win32 app GUIDs published from this project, used for targeted GRS re-evaluation.</summary>
    public List<string> IntuneAppIds { get; } = [];

    /// <summary>Process names without .exe, closed before the uninstall.</summary>
    public List<string> Processes { get; } = [];
    public List<string> ExcludedProcesses { get; } = [];

    public RemovalCleanup Cleanup { get; } = new();

    /// <summary>The full lifecycle test the plan uses, if any.</summary>
    public TestReport? Test { get; private init; }

    /// <summary>Cleanup items that use toolkit variables a script outside the toolkit doesn't have.</summary>
    public List<string> LeftOut { get; } = [];

    public const string CantFindMessage = "The removal scripts are disabled because Packwright cannot identify the app. Add an Installed apps name, MSI product code or MSIX package name to Uninstall or Detection and rebuild.";

    /// <summary>True when the remediation has something to look for.</summary>
    public bool CanFind => Names.Count > 0 || ProductCodes.Count > 0 || UpgradeCodes.Count > 0 || MsixPackages.Count > 0;

    /// <summary>The remediation as Intune lists it.</summary>
    public string DisplayName => Scope == RemovalScope.Everywhere ? $"Remove {AppName}" : $"Remove {AppName} installed by users";

    public string Description => Scope == RemovalScope.Everywhere
        ? $"Silently uninstalls all matching versions of {AppName} from user profiles and the whole PC, including copies installed by Intune."
        : $"Silently uninstalls all matching versions of {AppName} from user profiles. Copies installed for the whole PC stay.";

    /// <summary>
    /// The name of the app's key under Uninstall when its entry has no publisher, as HandBrake's. The key's name is then what
    /// tells the app from another one with the same name.
    /// </summary>
    internal static string KeyWithoutPublisher(InstallerAnalysis? installer) => installer switch
    {
        { InstalledApp: { DisplayName.Length: > 0 } seen } => seen.Publisher.Trim().Length == 0 ? seen.Key[(seen.Key.LastIndexOf('\\') + 1)..].Trim() : string.Empty,
        { Entry: { Key.Length: > 0, DisplayVersion.Length: > 0 } declared } => declared.Publisher.Trim().Length == 0 ? declared.Key.Trim() : string.Empty,
        _ => string.Empty,
    };

    /// <summary>The plan for <paramref name="project"/>, adding what <paramref name="test"/> found when there is one.</summary>
    public static RemovalPlan For(PackageProject project, TestReport? test = null)
    {
        var installer = InstallerSwitches.MainInstaller(project)?.Analysis;
        var known = KnownInstallers.FindFor(project, installer);
        var vendorName = string.IsNullOrWhiteSpace(project.App.Vendor) ? installer?.BestPublisher ?? string.Empty : project.App.Vendor;
        var plan = new RemovalPlan
        {
            AppName = AppNameOf(project),
            Vendor = ProjectFactory.CleanVendor(vendorName),
            Publisher = ProjectFactory.CleanVendor(string.IsNullOrWhiteSpace(vendorName) ? known?.Publishers.FirstOrDefault() : vendorName),
            Scope = project.Intune.RemovalScope,
            RestartIntuneAfterRemoval = project.Intune.RestartIntuneAfterRemoval,
            Test = test,
        };
        AddDistinct(plan.BundleFiles, [installer is { Framework: InstallerFramework.WixBurn } ? Path.GetFileName(installer.FileName) : string.Empty]);
        AddDistinct(plan.EntryKeys, [KeyWithoutPublisher(installer)]);
        if (installer?.Entry is { WindowsInstaller: true } declared)
        {
            plan.AddOwnCodes(declared.Key, string.Empty);
        }

        var publishers = new List<string>();
        if (!string.IsNullOrWhiteSpace(vendorName))
        {
            publishers.Add(vendorName);
        }

        if (!string.IsNullOrWhiteSpace(installer?.BestPublisher)
            && string.Equals(ProjectFactory.CleanVendor(installer.BestPublisher), ProjectFactory.CleanVendor(vendorName), StringComparison.OrdinalIgnoreCase))
        {
            publishers.Add(installer.BestPublisher);
        }

        if (known is not null)
        {
            publishers.AddRange(known.Publishers);
        }

        var vendor = PublisherPattern(publishers);
        var knownExeArgs = known is not null
            && !string.Equals(known.UninstallType, "MSI", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(known.Uninstall)
                ? known.Uninstall
                : null;

        foreach (var published in project.Publishing.History)
        {
            if (Guid.TryParse(published.AppId?.Trim(), out var id))
            {
                var guid = id.ToString("D").ToLowerInvariant();
                if (!plan.IntuneAppIds.Contains(guid, StringComparer.OrdinalIgnoreCase))
                {
                    plan.IntuneAppIds.Add(guid);
                }
            }
        }

        // The package's own uninstall: the apps it removes, with the switches it uses, and its cleanup.
        var primaryUninstall = project.Uninstall.Main.FirstOrDefault(s => s.Enabled && s.Type == "uninstall-app");
        foreach (var (type, _, step) in project.AllSteps())
        {
            if (type == DeploymentType.Uninstall && step.Enabled)
            {
                var isPrimaryAutoExe = ReferenceEquals(step, primaryUninstall) && installer is { Kind: InstallerKind.Exe };

                // A plug-in from another company has that company as its publisher.
                var publisher = KnownInstallers.PlugIn(known, step) is { } plugIn ? PublisherPattern(plugIn.Publishers) : vendor;
                plan.AddStep(step, publisher, installer, project.App.Version, isPrimaryAutoExe);
            }
        }

        // A bundle that registers itself for the System account is uninstalled with its own installer, which says nothing
        // about its name in Installed apps.
        if (primaryUninstall is null && installer is { Kind: InstallerKind.Exe, Entry.RegistersForAccount: true } && project.Uninstall.Main.Any(s => s.Enabled && s.Type == "exe"))
        {
            plan.AddStep(ProjectFactory.UninstallByName(installer, project.App.Name), vendor, installer, project.App.Version, isPrimaryAutoExe: true);
        }

        // Detection finds the installed app too (ignored in remediation-only projects, which have no Detection UI). A patch's
        // rule finds the app it updates, which removing the patch's package mustn't uninstall.
        if (!project.RemediationOnly && installer is not { Kind: InstallerKind.Msp })
        {
            foreach (var rule in project.Detection.Rules)
            {
                if (rule.Kind == DetectionKind.UninstallEntry && !string.IsNullOrWhiteSpace(rule.DisplayName))
                {
                    var name = rule.DisplayName.Trim();
                    var filter = rule.PublisherFilter.Trim();
                    var publisher = filter.Length == 0
                        ? vendor
                        : filter.Contains('*') || filter.Contains('?')
                            ? WildcardToRegex(filter)
                            : PublisherPattern(known is not null ? new[] { filter }.Concat(known.Publishers) : [filter]);
                    plan.AddDisplayName(name, HasVersionInside(name) && DetectionSuggestions.IsFilledIn(project, rule) ? VersionInside : "Detection",
                        publisher, string.Empty, plan.ArgumentsFor(name), rule.MinimumVersion, project.App.Version);
                }
                else if (rule.Kind == DetectionKind.Msi)
                {
                    plan.AddProductCode(rule.ProductCode);
                }
            }
        }

        // Include releases with different product codes, including a selected MSI inside an EXE.
        if (installer is { Kind: InstallerKind.Msi })
        {
            var includeMsiMetadata = !project.RemediationOnly
                || string.IsNullOrWhiteSpace(installer.ProductCode)
                || (Guid.TryParse(installer.ProductCode.Trim(), out var instCode)
                    && plan.ProductCodes.Contains(instCode.ToString("B"), StringComparer.OrdinalIgnoreCase));
            if (includeMsiMetadata)
            {
                plan.AddProductCode(installer.ProductCode);
                plan.AddOwnCodes(installer.ProductCode, installer.UpgradeCode);
                plan.AddMsi(installer.ProductName, installer.ProductVersion, installer.Manufacturer, installer.UpgradeCode, vendor, knownExeArgs);
            }
        }
        else if (installer is { Kind: InstallerKind.Msix })
        {
            if (!project.RemediationOnly || plan.MsixPackages.Contains(installer.PackageIdentityName.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                plan.AddMsixPackage(installer.PackageIdentityName);
                AddDistinct(plan.OwnMsixPackages, [installer.PackageIdentityName.Trim()]);
            }
        }
        else if (installer?.InstalledApp is { } seen)
        {
            if (seen.WindowsInstaller)
            {
                plan.AddProductCode(seen.ProductCode);
                plan.AddOwnCodes(seen.ProductCode, string.Empty);
            }

            var publisher = ResolveObservedPublisher(seen.Publisher, vendor);
            plan.AddDisplayName(seen.DisplayName, "Exact", publisher, string.Empty,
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

                var publisher = ResolveObservedPublisher(app.Publisher, vendor);
                plan.AddDisplayName(app.Name, "Exact", publisher, string.Empty,
                    plan.ArgumentsFor(app.Name), app.Version, project.App.Version);
            }

            foreach (var group in leftovers.Groups.Where(g => g.Kind is LeftoverGroupKind.LeftBehind or LeftoverGroupKind.StillInstalled))
            {
                foreach (var step in group.Fix)
                {
                    var observed = test.Apps.FirstOrDefault(a => a.Name == Ps.UnescapeVariables(step.Get("Name")));
                    plan.AddStep(step, PublisherPattern(observed?.Publisher), installer, observed?.Version ?? project.App.Version, isPrimaryAutoExe: false);
                }
            }
        }

        // Surface embedded MSIs: always include any explicitly selected ProductCode, and also surface non-runtime
        // primary MSIs from Burn/InstallShield/Advanced Installer/MSI-backed EXEs to capture UpgradeCodes.
        var allowAutoMsi = installer is { ContainsMsi: true }
            || string.Equals(installer?.KnownUninstallType, "MSI", StringComparison.OrdinalIgnoreCase)
            || installer?.Framework is InstallerFramework.InstallShieldMsi or InstallerFramework.AdvancedInstaller or InstallerFramework.WixBurn;
        foreach (var msi in installer?.Options?.Msis ?? [])
        {
            if (!Guid.TryParse(msi.ProductCode, out var code))
            {
                continue;
            }

            var formatted = code.ToString("B");
            var selected = plan.ProductCodes.Contains(formatted, StringComparer.OrdinalIgnoreCase);
            var autoMatched = !selected && allowAutoMsi && !IsSharedRuntimeMsi(msi.ProductName)
                && MatchesProductName(msi.ProductName, project, installer, plan);
            if (selected || autoMatched)
            {
                if (autoMatched)
                {
                    plan.AddProductCode(formatted);
                }

                // An MSI in the installer can also be another company's plug-in, which is still an app of its own.
                if (known?.PlugIns.Any(p => p.Name.Equals(msi.ProductName.Trim(), StringComparison.OrdinalIgnoreCase)) != true
                    && (plan.Publisher.Length == 0 || KnownCompanies.Same(plan.Publisher, msi.Manufacturer))
                    && MatchesProductName(msi.ProductName, project, installer, plan))
                {
                    plan.AddOwnCodes(formatted, msi.UpgradeCode);
                }

                plan.AddMsi(msi.ProductName, msi.ProductVersion, msi.Manufacturer, msi.UpgradeCode, vendor, knownExeArgs);
            }
        }

        // Enrich with known alternate display names (for example after a product rename, MSIX cross-format rules,
        // or MSI-backed EXEs identified by ProductCode) when the app is identifiable.
        if (known is { Names.Length: > 0 } && plan.CanFind)
        {
            var args = string.Equals(known.UninstallType, "MSI", StringComparison.OrdinalIgnoreCase)
                ? ((string?)null, string.Empty, string.Empty)
                : plan.ArgumentsFor(known.App) is { Arguments: null, Additional.Length: 0, MsiAdditional.Length: 0 } && known.Uninstall.Length > 0
                    ? (known.Uninstall, string.Empty, string.Empty)
                    : plan.ArgumentsFor(known.App);
            foreach (var alias in known.Names)
            {
                plan.AddDisplayName(alias, string.Empty, vendor, string.Empty, args, project.App.Version, installer?.BestVersion);
            }
        }

        plan.ExcludedProcesses.AddRange(ProcessSuggestions.Exclusions(project));
        foreach (var process in project.Experience.ProcessesToClose)
        {
            plan.AddProcess(process.Name);
        }

        if (installer is { Kind: InstallerKind.Msix, ShortcutPrograms.Count: > 0 } && plan.CanFind)
        {
            foreach (var program in installer.ShortcutPrograms)
            {
                plan.AddProcess(program);
            }
        }

        if (known is { Processes.Length: > 0 } && plan.CanFind)
        {
            foreach (var process in known.Processes)
            {
                plan.AddProcess(process);
            }
        }

        return plan;
    }

    /// <summary>
    /// True when both plans are for one app: they have its name, and either its publisher or a code only it can have. Different
    /// companies use the same short names, so when that isn't sure they are two apps. Plug-ins that the app carries, and
    /// their publishers, don't count.
    /// </summary>
    internal static bool SameApp(RemovalPlan a, RemovalPlan b) =>
        a.AppName.Trim().Equals(b.AppName.Trim(), StringComparison.OrdinalIgnoreCase)
        && (SamePublisher(a.Publisher, b.Publisher)
            || a.OwnCodes.Intersect(b.OwnCodes, StringComparer.OrdinalIgnoreCase).Any()

            // Two companies can give their packages the same name, so it only fills in for a publisher that's missing.
            || ((a.Publisher.Length == 0 || b.Publisher.Length == 0) && a.OwnMsixPackages.Intersect(b.OwnMsixPackages, StringComparer.OrdinalIgnoreCase).Any()));

    /// <summary>True for two names of one company, and when neither app has a publisher. One with a publisher and one without aren't known to be the same.</summary>
    internal static bool SamePublisher(string a, string b) =>
        string.IsNullOrWhiteSpace(a) ? string.IsNullOrWhiteSpace(b) : KnownCompanies.Same(a, b);

    private static void AddDistinct(List<string> target, IEnumerable<string> source)
    {
        foreach (var item in source)
        {
            if (!string.IsNullOrWhiteSpace(item) && !target.Contains(item, StringComparer.OrdinalIgnoreCase))
            {
                target.Add(item);
            }
        }
    }

    /// <summary>
    /// Combines several plans for the same app (such as x64 and x86 installers, multiple versions, or an MSI and EXE)
    /// into one plan that removes every copy any of them recognises. <see cref="SameApp"/> says which belong together.
    /// </summary>
    public static RemovalPlan Merge(IReadOnlyList<RemovalPlan> plans)
    {
        ArgumentNullException.ThrowIfNull(plans);
        if (plans.Count == 0)
        {
            throw new ArgumentException("At least one removal plan is required.", nameof(plans));
        }

        if (plans.Count == 1)
        {
            return plans[0];
        }

        var primary = plans[0];
        var merged = new RemovalPlan
        {
            AppName = primary.AppName,
            Vendor = primary.Vendor,
            Publisher = plans.Select(p => p.Publisher).FirstOrDefault(p => p.Length > 0) ?? string.Empty,
            Scope = primary.Scope,
            RestartIntuneAfterRemoval = plans.Any(p => p.RestartIntuneAfterRemoval),
            Test = primary.Test,
        };

        foreach (var plan in plans)
        {
            foreach (var rule in plan.Names)
            {
                merged.MergeNameRule(rule);
            }

            AddDistinct(merged.OwnCodes, plan.OwnCodes);
            AddDistinct(merged.OwnMsixPackages, plan.OwnMsixPackages);
            AddDistinct(merged.BundleFiles, plan.BundleFiles);
            AddDistinct(merged.EntryKeys, plan.EntryKeys);
            AddDistinct(merged.ProductCodes, plan.ProductCodes);
            AddDistinct(merged.UpgradeCodes, plan.UpgradeCodes);
            AddDistinct(merged.MsixPackages, plan.MsixPackages);
            AddDistinct(merged.IntuneAppIds, plan.IntuneAppIds);
            AddDistinct(merged.ExcludedProcesses, plan.ExcludedProcesses);
            AddDistinct(merged.LeftOut, plan.LeftOut);

            AddDistinct(merged.Cleanup.Folders, plan.Cleanup.Folders);
            AddDistinct(merged.Cleanup.Files, plan.Cleanup.Files);
            AddDistinct(merged.Cleanup.RegistryKeys, plan.Cleanup.RegistryKeys);
            AddDistinct(merged.Cleanup.ProfilePaths, plan.Cleanup.ProfilePaths);
            AddDistinct(merged.Cleanup.UserKeys, plan.Cleanup.UserKeys);
            AddDistinct(merged.Cleanup.EmptyFolders, plan.Cleanup.EmptyFolders);
            AddDistinct(merged.Cleanup.EmptyKeys, plan.Cleanup.EmptyKeys);
            AddDistinct(merged.Cleanup.EmptyProfilePaths, plan.Cleanup.EmptyProfilePaths);
            AddDistinct(merged.Cleanup.EmptyUserKeys, plan.Cleanup.EmptyUserKeys);
            AddDistinct(merged.Cleanup.ChildlessKeys, plan.Cleanup.ChildlessKeys);
            AddDistinct(merged.Cleanup.ChildlessUserKeys, plan.Cleanup.ChildlessUserKeys);
            AddDistinct(merged.Cleanup.Services, plan.Cleanup.Services);
            AddDistinct(merged.Cleanup.Tasks, plan.Cleanup.Tasks);
        }

        foreach (var plan in plans)
        {
            foreach (var process in plan.Processes)
            {
                merged.AddProcess(process);
            }
        }

        return merged;
    }

    private void MergeNameRule(RemovalNameRule incoming)
    {
        var existingIndex = Names.FindIndex(n =>
            n.Pattern.Equals(incoming.Pattern, StringComparison.OrdinalIgnoreCase)
            && n.Publisher.Equals(incoming.Publisher, StringComparison.OrdinalIgnoreCase));
        if (existingIndex < 0)
        {
            Names.Add(incoming);
            return;
        }

        var existing = Names[existingIndex];
        var nextType = (incoming.Type.Length == 0 && existing.Type.Length > 0)
            || (existing.Type.Length > 0 && incoming.Type.Length > 0 && !existing.Type.Equals(incoming.Type, StringComparison.OrdinalIgnoreCase))
                ? string.Empty
                : existing.Type;
        var nextArgs = existing.Arguments ?? incoming.Arguments;
        var nextExtra = existing.AdditionalArguments.Length > 0 ? existing.AdditionalArguments : incoming.AdditionalArguments;
        var nextMsiExtra = existing.MsiAdditionalArguments.Length > 0 ? existing.MsiAdditionalArguments : incoming.MsiAdditionalArguments;

        // An NSIS and an Inno Setup installer of one app need different switches, so every set is kept.
        // NSIS tells /S from /s.
        var others = (existing.OtherArguments ?? []).Append(incoming.Arguments ?? string.Empty).Concat(incoming.OtherArguments ?? [])
            .Where(a => !string.IsNullOrWhiteSpace(a) && a != nextArgs).Distinct(StringComparer.Ordinal).ToList();
        Names[existingIndex] = existing with
        {
            Type = nextType, Arguments = nextArgs, AdditionalArguments = nextExtra, MsiAdditionalArguments = nextMsiExtra,
            OtherArguments = others.Count > 0 ? others : null,
        };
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
                || reportName.Equals($"{title} {project.App.Version}".Trim(), StringComparison.OrdinalIgnoreCase)
                || reportName.Equals(project.App.VendorAndName, StringComparison.OrdinalIgnoreCase)
                || (reportName.StartsWith(title + " ", StringComparison.OrdinalIgnoreCase)
                    && ReportVersionSuffix().IsMatch(reportName[(title.Length + 1)..].Trim())));
    }

    /// <summary>What the remediation looks for and removes, one line each, for the Intune page and the README.</summary>
    public IReadOnlyList<string> Summary()
    {
        var lines = new List<string>();
        if (Names.Count > 0)
        {
            lines.Add("Installed apps entries " + InstallerOptions.List(Names.Select(n => n.Label).Distinct(StringComparer.OrdinalIgnoreCase).ToList()));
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

        if (MsixPackages.Count > 0)
        {
            lines.Add("MSIX packages " + InstallerOptions.List(MsixPackages.Select(p => $"named {p}").ToList()));
        }

        if (Processes.Count > 0)
        {
            lines.Add("Closes " + InstallerOptions.List(Processes.Select(p => p + ".exe").ToList()) + " first");
        }

        if (ExcludedProcesses.Count > 0)
        {
            lines.Add("Never stops " + InstallerOptions.List(ExcludedProcesses.Select(p => p + ".exe").ToList()));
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
            lines.Add("Then deletes what the uninstall leaves behind: " + InstallerOptions.List(cleanup));
        }

        if (Scope == RemovalScope.InstalledByUsers)
        {
            lines.Add("For a copy in someone's profile, also deletes its folder, shortcuts and startup entry if the uninstall left them");
        }
        else if (BundleFiles.Count > 0)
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

    private void AddStep(Step step, string vendor, InstallerAnalysis? installer, string version, bool isPrimaryAutoExe)
    {
        switch (step.Type)
        {
            case "uninstall-app":
            {
                var rawType = step.Get("ApplicationType");
                var type = rawType is "MSI" or "EXE" ? rawType : string.Empty;
                // ProjectFactory sets ApplicationType on the default EXE uninstall step for PSADT, but a removal
                // remediation should match both EXE and MSI copies of the same app unless narrowed by a custom step.
                if (isPrimaryAutoExe)
                {
                    var expectedDefault = string.Equals(installer?.KnownUninstallType, "MSI", StringComparison.OrdinalIgnoreCase) ? "MSI" : "EXE";
                    if (string.Equals(type, expectedDefault, StringComparison.OrdinalIgnoreCase))
                    {
                        type = string.Empty;
                    }
                }

                var arguments = step.Has("ArgumentList") ? step.Get("ArgumentList").Trim() : null;
                var additional = step.Get("AdditionalArgumentList").Trim();
                var exeAdditional = rawType == "MSI" ? string.Empty : additional;
                var msiAdditional = rawType == "EXE" ? string.Empty : additional;
                var match = step.Get("NameMatch");
                foreach (var name in Ps.SplitList(step.Get("Name")).Select(Ps.UnescapeVariables))
                {
                    AddDisplayName(name, match, vendor, type, (arguments, exeAdditional, msiAdditional), version, installer?.BestVersion);

                    // ProjectFactory strips "Installer" or "Setup" from a suggested step name. A bundle can
                    // register the original name. Keep both identities with the same silent switches.
                    if (match.Length == 0 && installer is { Kind: InstallerKind.Exe, ProductName.Length: > 0 }
                        && (name.Equals(ProjectFactory.CleanProductName(installer.ProductName, string.Empty, installer.BestVersion), StringComparison.OrdinalIgnoreCase)
                            || installer.ProductName.Contains(name, StringComparison.OrdinalIgnoreCase)))
                    {
                        AddDisplayName(installer.ProductName, match, vendor, type, (arguments, exeAdditional, msiAdditional), installer.BestVersion);
                    }
                }

                foreach (var code in Ps.SplitCsv(step.Get("ProductCode")))
                {
                    AddProductCode(code);
                }

                break;
            }

            case "msi" when step.Get("Action") == "Uninstall":
                if (step.Has("ProductCode"))
                {
                    foreach (var code in Ps.SplitCsv(step.Get("ProductCode")))
                    {
                        AddProductCode(code);
                    }
                }
                else if (installer is { Kind: InstallerKind.Msi })
                {
                    AddProductCode(installer.ProductCode);
                }

                break;

            case "msix-remove":
                foreach (var pkg in Ps.SplitList(step.Get("PackageName")).Select(Ps.UnescapeVariables))
                {
                    AddMsixPackage(pkg);
                }

                break;

            case "remove-leftovers":
                AddCleanup(step);
                break;
        }
    }

    private void AddMsi(string name, string version, string manufacturer, string upgradeCode, string vendor, string? knownExeArgs = null)
    {
        if (Guid.TryParse(upgradeCode, out var upgrade))
        {
            var packed = PackGuid(upgrade);
            if (!UpgradeCodes.Contains(packed))
            {
                UpgradeCodes.Add(packed);
            }
        }

        var publisher = ResolveObservedPublisher(manufacturer, vendor);
        var args = ArgumentsFor(name);
        if (args.Arguments is null && args.Additional.Length == 0 && !string.IsNullOrWhiteSpace(knownExeArgs))
        {
            args = (knownExeArgs, string.Empty, args.MsiAdditional);
        }

        // Match both MSI and EXE entries by name so MSI-based projects also remove user-installed EXE copies.
        AddDisplayName(name, "Exact", publisher, string.Empty, args, version);
    }

    private void AddMsixPackage(string? packageName)
    {
        var name = (packageName ?? string.Empty).Trim();
        if (name.Length > 0 && !MsixPackages.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            MsixPackages.Add(name);
        }
    }

    private void AddProcess(string? raw)
    {
        var name = (raw ?? string.Empty).Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        if (name.Length > 0 && !Processes.Contains(name, StringComparer.OrdinalIgnoreCase)
            && !ProcessSuggestions.Protected.Contains(name, StringComparer.OrdinalIgnoreCase)
            && !ExcludedProcesses.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            Processes.Add(name);
        }
    }

    /// <summary>Keeps known publisher aliases when an observed publisher already matches the vendor pattern.</summary>
    private static string ResolveObservedPublisher(string? observed, string vendorPattern)
    {
        var cleaned = (observed ?? string.Empty).Trim();
        if (cleaned.Length == 0)
        {
            return vendorPattern;
        }

        if (vendorPattern.Length > 0 && Matches(vendorPattern, cleaned))
        {
            return vendorPattern;
        }

        return PublisherPattern(cleaned) is { Length: > 0 } maker ? maker : vendorPattern;
    }

    private static bool IsSharedRuntimeMsi(string productName) =>
        string.IsNullOrWhiteSpace(productName)
        || InstalledAppNames.IsPrerequisite(productName)
        || SharedRuntimeMsi().IsMatch(productName);

    private static bool MatchesProductName(string msiProductName, PackageProject project, InstallerAnalysis? installer, RemovalPlan plan)
    {
        if (plan.Names.Any(r => Matches(r.Pattern, msiProductName)))
        {
            return true;
        }

        static HashSet<string> Words(string text) =>
            Regex.Split(text.ToLowerInvariant(), @"[^a-z0-9]+")
                .Where(w => w.Length > 1 && !ProductNoiseWords.Contains(w) && !w.All(char.IsDigit))
                .ToHashSet();

        var appWords = Words(!string.IsNullOrWhiteSpace(project.App.Name) ? project.App.Name : installer?.BestName ?? string.Empty);
        if (appWords.Count == 0)
        {
            return false;
        }

        var msiWords = Words(msiProductName);
        return appWords.All(msiWords.Contains);
    }

    /// <summary>The switches the package's uninstall uses for an app with this name, so the remediation runs what the test checked.</summary>
    private (string? Arguments, string Additional, string MsiAdditional) ArgumentsFor(string name)
    {
        var sample = InstalledAppNames.Sample(name);
        foreach (var rule in Names)
        {
            if (rule.Type != "MSI" && (rule.Arguments is not null || rule.AdditionalArguments.Length > 0 || rule.MsiAdditionalArguments.Length > 0) && Matches(rule.Pattern, sample))
            {
                return (rule.Arguments, rule.AdditionalArguments, rule.MsiAdditionalArguments);
            }
        }

        return (null, string.Empty, string.Empty);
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

    private void AddOwnCodes(string? productCode, string? upgradeCode)
    {
        AddDistinct(OwnCodes,
        [
            Guid.TryParse(productCode?.Trim(), out var product) ? product.ToString("B").ToUpperInvariant() : string.Empty,
            Guid.TryParse(upgradeCode?.Trim(), out var upgrade) ? PackGuid(upgrade) : string.Empty,
        ]);
    }

    private void AddCleanup(Step step)
    {
        void Add(string key, List<string> target, Func<string, string?> convert)
        {
            foreach (var raw in Ps.SplitList(step.Get(key)))
            {
                var item = convert(raw);
                if (item is null)
                {
                    continue;
                }

                // Removing an Installed apps entry would conceal a failed or unrelated installation.
                if (key is "UserKeys" or "EmptyUserKeys" or "ChildlessUserKeys" && UninstallRegistration().IsMatch(item.Replace('/', '\\')))
                {
                    continue;
                }

                if (!target.Contains(item, StringComparer.OrdinalIgnoreCase))
                {
                    target.Add(item);
                }
            }
        }

        // Redirect per-user %APPDATA% / %LOCALAPPDATA% / %USERPROFILE% entries placed in machine Folders, Files or EmptyFolders into profile paths.
        void AddMachineOrProfileItems(string key, List<string> machineTarget, List<string> profileTarget)
        {
            foreach (var raw in Ps.SplitList(step.Get(key)))
            {
                if (TryNormalizeProfileCleanupPath(raw, out var profileRel))
                {
                    if (profileRel is not null && !profileTarget.Contains(profileRel, StringComparer.OrdinalIgnoreCase))
                    {
                        profileTarget.Add(profileRel);
                    }

                    continue;
                }

                var item = NormalizeCleanupPath(raw);
                if (item is null)
                {
                    continue;
                }

                // A Sandbox GUID identifies the tested bundle. The script uses each installed bundle's
                // own cache directory instead, and only after the uninstaller has emptied it.
                if (PackageCachePath().IsMatch(item.Trim().Trim('"', '\'').Replace('/', '\\')))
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

                if (!machineTarget.Contains(item, StringComparer.OrdinalIgnoreCase))
                {
                    machineTarget.Add(item);
                }
            }
        }

        // Redirect HKCU entries accidentally listed in machine RegistryKeys, EmptyKeys or ChildlessKeys to user keys so SYSTEM cleans each profile.
        void AddMachineOrUserKeys(string key, List<string> machineTarget, List<string> userTarget)
        {
            foreach (var raw in Ps.SplitList(step.Get(key)))
            {
                var normalized = StepEmitter.NormalizeRegistryProviderPath(Ps.UnescapeVariables(raw).Trim().Replace('/', '\\'));
                if (UninstallRegistration().IsMatch(normalized.Replace('/', '\\')))
                {
                    continue;
                }

                if (normalized.StartsWith(@"HKCU:\", StringComparison.OrdinalIgnoreCase)
                    || normalized.StartsWith(@"Registry::HKEY_CURRENT_USER\", StringComparison.OrdinalIgnoreCase))
                {
                    if (UserKeyPath(normalized) is { } userKey && !userTarget.Contains(userKey, StringComparer.OrdinalIgnoreCase))
                    {
                        userTarget.Add(userKey);
                    }

                    continue;
                }

                if (!machineTarget.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                {
                    machineTarget.Add(normalized);
                }
            }
        }

        AddMachineOrProfileItems("Folders", Cleanup.Folders, Cleanup.ProfilePaths);
        AddMachineOrProfileItems("Files", Cleanup.Files, Cleanup.ProfilePaths);
        AddMachineOrUserKeys("RegistryKeys", Cleanup.RegistryKeys, Cleanup.UserKeys);

        // The remediation writes all of these as plain text. Only folders and files on the PC can hold toolkit variables.
        Add("ProfilePaths", Cleanup.ProfilePaths, p => NormalizeProfileCleanupPath(Ps.UnescapeVariables(p)));
        Add("UserKeys", Cleanup.UserKeys, k => UserKeyPath(Ps.UnescapeVariables(k)));
        Add("EmptyProfilePaths", Cleanup.EmptyProfilePaths, p => NormalizeProfileCleanupPath(Ps.UnescapeVariables(p)));
        Add("EmptyUserKeys", Cleanup.EmptyUserKeys, k => UserKeyPath(Ps.UnescapeVariables(k)));
        Add("ChildlessUserKeys", Cleanup.ChildlessUserKeys, k => UserKeyPath(Ps.UnescapeVariables(k)));
        AddMachineOrUserKeys("ChildlessKeys", Cleanup.ChildlessKeys, Cleanup.ChildlessUserKeys);
        AddMachineOrProfileItems("EmptyFolders", Cleanup.EmptyFolders, Cleanup.EmptyProfilePaths);
        AddMachineOrUserKeys("EmptyKeys", Cleanup.EmptyKeys, Cleanup.EmptyUserKeys);
        Add("Services", Cleanup.Services, s => Ps.UnescapeVariables(s).Trim() is { Length: > 0 } clean ? clean : null);
        Add("Tasks", Cleanup.Tasks, t => Ps.UnescapeVariables(t).Trim().Replace('/', '\\').TrimEnd('\\') is { Length: > 0 } clean ? (clean.StartsWith('\\') ? clean : "\\" + clean) : null);
    }

    /// <summary>Converts standard $env:Var and %VAR% prefixes into Packwright's toolkit path variables.</summary>
    private static string? NormalizeCleanupPath(string raw)
    {
        var path = raw.Trim().Replace('/', '\\');
        if (path.Length == 0)
        {
            return null;
        }

        foreach (var (prefix, variable) in EnvPathNormalisations)
        {
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && (path.Length == prefix.Length || path[prefix.Length] == '\\'))
            {
                return variable + path[prefix.Length..];
            }
        }

        return path;
    }

    private static bool TryNormalizeProfileCleanupPath(string raw, out string? profileRelativePath)
    {
        profileRelativePath = null;
        var path = raw.Trim().Replace('/', '\\');
        foreach (var (prefix, relativePrefix) in ProfileEnvPathNormalisations)
        {
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && (path.Length == prefix.Length || path[prefix.Length] == '\\'))
            {
                var rest = path[prefix.Length..].TrimStart('\\');
                var combined = string.IsNullOrEmpty(relativePrefix)
                    ? rest
                    : string.IsNullOrEmpty(rest) ? relativePrefix : $"{relativePrefix}\\{rest}";
                combined = combined.TrimEnd('\\');
                if (combined.Length > 0
                    && !combined.Equals("AppData", StringComparison.OrdinalIgnoreCase)
                    && !combined.Equals(@"AppData\Local", StringComparison.OrdinalIgnoreCase)
                    && !combined.Equals(@"AppData\LocalLow", StringComparison.OrdinalIgnoreCase)
                    && !combined.Equals(@"AppData\Roaming", StringComparison.OrdinalIgnoreCase)
                    && !combined.Contains("$(", StringComparison.Ordinal)
                    && !combined.Contains("${", StringComparison.Ordinal))
                {
                    profileRelativePath = combined;
                }

                return true;
            }
        }

        return false;
    }

    private static string? NormalizeProfileCleanupPath(string raw)
    {
        if (TryNormalizeProfileCleanupPath(raw, out var profileRel))
        {
            return profileRel;
        }

        return raw.Trim().Replace('/', '\\').TrimStart('\\') is { Length: > 0 } rel ? rel : null;
    }

    /// <summary>HKCU\Software\Contoso, HKCU:\Software\Contoso, Registry::HKEY_CURRENT_USER\Software\Contoso and Software\Contoso all become Software\Contoso.</summary>
    private static string? UserKeyPath(string key)
    {
        var trimmed = key.Trim().Replace('/', '\\');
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

        foreach (var otherHive in new[] { "HKEY_LOCAL_MACHINE\\", "HKLM:\\", "HKLM\\", "HKEY_CLASSES_ROOT\\", "HKCR:\\", "HKCR\\", "HKEY_USERS\\", "HKU:\\", "HKU\\", "HKEY_CURRENT_CONFIG\\", "HKCC:\\", "HKCC\\" })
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
        item = item.Replace("`$", string.Empty, StringComparison.Ordinal);
        foreach (Match match in VariableName().Matches(item))
        {
            if (!PathVariables.ContainsKey(match.Groups[1].Value))
            {
                return false;
            }
        }

        return !item.Contains("$(", StringComparison.Ordinal) && !item.Contains("${", StringComparison.Ordinal);
    }

    internal static bool Matches(string pattern, string text)
    {
        try
        {
            return Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }
        catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>A name short enough to match unrelated apps, such as "Go", isn't used.</summary>
    private static bool Meaningful(string name) => name.Count(char.IsLetterOrDigit) >= 3;

    // ------------------------------------------------------------------ names

    private static string AppNameOf(PackageProject project)
    {
        var name = IntuneArtifacts.DisplayName(project);
        return string.IsNullOrWhiteSpace(name) ? "the app" : name;
    }

    private const string Release = @"(?:[\s_-]+\(?|\()(?:v(?:ersion)?\.?\s*)?(?<number>\d+(?:\.\d+)*)\)?";
    private const string ReleaseChannel = @"(?:[\s_-]+\(?(?:LTSR|LTS|ESR|CR|CU\d+|SP\d+|Update\s+\d+|Hotfix\s+\d+|R\d+)\)?)+";
    // Notepad++ writes it twice: (64-bit x64). Firefox adds its language, with or without a country: (x64 en-US), (x64 de).
    // PowerShell uses a hyphen: PowerShell 7-x64.
    private const string Architecture = @"(?:\s*-\s*|\s*)\(?(?<![A-Za-z0-9])(?:x86|x64|amd64|arm64|(?:32|64)[ -]?bit)(?:[\s,]+(?:x86|x64|amd64|arm64|(?:32|64)[ -]?bit))?(?:\s+(?:edition|[A-Za-z]{2,3}-[A-Za-z]{2,4}|[A-Za-z]{2}(?=\))))?\)?";
    private const string InstallScope = @"(?: +\((?:Current +user|Per[- ]?user|Per[- ]?machine|User|Machine|System|All +Users)(?:,?\s*(?:x86|x64|amd64|arm64|(?:32|64)[ -]?bit))?\))";
    private const string Trademark = @"(?:\s*(?:\u00AE|\u2122|\(R\)|\(TM\)))?";

    [GeneratedRegex(Release + @"(?=$|[\s_(*?-]|\.[*?])", RegexOptions.IgnoreCase)]
    private static partial Regex ReleaseInName();

    [GeneratedRegex(Architecture + "$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingArchitecture();

    [GeneratedRegex(InstallScope + "$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingInstallScope();

    [GeneratedRegex(ReleaseChannel + "$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingReleaseChannel();

    [GeneratedRegex("^" + ReleaseChannel, RegexOptions.IgnoreCase)]
    private static partial Regex LeadingReleaseChannel();

    [GeneratedRegex(@"^(?:19|2[1-9])(?:0[1-9]|1[0-2])$")]
    private static partial Regex YearMonthRelease();

    [GeneratedRegex(@"\u00AE|\u2122|\(R\)|\(TM\)")]
    private static partial Regex TrademarkToken();

    [GeneratedRegex(@"^v?\d+(?:\.\d+)*(?:[+-][0-9A-Za-z.\-]+)?(?:\s+(?:LTSR|LTS|ESR|CR|CU\d+|SP\d+))*$", RegexOptions.IgnoreCase)]
    private static partial Regex ReportVersionSuffix();

    [GeneratedRegex(@"visual c\+\+|vc_?redist|vcruntime|\.net (desktop )?runtime|windowsdesktop-runtime|webview2|directx|sql server.*(local ?db|express)|redistributable", RegexOptions.IgnoreCase)]
    private static partial Regex SharedRuntimeMsi();

    // A standalone number can be a product name (Microsoft 365) or a short release (2402 / 2610 for 26.10).
    private static bool IsRelease(string number, string?[] versions) => number.Contains('.')
        || YearMonthRelease().IsMatch(number)
        || versions.Any(v => number == v?.Trim() || (Version.TryParse(v, out var version)
            && (number == $"{version.Major}" || number == $"{version.Major}{version.Minor:D2}")));

    private void AddDisplayName(string displayName, string match, string publisher, string type,
        (string? Arguments, string Additional, string MsiAdditional) arguments, params string?[] versions)
    {
        var name = displayName.Trim();
        if (!Meaningful(name))
        {
            return;
        }

        var (pattern, label) = DisplayNamePattern(name, match, versions);
        var existingIndex = Names.FindIndex(n =>
            n.Pattern.Equals(pattern, StringComparison.OrdinalIgnoreCase)
            && n.Publisher.Equals(publisher, StringComparison.OrdinalIgnoreCase));
        if (existingIndex >= 0)
        {
            var existing = Names[existingIndex];
            var nextType = (type.Length == 0 && existing.Type.Length > 0)
                || (existing.Type.Length > 0 && type.Length > 0 && !existing.Type.Equals(type, StringComparison.OrdinalIgnoreCase))
                    ? string.Empty
                    : existing.Type;
            var incomingArgs = type == "MSI" ? null : arguments.Arguments;
            var nextArgs = existing.Arguments ?? incomingArgs;
            var nextExtra = existing.AdditionalArguments.Length > 0 ? existing.AdditionalArguments : arguments.Additional;
            var nextMsiExtra = existing.MsiAdditionalArguments.Length > 0 ? existing.MsiAdditionalArguments : arguments.MsiAdditional;
            if (nextType != existing.Type || nextArgs != existing.Arguments || nextExtra != existing.AdditionalArguments || nextMsiExtra != existing.MsiAdditionalArguments)
            {
                Names[existingIndex] = existing with { Type = nextType, Arguments = nextArgs, AdditionalArguments = nextExtra, MsiAdditionalArguments = nextMsiExtra };
            }

            return;
        }

        Names.Add(new RemovalNameRule(pattern, label, publisher, type, type == "MSI" ? null : arguments.Arguments, arguments.Additional, arguments.MsiAdditional));
    }

    /// <summary>
    /// A pattern for the same product in any version, as the removal remediation recognises it. Empty for a name that's
    /// too short to tell apps apart.
    /// </summary>
    internal static string ProductPattern(string vendor, string name, string match, params string?[] versions) =>
        Meaningful(name) ? new RemovalPlan { Vendor = vendor }.DisplayNamePattern(name, match, versions).Pattern : string.Empty;

    /// <summary>Vary the release in a display name without turning "Agent 2.4" into a match for "Agent Viewer".</summary>
    private (string Pattern, string Label) DisplayNamePattern(string name, string match, string?[] versions)
    {
        if (match == "Regex")
        {
            return (name, $"matching {name}");
        }

        if (RuntimePattern(name) is { } runtime)
        {
            return runtime;
        }

        if (match == VersionInside || name.Contains(InstalledAppNames.VersionWildcard, StringComparison.Ordinal))
        {
            return VersionPattern(name);
        }

        var release = ReleaseInName().Matches(name).LastOrDefault(m => IsRelease(m.Groups["number"].Value, versions));
        // Packwright's suggested detection wildcard accounts for version suffixes. It is too broad
        // for removal, as "Agent*" also covers "Agent Helper". Preserve explicit custom wildcards.
        var wildcard = match is "Wildcard" or "Detection" || (match.Length == 0 && (name.Contains('*') || name.Contains('?')));
        if (match == "Detection" && release is null && name.EndsWith('*') && !name[..^1].Contains('*') && !name.Contains('?'))
        {
            name = name[..^1].TrimEnd();
            wildcard = false;
        }
        else if (match == "Detection" && !name.Contains('*') && !name.Contains('?'))
        {
            wildcard = false;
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

        var rawStem = release is null ? name : name[..release.Index];
        var stem = TrailingInstallScope().Replace(rawStem, string.Empty);
        stem = TrailingArchitecture().Replace(stem, string.Empty);
        stem = TrailingReleaseChannel().Replace(stem, string.Empty);
        stem = TrailingArchitecture().Replace(stem, string.Empty).TrimEnd();
        if (!Meaningful(stem))
        {
            return ("^" + EscapeProduct(name) + "$", $"named {name}");
        }

        // A trailing wildcard on the version (2.4.*) or enterprise channel suffix (LTSR CU2) must not lock the pattern.
        // Keep edition text such as "Pro" if it follows the version.
        var suffix = release is null ? "" : name[(release.Index + release.Length)..];
        var suffixWithoutChannel = LeadingReleaseChannel().Replace(suffix, string.Empty);
        var suffixWithoutScope = TrailingInstallScope().Replace(suffixWithoutChannel, string.Empty);
        var arch = suffixWithoutScope.Length == 0 || (wildcard && suffixWithoutScope is "*" or ".*")
            || TrailingArchitecture().Match(suffixWithoutScope) is { Success: true, Index: 0 };
        string Part(string text) => wildcard ? WildcardPart(text) : EscapeProduct(text);
        var end = arch ? $"(?:{Architecture})?" : Part(suffixWithoutScope);
        var start = contains ? "" : "^";
        var effectiveStem = stem;
        if (match is "" or "Detection" && Vendor.Length > 0)
        {
            if (stem.StartsWith(Vendor + " ", StringComparison.OrdinalIgnoreCase))
            {
                var remainder = stem[(Vendor.Length + 1)..].Trim();
                if (Meaningful(remainder) && !IsGenericProductName(remainder))
                {
                    start += $"(?:{Escape(Vendor)} +)?";
                    effectiveStem = remainder;
                }
            }
            else
            {
                start += $"(?:{Escape(Vendor)} +)?";
            }
        }

        // Some installers display the architecture first, include channel/CU tags, or mark per-user installations explicitly.
        var version = $"(?:{Release}|{Architecture}{Release})?(?:{ReleaseChannel})?";
        var trademark = wildcard && (effectiveStem.Contains('*') || effectiveStem.Contains('?')) ? string.Empty : Trademark;
        return ($"{start}{Part(effectiveStem)}{trademark}{version}{end}{InstallScope}?$", $"named {stem}" + (arch ? "" : suffixWithoutScope));
    }

    /// <summary>How <see cref="ProductPattern"/> reads a name Packwright filled in with a wildcard for the version, as in "Contoso * Tools*".</summary>
    internal const string VersionInside = "VersionInside";

    /// <summary>True for a name with a wildcard before its last words.</summary>
    internal static bool HasVersionInside(string name) => name.Trim().TrimEnd('*').Contains('*');

    /// <summary>Only a version fits the wildcard inside the name, so "Contoso * Tools*" isn't Contoso Agent Tools or Contoso 2.4 Tools Helper.</summary>
    private static (string Pattern, string Label) VersionPattern(string name)
    {
        var (at, length) = name.IndexOf(InstalledAppNames.VersionWildcard, StringComparison.Ordinal) is >= 0 and var number
            ? (number, InstalledAppNames.VersionWildcard.Length)
            : (name.IndexOf('*'), 1);
        return ($"^{Escape(name[..at].TrimStart())}{InstalledAppNames.VersionText}{WildcardPart(name[(at + length)..].TrimEnd('*', ' '))}{InstalledAppNames.ReleaseText}$",
            $"named {InstalledAppNames.WithoutWildcards(name)}");
    }

    /// <summary>
    /// A pattern for the whole name an installer gives, with another version in it. Java keeps its first number, as 17 and
    /// 21 are installed side by side. Empty when the name doesn't have the version.
    /// </summary>
    internal static (string Pattern, string AnotherVersion, bool IsJava) OwnNamePattern(string name, string version)
    {
        var number = Regex.Match(version.Trim(), @"\d+(?:\.\d+)*").Value;
        var parts = number.Split('.');
        for (var take = parts.Length; take > 0 && number.Length > 0; take--)
        {
            // "go1.23.4" and "2.10.36-1" too: the version ends at a space or a bracket, whatever is stuck to it.
            var shown = Regex.Match(name, $@"(?<![\d.]){Regex.Escape(string.Join('.', parts.Take(take)))}(?![\d.])[^\s()]*");
            if (shown.Success && (take > 1 || parts.Length == 1))
            {
                var isJava = JavaKit().IsMatch(name);
                var (before, after) = (name[..shown.Index], name[(shown.Index + shown.Length)..]);
                return ($@"^{Escape(before)}{(isJava ? parts[0] : @"\d+")}(?:\.\d+)*[^\s()]*{Escape(after)}$", $"{before}{parts[0]}.0{after}", isJava);
            }
        }

        return (string.Empty, string.Empty, false);
    }

    [GeneratedRegex(@"\b(?:JDK|JRE|Java)\b", RegexOptions.IgnoreCase)]
    private static partial Regex JavaKit();

    /// <summary>
    /// A shared runtime only varies in what replaces it: a .NET runtime within its series, and Visual C++ in any version, both
    /// for the same kind of processor. Null for any other app, and for a name that doesn't say which copy it means.
    /// </summary>
    private static (string Pattern, string Label)? RuntimePattern(string name)
    {
        var bare = name.Trim().TrimEnd('*').TrimEnd();
        if (!InstalledAppNames.StaysBesideOthers(bare))
        {
            return null;
        }

        var version = RuntimeVersion().Match(bare);
        var isDotNet = InstalledAppNames.IsDotNet(bare);
        if (isDotNet && !version.Success)
        {
            return null;
        }

        var (before, after) = version.Success ? (bare[..version.Index], bare[(version.Index + version.Length)..]) : (bare, string.Empty);

        // SDK 8.0.404 replaces 8.0.401, but stays beside 8.0.112.
        var patch = bare.Contains(" SDK ", StringComparison.OrdinalIgnoreCase) && version.Groups["band"].Success
            ? $@"\.{version.Groups["band"].Value}\d\d" : @"(?:\.\d+)*";
        var release = isDotNet ? version.Groups["dash"].Value + Escape(version.Groups["series"].Value) + patch : string.Empty;

        // Visual C++ 2008 has only a space before its version.
        var tail = isDotNet ? string.Empty : @"(?:\s+(?:-\s+)?\d+(?:\.\d+)*)?";
        var kind = AnyArchitecture().IsMatch(bare) ? string.Empty : $"(?:{Architecture})?";
        return ($"^{WildcardPart(before)}{release}{WildcardPart(after)}{kind}{tail}$",
            $"named {before}{(isDotNet ? version.Groups["dash"].Value + version.Groups["series"].Value : string.Empty)}{after}");
    }

    [GeneratedRegex(@"(?<dash>\s+-\s+|\s+)(?<series>\d+\.\d+)(?:\.(?<band>\d)\d\d(?=\s|$)|(?:\.\d+)*)\*?(?=\s|$)")]
    private static partial Regex RuntimeVersion();

    [GeneratedRegex(Architecture, RegexOptions.IgnoreCase)]
    private static partial Regex AnyArchitecture();

    /// <summary>Allow legal forms of the same publisher, never a partial match on a single company word.</summary>
    public static string PublisherPattern(string? company) =>
        string.IsNullOrWhiteSpace(company) ? string.Empty : PublisherPattern([company]);

    /// <summary>Allow legal forms of any of <paramref name="companies"/>, such as vendor rebrand aliases.</summary>
    public static string PublisherPattern(IEnumerable<string?> companies)
    {
        const string legalForm = @"(?:[\s,]+(?:Inc(?:orporated)?|Corp(?:oration)?|L(?:td|imited)|LLC|GmbH|AG|AB|Co|Company|S\.?A\.?|B\.?V\.?|N\.?V\.?|UAB|Pte\.?|Pty\.?|PLC|SE|Oy|S\.?r\.?l\.?|A/S)\.?){0,3}";
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddName(string value)
        {
            if (!string.IsNullOrWhiteSpace(value) && seen.Add(value))
            {
                names.Add(value);
            }
        }

        foreach (var company in companies)
        {
            if (string.IsNullOrWhiteSpace(company))
            {
                continue;
            }

            var raw = company.Trim();
            var cleaned = ProjectFactory.CleanVendor(raw);
            AddName(cleaned);

            // Preserve explicit publisher aliases or real ARP publishers whose non-legal details (such as "(MSI installer)"
            // or a trailing URL) were stripped by CleanVendor so the pattern still matches the real ARP Publisher value.
            if (!string.IsNullOrWhiteSpace(cleaned) && !Matches($@"^\s*{Escape(cleaned)}{legalForm}\s*$", raw))
            {
                AddName(raw);
            }
        }

        if (names.Count == 0)
        {
            return string.Empty;
        }

        var core = names.Count == 1 ? Escape(names[0]) : "(?:" + string.Join("|", names.Select(Escape)) + ")";
        return $@"^\s*{core}{legalForm}\s*$";
    }

    /// <summary>A wildcard pattern (* and ?) as an anchored regular expression.</summary>
    public static string WildcardToRegex(string wildcard) => "^" + WildcardPart(wildcard.Trim()) + "$";

    private static string WildcardPart(string text) =>
        Escape(text).Replace("\\*", ".*", StringComparison.Ordinal).Replace("\\?", ".", StringComparison.Ordinal);

    private static string EscapeProduct(string text)
    {
        var parts = TrademarkToken().Split(text);
        return parts.Length == 1
            ? Escape(text)
            : string.Join(Trademark, parts.Select(Escape));
    }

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
