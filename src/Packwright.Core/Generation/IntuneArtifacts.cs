using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Packwright.Core.Models;

namespace Packwright.Core.Generation;

/// <summary>Command lines, app definition and publish script for Microsoft Intune Win32 apps.</summary>
public static class IntuneArtifacts
{
    public const string SetupFile = "Invoke-AppDeployToolkit.exe";

    /// <summary>
    /// The return codes the IntuneWin32App module gives every app it creates, with their meaning. The publish script
    /// can only add codes to these.
    /// </summary>
    public static readonly IReadOnlyDictionary<int, string> ModuleDefaultReturnCodes = new Dictionary<int, string>
    {
        [0] = "success",
        [1707] = "success",
        [3010] = "softReboot",
        [1641] = "hardReboot",
        [1618] = "retry",
    };

    public static string InstallCommand(PackageProject project) =>
        !string.IsNullOrWhiteSpace(project.Intune.InstallCommandOverride)
            ? project.Intune.InstallCommandOverride.Trim()
            : Command("Install", project.Intune.DeployMode);

    public static string UninstallCommand(PackageProject project) =>
        !string.IsNullOrWhiteSpace(project.Intune.UninstallCommandOverride)
            ? project.Intune.UninstallCommandOverride.Trim()
            : Command("Uninstall", project.Intune.DeployMode);

    private static string Command(string type, string deployMode) =>
        string.IsNullOrWhiteSpace(deployMode) || deployMode == "Auto"
            ? $"{SetupFile} -DeploymentType {type}"
            : $"{SetupFile} -DeploymentType {type} -DeployMode {deployMode}";

    public static string DisplayName(PackageProject project) =>
        string.Join(' ', new[] { project.App.Vendor, project.App.Name }.Where(s => !string.IsNullOrWhiteSpace(s)));

    public static string Publisher(PackageProject project) => project.App.Vendor.Trim();

    public static string Description(PackageProject project)
    {
        if (!string.IsNullOrWhiteSpace(project.App.Description))
        {
            return project.App.Description.Trim();
        }

        return $"{DisplayName(project)} {project.App.Version}".Trim();
    }

    /// <summary>Converts HKLM:\ style paths to the HKEY_LOCAL_MACHINE\ form Intune expects.</summary>
    public static string IntuneRegistryPath(string path) => RegistryTarget.Parse(path).Path;

    public static string OperatorName(ComparisonOperator op) => op switch
    {
        ComparisonOperator.Equal => "equal",
        ComparisonOperator.NotEqual => "notEqual",
        ComparisonOperator.GreaterThan => "greaterThan",
        ComparisonOperator.GreaterThanOrEqual => "greaterThanOrEqual",
        ComparisonOperator.LessThan => "lessThan",
        ComparisonOperator.LessThanOrEqual => "lessThanOrEqual",
        _ => "equal",
    };

    /// <summary>A portable description of the Win32 app that other tooling can consume.</summary>
    public static string AppDefinitionJson(PackageProject project, string intunewinFileName, string? detectionScriptFileName,
        Guid? buildId = null, string? packageMac = null, string? iconFileName = null)
    {
        var i = project.Intune;
        var root = new JsonObject
        {
            ["schema"] = "packwright.intune-win32app/1",
            ["displayName"] = DisplayName(project),
            ["description"] = Description(project),
            ["publisher"] = Publisher(project),
            ["appVersion"] = project.App.Version,
            ["developer"] = i.Developer,
            ["owner"] = i.Owner,
            ["notes"] = i.Notes,
            ["informationUrl"] = i.InformationUrl,
            ["privacyUrl"] = i.PrivacyUrl,
            ["categories"] = new JsonArray(Ps.SplitCsvKeepSpaces(i.Categories).Select(c => (JsonNode)c).ToArray()),
            ["scopeTags"] = new JsonArray(Ps.SplitCsvKeepSpaces(i.ScopeTags).Select(c => (JsonNode)c).ToArray()),
            ["isFeatured"] = i.FeaturedInCompanyPortal,
            ["packageFile"] = intunewinFileName,
            ["setupFile"] = SetupFile,
            ["installCommandLine"] = InstallCommand(project),
            ["uninstallCommandLine"] = UninstallCommand(project),
            ["installExperience"] = new JsonObject
            {
                ["runAsAccount"] = i.InstallExperience,
                ["deviceRestartBehavior"] = i.RestartBehavior,
                ["maxRunTimeInMinutes"] = i.MaxRuntimeMinutes,
            },
            ["allowAvailableUninstall"] = i.AllowAvailableUninstall,
            ["returnCodes"] = new JsonArray(i.ReturnCodes.Select(r => (JsonNode)new JsonObject { ["returnCode"] = r.Code, ["type"] = r.Type }).ToArray()),
            ["requirements"] = RequirementsJson(project.Detection.Requirements),
            ["detectionRules"] = new JsonArray(project.Detection.Rules.Select(r => (JsonNode)RuleJson(r, detectionScriptFileName)).ToArray()),
        };
        if (iconFileName is not null)
        {
            root["iconFile"] = iconFileName;
        }

        if (buildId is not null)
        {
            root["buildId"] = buildId.Value;
            root["packageMac"] = packageMac;
        }

        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static JsonObject RequirementsJson(RequirementSettings r)
    {
        var o = new JsonObject
        {
            ["architecture"] = r.Architecture,
            ["minimumSupportedWindowsRelease"] = r.MinimumWindowsRelease,
        };
        if (r.MinimumFreeDiskSpaceMB is > 0)
        {
            o["minimumFreeDiskSpaceInMB"] = r.MinimumFreeDiskSpaceMB;
        }

        if (r.MinimumMemoryMB is > 0)
        {
            o["minimumMemoryInMB"] = r.MinimumMemoryMB;
        }

        if (r.MinimumProcessors is > 0)
        {
            o["minimumNumberOfProcessors"] = r.MinimumProcessors;
        }

        if (r.MinimumCpuSpeedMHz is > 0)
        {
            o["minimumCpuSpeedInMHz"] = r.MinimumCpuSpeedMHz;
        }

        return o;
    }

    private static JsonObject RuleJson(DetectionRule r, string? scriptFile) => r.Kind switch
    {
        DetectionKind.Msi => new JsonObject
        {
            ["type"] = "msi",
            ["productCode"] = r.ProductCode,
            ["productVersionOperator"] = r.CheckProductVersion ? OperatorName(r.Operator) : "notConfigured",
            ["productVersion"] = r.CheckProductVersion ? r.ProductVersion : null,
        },
        DetectionKind.File => new JsonObject
        {
            ["type"] = "file",
            ["path"] = r.Path,
            ["fileOrFolderName"] = r.Item,
            ["check32BitOn64System"] = r.Check32BitOn64System,
            ["operationType"] = r.FileType switch
            {
                FileDetectionType.Exists => "exists",
                FileDetectionType.DoesNotExist => "doesNotExist",
                FileDetectionType.Version => "version",
                FileDetectionType.Size => "sizeInMB",
                FileDetectionType.DateModified => "modifiedDate",
                _ => "createdDate",
            },
            ["operator"] = r.FileType is FileDetectionType.Exists or FileDetectionType.DoesNotExist ? "notConfigured" : OperatorName(r.Operator),
            ["comparisonValue"] = r.FileType is FileDetectionType.Exists or FileDetectionType.DoesNotExist ? null : r.Value,
        },
        DetectionKind.Registry => new JsonObject
        {
            ["type"] = "registry",
            ["keyPath"] = IntuneRegistryPath(r.Path),
            ["valueName"] = r.Item.Trim(),
            ["check32BitOn64System"] = RegistryTarget.For(r).Is32Bit,
            ["operationType"] = r.RegistryType switch
            {
                RegistryDetectionType.Exists => "exists",
                RegistryDetectionType.DoesNotExist => "doesNotExist",
                RegistryDetectionType.String => "string",
                RegistryDetectionType.Integer => "integer",
                _ => "version",
            },
            ["operator"] = r.RegistryType is RegistryDetectionType.Exists or RegistryDetectionType.DoesNotExist ? "notConfigured" : OperatorName(r.Operator),
            ["comparisonValue"] = r.RegistryType is RegistryDetectionType.Exists or RegistryDetectionType.DoesNotExist ? null : RegistryTarget.MarkerData(r),
        },
        _ => new JsonObject
        {
            ["type"] = "script",
            ["scriptFile"] = scriptFile,
            ["runAs32Bit"] = r.RunAs32Bit,
            ["enforceSignatureCheck"] = r.EnforceSignatureCheck,
        },
    };

    /// <summary>
    /// A script that publishes the package with the IntuneWin32App PowerShell module
    /// (https://github.com/MSEndpointMgr/IntuneWin32App).
    /// </summary>
    public static string PublishScript(PackageProject project, string intunewinFileName, string? detectionScriptFileName, string? iconFileName)
    {
        var i = project.Intune;
        var sb = new StringBuilder();
        void L(string text = "") => sb.Append(text).Append("\r\n");

        var name = DisplayName(project);
        L("#Requires -Modules IntuneWin32App");
        L("<#");
        L(".SYNOPSIS");
        L($"Publishes {Ps.Comment(name)} {Ps.Comment(project.App.Version)} to Microsoft Intune as a Win32 app.");
        L();
        L(".DESCRIPTION");
        L("Creates the Win32 app, uploads the .intunewin package and configures detection rules, requirements and return codes.");
        L("Requires the IntuneWin32App module (Install-Module -Name IntuneWin32App) and an Entra ID app registration with the");
        L("DeviceManagementApps.ReadWrite.All delegated permission.");
        L();
        L(".PARAMETER TenantId");
        L("Tenant ID or primary domain, for example contoso.onmicrosoft.com.");
        L();
        L(".PARAMETER ClientId");
        L("Application (client) ID of the app registration used to sign in.");
        L();
        L(".PARAMETER DeviceCode");
        L("Sign in with a device code instead of an interactive browser window.");
        L();
        L(".EXAMPLE");
        L($".\\Publish-IntuneApp.ps1 -TenantId contoso.onmicrosoft.com -ClientId 00000000-0000-0000-0000-000000000000");
        L("#>");
        L();
        L("[CmdletBinding()]");
        L("param");
        L("(");
        L("    [Parameter(Mandatory = $true)]");
        L("    [System.String]$TenantId,");
        L();
        L("    [Parameter(Mandatory = $true)]");
        L("    [System.String]$ClientId,");
        L();
        L("    [Parameter(Mandatory = $false)]");
        L("    [System.Management.Automation.SwitchParameter]$DeviceCode");
        L(")");
        L();
        L("$ErrorActionPreference = 'Stop'");
        L($"$packagePath = Join-Path -Path $PSScriptRoot -ChildPath {Ps.SingleQuote(intunewinFileName)}");
        L();
        L("if ($DeviceCode)");
        L("{");
        L("    Connect-MSIntuneGraph -TenantID $TenantId -ClientID $ClientId -DeviceCode");
        L("}");
        L("else");
        L("{");
        L("    Connect-MSIntuneGraph -TenantID $TenantId -ClientID $ClientId -Interactive");
        L("}");
        L();
        L("# Detection rules.");
        L("$detectionRules = @(");
        foreach (var rule in project.Detection.Rules)
        {
            L("    " + DetectionRuleCommand(rule, detectionScriptFileName));
        }

        L(")");
        L();
        var r = project.Detection.Requirements;
        // IntuneWin32App 1.5.0 lists Windows releases up to Windows 11 22H2. For a later one, pass a release it
        // accepts and then set the value Intune stores, which the module copies into the app unchanged.
        var moduleAccepts = RequirementSettings.ModuleAccepts(r.MinimumWindowsRelease);
        var req = new List<string>
        {
            $"-Architecture {Ps.SingleQuote(r.Architecture)}",
            $"-MinimumSupportedWindowsRelease {Ps.SingleQuote(moduleAccepts ? r.MinimumWindowsRelease : "W11_22H2")}",
        };
        if (r.MinimumFreeDiskSpaceMB is > 0)
        {
            req.Add($"-MinimumFreeDiskSpaceInMB {r.MinimumFreeDiskSpaceMB}");
        }

        if (r.MinimumMemoryMB is > 0)
        {
            req.Add($"-MinimumMemoryInMB {r.MinimumMemoryMB}");
        }

        if (r.MinimumProcessors is > 0)
        {
            req.Add($"-MinimumNumberOfProcessors {r.MinimumProcessors}");
        }

        if (r.MinimumCpuSpeedMHz is > 0)
        {
            req.Add($"-MinimumCPUSpeedInMHz {r.MinimumCpuSpeedMHz}");
        }

        L("# Requirements.");
        L($"$requirementRule = New-IntuneWin32AppRequirementRule {string.Join(' ', req)}");
        if (!moduleAccepts)
        {
            L($"# IntuneWin32App doesn't list {RequirementSettings.WindowsReleaseTitle(r.MinimumWindowsRelease)} yet, so set the minimum Windows release directly.");
            L($"$requirementRule['minimumSupportedWindowsRelease'] = {Ps.SingleQuote(RequirementSettings.GraphWindowsRelease(r.MinimumWindowsRelease))}");
        }

        L();

        var extraCodes = i.ReturnCodes.Where(c => !ModuleDefaultReturnCodes.ContainsKey(c.Code)).ToList();
        L("$appParams = @{");
        L("    FilePath = $packagePath");
        L($"    DisplayName = {Ps.SingleQuote(name)}");
        L($"    Description = {Ps.SingleQuote(Description(project))}");
        L($"    Publisher = {Ps.SingleQuote(Publisher(project))}");
        if (!string.IsNullOrWhiteSpace(project.App.Version))
        {
            L($"    AppVersion = {Ps.SingleQuote(project.App.Version)}");
        }

        void Optional(string key, string value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                L($"    {key} = {Ps.SingleQuote(value.Trim())}");
            }
        }

        Optional("Developer", i.Developer);
        Optional("Owner", i.Owner);
        Optional("Notes", i.Notes);
        Optional("InformationURL", i.InformationUrl);
        Optional("PrivacyURL", i.PrivacyUrl);
        var categories = Ps.SplitCsvKeepSpaces(i.Categories).ToList();
        if (categories.Count > 0)
        {
            L($"    CategoryName = @({string.Join(", ", categories.Select(Ps.SingleQuote))})");
        }

        var scopeTags = Ps.SplitCsvKeepSpaces(i.ScopeTags).ToList();
        if (scopeTags.Count > 0)
        {
            L($"    ScopeTagName = @({string.Join(", ", scopeTags.Select(Ps.SingleQuote))})");
        }

        if (i.FeaturedInCompanyPortal)
        {
            L("    CompanyPortalFeaturedApp = $true");
        }

        L($"    InstallCommandLine = {Ps.SingleQuote(InstallCommand(project))}");
        L($"    UninstallCommandLine = {Ps.SingleQuote(UninstallCommand(project))}");
        L($"    InstallExperience = {Ps.SingleQuote(i.InstallExperience)}");
        L($"    RestartBehavior = {Ps.SingleQuote(i.RestartBehavior)}");
        L($"    MaximumInstallationTimeInMinutes = {Math.Clamp(i.MaxRuntimeMinutes, 1, 1440).ToString(CultureInfo.InvariantCulture)}");
        if (i.AllowAvailableUninstall)
        {
            L("    AllowAvailableUninstall = $true");
        }

        L("    DetectionRule = $detectionRules");
        L("    RequirementRule = $requirementRule");
        if (extraCodes.Count > 0)
        {
            L("    ReturnCode = @(");
            foreach (var c in extraCodes)
            {
                L($"        New-IntuneWin32AppReturnCode -ReturnCode {c.Code} -Type {Ps.SingleQuote(c.Type)}");
            }

            L("    )");
        }

        if (!string.IsNullOrWhiteSpace(iconFileName))
        {
            L($"    Icon = New-IntuneWin32AppIcon -FilePath (Join-Path -Path $PSScriptRoot -ChildPath {Ps.SingleQuote(iconFileName)})");
        }

        L("}");
        L();
        L("$app = Add-IntuneWin32App @appParams");
        L("Write-Host \"Created '$($app.displayName)' with ID $($app.id).\"");
        return sb.ToString();
    }

    public static string DetectionRuleCommand(DetectionRule r, string? scriptFile)
    {
        var op = Ps.SingleQuote(OperatorName(r.Operator));
        switch (r.Kind)
        {
            case DetectionKind.Msi:
                var msi = $"New-IntuneWin32AppDetectionRuleMSI -ProductCode {Ps.SingleQuote(NormalizeGuid(r.ProductCode))}";
                return r.CheckProductVersion && !string.IsNullOrWhiteSpace(r.ProductVersion)
                    ? $"{msi} -ProductVersionOperator {op} -ProductVersion {Ps.SingleQuote(r.ProductVersion.Trim())}"
                    : msi;
            case DetectionKind.File:
                var bitness = r.Check32BitOn64System ? " -Check32BitOn64System $true" : string.Empty;
                var common = $"-Path {Ps.SingleQuote(r.Path.Trim())} -FileOrFolder {Ps.SingleQuote(r.Item.Trim())}{bitness}";
                return r.FileType switch
                {
                    FileDetectionType.Exists => $"New-IntuneWin32AppDetectionRuleFile -Existence {common} -DetectionType 'exists'",
                    FileDetectionType.DoesNotExist => $"New-IntuneWin32AppDetectionRuleFile -Existence {common} -DetectionType 'doesNotExist'",
                    FileDetectionType.Version => $"New-IntuneWin32AppDetectionRuleFile -Version {common} -Operator {op} -VersionValue {Ps.SingleQuote(r.Value.Trim())}",
                    FileDetectionType.Size => $"New-IntuneWin32AppDetectionRuleFile -Size {common} -Operator {op} -SizeInMBValue {Ps.SingleQuote(r.Value.Trim())}",
                    FileDetectionType.DateModified => $"New-IntuneWin32AppDetectionRuleFile -DateModified {common} -Operator {op} -DateTimeValue ([System.DateTime]{Ps.SingleQuote(r.Value.Trim())})",
                    _ => $"New-IntuneWin32AppDetectionRuleFile -DateCreated {common} -Operator {op} -DateTimeValue ([System.DateTime]{Ps.SingleQuote(r.Value.Trim())})",
                };
            case DetectionKind.Registry:
                var target = RegistryTarget.For(r);
                var key = $"-KeyPath {Ps.SingleQuote(target.Path)}";
                var value = string.IsNullOrWhiteSpace(r.Item) ? string.Empty : $" -ValueName {Ps.SingleQuote(r.Item.Trim())}";
                var bits = target.Is32Bit ? " -Check32BitOn64System $true" : string.Empty;
                return r.RegistryType switch
                {
                    RegistryDetectionType.Exists => $"New-IntuneWin32AppDetectionRuleRegistry -Existence {key}{value}{bits} -DetectionType 'exists'",
                    RegistryDetectionType.DoesNotExist => $"New-IntuneWin32AppDetectionRuleRegistry -Existence {key}{value}{bits} -DetectionType 'doesNotExist'",
                    RegistryDetectionType.String => $"New-IntuneWin32AppDetectionRuleRegistry -StringComparison {key}{value}{bits} -StringComparisonOperator {op} -StringComparisonValue {Ps.SingleQuote(r.Value)}",
                    RegistryDetectionType.Integer => $"New-IntuneWin32AppDetectionRuleRegistry -IntegerComparison {key}{value}{bits} -IntegerComparisonOperator {op} -IntegerComparisonValue {Ps.SingleQuote(r.Value.Trim())}",
                    _ => $"New-IntuneWin32AppDetectionRuleRegistry -VersionComparison {key}{value}{bits} -VersionComparisonOperator {op} -VersionComparisonValue {Ps.SingleQuote(r.Value.Trim())}",
                };
            default:
                var script = $"New-IntuneWin32AppDetectionRuleScript -ScriptFile (Join-Path -Path $PSScriptRoot -ChildPath {Ps.SingleQuote(scriptFile ?? "Detection.ps1")})";
                if (r.RunAs32Bit)
                {
                    script += " -RunAs32Bit $true";
                }

                if (r.EnforceSignatureCheck)
                {
                    script += " -EnforceSignatureCheck $true";
                }

                return script;
        }
    }

    public static string NormalizeGuid(string value) => Guid.TryParse(value.Trim(), out var g) ? g.ToString("B").ToUpperInvariant() : value.Trim();
}
