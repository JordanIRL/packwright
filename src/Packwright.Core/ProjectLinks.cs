using Packwright.Core.Models;

namespace Packwright.Core;

/// <summary>
/// Keeps values that were filled in from the app's details in step with them: when the version, name, vendor or
/// architecture changes, the detection rule, uninstall step, Intune publisher and requirements that still hold the
/// old value take the new one. Values someone changed by hand are left alone.
/// </summary>
public static class ProjectLinks
{
    public static void Follow(PackageProject project, string property, string? oldValue, string? newValue)
    {
        var before = oldValue ?? string.Empty;
        var after = newValue ?? string.Empty;
        if (before == after)
        {
            return;
        }

        switch (property)
        {
            case nameof(AppInfo.Version):
                FollowVersion(project, before, after);
                break;
            case nameof(AppInfo.Name):
                FollowName(project, before, after);
                break;
            case nameof(AppInfo.Vendor):
                foreach (var rule in project.Detection.Rules.Where(r => r.Kind == DetectionKind.UninstallEntry && before.Length > 0))
                {
                    if (rule.DisplayName.StartsWith(before + " ", StringComparison.Ordinal))
                    {
                        rule.DisplayName = (after.Length > 0 ? after + " " : string.Empty) + rule.DisplayName[(before.Length + 1)..];
                    }
                }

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

    private static void FollowVersion(PackageProject project, string before, string after)
    {
        foreach (var rule in project.Detection.Rules)
        {
            // Clearing the version field while retyping must not leave a required
            // MSI version blank. Empty optional version filters stay optional.
            if (before.Length == 0 && !(rule.Kind == DetectionKind.Msi && rule.CheckProductVersion))
            {
                continue;
            }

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
            }
        }
    }

    private static void FollowName(PackageProject project, string before, string after)
    {
        if (before.Length == 0 || after.Length == 0)
        {
            return;
        }

        foreach (var rule in project.Detection.Rules.Where(r => r.Kind == DetectionKind.UninstallEntry))
        {
            if (rule.DisplayName == before + "*")
            {
                rule.DisplayName = after + "*";
            }
            else if (rule.DisplayName.EndsWith(" " + before + "*", StringComparison.Ordinal))
            {
                rule.DisplayName = rule.DisplayName[..^(before.Length + 1)] + after + "*";
            }
        }

        foreach (var step in project.Uninstall.Main.Where(s => s.Type == "uninstall-app" && s.Get("Name") == before))
        {
            step.Set("Name", after);
        }
    }
}
