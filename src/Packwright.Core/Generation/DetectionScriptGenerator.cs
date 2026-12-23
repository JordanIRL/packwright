using System.Text;
using Packwright.Core.Models;

namespace Packwright.Core.Generation;

/// <summary>Builds Intune detection scripts. Intune treats exit code 0 with output on STDOUT as "installed".</summary>
public static class DetectionScriptGenerator
{
    public static string PsOperator(ComparisonOperator op) => op switch
    {
        ComparisonOperator.Equal => "-eq",
        ComparisonOperator.NotEqual => "-ne",
        ComparisonOperator.GreaterThan => "-gt",
        ComparisonOperator.GreaterThanOrEqual => "-ge",
        ComparisonOperator.LessThan => "-lt",
        ComparisonOperator.LessThanOrEqual => "-le",
        _ => "-ge",
    };

    /// <summary>Returns the detection script for a project, or null when it uses manual rules only.</summary>
    public static string? ForProject(PackageProject project)
    {
        var scriptRule = project.Detection.Rules.FirstOrDefault(r => r.IsScriptBased);
        if (scriptRule is null)
        {
            return null;
        }

        return scriptRule.Kind == DetectionKind.Script
            ? scriptRule.Script
            : UninstallEntryScript(scriptRule, includeUserHive: string.Equals(project.Intune.InstallExperience, "user", StringComparison.OrdinalIgnoreCase));
    }

    public static string UninstallEntryScript(DetectionRule rule, bool includeUserHive = false)
    {
        var sb = new StringBuilder();
        var name = string.IsNullOrWhiteSpace(rule.DisplayName) ? "*" : rule.DisplayName.Trim();
        sb.AppendLine("<#");
        sb.AppendLine(".SYNOPSIS");
        sb.AppendLine($"Detects {Ps.Comment(name)}{(string.IsNullOrWhiteSpace(rule.MinimumVersion) ? string.Empty : $" with a version {DetectionRule.OperatorText(rule.Operator)} {Ps.Comment(rule.MinimumVersion)}")} in Installed apps.");
        sb.AppendLine();
        sb.AppendLine(".DESCRIPTION");
        sb.AppendLine("Exits with 0 and writes to STDOUT when the application is found, as Microsoft Intune expects from a detection script.");
        sb.AppendLine("#>");
        sb.AppendLine();
        sb.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
        sb.AppendLine($"$displayName = {Ps.SingleQuote(Ps.LikePattern(name))}");
        sb.AppendLine($"$requiredVersion = {Ps.SingleQuote(rule.MinimumVersion.Trim())}");
        sb.AppendLine($"$publisher = {Ps.SingleQuote(Ps.LikePattern(rule.PublisherFilter.Trim()))}");
        sb.AppendLine();
        AppendConvertToDetectionVersion(sb);
        sb.AppendLine();
        sb.AppendLine("$uninstallKeys = @(");
        sb.AppendLine("    'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\*'");
        sb.AppendLine("    'HKLM:\\SOFTWARE\\WOW6432Node\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\*'");
        if (includeUserHive)
        {
            sb.AppendLine("    'HKCU:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\*'");
            sb.AppendLine("    'HKCU:\\SOFTWARE\\WOW6432Node\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\*'");
        }

        sb.AppendLine(")");
        sb.AppendLine();
        sb.AppendLine("$apps = Get-ItemProperty -Path $uninstallKeys | Where-Object {");
        sb.AppendLine("    $_.DisplayName -like $displayName -and (!$publisher -or $_.Publisher -like $publisher)");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("foreach ($app in $apps)");
        sb.AppendLine("{");
        sb.AppendLine("    if (!$requiredVersion)");
        sb.AppendLine("    {");
        sb.AppendLine("        Write-Output \"Detected $($app.DisplayName) $($app.DisplayVersion)\"");
        sb.AppendLine("        exit 0");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    $installed = ConvertTo-DetectionVersion $app.DisplayVersion");
        sb.AppendLine("    $required = ConvertTo-DetectionVersion $requiredVersion");
        sb.AppendLine($"    if ($installed -and $required -and $installed {PsOperator(rule.Operator)} $required)");
        sb.AppendLine("    {");
        sb.AppendLine("        Write-Output \"Detected $($app.DisplayName) $($app.DisplayVersion)\"");
        sb.AppendLine("        exit 0");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("exit 1");
        return sb.ToString().Replace("\r\n", "\n").Replace("\n", "\r\n");
    }

    public static string MsixScript(string packageName, string minimumVersion)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<#");
        sb.AppendLine(".SYNOPSIS");
        sb.AppendLine($"Detects the provisioned package {Ps.Comment(packageName)}{(string.IsNullOrWhiteSpace(minimumVersion) ? string.Empty : $" {Ps.Comment(minimumVersion)} or later")}.");
        sb.AppendLine("#>");
        sb.AppendLine();
        sb.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
        sb.AppendLine($"$packageName = {Ps.SingleQuote(packageName)}");
        sb.AppendLine($"$requiredVersion = {Ps.SingleQuote(minimumVersion.Trim())}");
        sb.AppendLine();
        AppendConvertToDetectionVersion(sb);
        sb.AppendLine();
        sb.AppendLine("$package = try { Get-AppxProvisionedPackage -Online -ErrorAction Stop | Where-Object { $_.DisplayName -eq $packageName } | Sort-Object -Property { ConvertTo-DetectionVersion $_.Version } -Descending | Select-Object -First 1 } catch { $null }");
        sb.AppendLine("if ($package)");
        sb.AppendLine("{");
        sb.AppendLine("    if (!$requiredVersion)");
        sb.AppendLine("    {");
        sb.AppendLine("        Write-Output \"Detected $($package.DisplayName) $($package.Version)\"");
        sb.AppendLine("        exit 0");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    $installed = ConvertTo-DetectionVersion $package.Version");
        sb.AppendLine("    $required = ConvertTo-DetectionVersion $requiredVersion");
        sb.AppendLine("    if ($installed -and $required -and $installed -ge $required)");
        sb.AppendLine("    {");
        sb.AppendLine("        Write-Output \"Detected $($package.DisplayName) $($package.Version)\"");
        sb.AppendLine("        exit 0");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("exit 1");
        return sb.ToString().Replace("\r\n", "\n").Replace("\n", "\r\n");
    }

    private static void AppendConvertToDetectionVersion(StringBuilder sb)
    {
        sb.AppendLine("function ConvertTo-DetectionVersion([string]$Value)");
        sb.AppendLine("{");
        sb.AppendLine("    $clean = (($Value.Trim() -replace '^[vV](?=\\d)', '') -replace '[^0-9\\.].*$', '').Trim('.')");
        sb.AppendLine("    $parts = @($clean -split '\\.' | Where-Object { $_ -ne '' } | Select-Object -First 4)");
        sb.AppendLine("    if ($parts.Count -eq 0) { return $null }");
        sb.AppendLine("    while ($parts.Count -lt 4) { $parts += '0' }");
        sb.AppendLine("    $parsed = $null");
        sb.AppendLine("    if ([System.Version]::TryParse(($parts -join '.'), [ref]$parsed)) { return $parsed }");
        sb.AppendLine("    return $null");
        sb.AppendLine("}");
    }
}
