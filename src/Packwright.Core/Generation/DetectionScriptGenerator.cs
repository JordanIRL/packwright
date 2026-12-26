using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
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
        AppendConvertToDetectionVersion(sb, textBefore: true);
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
        sb.AppendLine("# Read only these values: one damaged value in any app's entry would otherwise stop the whole search.");
        sb.AppendLine("$apps = Get-ItemProperty -Path $uninstallKeys -Name DisplayName, DisplayVersion, Publisher | Where-Object {");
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

    /// <summary>The name an Installed apps script looks for, as the script writes it. Empty for any other script.</summary>
    internal static string NameIn(string script) => Regex.Match(script, @"^\$displayName = (.+?)\r?$", RegexOptions.Multiline).Groups[1].Value;

    private static readonly string[] TextBeforeLines =
    [
        "    # Some apps write text before their version, such as \"ad 9.8.6\".",
        "    $Value = $Value.Trim() -replace '^[^0-9]+(?=[0-9]+\\.[0-9])', ''",
    ];

    /// <summary>
    /// The script without the lines earlier releases didn't write, so a script one of them filled in still counts as
    /// Packwright's own.
    /// </summary>
    internal static string Comparable(string script) =>
        TextBeforeLines.Aggregate(script.ReplaceLineEndings("\n"), (text, line) => text.Replace(line + "\n", string.Empty, StringComparison.Ordinal)).Trim();

    /// <summary>AnyDesk shows its version as "ad 9.8.6".</summary>
    private static readonly Regex TextBeforeVersion = new(@"^[^0-9]+(?=[0-9]+\.[0-9])", RegexOptions.CultureInvariant);

    /// <summary>The version the scripts' ConvertTo-DetectionVersion finds in the text, such as 5.2 in "v5.2 (x64)". Empty when it finds none.</summary>
    public static string ReadVersion(string text)
    {
        var clean = Regex.Match(TextBeforeVersion.Replace(text.Trim(), string.Empty), @"^(?:[vV](?=[0-9]))?([0-9.]*)").Groups[1].Value;
        var parts = clean.Split('.', StringSplitOptions.RemoveEmptyEntries).Take(4).ToList();
        return parts.All(p => int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out _)) ? string.Join('.', parts) : string.Empty;
    }

    private static void AppendConvertToDetectionVersion(StringBuilder sb, bool textBefore = false)
    {
        sb.AppendLine("function ConvertTo-DetectionVersion([string]$Value)");
        sb.AppendLine("{");
        if (textBefore)
        {
            foreach (var line in TextBeforeLines)
            {
                sb.AppendLine(line);
            }
        }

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
