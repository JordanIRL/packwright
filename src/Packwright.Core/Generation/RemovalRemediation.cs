using System.Globalization;
using System.Text;
using Packwright.Core.Models;
using Packwright.Core.Packaging;

namespace Packwright.Core.Generation;

/// <summary>
/// An Intune remediation that finds copies of the app on a PC and removes them: Detect.ps1 exits with 1 when it finds
/// one, so Intune runs Remediate.ps1. Both run as System in 64-bit PowerShell, outside the toolkit.
/// </summary>
public static class RemovalRemediation
{
    public const string FolderName = "Remediation";
    public const string DetectionFile = "Detect.ps1";
    public const string RemediationFile = "Remediate.ps1";
    public const string PublishFile = "Publish-Remediation.ps1";
    public const string ReadmeFile = "README.txt";

    /// <summary>How long one uninstaller may run before the remediation stops it.</summary>
    public const int UninstallMinutes = 15;

    /// <summary>Exit codes that mean the app is gone or going: success, restart needed, or already not installed.</summary>
    private const string DoneCodes = "0, 1605, 1614, 1641, 3010";

    /// <summary>Writes the four files to <paramref name="folder"/>.</summary>
    public static void WriteTo(string folder, PackageProject project, RemovalPlan plan)
    {
        Directory.CreateDirectory(folder);
        var noBom = new UTF8Encoding(false);
        File.WriteAllText(Path.Combine(folder, DetectionFile), DetectionScript(project, plan), noBom);
        File.WriteAllText(Path.Combine(folder, RemediationFile), RemediationScript(project, plan), noBom);
        File.WriteAllText(Path.Combine(folder, PublishFile), PublishScript(project, plan), noBom);
        File.WriteAllText(Path.Combine(folder, ReadmeFile), Readme(project, plan), noBom);
    }

    // ------------------------------------------------------------------ detection

    public static string DetectionScript(PackageProject project, RemovalPlan plan)
    {
        var s = new ScriptWriter();
        s.Line("<#");
        s.Line(".SYNOPSIS");
        s.Line(plan.Scope == RemovalScope.Everywhere
            ? $"Finds all matching versions of {Ascii(plan.AppName)} in user profiles and on the whole PC."
            : $"Finds all matching versions of {Ascii(plan.AppName)} in user profiles only.");
        s.Line();
        s.Line(".DESCRIPTION");
        s.Line("The detection script of an Intune remediation. It exits with 1 when it finds a copy, so Intune runs");
        s.Line($"{RemovalRemediation.RemediationFile}, and with 0 when there's none.");
        if (plan.Scope == RemovalScope.InstalledByUsers)
        {
            s.Line("Copies installed for the whole PC don't count.");
        }

        s.Line();
        s.Line("Run it as System in 64-bit PowerShell: in Intune, turn off \"Run this script using the logged-on credentials\"");
        s.Line("and turn on \"Run script in 64-bit PowerShell\".");
        s.Line();
        s.Line($"Built from {Ascii(Built(project))}. The package version does not limit detection.");
        s.Line("#>");
        s.Line();
        Settings(s, plan, remediation: false);
        s.Raw(Preamble);
        s.Raw(FindFunctions);
        s.Raw("""
            $hives = @(Get-UserHive)
            $copies = @(Get-InstalledCopy -Hives $hives)
            Dismount-UserHive -Hives $hives

            if ($copies.Count -eq 0)
            {
                Write-Output "No copies of $appName found."
                exit 0
            }

            $found = ($copies | ForEach-Object { '{0} ({1})' -f (Get-CopyName $_), $(if ($_.Hive) { 'installed by a user' } else { 'installed for the PC' }) }) -join '; '
            $message = "Found $($copies.Count) $(if ($copies.Count -eq 1) { 'copy' } else { 'copies' }): $found"
            if ($message.Length -gt 2000) { $message = $message.Substring(0, 1997) + '...' }
            Write-Output $message
            exit 1

            """);
        return s.ToString();
    }

    // ------------------------------------------------------------------ remediation

    public static string RemediationScript(PackageProject project, RemovalPlan plan)
    {
        var s = new ScriptWriter();
        s.Line("<#");
        s.Line(".SYNOPSIS");
        s.Line(plan.Scope == RemovalScope.Everywhere
            ? $"Removes all matching versions of {Ascii(plan.AppName)}, including copies installed by Intune."
            : $"Removes all matching versions of {Ascii(plan.AppName)} from user profiles only.");
        s.Line();
        s.Line(".DESCRIPTION");
        s.Line("The remediation script of an Intune remediation. It closes the app, runs its uninstall silently with the switches");
        s.Line("the package uses, and then deletes what the uninstall leaves behind.");
        if (plan.Scope == RemovalScope.InstalledByUsers)
        {
            s.Line("For a copy in someone's profile it also deletes the app's folder, shortcuts and startup entry if the uninstall");
            s.Line("left them. Copies installed for the whole PC stay.");
        }

        s.Line($"It writes what it did to {LogName(plan)} in the Intune Management Extension's log folder.");
        s.Line();
        s.Line("Run it as System in 64-bit PowerShell.");
        s.Line();
        s.Line($"Built from {Ascii(Built(project))}. The package version does not limit removal.");
        s.Line("#>");
        s.Line();
        Settings(s, plan, remediation: true);
        s.Raw(Preamble);
        s.Raw(FindFunctions);
        s.Line($"$logFile = Join-Path -Path $env:ProgramData -ChildPath {Ps.SingleQuote("Microsoft\\IntuneManagementExtension\\Logs\\" + LogName(plan))}");
        s.Raw(RemoveFunctions);
        PathVariables(s, plan);
        ProfileCleanup(s, plan);
        if (plan.Scope == RemovalScope.Everywhere)
        {
            MachineCleanup(s, plan);
        }

        s.Raw("""
            Write-Log "Looking for $(if ($scope -eq 'All') { 'every copy' } else { 'copies people installed for themselves' }) of $appName."
            $hives = @(Get-UserHive)
            $removed = 0
            $failed = 0
            try
            {
                $copies = @(Get-InstalledCopy -Hives $hives)
                Write-Log "Found $($copies.Count)."
                if ($scope -eq 'All' -and $copies.Count -gt 0)
                {
                    Stop-AppProcess
                }

                $cleaned = [System.Collections.Generic.HashSet[System.String]]::new([System.StringComparer]::OrdinalIgnoreCase)
                foreach ($copy in $copies)
                {
                    if (Remove-Copy -Copy $copy)
                    {
                        $removed++
                        if ($copy.Hive) { $null = $cleaned.Add($copy.Hive.Sid) }
                    }
                    else
                    {
                        $failed++
                    }
                }

                if ($scope -eq 'All' -and $removed -gt 0 -and $failed -eq 0)
                {
                    Remove-MachineLeftover
                    foreach ($hive in $hives) { Remove-ProfileLeftover -Hive $hive }
                    Remove-EmptyLeftover
                }
                elseif ($scope -eq 'User')
                {
                    foreach ($hive in @($hives | Where-Object { $cleaned.Contains($_.Sid) })) { Remove-ProfileLeftover -Hive $hive }
                }
            }
            finally
            {
                Dismount-UserHive -Hives $hives
            }

            if ($failed -gt 0)
            {
                Write-Output "Removed $removed of $($removed + $failed) copies of $appName. The log in the Intune Management Extension's log folder says what went wrong."
                exit 1
            }

            Write-Output "Removed $removed $(if ($removed -eq 1) { 'copy' } else { 'copies' }) of $appName."
            exit 0

            """);
        return s.ToString();
    }

    // ------------------------------------------------------------------ publish

    public static string PublishScript(PackageProject project, RemovalPlan plan)
    {
        var s = new ScriptWriter();
        if (!plan.CanFind)
        {
            s.Line($"throw {Lit(RemovalPlan.CantFindMessage)}");
            return s.ToString();
        }

        s.Line("#Requires -Modules Microsoft.Graph.Authentication");
        s.Line("<#");
        s.Line(".SYNOPSIS");
        s.Line($"Adds the remediation \"{Ascii(plan.DisplayName)}\" to Microsoft Intune.");
        s.Line();
        s.Line(".DESCRIPTION");
        s.Line($"Uploads {DetectionFile} and {RemediationFile} as a script package that runs as System in 64-bit PowerShell. It isn't");
        s.Line("assigned to anyone: assign it in the Intune admin center under Devices > Scripts and remediations.");
        s.Line("Requires the Microsoft.Graph.Authentication module (Install-Module -Name Microsoft.Graph.Authentication) and an Entra ID");
        s.Line("app registration with the DeviceManagementScripts.ReadWrite.All delegated permission.");
        s.Line();
        s.Line(".PARAMETER TenantId");
        s.Line("Tenant ID or primary domain, for example contoso.onmicrosoft.com.");
        s.Line();
        s.Line(".PARAMETER ClientId");
        s.Line("Application (client) ID of the app registration used to sign in.");
        s.Line();
        s.Line(".PARAMETER DeviceCode");
        s.Line("Sign in with a device code instead of an interactive browser window.");
        s.Line();
        s.Line(".EXAMPLE");
        s.Line($".\\{PublishFile} -TenantId contoso.onmicrosoft.com -ClientId 00000000-0000-0000-0000-000000000000");
        s.Line("#>");
        s.Line();
        s.Raw("""
            [CmdletBinding()]
            param
            (
                [Parameter(Mandatory = $true)]
                [System.String]$TenantId,

                [Parameter(Mandatory = $true)]
                [System.String]$ClientId,

                [Parameter(Mandatory = $false)]
                [System.Management.Automation.SwitchParameter]$DeviceCode
            )

            $ErrorActionPreference = 'Stop'
            Connect-MgGraph -TenantId $TenantId -ClientId $ClientId -Scopes 'DeviceManagementScripts.ReadWrite.All' -UseDeviceCode:$DeviceCode -NoWelcome

            function Get-ScriptContent([System.String]$FileName)
            {
                [System.Convert]::ToBase64String([System.IO.File]::ReadAllBytes((Join-Path -Path $PSScriptRoot -ChildPath $FileName)))
            }

            """);
        s.Line("$scriptPackage = @{");
        s.Line("    '@odata.type' = '#microsoft.graph.deviceHealthScript'");
        s.Line($"    displayName = {Lit(plan.DisplayName)}");
        s.Line($"    description = {Lit(plan.Description)}");
        s.Line($"    publisher = {Lit(string.IsNullOrWhiteSpace(project.Intune.Developer) ? "Packwright" : project.Intune.Developer.Trim())}");
        s.Line("    runAsAccount = 'system'");
        s.Line("    runAs32Bit = $false");
        s.Line("    enforceSignatureCheck = $false");
        s.Line($"    detectionScriptContent = Get-ScriptContent {Ps.SingleQuote(DetectionFile)}");
        s.Line($"    remediationScriptContent = Get-ScriptContent {Ps.SingleQuote(RemediationFile)}");
        s.Line("}");
        s.Raw("""

            $created = Invoke-MgGraphRequest -Method POST -Uri 'https://graph.microsoft.com/beta/deviceManagement/deviceHealthScripts' -Body ($scriptPackage | ConvertTo-Json) -ContentType 'application/json'
            Write-Host "Created '$($created.displayName)' with ID $($created.id). Assign it under Devices > Scripts and remediations."

            """);
        return s.ToString();
    }

    // ------------------------------------------------------------------ readme

    public static string Readme(PackageProject project, RemovalPlan plan)
    {
        var sb = new StringBuilder();
        sb.AppendLine(plan.DisplayName);
        sb.AppendLine(new string('=', 60));
        sb.AppendLine();
        if (!plan.CanFind)
        {
            sb.AppendLine(RemovalPlan.CantFindMessage);
            return sb.ToString();
        }

        sb.AppendLine(plan.Description);
        sb.AppendLine("The package version and the version tested in Windows Sandbox do not limit removal.");
        sb.AppendLine("Review the matching rules below before assigning the remediation.");
        sb.AppendLine();
        sb.AppendLine("What it looks for and removes:");
        foreach (var line in plan.Summary())
        {
            sb.AppendLine("  " + line + ".");
        }

        sb.AppendLine();
        sb.AppendLine(plan.Test is { } test
            ? $"The cleanup includes what the {test.Title.ToLowerInvariant()} test on {(test.Finished ?? test.Started)?.ToString("d MMM yyyy HH:mm", CultureInfo.InvariantCulture)} found."
            : "No full lifecycle test has run yet. Run one in Windows Sandbox and build again to add what the uninstall leaves behind.");
        sb.AppendLine();
        sb.AppendLine("Files:");
        sb.AppendLine($"  {DetectionFile,-26}Detection script. Exits with 1 when it finds a copy.");
        sb.AppendLine($"  {RemediationFile,-26}Remediation script. Removes the copies it finds.");
        sb.AppendLine($"  {PublishFile,-26}Adds both to Intune as a script package, unassigned.");
        sb.AppendLine();
        sb.AppendLine("Settings, if you add the scripts in the Intune admin center yourself:");
        sb.AppendLine("  Run this script using the logged-on credentials:  No");
        sb.AppendLine("  Enforce script signature check:                   No");
        sb.AppendLine("  Run script in 64-bit PowerShell:                  Yes");
        sb.AppendLine();
        sb.AppendLine("Assign it to device groups under Devices > Scripts and remediations, with a daily schedule.");
        if (plan.Scope == RemovalScope.Everywhere)
        {
            sb.AppendLine("It removes copies Intune installed too, so don't assign it to devices that get the app from Intune.");
        }
        else if (string.Equals(project.Intune.InstallExperience, "user", StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine("The package installs for the signed-in user, so it counts as installed by the user too. Don't assign the");
            sb.AppendLine("remediation to devices that get the package from Intune.");
        }

        sb.AppendLine("Remediations need Windows Enterprise E3 or E5, Windows Education A3 or A5, or Windows VDA per user.");
        sb.AppendLine();
        sb.AppendLine($"Publish with: .\\{PublishFile} -TenantId <tenant> -ClientId <app registration id>");
        sb.AppendLine("The app registration needs the DeviceManagementScripts.ReadWrite.All delegated permission.");
        sb.AppendLine();
        sb.AppendLine($"On each PC, the remediation writes what it did to {LogName(plan)} in");
        sb.AppendLine(@"C:\ProgramData\Microsoft\IntuneManagementExtension\Logs.");
        return sb.ToString().Replace("\r\n", "\n").Replace("\n", "\r\n");
    }

    // ------------------------------------------------------------------ pieces

    private static void Settings(ScriptWriter s, RemovalPlan plan, bool remediation)
    {
        if (!plan.CanFind)
        {
            s.Line($"throw {Lit(RemovalPlan.CantFindMessage)}");
        }

        s.Line($"$appName = {Lit(plan.AppName)}");
        s.Line("# User: copies people installed for themselves, in their own profile. All: every copy, including ones installed for the PC.");
        s.Line($"$scope = {(plan.Scope == RemovalScope.Everywhere ? "'All'" : "'User'")}");
        s.Line();
        s.Line("# Installed apps entries whose name matches a pattern. Where a publisher is given, an entry that names its publisher");
        s.Line("# must match it too. Arguments replace the EXE uninstaller's own, as the package's uninstall uses them.");
        if (plan.Names.Count == 0)
        {
            s.Line("$nameRules = @()");
        }
        else
        {
            s.Line("$nameRules = @(");
            foreach (var rule in plan.Names)
            {
                var arguments = rule.Arguments is null ? "$null" : Lit(rule.Arguments);
                s.Line($"    @{{ Pattern = {Lit(rule.Pattern)}; Publisher = {Lit(rule.Publisher)}; Type = {Lit(rule.Type)}; Arguments = {arguments}; AdditionalArguments = {Lit(rule.AdditionalArguments)} }}");
            }

            s.Line(")");
        }

        s.Line();
        s.Line("# Windows Installer product codes, and upgrade codes in the packed form Windows Installer keeps them in.");
        s.Line($"$productCodes = {List(plan.ProductCodes)}");
        s.Line($"$upgradeCodes = {List(plan.UpgradeCodes)}");
        if (remediation)
        {
            s.Line();
            s.Line("# Processes the package closes before it uninstalls.");
            s.Line($"$processNames = {List(plan.Processes)}");
            s.Line($"$uninstallMinutes = {UninstallMinutes}");
            s.Line($"$doneExitCodes = @({DoneCodes})");
        }

        s.Line();
    }

    private static void PathVariables(ScriptWriter s, RemovalPlan plan)
    {
        var c = plan.Cleanup;
        var used = c.Folders.Concat(c.Files).Concat(c.EmptyFolders).ToList();
        var names = RemovalPlan.PathVariables.Keys.Where(v => used.Any(p => p.Contains("$" + v, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(v => v.Length).ToList();
        if (plan.Scope != RemovalScope.Everywhere || names.Count == 0)
        {
            return;
        }

        s.Line("# Folders the toolkit names in its cleanup paths.");
        foreach (var name in names.OrderBy(n => n, StringComparer.Ordinal))
        {
            s.Line($"${name} = {RemovalPlan.PathVariables[name]}");
        }

        s.Line();
    }

    private static void ProfileCleanup(ScriptWriter s, RemovalPlan plan)
    {
        var c = plan.Cleanup;
        s.Line("# What the uninstall leaves in a user's profile and registry, as the package's cleanup lists it.");
        s.Line($"$profileLeftovers = {List(c.ProfilePaths)}");
        s.Line($"$userKeyLeftovers = {List(c.UserKeys)}");
        s.Raw("""

            function Remove-ProfileLeftover($Hive)
            {
                foreach ($leftover in $profileLeftovers)
                {
                    Remove-Leftover -Path (Join-Path -Path $Hive.ProfilePath -ChildPath $leftover)
                }

                foreach ($leftover in $userKeyLeftovers)
                {
                    Remove-Leftover -Path "$($Hive.Root)\$leftover"
                }
            }

            """);
    }

    private static void MachineCleanup(ScriptWriter s, RemovalPlan plan)
    {
        var c = plan.Cleanup;
        s.Line("# What the uninstall leaves on the PC, as the package's cleanup lists it. Services and tasks go first, so nothing");
        s.Line("# still running holds the files.");
        s.Line("function Remove-MachineLeftover");
        s.Line("{");
        foreach (var service in c.Services)
        {
            var name = Lit(service);
            s.Line($"    if (Get-Service -Name {name})");
            s.Line("    {");
            s.Line($"        Stop-Service -Name {name} -Force");
            s.Line($"        $null = & \"$env:WINDIR\\System32\\sc.exe\" delete {name}");
            s.Line($"        Write-Log \"Deleted the service $({name})\"");
            s.Line("    }");
        }

        foreach (var task in c.Tasks)
        {
            var cut = task.LastIndexOf('\\');
            s.Line($"    Get-ScheduledTask -TaskPath {Lit(task[..(cut + 1)])} -TaskName {Lit(task[(cut + 1)..])} | Unregister-ScheduledTask -Confirm:$false");
        }

        var items = c.Folders.Concat(c.Files).Concat(c.RegistryKeys).ToList();
        if (items.Count > 0)
        {
            s.Line("    foreach ($leftover in @(");
            foreach (var item in items)
            {
                s.Line("        " + Lit(item, expand: true));
            }

            s.Line("    ))");
            s.Line("    {");
            s.Line("        Remove-Leftover -Path $leftover");
            s.Line("    }");
        }

        if (c.Services.Count + c.Tasks.Count + items.Count == 0)
        {
            s.Line("    # The package lists nothing to clean up on the PC.");
        }

        s.Line("}");
        s.Line();
        s.Line("# Folders and keys other apps may share go only once they're empty.");
        s.Line("function Remove-EmptyLeftover");
        s.Line("{");
        foreach (var folder in c.EmptyFolders)
        {
            s.Line($"    $leftover = {Lit(folder, expand: true)}");
            s.Line("    if ((Test-Path -LiteralPath $leftover -PathType Container) -and !(Get-ChildItem -LiteralPath $leftover -Force)) { Remove-Leftover -Path $leftover }");
        }

        foreach (var key in c.EmptyKeys)
        {
            s.Line($"    $leftover = {Lit(key)}");
            s.Line("    if (Get-Item -LiteralPath $leftover | Where-Object { !$_.SubKeyCount -and !$_.ValueCount }) { Remove-Leftover -Path $leftover }");
        }

        if (c.EmptyFolders.Count + c.EmptyKeys.Count == 0)
        {
            s.Line("    # The package lists no shared folders or keys.");
        }

        s.Line("}");
        s.Line();
    }

    private static string Built(PackageProject project) => $"{IntuneArtifacts.DisplayName(project)} {project.App.Version}".Trim();

    private static string LogName(RemovalPlan plan)
    {
        var name = new string(Ascii(plan.AppName).Where(char.IsLetterOrDigit).ToArray());
        return $"Packwright-Remove-{(name.Length > 0 ? name : "App")}.log";
    }

    private static string List(IReadOnlyCollection<string> items) =>
        items.Count == 0 ? "@()" : "@(" + string.Join(", ", items.Select(i => Lit(i))) + ")";

    /// <summary>
    /// A PowerShell string literal made of ASCII only. Windows PowerShell reads a script without a byte order mark in the
    /// PC's code page, and a remediation script mustn't have one, so other characters are written as character codes.
    /// With <paramref name="expand"/>, toolkit variables such as $envProgramFiles expand.
    /// </summary>
    public static string Lit(string value, bool expand = false)
    {
        string Quote(string text) => expand ? Ps.Quote(text) : Ps.SingleQuote(text);
        if (value.All(c => c < 128))
        {
            return Quote(value);
        }

        var parts = new List<string>();
        var run = new StringBuilder();
        foreach (var c in value)
        {
            if (c < 128)
            {
                run.Append(c);
                continue;
            }

            if (run.Length > 0)
            {
                parts.Add(Quote(run.ToString()));
                run.Clear();
            }

            parts.Add($"[char]0x{(int)c:X4}");
        }

        if (run.Length > 0)
        {
            parts.Add(Quote(run.ToString()));
        }

        return "(-join @(" + string.Join(", ", parts) + "))";
    }

    /// <summary>Text for a comment, in ASCII: accents are dropped and anything else becomes a question mark.</summary>
    public static string Ascii(string text)
    {
        var sb = new StringBuilder();
        foreach (var c in Ps.Comment(text).Normalize(NormalizationForm.FormD))
        {
            if (c < 128)
            {
                sb.Append(c);
            }
            else if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append('?');
            }
        }

        return sb.ToString();
    }

    /// <summary>Collects lines with Windows line endings.</summary>
    private sealed class ScriptWriter
    {
        private readonly StringBuilder _sb = new();

        public void Line(string text = "") => _sb.Append(text).Append("\r\n");

        public void Raw(string block)
        {
            foreach (var line in block.Replace("\r\n", "\n").Split('\n'))
            {
                Line(line);
            }
        }

        public override string ToString() => _sb.ToString().TrimEnd('\r', '\n') + "\r\n";
    }

    // ------------------------------------------------------------------ shared PowerShell

    private const string Preamble = """
        $ErrorActionPreference = 'SilentlyContinue'

        # Intune runs remediation scripts in 32-bit PowerShell unless told otherwise, which sees another registry and Program Files.
        if ([System.Environment]::Is64BitOperatingSystem -and ![System.Environment]::Is64BitProcess)
        {
            $powerShell = Join-Path -Path $env:WINDIR -ChildPath 'SysNative\WindowsPowerShell\v1.0\powershell.exe'
            & $powerShell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $PSCommandPath
            exit $LASTEXITCODE
        }

        $principal = [System.Security.Principal.WindowsPrincipal][System.Security.Principal.WindowsIdentity]::GetCurrent()
        if (!$principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator))
        {
            Write-Output 'Not checked: run this script as System. In Intune, turn off "Run this script using the logged-on credentials".'
            exit 1
        }

        """;

    private const string FindFunctions = """
        function ConvertFrom-PackedGuid([System.String]$Packed)
        {
            # Windows Installer keeps codes with the characters of each part of the GUID in reverse order.
            if ($Packed -notmatch '^[0-9A-Fa-f]{32}$') { return $null }
            $order = 7, 6, 5, 4, 3, 2, 1, 0, 11, 10, 9, 8, 15, 14, 13, 12, 17, 16, 19, 18, 21, 20, 23, 22, 25, 24, 27, 26, 29, 28, 31, 30
            $hex = -join ($order | ForEach-Object { $Packed[$_] })
            return ('{{{0}-{1}-{2}-{3}-{4}}}' -f $hex.Substring(0, 8), $hex.Substring(8, 4), $hex.Substring(12, 4), $hex.Substring(16, 4), $hex.Substring(20, 12)).ToUpperInvariant()
        }

        function Get-UserHive
        {
            # Every profile on the PC with its part of the registry: already loaded for anyone signed in, loaded here for the rest.
            $profileList = 'Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList'
            foreach ($profileKey in @(Get-ChildItem -LiteralPath $profileList))
            {
                $sid = $profileKey.PSChildName
                if ($sid -notmatch '^S-1-(5-21|12-1)-') { continue }
                $profilePath = ([System.String]$profileKey.GetValue('ProfileImagePath')).TrimEnd('\')
                if (!$profilePath -or !(Test-Path -LiteralPath $profilePath -PathType Container)) { continue }
                $root = "Registry::HKEY_USERS\$sid"
                $loaded = $false
                if (!(Test-Path -LiteralPath $root))
                {
                    $hive = Join-Path -Path $profilePath -ChildPath 'NTUSER.DAT'
                    if (!(Test-Path -LiteralPath $hive -PathType Leaf)) { continue }
                    $load = Start-Process -FilePath "$env:WINDIR\System32\reg.exe" -ArgumentList "load `"HKU\$sid`" `"$hive`"" -WindowStyle Hidden -Wait -PassThru
                    if (!$load -or $load.ExitCode -ne 0) { continue }
                    $loaded = $true
                }

                [pscustomobject]@{ Sid = $sid; ProfilePath = $profilePath; Root = $root; Loaded = $loaded }
            }
        }

        function Dismount-UserHive($Hives)
        {
            # Windows can only unload a user's registry once nothing here holds it open.
            [System.GC]::Collect()
            [System.GC]::WaitForPendingFinalizers()
            foreach ($hive in @($Hives | Where-Object { $_.Loaded }))
            {
                $null = Start-Process -FilePath "$env:WINDIR\System32\reg.exe" -ArgumentList "unload `"HKU\$($hive.Sid)`"" -WindowStyle Hidden -Wait -PassThru
            }
        }

        function Add-RelatedProduct($Codes, [System.String]$Root)
        {
            # Related MSI releases can share an upgrade code even when their product codes change.
            foreach ($upgradeCode in $upgradeCodes)
            {
                $related = Get-Item -LiteralPath "$Root\$upgradeCode"
                if (!$related) { continue }
                foreach ($packed in $related.GetValueNames())
                {
                    $code = ConvertFrom-PackedGuid $packed
                    if ($code) { $null = $Codes.Add($code) }
                }
            }
        }

        function Get-InstalledCopy($Hives)
        {
            $codes = [System.Collections.Generic.HashSet[System.String]]::new([System.StringComparer]::OrdinalIgnoreCase)
            foreach ($code in $productCodes) { $null = $codes.Add($code) }

            $places = [System.Collections.Generic.List[System.Object]]::new()
            $uninstallPaths = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', 'SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall'
            if ($scope -eq 'All')
            {
                Add-RelatedProduct -Codes $codes -Root 'Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Classes\Installer\UpgradeCodes'
                Add-RelatedProduct -Codes $codes -Root 'Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UpgradeCodes'
                foreach ($path in $uninstallPaths)
                {
                    $places.Add([pscustomobject]@{ Path = "Registry::HKEY_LOCAL_MACHINE\$path"; Hive = $null })
                }
            }

            foreach ($hive in $Hives)
            {
                Add-RelatedProduct -Codes $codes -Root "$($hive.Root)\Software\Microsoft\Installer\UpgradeCodes"
                foreach ($path in $uninstallPaths)
                {
                    $places.Add([pscustomobject]@{ Path = "$($hive.Root)\$path"; Hive = $hive })
                }
            }

            foreach ($place in $places)
            {
                foreach ($key in @(Get-ChildItem -LiteralPath $place.Path))
                {
                    $name = [System.String]$key.GetValue('DisplayName')
                    if (!$name -or $key.GetValue('SystemComponent') -eq 1 -or $key.GetValue('ParentKeyName')) { continue }
                    $msi = $key.GetValue('WindowsInstaller') -eq 1
                    $publisher = [System.String]$key.GetValue('Publisher')
                    $rule = $null
                    if (!$codes.Contains($key.PSChildName))
                    {
                        $rule = @($nameRules | Where-Object {
                            ($name -match $_.Pattern) -and
                            (!$_.Type -or ($_.Type -eq 'MSI') -eq $msi) -and
                            (!$_.Publisher -or !$publisher -or $publisher -match $_.Publisher)
                        })[0]
                        if (!$rule) { continue }
                    }

                    [pscustomobject]@{
                        Name = $name
                        Version = [System.String]$key.GetValue('DisplayVersion')
                        Key = $key.PSPath
                        Code = $key.PSChildName
                        Msi = $msi
                        UninstallString = [System.String]$key.GetValue('UninstallString')
                        QuietUninstallString = [System.String]$key.GetValue('QuietUninstallString')
                        InstallLocation = ([System.String]$key.GetValue('InstallLocation')).Trim().Trim('"').TrimEnd('\')
                        Rule = $rule
                        Hive = $place.Hive
                    }
                }
            }
        }

        function Get-CopyName($Copy)
        {
            if ($Copy.Version -and $Copy.Name -notlike "*$($Copy.Version)*") { return "$($Copy.Name) $($Copy.Version)" }
            return $Copy.Name
        }

        """;

    private const string RemoveFunctions = """
        function Write-Log([System.String]$Message)
        {
            $null = New-Item -Path (Split-Path -Path $logFile -Parent) -ItemType Directory -Force
            Add-Content -LiteralPath $logFile -Value ('{0:yyyy-MM-dd HH:mm:ss}  {1}' -f (Get-Date), $Message)
        }

        function Split-Command([System.String]$CommandLine)
        {
            # "C:\Program Files\Contoso\uninstall.exe" /x, or the same without quotes.
            $text = $CommandLine.Trim()
            if ($text.StartsWith('"'))
            {
                $end = $text.IndexOf('"', 1)
                if ($end -gt 0) { return [pscustomobject]@{ FilePath = $text.Substring(1, $end - 1); Arguments = $text.Substring($end + 1).Trim() } }
                return [pscustomobject]@{ FilePath = $text.Trim('"'); Arguments = '' }
            }

            $match = [System.Text.RegularExpressions.Regex]::Match($text, '^(.+?\.exe)(\s+(.*))?$', 'IgnoreCase')
            if ($match.Success) { return [pscustomobject]@{ FilePath = $match.Groups[1].Value; Arguments = $match.Groups[3].Value.Trim() } }
            $parts = $text.Split(' ', 2)
            return [pscustomobject]@{ FilePath = $parts[0]; Arguments = $(if ($parts.Count -gt 1) { $parts[1].Trim() } else { '' }) }
        }

        function Expand-CopyPath([System.String]$Path, $Hive)
        {
            # Paths in a user's entry mean that user's folders, not System's.
            if (!$Path) { return $Path }
            if ($Hive)
            {
                $Path = $Path -replace '%USERPROFILE%', $Hive.ProfilePath.Replace('$', '$$')
                $Path = $Path -replace '%LOCALAPPDATA%', (Join-Path -Path $Hive.ProfilePath -ChildPath 'AppData\Local').Replace('$', '$$')
                $Path = $Path -replace '%APPDATA%', (Join-Path -Path $Hive.ProfilePath -ChildPath 'AppData\Roaming').Replace('$', '$$')
                if ($Path -match '%') { return $null }
            }

            return [System.Environment]::ExpandEnvironmentVariables($Path)
        }

        function Test-UserFolder([System.String]$Folder, [System.String]$ProfilePath)
        {
            # The app's own folder in a profile, such as AppData\Local\Programs\Contoso: never the profile, a known folder or one Windows shares.
            if (!$Folder -or !$Folder.StartsWith($ProfilePath + '\', [System.StringComparison]::OrdinalIgnoreCase)) { return $false }
            $relative = $Folder.Substring($ProfilePath.Length + 1).TrimEnd('\')
            $parts = @($relative.Split('\') | Where-Object { $_ })
            if ($parts.Count -lt 3 -or $parts -contains '..' -or $parts -contains '.') { return $false }
            return $relative -notmatch '^AppData\\(Local|LocalLow|Roaming)\\(Programs|Microsoft|Packages|Temp)$'
        }

        function Test-MachineFolder([System.String]$Folder)
        {
            if (!$Folder) { return $false }
            foreach ($root in @($env:ProgramFiles, ${env:ProgramFiles(x86)}, $env:ProgramData))
            {
                if ($root -and $Folder.StartsWith($root.TrimEnd('\') + '\', [System.StringComparison]::OrdinalIgnoreCase) -and $Folder -notmatch '\\\.\.?(\\|$)') { return $true }
            }

            return $false
        }

        function Get-AppFolder($Copy)
        {
            $location = Expand-CopyPath -Path $Copy.InstallLocation -Hive $Copy.Hive
            if ($location) { return $location.TrimEnd('\') }
            foreach ($commandLine in $Copy.QuietUninstallString, $Copy.UninstallString)
            {
                if (!$commandLine) { continue }
                $file = Expand-CopyPath -Path (Split-Command $commandLine).FilePath -Hive $Copy.Hive
                if ($file -and $file -notmatch '(^|\\)msiexec(\.exe)?$') { return Split-Path -Path $file -Parent }
            }

            return $null
        }

        function Stop-AppProcess([System.String]$Within, [System.String]$Folder)
        {
            # The processes the package closes, only those running from $Within when it's given, and anything running from $Folder.
            foreach ($process in @(Get-Process))
            {
                $path = [System.String]$process.Path
                $named = $processNames -contains $process.ProcessName -and (!$Within -or $path.StartsWith($Within + '\', [System.StringComparison]::OrdinalIgnoreCase))
                $inFolder = $Folder -and $path.StartsWith($Folder + '\', [System.StringComparison]::OrdinalIgnoreCase)
                if ($named -or $inFolder)
                {
                    Stop-Process -Id $process.Id -Force
                    Write-Log "Closed $($process.ProcessName) ($path)"
                }
            }
        }

        function Start-Uninstaller([System.String]$FilePath, [System.String]$Arguments)
        {
            Write-Log "Running $FilePath $Arguments"
            $params = @{ FilePath = $FilePath; WindowStyle = 'Hidden'; PassThru = $true }
            if ($Arguments) { $params.ArgumentList = $Arguments }
            $process = Start-Process @params
            if (!$process)
            {
                Write-Log 'It didn''t start.'
                return $null
            }

            $null = $process.Handle
            if (!$process.WaitForExit($uninstallMinutes * 60000))
            {
                Stop-Process -Id $process.Id -Force
                Write-Log "Stopped it: still running after $uninstallMinutes minutes."
                return $null
            }

            Write-Log "It finished with exit code $($process.ExitCode)."
            return $process.ExitCode
        }

        function Invoke-Uninstall($Copy)
        {
            $additional = if ($Copy.Rule) { [System.String]$Copy.Rule.AdditionalArguments } else { '' }
            if ($Copy.Msi -and $Copy.Code -match '^\{[0-9A-Fa-f-]{36}\}$')
            {
                return Start-Uninstaller -FilePath "$env:WINDIR\System32\msiexec.exe" -Arguments ("/x $($Copy.Code) /qn /norestart REBOOT=ReallySuppress $additional").Trim()
            }

            # As the toolkit does: the quiet uninstall command if there is one, with the package's arguments in place of its own.
            $commandLine = if ($Copy.QuietUninstallString) { $Copy.QuietUninstallString } else { $Copy.UninstallString }
            if (!$commandLine)
            {
                Write-Log 'It has no uninstall command.'
                return $null
            }

            $command = Split-Command $commandLine
            if ($command.FilePath -match '(^|\\)msiexec(\.exe)?$' -and $commandLine -match '\{[0-9A-Fa-f-]{36}\}')
            {
                return Start-Uninstaller -FilePath "$env:WINDIR\System32\msiexec.exe" -Arguments "/x $($Matches[0]) /qn /norestart REBOOT=ReallySuppress"
            }

            $arguments = if ($Copy.Rule -and $null -ne $Copy.Rule.Arguments) { [System.String]$Copy.Rule.Arguments } else { $command.Arguments }
            $arguments = "$arguments $additional".Trim()
            $file = Expand-CopyPath -Path $command.FilePath -Hive $Copy.Hive
            if (!$file -or !(Test-Path -LiteralPath $file -PathType Leaf))
            {
                Write-Log "Its uninstaller isn't there: $($command.FilePath)"
                return $null
            }

            return Start-Uninstaller -FilePath $file -Arguments $arguments
        }

        function Remove-Leftover([System.String]$Path)
        {
            if (!(Test-Path -LiteralPath $Path)) { return }
            Remove-Item -LiteralPath $Path -Recurse -Force
            if (Test-Path -LiteralPath $Path) { Write-Log "Couldn't delete $Path" } else { Write-Log "Deleted $Path" }
        }

        function Remove-Shortcut([System.String]$ProfilePath, [System.String]$Folder)
        {
            # Shortcuts in the profile that open something in the app's folder.
            $shell = New-Object -ComObject WScript.Shell
            $startMenu = Join-Path -Path $ProfilePath -ChildPath 'AppData\Roaming\Microsoft\Windows\Start Menu\Programs'
            $places = @(
                (Join-Path -Path $ProfilePath -ChildPath 'Desktop')
                $startMenu
                (Join-Path -Path $ProfilePath -ChildPath 'AppData\Roaming\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar')
            )
            foreach ($place in $places)
            {
                foreach ($link in @(Get-ChildItem -LiteralPath $place -Filter '*.lnk' -File -Recurse))
                {
                    $target = [System.String]$shell.CreateShortcut($link.FullName).TargetPath
                    if (!$target.StartsWith($Folder + '\', [System.StringComparison]::OrdinalIgnoreCase)) { continue }
                    Remove-Leftover -Path $link.FullName
                    $parent = $link.DirectoryName
                    if ($parent.StartsWith($startMenu + '\', [System.StringComparison]::OrdinalIgnoreCase) -and !(Get-ChildItem -LiteralPath $parent -Force))
                    {
                        Remove-Leftover -Path $parent
                    }
                }
            }
        }

        function Remove-StartupEntry($Hive, [System.String]$Folder)
        {
            $run = "$($Hive.Root)\Software\Microsoft\Windows\CurrentVersion\Run"
            $runKey = Get-Item -LiteralPath $run
            if (!$runKey) { return }
            foreach ($valueName in $runKey.GetValueNames())
            {
                $data = [System.String]$runKey.GetValue($valueName)
                if ($data.IndexOf($Folder + '\', [System.StringComparison]::OrdinalIgnoreCase) -ge 0)
                {
                    Remove-ItemProperty -LiteralPath $run -Name $valueName
                    Write-Log "Removed the startup entry $valueName"
                }
            }
        }

        function Remove-Copy($Copy)
        {
            $where = if ($Copy.Hive) { $Copy.Hive.ProfilePath } else { 'the PC' }
            Write-Log "Removing $(Get-CopyName $Copy) from $where"
            $folder = Get-AppFolder $Copy
            $ownFolder = if ($Copy.Hive) { Test-UserFolder -Folder $folder -ProfilePath $Copy.Hive.ProfilePath } else { Test-MachineFolder -Folder $folder }
            $within = if ($Copy.Hive) { $Copy.Hive.ProfilePath } else { $null }
            Stop-AppProcess -Within $within -Folder $(if ($ownFolder) { $folder } else { $null })

            $exitCode = Invoke-Uninstall -Copy $Copy
            if ($null -ne $exitCode -and $doneExitCodes -contains $exitCode)
            {
                # Uninstallers often hand over to a copy of themselves and return straight away, so give the entry time to go.
                for ($waited = 0; (Test-Path -LiteralPath $Copy.Key) -and $waited -lt 120; $waited += 5) { Start-Sleep -Seconds 5 }
            }

            if ($Copy.Hive -and $ownFolder)
            {
                # An uninstaller run as System can miss what it installed for the user, so finish the job.
                Stop-AppProcess -Folder $folder
                Remove-Leftover -Path $folder
                Remove-Shortcut -ProfilePath $Copy.Hive.ProfilePath -Folder $folder
                Remove-StartupEntry -Hive $Copy.Hive -Folder $folder
                if (!(Test-Path -LiteralPath $folder)) { Remove-Leftover -Path $Copy.Key }
            }

            if (Test-Path -LiteralPath $Copy.Key)
            {
                Write-Log "Still in Installed apps: $(Get-CopyName $Copy)"
                return $false
            }

            Write-Log "Removed $(Get-CopyName $Copy)"
            return $true
        }

        """;
}
