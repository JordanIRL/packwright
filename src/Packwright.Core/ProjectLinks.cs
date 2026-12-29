using System.Runtime.CompilerServices;
using Packwright.Core.Analysis;
using Packwright.Core.Models;

namespace Packwright.Core;

/// <summary>
/// Keeps values that were filled in from the app's details in step with them: when the version, name, vendor,
/// architecture or install account changes, the detection rule, uninstall step, Intune publisher and requirements that
/// still hold the old value take the new one. Values someone changed by hand are left alone.
/// </summary>
public static class ProjectLinks
{
    // Text boxes report clearing and retyping as separate changes. Keep this edit state
    // with the open project only, so a saved blank filter stays blank on reopening.
    private static readonly ConditionalWeakTable<PackageProject, ClearedValues> Cleared = new();

    private sealed class ClearedValues
    {
        public string Name = string.Empty;
        public string Vendor = string.Empty;
        public HashSet<DetectionRule> UnprefixedNames { get; } = [];

        /// <summary>Rules that follow the version, while the text typed so far is empty or isn't a version yet.</summary>
        public Dictionary<DetectionRule, VersionLink> Links { get; } = [];

        /// <summary>Rules that don't hold the version and differ from what Packwright fills in, so they're someone's own.</summary>
        public HashSet<DetectionRule> Own { get; } = [];


        /// <summary>Rules that hold the app's version without the zeros at its end.</summary>
        public HashSet<DetectionRule> Shortened { get; } = [];

        public Func<IEnumerable<DetectionRule>> SetAside = () => [];
    }

    /// <param name="Origin">The rule when it last held a whole version.</param>
    /// <param name="Now">The rule as it was left. When it differs, someone changed it and the link ends.</param>
    /// <param name="Untouched">Nobody changed the rule after Packwright filled it in.</param>
    private sealed record VersionLink(DetectionRule Origin, DetectionRule Now, bool Untouched);

    /// <summary>
    /// Also keeps detection rules that aren't in the project in step, such as those set aside while someone tries another
    /// detection method. A later call for the same project replaces this one.
    /// </summary>
    public static void AlsoFollow(PackageProject project, Func<IEnumerable<DetectionRule>> rules) => Cleared.GetOrCreateValue(project).SetAside = rules;

    private static List<DetectionRule> Rules(PackageProject project, ClearedValues cleared) => project.Detection.Rules.Concat(cleared.SetAside()).Distinct().ToList();

    public static void Follow(PackageProject project, string property, string? oldValue, string? newValue)
    {
        var before = oldValue ?? string.Empty;
        var after = newValue ?? string.Empty;
        if (before == after)
        {
            return;
        }

        var cleared = Cleared.GetOrCreateValue(project);
        var was = AsItWas(project, property, before);
        switch (property)
        {
            case nameof(AppInfo.Version):
                FollowVersion(project, was, before, after, cleared);
                break;
            case nameof(AppInfo.Name):
                FollowGuesses(project, was, cleared);
                FollowName(project, before.Length == 0 ? cleared.Name : before, after, cleared);
                cleared.Name = after.Length == 0 ? before : string.Empty;
                break;
            case nameof(AppInfo.Vendor):
                FollowGuesses(project, was, cleared);
                FollowVendor(project, before, after, cleared);
                cleared.Vendor = after.Length == 0 ? before : string.Empty;
                break;
            case nameof(IntuneSettings.InstallExperience):
                FollowGuesses(project, was, cleared);
                break;
            case nameof(AppInfo.Architecture):
                if (project.Detection.Requirements.Architecture == RequirementFor(before))
                {
                    project.Detection.Requirements.Architecture = RequirementFor(after);
                }

                break;
        }
    }

    /// <summary>The Intune architecture requirement that suits an app built for <paramref name="architecture"/>.</summary>
    public static string RequirementFor(string architecture) =>
        string.Equals(architecture?.Trim(), "arm64", StringComparison.OrdinalIgnoreCase) ? "arm64" : "x64";

    /// <summary>What detection rules are filled in from, with one detail as it was before it changed.</summary>
    private static PackageProject AsItWas(PackageProject project, string property, string before)
    {
        string Was(string name, string now) => name == property ? before : now;
        var app = project.App;
        return new PackageProject
        {
            App = new AppInfo
            {
                Vendor = Was(nameof(AppInfo.Vendor), app.Vendor),
                Name = Was(nameof(AppInfo.Name), app.Name),
                Version = Was(nameof(AppInfo.Version), app.Version),
                Architecture = app.Architecture,
            },
            Files = project.Files,
            Intune = new IntuneSettings { InstallExperience = Was(nameof(IntuneSettings.InstallExperience), project.Intune.InstallExperience) },
        };
    }

    /// <summary>
    /// Fills in the folder, file, key or script again where it's still what Packwright filled in, even when someone
    /// changed how the rule checks the version.
    /// </summary>
    private static void FollowGuesses(PackageProject project, PackageProject was, ClearedValues cleared)
    {
        foreach (var rule in Rules(project, cleared).Where(r => r.Kind is DetectionKind.File or DetectionKind.Registry or DetectionKind.Script && r.RegistryMarkerId is null))
        {
            if (!DetectionSuggestions.SameTarget(DetectionSuggestions.Create(was, rule.Kind).Rule, rule))
            {
                continue;
            }

            var next = DetectionSuggestions.Create(project, rule.Kind).Rule;
            rule.Path = next.Path;
            rule.Script = next.Script;
            if (rule.Kind == DetectionKind.File)
            {
                rule.Item = next.Item;
            }
        }
    }

    /// <summary>
    /// Moves rules that hold the app's version to the new one. A version is typed one character at a time, so a rule
    /// stays linked while the text isn't a version, and ends up the same however it was typed.
    /// </summary>
    private static void FollowVersion(PackageProject project, PackageProject was, string before, string after, ClearedValues cleared)
    {
        foreach (var rule in Rules(project, cleared))
        {
            if (cleared.Links.Remove(rule, out var link) && !DetectionSuggestions.SameRule(link.Now, rule))
            {
                link = null;
            }

            var untouched = link?.Untouched ?? (!cleared.Own.Contains(rule) && DetectionSuggestions.IsFilledIn(was, rule));

            // Clearing the version field while retyping must not leave a required
            // MSI version blank. Empty optional version filters stay optional.
            var held = link is not null || (HoldsVersion(rule, before) && (before.Length > 0 || (rule.Kind == DetectionKind.Msi && rule.CheckProductVersion)));
            if (!held)
            {
                if (untouched)
                {
                    FillIn(project, rule);
                }
                else
                {
                    cleared.Own.Add(rule);
                }

                continue;
            }

            if (link is null && before.Length > 0)
            {
                if (VersionIn(rule) != before)
                {
                    cleared.Shortened.Add(rule);
                }
                else if (DetectionRules.WithoutTrailingZeros(before) != before)
                {
                    cleared.Shortened.Remove(rule);
                }
            }

            var origin = link?.Origin ?? Copy(rule);
            var complete = CanCompare(origin, after);
            if (complete || after.Length == 0 || !untouched || !FillIn(project, rule))
            {
                rule.CopyFrom(origin);
                SetVersion(rule, after, cleared.Shortened.Contains(rule));
            }

            if (!complete)
            {
                cleared.Links[rule] = new VersionLink(origin, Copy(rule), untouched);
            }
        }
    }

    private static bool FillIn(PackageProject project, DetectionRule rule)
    {
        if (DetectionSuggestions.Create(project, rule.Kind) is not { IsFilled: true } fill)
        {
            return false;
        }

        rule.CopyFrom(fill.Rule);
        return true;
    }

    private static DetectionRule Copy(DetectionRule rule)
    {
        var copy = new DetectionRule();
        copy.CopyFrom(rule);
        return copy;
    }
    /// <summary>The version the rule looks for, whether or not it checks it.</summary>
    private static string VersionIn(DetectionRule rule) => rule.Kind switch
    {
        DetectionKind.UninstallEntry => rule.MinimumVersion,
        DetectionKind.Msi => rule.ProductVersion,
        DetectionKind.File when rule.FileType == FileDetectionType.Version => rule.Value,
        DetectionKind.Registry when rule.RegistryType == RegistryDetectionType.Version => rule.Value,
        DetectionKind.Registry when rule.RegistryType == RegistryDetectionType.String && rule.Item == RegistryTarget.DisplayVersion => rule.Value,
        _ => string.Empty,
    };

    /// <summary>True when the rule can look for this version as it's written.</summary>
    private static bool CanCompare(DetectionRule rule, string version) => version.Length > 0 && rule.Kind switch
    {
        DetectionKind.UninstallEntry => DetectionRules.IsEntryVersion(version),
        DetectionKind.File => DetectionRules.IsVersion(version),
        DetectionKind.Registry => rule.RegistryType == RegistryDetectionType.String || DetectionRules.IsVersion(version),
        _ => true,
    };

    /// <summary>Moves a rule that looks for one version to another. False when it looks for something else.</summary>
    internal static bool UpdateVersion(DetectionRule rule, string before, string after)
    {
        if (!HoldsVersion(rule, before))
        {
            return false;
        }

        SetVersion(rule, after, VersionIn(rule) != before);
        return true;
    }

    /// <param name="shorten">Leave the zeros at the end off whatever the comparison, as the rule did before.</param>
    private static void SetVersion(DetectionRule rule, string version, bool shorten)
    {
        // The package writes a marker's value itself, so that one keeps the version exactly.
        // String registry comparisons compare literal text, so they must not drop trailing zeros either.
        var canShorten = rule.RegistryMarkerId is null && !DetectionRules.ComparesText(rule);
        var next = shorten && canShorten ? DetectionRules.WithoutTrailingZeros(version) : version;
        switch (rule.Kind)
        {
            case DetectionKind.UninstallEntry:
                rule.MinimumVersion = version;
                break;
            case DetectionKind.Msi:
                rule.ProductVersion = next;
                break;
            default:
                rule.Value = rule.Operator == ComparisonOperator.GreaterThanOrEqual && canShorten ? DetectionRules.WithoutTrailingZeros(version) : next;
                break;
        }
    }
    /// <summary>True when the rule looks for this version, with or without the zeros at its end. Text has to be the same.</summary>
    internal static bool HoldsVersion(DetectionRule rule, string version) =>
        rule.Kind switch
        {
            DetectionKind.File when rule.FileType != FileDetectionType.Version => false,
            DetectionKind.Registry when rule.RegistryType != RegistryDetectionType.Version
                && !(rule.RegistryType == RegistryDetectionType.String && rule.Item == RegistryTarget.DisplayVersion) => false,
            DetectionKind.Script => false,
            _ => VersionIn(rule) is var held && (held == version
                || (version.Length > 0 && !DetectionRules.ComparesText(rule) && DetectionRules.WithoutTrailingZeros(held) == DetectionRules.WithoutTrailingZeros(version))),
        };
    private static void FollowName(PackageProject project, string before, string after, ClearedValues cleared)
    {
        if (before.Length == 0 || after.Length == 0)
        {
            return;
        }

        var vendor = cleared.Vendor.Length > 0 ? cleared.Vendor : project.App.Vendor;
        foreach (var rule in Rules(project, cleared).Where(r => r.Kind == DetectionKind.UninstallEntry))
        {
            if (rule.DisplayName == before + "*")
            {
                rule.DisplayName = after + "*";
            }
            else if (!string.IsNullOrEmpty(vendor) && rule.DisplayName == $"{vendor} {before}*")
            {
                rule.DisplayName = $"{vendor} {after}*";
            }
        }

        RenameUninstall(project, before, after, vendor);
    }

    private static void FollowVendor(PackageProject project, string before, string after, ClearedValues cleared)
    {
        var name = cleared.Name.Length > 0 ? cleared.Name : project.App.Name;
        var vendor = before.Length > 0 ? before : cleared.Vendor;
        if (vendor.Length == 0 || string.IsNullOrEmpty(name))
        {
            return;
        }

        var oldDisplay = before.Length > 0 ? $"{before} {name}*" : name + "*";
        var newDisplay = after.Length > 0 ? $"{after} {name}*" : name + "*";
        foreach (var rule in Rules(project, cleared).Where(r => r.Kind == DetectionKind.UninstallEntry && r.DisplayName == oldDisplay))
        {
            if (before.Length == 0 && !cleared.UnprefixedNames.Contains(rule))
            {
                continue;
            }

            rule.DisplayName = newDisplay;
            if (after.Length == 0)
            {
                cleared.UnprefixedNames.Add(rule);
            }
        }

        // Never broaden an uninstall match while a publisher is being replaced.
        if (after.Length > 0)
        {
            cleared.UnprefixedNames.Clear();
            RenameUninstall(project, vendor + " " + name, after + " " + name);
        }
    }

    private static void RenameUninstall(PackageProject project, string before, string after, string? vendor = null)
    {
        foreach (var step in project.Uninstall.Main.Where(s => s.Type == "uninstall-app"))
        {
            var raw = step.Get("Name");
            if (Generation.Ps.ContainsVariable(raw))
            {
                continue;
            }

            var plain = Generation.Ps.UnescapeVariables(raw);
            if (plain == before)
            {
                step.Set("Name", Generation.Ps.EscapeVariables(after));
            }
            else if (!string.IsNullOrEmpty(vendor) && plain == vendor + " " + before)
            {
                step.Set("Name", Generation.Ps.EscapeVariables(vendor + " " + after));
            }
        }
    }
}
