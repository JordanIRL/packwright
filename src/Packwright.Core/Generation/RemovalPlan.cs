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

    private static readonly HashSet<string> CompanyWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "inc", "incorporated", "ltd", "limited", "llc", "corp", "corporation", "company", "gmbh", "ag", "bv", "sa", "sas", "srl", "plc", "pty", "co", "software", "systems", "technologies", "technology",
    };

    public string AppName { get; private init; } = string.Empty;

    public RemovalScope Scope { get; private init; }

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

    public const string CantFindMessage = "The removal remediation wasn't built because Packwright can't tell how to find the app. Name it in an Uninstall application step, or detect it by its Installed apps entry.";

    /// <summary>True when the remediation has something to look for.</summary>
    public bool CanFind => Names.Count > 0 || ProductCodes.Count > 0 || UpgradeCodes.Count > 0;

    /// <summary>The remediation as Intune lists it.</summary>
    public string DisplayName => Scope == RemovalScope.Everywhere ? $"Remove {AppName}" : $"Remove {AppName} installed by users";

    public string Description => Scope == RemovalScope.Everywhere
        ? $"Finds every copy of {AppName} on the PC and uninstalls it silently, then deletes what its uninstall leaves behind."
        : $"Finds copies of {AppName} that people installed for themselves and uninstalls them silently, then deletes what's left in their profile. Copies installed for the whole PC stay.";

    /// <summary>The plan for <paramref name="project"/>, adding what <paramref name="test"/> found when there is one.</summary>
    public static RemovalPlan For(PackageProject project, TestReport? test = null)
    {
        var plan = new RemovalPlan { AppName = AppNameOf(project), Scope = project.Intune.RemovalScope, Test = test };
        var vendor = PublisherPattern(project.App.Vendor);
        var installer = InstallerSwitches.MainInstaller(project)?.Analysis;

        // The package's own uninstall: the apps it removes, with the switches it uses, and its cleanup.
        foreach (var (type, _, step) in project.AllSteps())
        {
            if (type == DeploymentType.Uninstall && step.Enabled)
            {
                plan.AddStep(step, vendor, installer);
            }
        }

        // Detection finds the installed app too.
        foreach (var rule in project.Detection.Rules)
        {
            if (rule.Kind == DetectionKind.UninstallEntry && !string.IsNullOrWhiteSpace(rule.DisplayName))
            {
                var name = rule.DisplayName.Trim();
                var publisher = string.IsNullOrWhiteSpace(rule.PublisherFilter) ? vendor : WildcardToRegex(rule.PublisherFilter.Trim());
                plan.AddName(WildcardToRegex(name), Label(name, wildcard: true), publisher, string.Empty, plan.ArgumentsFor(name));
            }
            else if (rule.Kind == DetectionKind.Msi)
            {
                plan.AddProductCode(rule.ProductCode);
            }
        }

        // Every version of an MSI shares its upgrade code, and Installed apps shows the MSI's product name.
        if (installer is { Kind: InstallerKind.Msi })
        {
            if (Guid.TryParse(installer.UpgradeCode, out var upgrade))
            {
                plan.UpgradeCodes.Add(PackGuid(upgrade));
            }

            plan.AddProductCode(installer.ProductCode);
            if (!string.IsNullOrWhiteSpace(installer.ProductName))
            {
                var pattern = NamePattern(installer.ProductName, installer.ProductVersion);
                var publisher = PublisherPattern(installer.Manufacturer) is { Length: > 0 } maker ? maker : vendor;
                plan.AddName(WildcardToRegex(pattern), Label(pattern, wildcard: pattern.EndsWith('*')), publisher, "MSI", null);
            }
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

                // A name an existing rule already finds, with this publisher, adds nothing.
                if (plan.Names.Any(n => Matches(n.Pattern, app.Name) && (n.Publisher.Length == 0 || app.Publisher.Length == 0 || Matches(n.Publisher, app.Publisher))))
                {
                    continue;
                }

                var pattern = NamePattern(app.Name, app.Version);
                var wildcard = pattern.EndsWith('*');
                plan.AddName(WildcardToRegex(pattern), Label(pattern, wildcard), wildcard ? vendor : string.Empty,
                    app.Msi switch { true => "MSI", false => "EXE", _ => string.Empty }, plan.ArgumentsFor(app.Name));
            }

            foreach (var group in leftovers.Groups.Where(g => g.Kind is LeftoverGroupKind.LeftBehind or LeftoverGroupKind.StillInstalled))
            {
                foreach (var step in group.Fix)
                {
                    plan.AddStep(step, vendor, installer);
                }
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
    public static TestReport? LatestTest(string? sandboxDir)
    {
        if (string.IsNullOrWhiteSpace(sandboxDir))
        {
            return null;
        }

        return TestReport.ReadAll(sandboxDir)
            .Where(r => r.IsFinished && r.ScenarioValue == TestScenario.Lifecycle && r.Checks.Any(c => c.Id == "uninstall-apps"))
            .MaxBy(r => r.Finished);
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
                parts.Add("the upgrade code every version of the MSI shares");
            }

            lines.Add("Windows Installer products with " + StepCatalog.JoinWords(parts));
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

        return lines;
    }

    // ------------------------------------------------------------------ building

    private void AddStep(Step step, string vendor, InstallerAnalysis? installer)
    {
        switch (step.Type)
        {
            case "uninstall-app":
            {
                var type = step.Get("ApplicationType") is "MSI" or "EXE" ? step.Get("ApplicationType") : string.Empty;
                var arguments = step.Has("ArgumentList") ? step.Get("ArgumentList").Trim() : null;
                var additional = step.Get("AdditionalArgumentList").Trim();
                foreach (var name in Ps.SplitList(step.Get("Name")))
                {
                    var (pattern, label, publisher) = step.Get("NameMatch") switch
                    {
                        "Exact" => ("^" + Escape(name) + "$", $"named {name}", string.Empty),
                        "Wildcard" => (WildcardToRegex(name), Label(name, wildcard: true), vendor),
                        "Regex" => (name, $"matching {name}", vendor),
                        _ => (Escape(name), $"with {name} in the name", vendor),
                    };
                    if (Meaningful(name))
                    {
                        AddName(pattern, label, publisher, type, (arguments, additional));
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

    private void AddName(string pattern, string label, string publisher, string type, (string? Arguments, string Additional) arguments)
    {
        if (Names.Any(n => string.Equals(n.Pattern, pattern, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        Names.Add(new RemovalNameRule(pattern, label, publisher, type, type == "MSI" ? null : arguments.Arguments, arguments.Additional));
    }

    private void AddName(string pattern, string label, string publisher, string type, string? arguments)
        => AddName(pattern, label, publisher, type, (arguments, string.Empty));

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
        Add("Tasks", Cleanup.Tasks, t => t.StartsWith('\\') ? t : "\\" + t);
    }

    /// <summary>HKCU\Software\Contoso and HKCU:\Software\Contoso both become Software\Contoso.</summary>
    private static string? UserKeyPath(string key)
    {
        foreach (var prefix in new[] { "HKEY_CURRENT_USER\\", "HKCU:\\", "HKCU\\" })
        {
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var rest = key[prefix.Length..].Trim('\\');
                return rest.Length > 0 ? rest : null;
            }
        }

        return null;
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

    private static string Label(string pattern, bool wildcard) => wildcard ? $"named like {pattern}" : $"named {pattern}";

    /// <summary>"Contoso Agent 2.4.1" with version 2.4.1 becomes "Contoso Agent*", so other versions match too.</summary>
    public static string NamePattern(string displayName, string version)
    {
        var name = displayName.Trim();
        var shown = version?.Trim() ?? string.Empty;
        if (shown.Length > 0)
        {
            var index = name.IndexOf(shown, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                var shortVersion = string.Join('.', shown.Split('.').Take(2));
                index = shortVersion.Contains('.') ? name.IndexOf(shortVersion, StringComparison.OrdinalIgnoreCase) : -1;
            }

            if (index > 0)
            {
                var stem = name[..index].TrimEnd(' ', '-', 'v', 'V', '(');
                if (Meaningful(stem))
                {
                    return stem + "*";
                }
            }
        }

        return name;
    }

    /// <summary>"Contoso Ltd." becomes Contoso: a publisher must contain the company's first distinctive word.</summary>
    public static string PublisherPattern(string? company)
    {
        var word = WordSplit().Split(company ?? string.Empty)
            .FirstOrDefault(w => w.Length >= 3 && !CompanyWords.Contains(w));
        return word is null ? string.Empty : Escape(word);
    }

    /// <summary>A wildcard pattern (* and ?) as an anchored regular expression.</summary>
    public static string WildcardToRegex(string wildcard)
    {
        var escaped = Escape(wildcard.Trim()).Replace("\\*", ".*", StringComparison.Ordinal).Replace("\\?", ".", StringComparison.Ordinal);
        return "^" + escaped + "$";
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

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex WordSplit();
}
