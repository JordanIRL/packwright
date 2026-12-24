namespace Packwright.Core.Models;

/// <summary>One registry location shared by deployment, Sandbox and the Intune export.</summary>
public readonly record struct RegistryTarget(string Path, bool Is32Bit)
{
    private const string MachineSoftware = @"HKEY_LOCAL_MACHINE\SOFTWARE\";
    private const string Redirected = MachineSoftware + @"WOW6432Node\";
    public const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\";

    /// <summary>The value of an Installed apps entry that holds the app's version.</summary>
    public const string DisplayVersion = "DisplayVersion";

    private string SafePath => Path ?? string.Empty;

    public string ItemPath => SafePath.IndexOf('\\') is >= 0 and var slash ? SafePath[(slash + 1)..] : string.Empty;
    public bool IsMachine => SafePath.StartsWith(@"HKEY_LOCAL_MACHINE\", StringComparison.OrdinalIgnoreCase);
    public bool IsUser => SafePath.StartsWith(@"HKEY_CURRENT_USER\", StringComparison.OrdinalIgnoreCase);
    public bool IsValid => (IsMachine || IsUser || SafePath.StartsWith(@"HKEY_CLASSES_ROOT\", StringComparison.OrdinalIgnoreCase)
        || SafePath.StartsWith(@"HKEY_USERS\", StringComparison.OrdinalIgnoreCase))
        && !string.IsNullOrWhiteSpace(ItemPath) && !SafePath.Contains(@"\\") && !SafePath.Contains('\0');

    /// <summary>True for a key below Uninstall, which an installer adds for Installed apps.</summary>
    public bool IsUninstallEntry => ItemPath.StartsWith(Uninstall, StringComparison.OrdinalIgnoreCase) && ItemPath.Length > Uninstall.Length;

    public string EditorPath => Is32Bit && SafePath.StartsWith(MachineSoftware, StringComparison.OrdinalIgnoreCase)
        ? Redirected + SafePath[MachineSoftware.Length..] : SafePath;

    public static RegistryTarget For(DetectionRule rule) => Parse(rule.Path, rule.Check32BitOn64System);

    public static RegistryTarget Parse(string input, bool is32Bit = false)
    {
        var path = (input ?? string.Empty).Trim().TrimEnd('\\');
        foreach (var prefix in new[] { @"Computer\", @"Microsoft.PowerShell.Core\", "Registry::" })
        {
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                path = path[prefix.Length..];
            }
        }

        var slash = path.IndexOf('\\');
        if (slash < 0)
        {
            return new(path, is32Bit);
        }

        var hive = path[..slash].TrimEnd(':').ToUpperInvariant() switch
        {
            "HKLM" or "HKEY_LOCAL_MACHINE" => "HKEY_LOCAL_MACHINE",
            "HKCU" or "HKEY_CURRENT_USER" => "HKEY_CURRENT_USER",
            "HKCR" or "HKEY_CLASSES_ROOT" => "HKEY_CLASSES_ROOT",
            "HKU" or "HKEY_USERS" => "HKEY_USERS",
            _ => path[..slash],
        };
        path = hive + path[slash..];
        return path.StartsWith(Redirected, StringComparison.OrdinalIgnoreCase)
            ? new(MachineSoftware + path[Redirected.Length..], true)
            : new(path, is32Bit);
    }

    /// <summary>Only a positive rule with a matching write can own an application-specific entry.</summary>
    public string? MarkerProblem(DetectionRule rule)
    {
        if (!IsValid || !(IsMachine || IsUser) || !ItemPath.StartsWith(@"SOFTWARE\", StringComparison.OrdinalIgnoreCase)
            || ItemPath.StartsWith(Uninstall, StringComparison.OrdinalIgnoreCase)
            || ItemPath.Equals(Uninstall.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            return @"Choose a dedicated app key under HKLM\Software or HKCU\Software. Leave Windows uninstall entries to the installer.";
        }

        if (rule.RegistryType == RegistryDetectionType.DoesNotExist)
        {
            return "A rule that checks for a missing entry cannot create it.";
        }

        if (rule.RegistryType != RegistryDetectionType.Exists &&
            rule.Operator is not (ComparisonOperator.Equal or ComparisonOperator.GreaterThanOrEqual or ComparisonOperator.LessThanOrEqual))
        {
            return "Choose a comparison that matches the exact value the package writes.";
        }

        return null;
    }

    public static string? CheckMarker(PackageProject project, DetectionRule rule)
    {
        var target = For(rule);
        if (target.MarkerProblem(rule) is { } problem)
        {
            return problem;
        }

        if (target.IsUser && !string.Equals(project.Intune.InstallExperience, "user", StringComparison.OrdinalIgnoreCase))
        {
            return @"A System install writes HKCU under the System account. Use HKLM\Software or choose the signed-in user on the Intune page.";
        }

        if (rule.RegistryType == RegistryDetectionType.Integer && (!int.TryParse(rule.Value.Trim(), out var number) || number < 0))
        {
            return "Choose a whole number between 0 and 2147483647 for the DWORD value.";
        }

        if (rule.RegistryType != RegistryDetectionType.Exists && string.IsNullOrWhiteSpace(rule.Value))
        {
            return "Enter the value the package should write.";
        }

        if (Markers(project, DeploymentType.Install).Any(r => string.Equals(rule.Item.Trim(), $"Packwright.{r.RegistryMarkerId:N}", StringComparison.OrdinalIgnoreCase)))
        {
            return "Choose a different value name. This name records ownership of a detection entry.";
        }

        foreach (var other in Markers(project, DeploymentType.Install).Where(r => r != rule))
        {
            if (other.RegistryMarkerId == rule.RegistryMarkerId ||
                (string.Equals(For(other).EditorPath, target.EditorPath, StringComparison.OrdinalIgnoreCase)
                && (KeyOnly(other) || KeyOnly(rule) || string.Equals(other.Item.Trim(), rule.Item.Trim(), StringComparison.OrdinalIgnoreCase))))
            {
                return "Two rules would create the same registry entry. Choose one rule to manage it.";
            }
        }

        return null;
    }

    public static bool KeyOnly(DetectionRule rule) => rule.RegistryType == RegistryDetectionType.Exists && string.IsNullOrWhiteSpace(rule.Item);

    public static string MarkerData(DetectionRule rule) => rule.RegistryType switch
    {
        RegistryDetectionType.Exists => "1",
        RegistryDetectionType.String => rule.Value,
        _ => rule.Value.Trim(),
    };

    public static string Describe(DetectionRule rule)
    {
        var path = For(rule).EditorPath;
        if (KeyOnly(rule))
        {
            return path;
        }

        var name = string.IsNullOrWhiteSpace(rule.Item) ? "(Default)" : rule.Item.Trim();
        return $@"{path}  ·  {name} = {MarkerData(rule)}";
    }

    public static IEnumerable<DetectionRule> Markers(PackageProject project, DeploymentType type)
    {
        var rules = project.Detection.Rules.Where(r => r.Kind == DetectionKind.Registry && r.RegistryMarkerId.HasValue);
        return type switch
        {
            DeploymentType.Install => rules,
            DeploymentType.Uninstall => rules.Reverse(),
            _ => [],
        };
    }
}
