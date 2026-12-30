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

    /// <summary>The deployment script that <see cref="SetupFile"/> runs.</summary>
    public const string ScriptFile = "Invoke-AppDeployToolkit.ps1";

    /// <summary>The name in Intune of the requirement script that checks the Windows build.</summary>
    public const string WindowsBuildScriptName = "WindowsBuild.ps1";

    /// <summary>
    /// Writes the Windows build number, such as 26200 for Windows 11 25H2, for a requirement rule. It reads CurrentBuild
    /// because the release that an enablement package turns on, such as 25H2, changes it but not the file versions.
    /// </summary>
    public const string WindowsBuildScript = @"(Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -Name CurrentBuild).CurrentBuild";

    /// <summary>The largest Win32 app Intune takes.</summary>
    public const long MaxAppBytes = 30L * 1024 * 1024 * 1024;

    /// <summary>Why Intune won't take a package of this size, or null when it will. The publish script says the same.</summary>
    public static string? SizeProblem(long bytes) => bytes <= MaxAppBytes ? null
        : $"This package is {(Math.Ceiling(bytes / 1024.0 / 1024 / 1024 * 10) / 10).ToString(CultureInfo.InvariantCulture)} GB. Intune takes 30 GB at most, so it can't be published.";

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

    /// <summary>The app's name in Intune, such as "Citrix Workspace". The publisher has a field of its own, so it isn't repeated.</summary>
    public static string DisplayName(PackageProject project) => project.App.DefaultInstallTitle;

    public static string Publisher(PackageProject project) => project.App.Vendor.Trim();

    public static string Description(PackageProject project)
    {
        if (!string.IsNullOrWhiteSpace(project.App.Description))
        {
            return project.App.Description.Trim();
        }

        return project.App.DisplayTitle;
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

        return root.ToJsonString(IndentedJson);
    }

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    private static JsonObject RequirementsJson(RequirementSettings r)
    {
        var o = new JsonObject
        {
            ["architecture"] = r.Architecture,
            ["minimumSupportedWindowsRelease"] = RequirementSettings.IntuneWindowsRelease,
            ["minimumWindowsBuild"] = RequirementSettings.MinimumWindowsBuild,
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
    /// A script that publishes the package as a Win32 app through Microsoft Graph. The administrator who runs it signs in
    /// through the Windows sign-in window, so it needs no app registration or tenant ID.
    /// </summary>
    public static string PublishScript(PackageProject project, string intunewinFileName, string? detectionScriptFileName, string? iconFileName, Guid? buildId = null)
    {
        var i = project.Intune;
        var sb = new StringBuilder();
        void L(string text = "") => sb.Append(text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Replace("\n", "\r\n")).Append("\r\n");
        void Raw(string block)
        {
            foreach (var line in block.Replace("\r\n", "\n").Split('\n'))
            {
                L(line);
            }
        }

        var categories = Ps.SplitCsvKeepSpaces(i.Categories).ToList();
        var scopeTags = Ps.SplitCsvKeepSpaces(i.ScopeTags).ToList();
        string[] permissions = scopeTags.Count > 0 ? [AppPermission, ScopeTagPermission] : [AppPermission];
        var readsFiles = iconFileName is not null || project.Detection.Rules.Any(r => r.IsScriptBased);

        var name = DisplayName(project);
        L(GraphSignIn.Requires);
        L("<#");
        L(".SYNOPSIS");
        L($"Publishes {Ps.Comment(name)} {Ps.Comment(project.App.Version)} to Microsoft Intune as a Win32 app.");
        L();
        L(".DESCRIPTION");
        L("Creates the Win32 app, uploads the .intunewin package and sets its detection rules, requirements and return codes.");
        L("With -SupersedeAppId it updates or replaces an earlier version of the app. Intune applies that only on devices this");
        L("version is assigned to. It isn't assigned to anyone unless -CopyAssignments gives it the earlier version's");
        L("assignments: otherwise assign it in the Intune admin center under Apps > Windows.");
        foreach (var line in GraphSignIn.Help(permissions))
        {
            L(line);
        }

        L();
        L(".PARAMETER SupersedeAppId");
        L("The Intune app ID of the earlier version this one supersedes. Packwright passes the last app it published from");
        L("this project. Separate several IDs with commas: only the one in the tenant you sign in to is used.");
        L();
        L(".PARAMETER UninstallPreviousVersion");
        L("Intune uninstalls the earlier version before installing this one, instead of letting this installer update it.");
        L();
        L(".PARAMETER CopyAssignments");
        L("Gives this version the earlier version's assignments. Available assignments also update copies people installed");
        L("from Company Portal.");
        L();
        L(".PARAMETER ResultPath");
        L($"Where to write what was published, for Packwright. By default {IntunePublisherResultName} next to this script.");
        L();
        L(".EXAMPLE");
        L(".\\Publish-IntuneApp.ps1");
        L();
        L(".EXAMPLE");
        L(".\\Publish-IntuneApp.ps1 -SupersedeAppId '00000000-0000-0000-0000-000000000000' -CopyAssignments");
        L("#>");
        L();
        L("[CmdletBinding()]");
        L("param (");
        L("    [System.String]$SupersedeAppId,");
        L("    [switch]$UninstallPreviousVersion,");
        L("    [switch]$CopyAssignments,");
        L($"    {Packaging.IntunePublisher.ResultPathParameter}(Join-Path -Path $PSScriptRoot -ChildPath '{IntunePublisherResultName}')");
        L(")");
        L();
        L("$ErrorActionPreference = 'Stop'");
        L("$graph = 'https://graph.microsoft.com/beta'");
        L($"$packageFile = {Ps.SingleQuote(intunewinFileName)}");
        L();
        L("# What was published, for Packwright.");
        L("$warnings = [System.Collections.Generic.List[System.String]]::new()");
        L("$result = [ordered]@{");
        L($"    buildId = {(buildId is { } id ? Ps.SingleQuote(id.ToString()) : "$null")}");
        L("    tenantId = $null");
        L("    appId = $null");
        L($"    displayName = {Ps.SingleQuote(name)}");
        L($"    version = {Ps.SingleQuote(project.App.Version.Trim())}");
        L("    published = $null");
        L("    supersededAppId = $null");
        L("    supersededDisplayName = $null");
        L("    supersededVersion = $null");
        L("    supersedenceType = $null");
        L("    assignmentsCopied = 0");
        L("    warnings = $warnings");
        L("    error = $null");
        L("}");
        Raw("""

            function Invoke-Graph([System.String]$Method, [System.String]$Path, $Body)
            {
                $request = @{ Method = $Method; Uri = "$graph/$Path" }
                if ($null -ne $Body)
                {
                    $request.Body = ConvertTo-Json -InputObject $Body -Depth 10 -Compress
                    $request.ContentType = 'application/json; charset=utf-8'
                }

                Invoke-MgGraphRequest @request
            }

            function Get-GraphList([System.String]$Path)
            {
                $page = Invoke-Graph -Method GET -Path $Path
                if ($null -ne $page) { $page.value }
                while ($null -ne $page)
                {
                    $nextLink = if ($page -is [System.Collections.IDictionary]) { $page['@odata.nextLink'] } elseif ($page.PSObject.Properties['@odata.nextLink']) { $page.'@odata.nextLink' } else { $null }
                    if (!$nextLink) { break }
                    $page = Invoke-MgGraphRequest -Method GET -Uri $nextLink
                    if ($null -ne $page) { $page.value }
                }
            }
            """);

        if (readsFiles)
        {
            Raw("""

                function Get-FileContent([System.String]$FileName)
                {
                    [System.Convert]::ToBase64String([System.IO.File]::ReadAllBytes((Join-Path -Path $PSScriptRoot -ChildPath $FileName)))
                }
                """);
        }

        L();
        Raw(PublishResultScript.Functions);
        Raw("""

            # A copy of an assignment of the earlier version. Available assignments can update copies people installed
            # from Company Portal.
            function ConvertTo-AssignmentCopy($Assignment, [switch]$AutoUpdate)
            {
                $copy = [ordered]@{
                    '@odata.type' = '#microsoft.graph.mobileAppAssignment'
                    intent = $Assignment.intent
                    target = $Assignment.target
                }

                # Copy the settings, so turning on auto-update leaves the earlier version's unchanged.
                $settings = $null
                if ($Assignment.settings -is [System.Collections.IDictionary])
                {
                    $settings = @{}
                    foreach ($key in $Assignment.settings.Keys)
                    {
                        $settings[$key] = $Assignment.settings[$key]
                    }
                }
                elseif ($Assignment.settings)
                {
                    $settings = @{}
                    foreach ($prop in $Assignment.settings.PSObject.Properties)
                    {
                        $settings[$prop.Name] = $prop.Value
                    }
                }

                if ($AutoUpdate -and $Assignment.intent -eq 'available' -and $Assignment.target.'@odata.type' -ne '#microsoft.graph.exclusionGroupAssignmentTarget')
                {
                    if (!$settings)
                    {
                        $settings = @{ '@odata.type' = '#microsoft.graph.win32LobAppAssignmentSettings' }
                    }
                    elseif (!$settings.ContainsKey('@odata.type'))
                    {
                        $settings['@odata.type'] = '#microsoft.graph.win32LobAppAssignmentSettings'
                    }

                    $settings['autoUpdateSettings'] = @{ '@odata.type' = '#microsoft.graph.win32LobAppAutoUpdateSettings'; autoUpdateSupersededAppsState = 'enabled' }
                }

                if ($settings)
                {
                    $copy.settings = $settings
                }

                $copy
            }

            # Waits until Intune has finished a step of the upload, such as azureStorageUriRequest or commitFile.
            function Wait-Upload([System.String]$Path, [System.String]$Stage)
            {
                $timer = [System.Diagnostics.Stopwatch]::StartNew()
                while ($timer.Elapsed.TotalMinutes -lt 30)
                {
                    $file = Invoke-Graph -Method GET -Path $Path
                    if ($file.uploadState -eq "$($Stage)Success")
                    {
                        return $file
                    }

                    if ($file.uploadState -in "$($Stage)Failed", "$($Stage)TimedOut")
                    {
                        throw "Intune stopped the upload: $($file.uploadState)."
                    }

                    Start-Sleep -Seconds 2
                }

                throw "Intune didn't finish $Stage within 30 minutes."
            }

            # Sends part of the package to the storage Intune provides, trying again after a network error.
            function Send-Blob([System.String]$Uri, [System.Byte[]]$Body, [System.Collections.Hashtable]$Headers = @{})
            {
                # Windows PowerShell 5.1 defaults to TLS 1.0 unless TLS 1.2 is enabled explicitly.
                [System.Net.ServicePointManager]::SecurityProtocol = [System.Net.ServicePointManager]::SecurityProtocol -bor [System.Net.SecurityProtocolType]::Tls12
                # The progress bar of Invoke-WebRequest slows uploads down in Windows PowerShell.
                $ProgressPreference = 'SilentlyContinue'
                for ($attempt = 1; ; $attempt++)
                {
                    try
                    {
                        $null = Invoke-WebRequest -Uri $Uri -Method Put -Headers $Headers -Body $Body -ContentType 'application/octet-stream' -UseBasicParsing
                        return
                    }
                    catch
                    {
                        if ($attempt -ge 4)
                        {
                            throw
                        }

                        Start-Sleep -Seconds (10 * $attempt)
                    }
                }
            }

            """);
        foreach (var line in GraphSignIn.Connect(permissions))
        {
            L(line);
        }

        L("$mgContext = Get-MgContext");
        L("if (!$mgContext -or !$mgContext.TenantId) { throw 'Not signed in to Microsoft Graph.' }");
        L("$result.tenantId = [System.String]$mgContext.TenantId");

        if (scopeTags.Count > 0)
        {
            L();
            L("# Scope tags, found by name.");
            L("$scopeTags = @(Get-GraphList -Path 'deviceManagement/roleScopeTags')");
            L($"$scopeTagIds = @(foreach ($name in @({string.Join(", ", scopeTags.Select(Ps.SingleQuote))}))");
            Raw("""
                {
                    $tag = $scopeTags | Where-Object { $_.displayName -eq $name } | Select-Object -First 1
                    if (!$tag)
                    {
                        throw "Intune has no scope tag named '$name'."
                    }

                    $tag.id
                })
                """);
        }

        if (categories.Count > 0)
        {
            L();
            L("# Categories, found by name.");
            L("$categories = @(Get-GraphList -Path 'deviceAppManagement/mobileAppCategories')");
            L($"$categoryIds = @(foreach ($name in @({string.Join(", ", categories.Select(Ps.SingleQuote))}))");
            Raw("""
                {
                    $category = $categories | Where-Object { $_.displayName -eq $name } | Select-Object -First 1
                    if ($category)
                    {
                        $category.id
                    }
                    else
                    {
                        Add-PublishWarning "Intune has no app category named '$name', so the app won't have it."
                    }
                })
                """);
        }

        var build = RequirementSettings.MinimumWindowsBuild.ToString(CultureInfo.InvariantCulture);
        L();
        L($"# Intune takes Windows 11 23H2 at most as the minimum Windows release, so a requirement script checks for");
        L($"# {RequirementSettings.MinimumWindows} (build {build}) or later.");
        L($"$windowsBuildScript = {Ps.SingleQuote(WindowsBuildScript)}");

        L();
        L("$app = [ordered]@{");
        L("    '@odata.type' = '#microsoft.graph.win32LobApp'");
        L($"    displayName = {Ps.SingleQuote(name)}");
        L($"    description = {Ps.SingleQuote(Description(project))}");
        L($"    publisher = {Ps.SingleQuote(Publisher(project))}");
        L($"    displayVersion = {Ps.SingleQuote(project.App.Version.Trim())}");
        L($"    developer = {Ps.SingleQuote(i.Developer.Trim())}");
        L($"    owner = {Ps.SingleQuote(i.Owner.Trim())}");
        L($"    notes = {Ps.SingleQuote(i.Notes.Trim())}");
        L($"    informationUrl = {OptionalString(i.InformationUrl)}");
        L($"    privacyInformationUrl = {OptionalString(i.PrivacyUrl)}");
        L($"    isFeatured = {Bool(i.FeaturedInCompanyPortal)}");
        if (scopeTags.Count > 0)
        {
            L("    roleScopeTagIds = $scopeTagIds");
        }

        if (iconFileName is not null)
        {
            L($"    largeIcon = @{{ type = {Ps.SingleQuote(IconType(iconFileName))}; value = Get-FileContent {Ps.SingleQuote(iconFileName)} }}");
        }

        L("    fileName = $packageFile");
        L($"    setupFilePath = {Ps.SingleQuote(SetupFile)}");
        L($"    installCommandLine = {Ps.SingleQuote(InstallCommand(project))}");
        L($"    uninstallCommandLine = {Ps.SingleQuote(UninstallCommand(project))}");
        L("    installExperience = [ordered]@{");
        L($"        runAsAccount = {Ps.SingleQuote(i.InstallExperience)}");
        L($"        deviceRestartBehavior = {Ps.SingleQuote(i.RestartBehavior)}");
        L($"        maxRunTimeInMinutes = {Math.Clamp(i.MaxRuntimeMinutes, 1, 1440).ToString(CultureInfo.InvariantCulture)}");
        L("    }");
        L($"    allowAvailableUninstall = {Bool(i.AllowAvailableUninstall)}");

        var r = project.Detection.Requirements;
        L($"    allowedArchitectures = {Ps.SingleQuote(r.Architecture)}");
        L("    applicableArchitectures = 'none'");
        L($"    minimumSupportedWindowsRelease = {Ps.SingleQuote(RequirementSettings.IntuneWindowsRelease)}");
        L("    requirementRules = @(");
        L("        [ordered]@{");
        L("            '@odata.type' = '#microsoft.graph.win32LobAppPowerShellScriptRequirement'");
        L($"            displayName = {Ps.SingleQuote(WindowsBuildScriptName)}");
        L("            scriptContent = [System.Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($windowsBuildScript))");
        L("            enforceSignatureCheck = $false");
        L("            runAs32Bit = $false");
        L("            runAsAccount = 'system'");
        L("            detectionType = 'integer'");
        L("            operator = 'greaterThanOrEqual'");
        L($"            detectionValue = '{build}'");
        L("        }");
        L("    )");

        void Minimum(string key, int? value)
        {
            if (value is > 0)
            {
                L($"    {key} = {value.Value.ToString(CultureInfo.InvariantCulture)}");
            }
        }

        Minimum("minimumFreeDiskSpaceInMB", r.MinimumFreeDiskSpaceMB);
        Minimum("minimumMemoryInMB", r.MinimumMemoryMB);
        Minimum("minimumNumberOfProcessors", r.MinimumProcessors);
        Minimum("minimumCpuSpeedInMHz", r.MinimumCpuSpeedMHz);

        L("    detectionRules = @(");
        foreach (var rule in project.Detection.Rules)
        {
            L("        [ordered]@{");
            foreach (var (key, value) in DetectionRuleFields(rule, detectionScriptFileName))
            {
                L($"            {key} = {value}");
            }

            L("        }");
        }

        L("    )");
        L("    returnCodes = @(");
        foreach (var c in i.ReturnCodes)
        {
            L($"        @{{ returnCode = {c.Code.ToString(CultureInfo.InvariantCulture)}; type = {Ps.SingleQuote(c.Type)} }}");
        }

        L("    )");
        L("}");
        Raw("""

            Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
            $archive = [System.IO.Compression.ZipFile]::OpenRead((Join-Path -Path $PSScriptRoot -ChildPath $packageFile))
            $created = $null
            try
            {
                $metadataEntry = $archive.GetEntry('IntuneWinPackage/Metadata/Detection.xml')
                $content = $archive.GetEntry('IntuneWinPackage/Contents/IntunePackage.intunewin')
                if (!$metadataEntry -or !$content)
                {
                    throw "$packageFile isn't an .intunewin package."
                }
                if ($content.Length -gt 30GB)
                {
                    throw "This package is $([System.Math]::Ceiling($content.Length / 1GB * 10) / 10) GB. Intune takes 30 GB at most, so it can't be published."
                }

                $reader = [System.IO.StreamReader]::new($metadataEntry.Open())
                try
                {
                    $metadata = ([xml]$reader.ReadToEnd()).ApplicationInfo
                }
                finally
                {
                    $reader.Dispose()
                }

                $created = Invoke-Graph -Method POST -Path 'deviceAppManagement/mobileApps' -Body $app
                $appPath = "deviceAppManagement/mobileApps/$($created.id)"
            """);
        if (categories.Count > 0)
        {
            Raw("""
                    foreach ($id in $categoryIds)
                    {
                        $null = Invoke-Graph -Method POST -Path "$appPath/categories/`$ref" -Body @{ '@odata.id' = "$graph/deviceAppManagement/mobileAppCategories/$id" }
                    }
                """);
        }

        Raw("""

                # Upload the encrypted package in blocks to the storage Intune provides.
                $versionsPath = "$appPath/microsoft.graph.win32LobApp/contentVersions"
                $version = Invoke-Graph -Method POST -Path $versionsPath -Body @{}
                $filesPath = "$versionsPath/$($version.id)/files"
                $file = Invoke-Graph -Method POST -Path $filesPath -Body ([ordered]@{
                    '@odata.type' = '#microsoft.graph.mobileAppContentFile'
                    name = $packageFile
                    size = [System.Int64]$metadata.UnencryptedContentSize
                    sizeEncrypted = $content.Length
                    manifest = $null
                    isDependency = $false
                })
                $filePath = "$filesPath/$($file.id)"
                $storageUri = (Wait-Upload -Path $filePath -Stage 'azureStorageUriRequest').azureStorageUri

                $blockSize = 6MB
                $blockCount = [System.Math]::Ceiling($content.Length / $blockSize)
                $buffer = New-Object -TypeName System.Byte[] -ArgumentList $blockSize
                $blockIds = [System.Collections.Generic.List[System.String]]::new()
                $renewal = [System.Diagnostics.Stopwatch]::StartNew()
                $stream = $content.Open()
                try
                {
                    for ($block = 0; $block -lt $blockCount; $block++)
                    {
                        # The storage address expires, so ask for a new one every 7 minutes.
                        if ($renewal.Elapsed.TotalMinutes -ge 7)
                        {
                            $null = Invoke-Graph -Method POST -Path "$filePath/renewUpload" -Body @{}
                            $storageUri = (Wait-Upload -Path $filePath -Stage 'azureStorageUriRenewal').azureStorageUri
                            $renewal.Restart()
                        }

                        $read = 0
                        while ($read -lt $blockSize)
                        {
                            $count = $stream.Read($buffer, $read, $blockSize - $read)
                            if ($count -eq 0)
                            {
                                break
                            }

                            $read += $count
                        }

                        $body = $buffer
                        if ($read -lt $blockSize)
                        {
                            $body = New-Object -TypeName System.Byte[] -ArgumentList $read
                            [System.Array]::Copy($buffer, $body, $read)
                        }

                        $blockId = [System.Convert]::ToBase64String([System.Text.Encoding]::ASCII.GetBytes($block.ToString('000000')))
                        Write-Progress -Activity "Uploading $packageFile" -Status "Block $($block + 1) of $blockCount" -PercentComplete (100 * $block / $blockCount)
                        Send-Blob -Uri "$storageUri&comp=block&blockid=$([System.Uri]::EscapeDataString($blockId))" -Body $body -Headers @{ 'x-ms-blob-type' = 'BlockBlob' }
                        $blockIds.Add($blockId)
                    }
                }
                finally
                {
                    $stream.Dispose()
                    Write-Progress -Activity "Uploading $packageFile" -Completed
                }

                if ($renewal.Elapsed.TotalMinutes -ge 7)
                {
                    $null = Invoke-Graph -Method POST -Path "$filePath/renewUpload" -Body @{}
                    $storageUri = (Wait-Upload -Path $filePath -Stage 'azureStorageUriRenewal').azureStorageUri
                    $renewal.Restart()
                }

                $blockList = '<?xml version="1.0" encoding="utf-8"?><BlockList>' + (-join ($blockIds | ForEach-Object { "<Latest>$_</Latest>" })) + '</BlockList>'
                Send-Blob -Uri "$storageUri&comp=blocklist" -Body ([System.Text.Encoding]::UTF8.GetBytes($blockList))

                # Intune decrypts the package with the keys in Detection.xml.
                $encryption = $metadata.EncryptionInfo
                $null = Invoke-Graph -Method POST -Path "$filePath/commit" -Body @{
                    fileEncryptionInfo = [ordered]@{
                        encryptionKey = $encryption.EncryptionKey
                        macKey = $encryption.MacKey
                        initializationVector = $encryption.InitializationVector
                        mac = $encryption.Mac
                        profileIdentifier = 'ProfileVersion1'
                        fileDigest = $encryption.FileDigest
                        fileDigestAlgorithm = 'SHA256'
                    }
                }
                $null = Wait-Upload -Path $filePath -Stage 'commitFile'
                $null = Invoke-Graph -Method PATCH -Path $appPath -Body @{ '@odata.type' = '#microsoft.graph.win32LobApp'; committedContentVersion = $version.id }
            }
            catch
            {
                $failure = $_
                if ($created)
                {
                    Write-Warning "Publishing stopped, so the unfinished app is being removed from Intune."
                    try
                    {
                        $null = Invoke-Graph -Method DELETE -Path "deviceAppManagement/mobileApps/$($created.id)"
                    }
                    catch
                    {
                        Write-Warning "Delete '$($created.displayName)' in the Intune admin center: $($_.Exception.Message)"
                    }
                }

                throw $failure
            }
            finally
            {
                $archive.Dispose()
            }

            $result.appId = $created.id

            # Link this version to the earlier one. Intune then updates or replaces it on devices this version is assigned to.
            $previous = $null
            $supersedenceLookupFailed = $false
            $supersedenceCandidates = @($SupersedeAppId -split '[,;\s]+' | Where-Object { $_ -match '^[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}$' })
            foreach ($candidate in $supersedenceCandidates)
            {
                try
                {
                    $found = Invoke-Graph -Method GET -Path "deviceAppManagement/mobileApps/$candidate"
                }
                catch
                {
                    if (Test-GraphNotFoundError $_)
                    {
                        # Not in this tenant, or deleted.
                        continue
                    }

                    $supersedenceLookupFailed = $true
                    Add-PublishWarning "Couldn't check the earlier version '$candidate': $(Format-PublishError $_)"
                    break
                }

                if ($found.'@odata.type' -eq '#microsoft.graph.win32LobApp')
                {
                    $previous = $found
                    break
                }
            }

            if ($SupersedeAppId -and !$previous -and !$supersedenceLookupFailed)
            {
                Add-PublishWarning "The earlier version isn't in this tenant any more, so this version doesn't supersede it."
            }

            if ($previous)
            {
                $type = if ($UninstallPreviousVersion) { 'replace' } else { 'update' }
                try
                {
                    $null = Invoke-Graph -Method POST -Path "$appPath/updateRelationships" -Body @{
                        relationships = @(
                            [ordered]@{
                                '@odata.type' = '#microsoft.graph.mobileAppSupersedence'
                                targetId = $previous.id
                                supersedenceType = $type
                            }
                        )
                    }
                    $result.supersededAppId = $previous.id
                    $result.supersededDisplayName = $previous.displayName
                    $result.supersededVersion = $previous.displayVersion
                    $result.supersedenceType = $type
                    if ($type -eq 'replace')
                    {
                        Write-Host "It replaces '$($previous.displayName)' $($previous.displayVersion): Intune uninstalls that first."
                    }
                    else
                    {
                        Write-Host "It updates '$($previous.displayName)' $($previous.displayVersion)."
                    }
                }
                catch
                {
                    # Intune links 11 apps at most: this version, the earlier one and 9 more. In Microsoft Graph,
                    # supersedingAppCount is how many apps an app supersedes, and supersededAppCount how many supersede it.
                    $linked = [int]$previous.supersedingAppCount + [int]$previous.supersededAppCount
                    if ($linked -ge 9)
                    {
                        Add-PublishWarning "Couldn't link it to '$($previous.displayName)', which is already linked to $linked other versions. Intune links 11 apps at most. In the Intune admin center, delete the oldest versions or remove them under Supersedence. Then open this version's properties, add '$($previous.displayName)' $($previous.displayVersion) under Supersedence and assign it. Intune's answer: $(Format-PublishError $_)"
                    }
                    else
                    {
                        Add-PublishWarning "Couldn't link it to '$($previous.displayName)': $(Format-PublishError $_)"
                    }
                    $previous = $null
                }
            }

            if ($previous -and $CopyAssignments)
            {
                try
                {
                    $assignments = @(Get-GraphList -Path "deviceAppManagement/mobileApps/$($previous.id)/assignments" | Where-Object { $_ })
                    if ($assignments.Count -eq 0)
                    {
                        Add-PublishWarning "'$($previous.displayName)' has no assignments to copy."
                    }
                    else
                    {
                        try
                        {
                            $null = Invoke-Graph -Method POST -Path "$appPath/assign" -Body @{ mobileAppAssignments = @($assignments | ForEach-Object { ConvertTo-AssignmentCopy -Assignment $_ -AutoUpdate }) }
                        }
                        catch
                        {
                            # Copy them unchanged if Intune doesn't take auto-update on one of them.
                            $null = Invoke-Graph -Method POST -Path "$appPath/assign" -Body @{ mobileAppAssignments = @($assignments | ForEach-Object { ConvertTo-AssignmentCopy -Assignment $_ }) }
                            Add-PublishWarning "Copied the assignments without updating copies people installed from Company Portal: $(Format-PublishError $_)"
                        }

                        $result.assignmentsCopied = $assignments.Count
                    }
                }
                catch
                {
                    Add-PublishWarning "Couldn't copy the assignments of '$($previous.displayName)': $(Format-PublishError $_)"
                }
            }

            Write-PublishResult
            if ($result.assignmentsCopied -gt 0)
            {
                Write-Host "Created '$($created.displayName)' with ID $($created.id) and $($result.assignmentsCopied) assignment(s) of the earlier version."
            }
            else
            {
                Write-Host "Created '$($created.displayName)' with ID $($created.id). Assign it under Apps > Windows."
            }
            """);
        return sb.ToString();
    }

    private const string IntunePublisherResultName = Packaging.IntunePublisher.ResultName;

    /// <summary>The delegated Microsoft Graph permission Publish-IntuneApp.ps1 asks for.</summary>
    public const string AppPermission = "DeviceManagementApps.ReadWrite.All";

    /// <summary>The permission Publish-IntuneApp.ps1 also asks for to find scope tags by name.</summary>
    public const string ScopeTagPermission = "DeviceManagementRBAC.Read.All";

    private static string Bool(bool value) => value ? "$true" : "$false";

    private static string OptionalString(string value) => string.IsNullOrWhiteSpace(value) ? "$null" : Ps.SingleQuote(value.Trim());

    private static string IconType(string fileName) => AppIcon.MimeType(fileName);

    /// <summary>The properties of a detection rule as Microsoft Graph takes them, as PowerShell values.</summary>
    public static IEnumerable<(string Key, string Value)> DetectionRuleFields(DetectionRule r, string? scriptFile)
    {
        var op = Ps.SingleQuote(OperatorName(r.Operator));
        switch (r.Kind)
        {
            case DetectionKind.Msi:
                var version = r.CheckProductVersion && !string.IsNullOrWhiteSpace(r.ProductVersion);
                yield return ("'@odata.type'", "'#microsoft.graph.win32LobAppProductCodeDetection'");
                yield return ("productCode", Ps.SingleQuote(NormalizeGuid(r.ProductCode)));
                yield return ("productVersionOperator", version ? op : "'notConfigured'");
                yield return ("productVersion", version ? Ps.SingleQuote(r.ProductVersion.Trim()) : "$null");
                break;
            case DetectionKind.File:
                var existence = r.FileType is FileDetectionType.Exists or FileDetectionType.DoesNotExist;
                yield return ("'@odata.type'", "'#microsoft.graph.win32LobAppFileSystemDetection'");
                yield return ("path", Ps.SingleQuote(r.Path.Trim()));
                yield return ("fileOrFolderName", Ps.SingleQuote(r.Item.Trim()));
                yield return ("check32BitOn64System", Bool(r.Check32BitOn64System));
                yield return ("detectionType", Ps.SingleQuote(r.FileType switch
                {
                    FileDetectionType.Exists => "exists",
                    FileDetectionType.DoesNotExist => "doesNotExist",
                    FileDetectionType.Version => "version",
                    FileDetectionType.Size => "sizeInMB",
                    FileDetectionType.DateModified => "modifiedDate",
                    _ => "createdDate",
                }));
                yield return ("operator", existence ? "'notConfigured'" : op);
                yield return ("detectionValue", existence ? "$null" : Ps.SingleQuote(r.FileType is FileDetectionType.DateModified or FileDetectionType.DateCreated
                    ? GraphDate(r.Value)
                    : r.Value.Trim()));
                break;
            case DetectionKind.Registry:
                var target = RegistryTarget.For(r);
                var exists = r.RegistryType is RegistryDetectionType.Exists or RegistryDetectionType.DoesNotExist;
                yield return ("'@odata.type'", "'#microsoft.graph.win32LobAppRegistryDetection'");
                yield return ("keyPath", Ps.SingleQuote(target.Path));
                yield return ("valueName", Ps.SingleQuote(r.Item.Trim()));
                yield return ("check32BitOn64System", Bool(target.Is32Bit));
                yield return ("detectionType", Ps.SingleQuote(r.RegistryType switch
                {
                    RegistryDetectionType.Exists => "exists",
                    RegistryDetectionType.DoesNotExist => "doesNotExist",
                    RegistryDetectionType.String => "string",
                    RegistryDetectionType.Integer => "integer",
                    _ => "version",
                }));
                yield return ("operator", exists ? "'notConfigured'" : op);
                yield return ("detectionValue", exists ? "$null" : Ps.SingleQuote(RegistryTarget.MarkerData(r)));
                break;
            default:
                yield return ("'@odata.type'", "'#microsoft.graph.win32LobAppPowerShellScriptDetection'");
                yield return ("enforceSignatureCheck", Bool(r.EnforceSignatureCheck));
                yield return ("runAs32Bit", Bool(r.RunAs32Bit));
                yield return ("scriptContent", $"Get-FileContent {Ps.SingleQuote(scriptFile ?? "Detection.ps1")}");
                break;
        }
    }

    /// <summary>A file date as Intune stores it, such as 2026-01-31T00:00:00.000Z for 2026-01-31.</summary>
    private static string GraphDate(string value) =>
        DateTime.TryParse(value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)
            ? date.ToString("yyyy-MM-dd'T'HH:mm:ss'.000Z'", CultureInfo.InvariantCulture)
            : value.Trim();

    public static string NormalizeGuid(string value) => Guid.TryParse(value.Trim(), out var g) ? g.ToString("B").ToUpperInvariant() : value.Trim();
}
