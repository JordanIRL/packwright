using System.Runtime.CompilerServices;
using Packwright.Core.Models;

namespace Packwright.Core;

/// <summary>
/// Keeps values that were filled in from the app's details in step with them: when the version, name, vendor or
/// architecture changes, the detection rule, uninstall step, Intune publisher and requirements that still hold the
/// old value take the new one. Values someone changed by hand are left alone.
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
        public HashSet<DetectionRule> Versions { get; } = [];
    }

    public static void Follow(PackageProject project, string property, string? oldValue, string? newValue)
    {
        var before = oldValue ?? string.Empty;
        var after = newValue ?? string.Empty;
        if (before == after)
        {
            return;
        }

        var cleared = Cleared.GetOrCreateValue(project);
        switch (property)
        {
            case nameof(AppInfo.Version):
                FollowVersion(project, before, after, cleared);
                break;
            case nameof(AppInfo.Name):
                FollowName(project, before.Length == 0 ? cleared.Name : before, after, cleared);
                cleared.Name = after.Length == 0 ? before : string.Empty;
                break;
            case nameof(AppInfo.Vendor):
                FollowVendor(project, before, after, cleared);
                cleared.Vendor = after.Length == 0 ? before : string.Empty;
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
    public static string RequirementFor(string architecture) => architecture switch
    {
        "x86" => "x64x86",
        "arm64" => "arm64",
        _ => "x64",
    };

    private static void FollowVersion(PackageProject project, string before, string after, ClearedValues cleared)
    {
        foreach (var rule in project.Detection.Rules)
        {
            // Clearing the version field while retyping must not leave a required
            // MSI version blank. Empty optional version filters stay optional.
            if (before.Length == 0 && !cleared.Versions.Contains(rule) && !(rule.Kind == DetectionKind.Msi && rule.CheckProductVersion))
            {
                continue;
            }

            if (UpdateVersion(rule, before, after) && after.Length == 0)
            {
                cleared.Versions.Add(rule);
            }
        }

        if (after.Length > 0)
        {
            cleared.Versions.Clear();
        }
    }

    internal static bool UpdateVersion(DetectionRule rule, string before, string after)
    {
        switch (rule.Kind)
        {
            case DetectionKind.UninstallEntry when rule.MinimumVersion == before:
                rule.MinimumVersion = after;
                break;
            case DetectionKind.Msi when rule.ProductVersion == before:
                rule.ProductVersion = after;
                break;
            case DetectionKind.File when rule.FileType == FileDetectionType.Version && rule.Value == before:
            case DetectionKind.Registry when rule.RegistryType == RegistryDetectionType.Version && rule.Value == before:
                rule.Value = after;
                break;
            default:
                return false;
        }

        return true;
    }

    private static void FollowName(PackageProject project, string before, string after, ClearedValues cleared)
    {
        if (before.Length == 0 || after.Length == 0)
        {
            return;
        }

        var vendor = cleared.Vendor.Length > 0 ? cleared.Vendor : project.App.Vendor;
        foreach (var rule in project.Detection.Rules.Where(r => r.Kind == DetectionKind.UninstallEntry))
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
        foreach (var rule in project.Detection.Rules.Where(r => r.Kind == DetectionKind.UninstallEntry && r.DisplayName == oldDisplay))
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
            var name = step.Get("Name");
            if (name == before)
            {
                step.Set("Name", after);
            }
            else if (!string.IsNullOrEmpty(vendor) && name == vendor + " " + before)
            {
                step.Set("Name", vendor + " " + after);
            }
        }
    }
}
