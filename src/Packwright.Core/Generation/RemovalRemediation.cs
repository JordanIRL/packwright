using System.Globalization;
using System.Text;
using Packwright.Core.Models;
using Packwright.Core.Packaging;

namespace Packwright.Core.Generation;

/// <summary>The folder and plan produced by exporting only the removal remediation.</summary>
public sealed record RemediationExportResult(string Folder, RemovalPlan Plan);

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

    /// <summary>The delegated Microsoft Graph permission <see cref="PublishFile"/> asks for.</summary>
    public const string Permission = "DeviceManagementScripts.ReadWrite.All";

    /// <summary>How long one uninstaller may run before the remediation stops it.</summary>
    public const int UninstallMinutes = 15;

    /// <summary>Even after these success and restart codes the registration must disappear.</summary>
    private const string DoneCodes = "0, 1641, 3010";

    /// <summary>The four files written by <see cref="WriteTo"/> and <see cref="Export"/>.</summary>
    public static readonly string[] OutputFiles = [DetectionFile, RemediationFile, PublishFile, ReadmeFile];

    /// <summary>True when <paramref name="folder"/> already holds any generated remediation file.</summary>
    public static bool HasExistingFiles(string folder) =>
        Directory.Exists(folder) && OutputFiles.Any(name => File.Exists(Path.Combine(folder, name)));

    /// <summary>
    /// Generates and writes Detect.ps1, Remediate.ps1, Publish-Remediation.ps1 and README.txt to
    /// <paramref name="folder"/> without requiring PSAppDeployToolkit or a full package build.
    /// </summary>
    public static RemediationExportResult Export(string folder, PackageProject project, TestReport? test = null)
    {
        var plan = RemovalPlan.For(project, test);
        if (!plan.CanFind)
        {
            throw new InvalidOperationException(RemovalPlan.CantFindMessage);
        }

        var target = Path.GetFullPath(folder);
        if (Directory.Exists(target) && new DirectoryInfo(target).LinkTarget is not null)
        {
            throw new IOException($"The output folder '{target}' is a link. Choose a separate folder for the remediation.");
        }

        Directory.CreateDirectory(target);
        var stage = Directory.CreateDirectory(Path.Combine(target, $".packwright-{Guid.NewGuid():N}")).FullName;
        try
        {
            WriteTo(stage, project, plan);
            foreach (var name in OutputFiles)
            {
                File.Move(Path.Combine(stage, name), Path.Combine(target, name), overwrite: true);
            }

            // A result from publishing the scripts that were here before doesn't belong to these.
            File.Delete(Path.Combine(target, Packaging.IntunePublisher.ResultName));
        }
        finally
        {
            try
            {
                if (Directory.Exists(stage))
                {
                    Directory.Delete(stage, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return new RemediationExportResult(target, plan);
    }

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
        s.Line($"{RemediationFile}. It exits with 0 after a complete scan finds none, or 2 if the scan was incomplete and found none.");
        if (plan.Scope == RemovalScope.InstalledByUsers)
        {
            s.Line("Copies installed for the whole PC don't count.");
        }

        s.Line();
        s.Line("Run it as System in 64-bit PowerShell: in Intune, turn off \"Run this script using the logged-on credentials\"");
        s.Line("and turn on \"Run script in 64-bit PowerShell\".");
        s.Line();
        s.Line($"Built from {Ascii(Built(project, plan))}. The package version does not limit detection.");
        s.Line("#>");
        s.Line();
        Settings(s, plan, remediation: false);
        s.Line("$ProfileOwner = $null");
        s.Line("$CleanupOnly = $false");
        s.Raw(Preamble);
        s.Raw(FindFunctions);
        s.Raw("""
            $hives = @(Get-UserHive)
            try { $copies = @(Get-InstalledCopy -Hives $hives) }
            finally { Dismount-UserHive -Hives $hives }

            if ($copies.Count -eq 0)
            {
                if ($scanProblems.Count)
                {
                    Write-Output "Incomplete scan of $appName. $($scanProblems[0])"
                    exit 2
                }
                Write-Output "No copies of $appName found."
                exit 0
            }

            $found = ($copies | ForEach-Object { '{0} ({1})' -f (Get-CopyName $_), $(if ($_.Hive) { 'installed by a user' } else { 'installed for the PC' }) }) -join '; '
            $warning = if ($scanProblems.Count) { 'Some locations could not be checked. ' } else { '' }
            $message = "$($warning)Found $($copies.Count) $(if ($copies.Count -eq 1) { 'copy' } else { 'copies' }): $found"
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
        s.Line("the package uses and verifies removal before cleaning up. Per-user uninstallers run as the profile owner.");
        if (plan.Scope == RemovalScope.InstalledByUsers)
        {
            s.Line("For a copy in someone's profile it also deletes the app's folder, shortcuts and startup entry if the uninstall");
            s.Line("left them. Copies installed for the whole PC stay.");
        }

        if (plan.RestartIntuneAfterRemoval)
        {
            s.Line("After verified removal, it schedules a one-time delayed Intune Management Extension check-in (waiting for");
            s.Line("post-remediation reporting and active Intune operations to finish first), resets stale Win32 app");
            s.Line("re-evaluation/GRS timers while IME is stopped so Required app assignments reinstall promptly, then removes");
            s.Line("the temporary scheduled task and staged script automatically.");
        }

        s.Line($"It writes what it did to {LogName(plan)} in the Intune Management Extension's log folder.");
        s.Line();
        s.Line("Run it as System in 64-bit PowerShell.");
        s.Line();
        s.Line($"Built from {Ascii(Built(project, plan))}. The package version does not limit removal.");
        s.Line("#>");
        s.Line();
        s.Line(plan.RestartIntuneAfterRemoval
            ? "param([string]$ProfileOwner, [switch]$CleanupOnly, [string]$SyncIntuneTask, [string]$SyncPolicyId, [string]$SyncSinceUtc)"
            : "param([string]$ProfileOwner, [switch]$CleanupOnly)");
        Settings(s, plan, remediation: true);
        s.Raw(Preamble);
        s.Raw(FindFunctions);
        s.Line($"$logFile = if ($ProfileOwner) {{ Join-Path $env:LOCALAPPDATA {Ps.SingleQuote("Packwright\\Logs\\" + LogName(plan))} }}");
        s.Line($"    else {{ Join-Path $env:ProgramData {Ps.SingleQuote("Microsoft\\IntuneManagementExtension\\Logs\\" + LogName(plan))} }}");
        s.Raw(RemoveFunctions);
        s.Raw(RemovalProfileRunner.Script);
        if (plan.RestartIntuneAfterRemoval)
        {
            s.Raw(RemovalIntuneSync.Script);
        }

        PathVariables(s, plan);
        ProfileCleanup(s, plan);
        if (plan.Scope == RemovalScope.Everywhere)
        {
            MachineCleanup(s, plan);
        }

        if (plan.RestartIntuneAfterRemoval)
        {
            s.Raw("""
                if ($SyncIntuneTask)
                {
                    Invoke-IntuneSyncTask -TaskName $SyncIntuneTask -PolicyId $SyncPolicyId -SinceUtc $SyncSinceUtc
                    exit 0
                }

                """);
        }

        s.Raw("""
            # A limited task reads its own registration again. No user-provided command runs as System.
            if ($ProfileOwner)
            {
                $scope = 'User'
                $hives = @([pscustomobject]@{ Sid = $ProfileOwner; Root = 'Registry::HKEY_CURRENT_USER'; ProfilePath = $env:USERPROFILE; Loaded = $false })
            }
            else
            {
                $hives = @(Get-UserHive)
            }

            $removed = 0
            $failed = 0
            $machineRemoved = 0
            $machineFailed = 0
            $remaining = @()
            try
            {
                $copies = @(Get-InstalledCopy -Hives $hives)
                Write-Log "Found $($copies.Count) copies of $appName."
                foreach ($copy in $copies)
                {
                    if ($CleanupOnly -or ($copy.Hive -and !$ProfileOwner)) { continue }
                    try
                    {
                        $ok = Remove-Copy -Copy $copy
                    }
                    catch
                    {
                        Write-Log "Could not remove $($copy.Name): $($_.Exception.Message)"
                        $ok = $false
                    }
                    if ($ok)
                    {
                        $removed++
                        if (!$copy.Hive) { $machineRemoved++ }
                    }
                    else
                    {
                        $failed++
                        if (!$copy.Hive) { $machineFailed++ }
                    }
                }

                if ($ProfileOwner)
                {
                    $remaining = @(Get-InstalledCopy -Hives $hives)
                    if (!$remaining.Count -and !$failed -and !$scanProblems.Count -and ($removed -or $CleanupOnly))
                    {
                        foreach ($copy in $copies)
                        {
                            try { Remove-ProfileAppFolder $copy }
                            catch { $cleanupProblems.Add("Could not finish profile cleanup. $($_.Exception.Message)") }
                        }
                        Remove-ProfileLeftover -Hive $hives[0]
                    }
                }
                else
                {
                    # Check the whole machine again before cleaning shared paths. An upgrade can change the key.
                    $cleanMachine = $false
                    if ($machineRemoved -gt 0 -and !$machineFailed)
                    {
                        $beforeCheck = $scanProblems.Count
                        $machineLeft = @(Get-InstalledCopy -Hives @())
                        $cleanMachine = !$machineLeft.Count -and $scanProblems.Count -eq $beforeCheck
                    }
                    if ($cleanMachine)
                    {
                        Remove-MachineLeftover
                        Remove-EmptyLeftover
                    }

                    $refreshProfiles = $false
                    foreach ($hive in $hives)
                    {
                        $inProfile = @($copies | Where-Object { $_.Hive -and $_.Hive.Sid -eq $hive.Sid })
                        $onlyCleanup = !$inProfile.Count
                        if ($onlyCleanup -and (!$cleanMachine -or !(Test-ProfileLeftover $hive))) { continue }
                        if ($hive.Loaded)
                        {
                            Dismount-UserHive -Hives @($hive)
                            $refreshProfiles = $true
                            if ($hive.Loaded) { $failed += $inProfile.Count; continue }
                        }
                        $ok = Invoke-ProfileRemoval -Hive $hive -CleanupOnly:$onlyCleanup
                        if ($ok)
                        {
                            $removed += $inProfile.Count
                        }
                        elseif ($onlyCleanup)
                        {
                            $cleanupProblems.Add('Profile cleanup could not run.')
                        }
                        else
                        {
                            $failed += $inProfile.Count
                            Write-Log "User removal could not be verified for $($hive.Sid). Retry on the next run."
                        }
                    }
                    if ($refreshProfiles)
                    {
                        Dismount-UserHive -Hives $hives
                        $hives = @(Get-UserHive)
                    }
                    $remaining = @(Get-InstalledCopy -Hives $hives)
                }
            }
            catch
            {
                $scanProblems.Add("Removal could not be verified. $($_.Exception.Message)")
            }
            finally
            {
                Dismount-UserHive -Hives $hives
            }

            foreach ($problem in @($scanProblems) + @($cleanupProblems)) { Write-Log $problem }
            if ($failed -or $remaining.Count -or $scanProblems.Count -or $cleanupProblems.Count)
            {
                Write-Output "$appName removal incomplete. Failed or pending: $failed. Still detected: $($remaining.Count). Scan errors: $($scanProblems.Count). Cleanup errors: $($cleanupProblems.Count)."
                exit 1
            }

            Write-Output "Removed $removed $(if ($removed -eq 1) { 'copy' } else { 'copies' }) of $appName."
            exit 0

            """);
        if (plan.RestartIntuneAfterRemoval)
        {
            // Insert the delayed Intune sync call right after verified removal passes and before exit 0.
            var text = s.ToString();
            const string anchor = "Write-Output \"Removed $removed $(if ($removed -eq 1) { 'copy' } else { 'copies' }) of $appName.\"";
            const string syncCall =
                "if (!$ProfileOwner -and $removed -gt 0)\r\n" +
                "{\r\n" +
                "    Register-IntuneSyncTask\r\n" +
                "}\r\n" +
                "\r\n";
            return text.Replace(anchor, syncCall + anchor, StringComparison.Ordinal);
        }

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

        s.Line(GraphSignIn.Requires);
        s.Line("<#");
        s.Line(".SYNOPSIS");
        s.Line($"Adds the remediation \"{Ascii(plan.DisplayName)}\" to Microsoft Intune.");
        s.Line();
        s.Line(".DESCRIPTION");
        s.Line($"Uploads {DetectionFile} and {RemediationFile} as a script package that runs as System in 64-bit PowerShell. With");
        s.Line("-UpdateScriptId it replaces the scripts of that remediation instead, which keeps its assignments. A new remediation");
        s.Line("isn't assigned to anyone: assign it in the Intune admin center under Devices > Scripts and remediations.");
        foreach (var line in GraphSignIn.Help(Permission))
        {
            s.Line(line);
        }

        s.Line();
        s.Line(".PARAMETER UpdateScriptId");
        s.Line("The ID of the remediation published before. Packwright passes the last one it published from this project.");
        s.Line("Separate several IDs with commas: only the one in the tenant you sign in to is updated.");
        s.Line();
        s.Line(".PARAMETER ResultPath");
        s.Line($"Where to write what was published, for Packwright. By default {Packaging.IntunePublisher.ResultName} next to this script.");
        s.Line();
        s.Line(".EXAMPLE");
        s.Line($".\\{PublishFile}");
        s.Line();
        s.Line(".EXAMPLE");
        s.Line($".\\{PublishFile} -UpdateScriptId '00000000-0000-0000-0000-000000000000'");
        s.Line("#>");
        s.Line();
        s.Line("[CmdletBinding()]");
        s.Line("param (");
        s.Line("    [System.String]$UpdateScriptId,");
        s.Line($"    {Packaging.IntunePublisher.ResultPathParameter}(Join-Path -Path $PSScriptRoot -ChildPath '{Packaging.IntunePublisher.ResultName}')");
        s.Line(")");
        s.Line();
        s.Line("$ErrorActionPreference = 'Stop'");
        s.Line();
        s.Line("# What was published, for Packwright.");
        s.Line("$warnings = [System.Collections.Generic.List[System.String]]::new()");
        s.Line("$result = [ordered]@{");
        s.Line("    tenantId = $null");
        s.Line("    scriptId = $null");
        s.Line($"    displayName = {Lit(plan.DisplayName)}");
        s.Line("    updated = $false");
        s.Line("    published = $null");
        s.Line("    warnings = $warnings");
        s.Line("    error = $null");
        s.Line("}");
        s.Line();
        s.Raw(PublishResultScript.Functions);
        s.Line();
        foreach (var line in GraphSignIn.Connect(Permission))
        {
            s.Line(line);
        }

        s.Line("$result.tenantId = [System.String](Get-MgContext).TenantId");
        s.Raw("""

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

            $scripts = 'https://graph.microsoft.com/beta/deviceManagement/deviceHealthScripts'

            # The remediation published before, if it's in this tenant.
            $existing = $null
            foreach ($candidate in @($UpdateScriptId -split '[,;\s]+' | Where-Object { $_ }))
            {
                if ($candidate -notmatch '^[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}$')
                {
                    continue
                }

                try
                {
                    $existing = Invoke-MgGraphRequest -Method GET -Uri "$scripts/$candidate"
                    break
                }
                catch
                {
                    # Not in this tenant, or deleted.
                    $existing = $null
                }
            }

            if ($UpdateScriptId -and !$existing)
            {
                Add-PublishWarning "The remediation published before isn't in this tenant any more, so a new one is added."
            }

            if ($existing)
            {
                $null = Invoke-MgGraphRequest -Method PATCH -Uri "$scripts/$($existing.id)" -Body ($scriptPackage | ConvertTo-Json) -ContentType 'application/json'
                $result.scriptId = $existing.id
                $result.updated = $true
                Write-PublishResult
                Write-Host "Updated '$($scriptPackage.displayName)' with ID $($existing.id). It keeps its assignments, so devices run the new scripts at their next check."
            }
            else
            {
                $created = Invoke-MgGraphRequest -Method POST -Uri $scripts -Body ($scriptPackage | ConvertTo-Json) -ContentType 'application/json'
                $result.scriptId = $created.id
                Write-PublishResult
                Write-Host "Created '$($created.displayName)' with ID $($created.id). Assign it under Devices > Scripts and remediations."
            }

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
        sb.AppendLine("Matching rules and cleanup");
        foreach (var line in plan.Summary())
        {
            sb.AppendLine("  " + line + ".");
        }

        sb.AppendLine();
        if (plan.Test is { } test)
        {
            sb.AppendLine($"The cleanup includes what the {test.Title.ToLowerInvariant()} test on {(test.Finished ?? test.Started)?.ToString("d MMM yyyy HH:mm", CultureInfo.InvariantCulture)} found.");
            sb.AppendLine();
        }
        else if (!project.RemediationOnly)
        {
            sb.AppendLine("No full lifecycle test has run yet. Run one in Windows Sandbox and build again to add what the uninstall leaves behind.");
            sb.AppendLine();
        }
        sb.AppendLine("Files");
        sb.AppendLine($"  {DetectionFile,-26}Detection script. Exits with 1 when it finds a copy.");
        sb.AppendLine($"  {RemediationFile,-26}Remediation script. Removes the copies it finds.");
        sb.AppendLine($"  {PublishFile,-26}Adds both to Intune as a script package, unassigned.");
        sb.AppendLine();
        sb.AppendLine("How to interpret the results");
        sb.AppendLine("  If no copies are found, detection returns 0 for a complete scan or 2 for an incomplete scan.");
        sb.AppendLine("  An entry missing an expected publisher needs a matching signed installer or a known MSI code.");
        if (plan.Scope == RemovalScope.Everywhere)
        {
            sb.AppendLine("  PC-wide uninstallers must be protected against replacement by ordinary users.");
        }
        sb.AppendLine("  Each profile uses a temporary task with its owner's limited permissions. If Windows cannot start");
        sb.AppendLine("  that session, the next scheduled check can retry while the app remains registered.");
        sb.AppendLine("  The script retries a busy Windows Installer twice. It checks for remaining registrations before");
        sb.AppendLine("  cleanup and reports incomplete removal if a copy remains or a check fails.");
        if (plan.RestartIntuneAfterRemoval)
        {
            sb.AppendLine("  After verified removal, it registers a one-time SYSTEM task that waits up to 15 minutes for Intune to");
            sb.AppendLine("  finish post-remediation detection, IME's delayed HealthScripts report upload (up to two minutes) and");
            sb.AppendLine("  any active AgentExecutor, Windows Installer, app deployment or IME content staging work. If Intune is");
            sb.AppendLine("  still busy, it leaves the service running. Otherwise it stops IntuneManagementExtension, clears stale");
            sb.AppendLine("  Win32 app re-evaluation/GRS timers for the removed app (preserving failed-app backoff on unrelated");
            sb.AppendLine("  apps), starts the service again so Required assignments reinstall promptly, and deletes its temporary");
            sb.AppendLine("  task and file.");
        }
        sb.AppendLine();
        sb.AppendLine("Settings for manual upload in the Intune admin center");
        sb.AppendLine("  Run this script using the logged-on credentials:  No");
        sb.AppendLine("  Enforce script signature check:                   No");
        sb.AppendLine("  Run script in 64-bit PowerShell:                  Yes");
        sb.AppendLine();
        sb.AppendLine("Assign it to device groups under Devices > Scripts and remediations, with a daily schedule.");
        if (plan.Scope == RemovalScope.Everywhere)
        {
            sb.AppendLine("It removes copies Intune installed too, so don't assign it to devices that get the app from Intune.");
        }
        else if (!project.RemediationOnly && string.Equals(project.Intune.InstallExperience, "user", StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine("The package installs for the signed-in user, so it counts as installed by the user too. Don't assign the");
            sb.AppendLine("remediation to devices that get the package from Intune.");
        }

        sb.AppendLine("Remediations need Windows Enterprise E3 or E5, Windows Education A3 or A5, or Windows VDA per user.");
        sb.AppendLine();
        sb.AppendLine("Optional upload command");
        sb.AppendLine($".\\{PublishFile}");
        sb.AppendLine("Sign in as an Intune administrator in the Windows sign-in window. It needs no app registration or tenant ID.");
        sb.AppendLine($"It needs the Microsoft.Graph.Authentication module {GraphSignIn.ModuleVersion} or later and asks for the {Permission} permission.");
        sb.AppendLine();
        sb.AppendLine($"On each PC, the remediation writes what it did to {LogName(plan)} in");
        sb.AppendLine(@"C:\ProgramData\Microsoft\IntuneManagementExtension\Logs.");
        sb.AppendLine(@"Each profile task writes its own log under %LOCALAPPDATA%\Packwright\Logs.");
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
        s.Line("# Match the product name and publisher. A missing publisher needs independent evidence.");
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
        s.Line($"$bundleFile = {Lit(plan.BundleFile)}");
        s.Line("$scanProblems = [System.Collections.Generic.List[string]]::new()");
        if (remediation)
        {
            s.Line("$cleanupProblems = [System.Collections.Generic.List[string]]::new()");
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
                    if ($leftover -match '(^|[\\/])\.\.([\\/]|$)|:|^[\\/]') { $cleanupProblems.Add('Invalid profile cleanup path.'); continue }
                    Remove-Leftover -Path (Join-Path -Path $Hive.ProfilePath -ChildPath $leftover)
                }

                foreach ($leftover in $userKeyLeftovers)
                {
                    Remove-Leftover -Path "$($Hive.Root)\$leftover"
                }
            }

            function Test-ProfileLeftover($Hive)
            {
                try
                {
                    foreach ($leftover in $profileLeftovers)
                    {
                        if (Test-Path -LiteralPath (Join-Path -Path $Hive.ProfilePath -ChildPath $leftover) -ErrorAction Stop) { return $true }
                    }
                    foreach ($leftover in $userKeyLeftovers)
                    {
                        if (Test-Path -LiteralPath "$($Hive.Root)\$leftover" -ErrorAction Stop) { return $true }
                    }
                }
                catch { return $true }
                return $false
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
            s.Line("    try {");
            s.Line($"        if (Get-Service -Name {name} -ErrorAction SilentlyContinue)");
            s.Line("        {");
            s.Line($"            Stop-Service -Name {name} -Force -ErrorAction SilentlyContinue");
            s.Line($"            $null = & \"$env:WINDIR\\System32\\sc.exe\" delete {name}");
            s.Line("            if ($LASTEXITCODE -notin 0, 1060, 1072) { throw 'Service deletion failed.' }");
            s.Line($"            Write-Log \"Deleted the service $({name})\"");
            s.Line("        }");
            s.Line("    }");
            s.Line("    catch { $cleanupProblems.Add($_.Exception.Message) }");
        }

        foreach (var task in c.Tasks)
        {
            var cut = task.LastIndexOf('\\');
            s.Line($"    try {{ Get-ScheduledTask -TaskPath {Lit(task[..(cut + 1)])} -TaskName {Lit(task[(cut + 1)..])} -ErrorAction SilentlyContinue | Unregister-ScheduledTask -Confirm:$false }}");
            s.Line("    catch { $cleanupProblems.Add($_.Exception.Message) }");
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
            s.Line($"    Remove-EmptyDirectory -Path {Lit(folder, expand: true)}");
        }

        foreach (var key in c.EmptyKeys)
        {
            s.Line($"    $leftover = {Lit(key)}");
            s.Line("    try { if (Get-Item -LiteralPath $leftover -ErrorAction Stop | Where-Object { !$_.SubKeyCount -and !$_.ValueCount }) { Remove-Leftover -Path $leftover } }");
            s.Line("    catch [System.Management.Automation.ItemNotFoundException] {}");
            s.Line("    catch { $cleanupProblems.Add($_.Exception.Message) }");
        }

        if (c.EmptyFolders.Count + c.EmptyKeys.Count == 0)
        {
            s.Line("    # The package lists no shared folders or keys.");
        }

        s.Line("}");
        s.Line();
    }

    private static string Built(PackageProject project, RemovalPlan plan) =>
        $"{IntuneArtifacts.DisplayName(project)} {project.App.Version}".Trim() is { Length: > 0 } text ? text : plan.AppName;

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
        $ErrorActionPreference = 'Stop'

        # Intune runs remediation scripts in 32-bit PowerShell unless told otherwise, which sees another registry and Program Files.
        if ([System.Environment]::Is64BitOperatingSystem -and ![System.Environment]::Is64BitProcess)
        {
            $powerShell = Join-Path -Path $env:WINDIR -ChildPath 'SysNative\WindowsPowerShell\v1.0\powershell.exe'
            $forwardArgs = [System.Collections.Generic.List[string]]::new()
            foreach ($entry in $PSBoundParameters.GetEnumerator())
            {
                if ($entry.Value -is [System.Management.Automation.SwitchParameter])
                {
                    if ($entry.Value.IsPresent) { $forwardArgs.Add("-$($entry.Key)") }
                }
                else
                {
                    $forwardArgs.Add("-$($entry.Key)")
                    $forwardArgs.Add([string]$entry.Value)
                }
            }
            & $powerShell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $PSCommandPath @forwardArgs
            exit $LASTEXITCODE
        }

        $identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
        $principal = [System.Security.Principal.WindowsPrincipal]$identity
        $elevated = $principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)
        if ($ProfileOwner)
        {
            if ($identity.IsSystem -or $identity.User.Value -ne $ProfileOwner)
            {
                Write-Output "Profile removal blocked: running as $($identity.User.Value) instead of $ProfileOwner."
                exit 2
            }
            if ($elevated)
            {
                Write-Output "Profile removal skipped for $ProfileOwner because the task token is still elevated (for example UAC is disabled or this is the built-in Administrator account)."
                exit 3
            }
        }
        elseif (!$elevated -or $CleanupOnly)
        {
            Write-Output 'Not checked: run this script as System. In Intune, turn off "Run this script using the logged-on credentials".'
            exit 2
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
            $profileList = 'Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList'
            try { $profiles = @(Get-ChildItem -LiteralPath $profileList -ErrorAction Stop) }
            catch { $scanProblems.Add('Could not read the Windows profile list.'); return }
            foreach ($profileKey in $profiles)
            {
                $sid = $profileKey.PSChildName
                if ($sid -notmatch '^S-1-(5-21|12-1)(-\d+){4}$') { continue }
                try
                {
                    $profilePath = ([string]$profileKey.GetValue('ProfileImagePath')).TrimEnd('\')
                    if (!$profilePath) { throw 'Profile path is missing.' }
                    $root = "Registry::HKEY_USERS\$sid"
                    $loaded = $false
                    if (!(Test-Path -LiteralPath $root -ErrorAction Stop))
                    {
                        if (!(Test-Path -LiteralPath $profilePath -PathType Container -ErrorAction Stop)) { continue }
                        $hive = Join-Path -Path $profilePath -ChildPath 'NTUSER.DAT'
                        if (!(Test-Path -LiteralPath $hive -PathType Leaf -ErrorAction Stop)) { throw 'User registry unavailable.' }
                        $load = Start-Process -FilePath "$env:WINDIR\System32\reg.exe" -ArgumentList "load `"HKU\$sid`" `"$hive`"" -WindowStyle Hidden -Wait -PassThru -ErrorAction Stop
                        $loaded = $load.ExitCode -eq 0
                        if (!$loaded -and !(Test-Path -LiteralPath $root -ErrorAction Stop)) { throw 'User registry unavailable.' }
                    }

                    [pscustomobject]@{ Sid = $sid; ProfilePath = $profilePath; Root = $root; Loaded = $loaded }
                }
                catch { $scanProblems.Add('Could not inspect a Windows user profile.') }
            }
        }

        function Dismount-UserHive($Hives)
        {
            foreach ($hive in @($Hives | Where-Object { $_.Loaded }))
            {
                try
                {
                    [System.GC]::Collect()
                    [System.GC]::WaitForPendingFinalizers()
                    $unload = Start-Process -FilePath "$env:WINDIR\System32\reg.exe" -ArgumentList "unload `"HKU\$($hive.Sid)`"" -WindowStyle Hidden -Wait -PassThru -ErrorAction Stop
                    if ($unload.ExitCode -ne 0) { throw 'User registry in use.' }
                    $hive.Loaded = $false
                }
                catch { $scanProblems.Add('Could not unload a user registry.') }
            }
        }

        function Get-ProductCodes($Hive)
        {
            # Never mix MSI registrations from one profile with another profile or the machine.
            $codes = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
            foreach ($code in $productCodes) { $null = $codes.Add($code) }
            $roots = if ($Hive) { "$($Hive.Root)\Software\Microsoft\Installer\UpgradeCodes" }
                else { 'Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Classes\Installer\UpgradeCodes', 'Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UpgradeCodes' }
            foreach ($root in $roots)
            {
                foreach ($upgradeCode in $upgradeCodes)
                {
                    try
                    {
                        $related = Get-Item -LiteralPath "$root\$upgradeCode" -ErrorAction Stop
                        if (!$related) { continue }
                        foreach ($packed in $related.GetValueNames())
                        {
                            $code = ConvertFrom-PackedGuid $packed
                            if ($code) { $null = $codes.Add($code) }
                        }
                    }
                    catch [System.Management.Automation.ItemNotFoundException] { continue }
                    catch { $scanProblems.Add('Could not read an MSI upgrade registration.') }
                }
            }
            return ,$codes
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

        function Test-PublisherEvidence($Key, $Rule, $Hive)
        {
            # Some bundles omit Publisher. Require a signed installer for this product instead.
            foreach ($field in 'BundleCachePath', 'QuietUninstallString', 'UninstallString', 'CachedInstaller')
            {
                $command = if ($field -eq 'CachedInstaller')
                {
                    if ($Hive -or !$bundleFile -or $Key.PSChildName -notmatch '^\{[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}\}$') { continue }
                    "$env:ProgramData\Package Cache\$($Key.PSChildName)\$bundleFile"
                }
                elseif ($Hive -and $Key -is [Microsoft.Win32.RegistryKey])
                {
                    # SYSTEM must not expand per-user environment variables against its own profile.
                    [string]$Key.GetValue($field, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
                }
                else { [string]$Key.GetValue($field) }
                $command = Expand-CopyPath -Path $command -Hive $Hive
                if ($command -notmatch '^\s*"?([a-z]:\\[^":]+?\.exe)(?:"|\s|$)') { continue }
                $file = $Matches[1]
                if ($file -match '\\\.\.?(\\|$)') { continue }
                if ($Hive -and !$ProfileOwner -and !$file.StartsWith($Hive.ProfilePath + '\', [System.StringComparison]::OrdinalIgnoreCase)) { continue }
                try
                {
                    $item = Get-Item -LiteralPath $file -ErrorAction Stop
                    $product = $item.VersionInfo.ProductName
                    if (!$product) { continue }
                    if ($product -notmatch $Rule.Pattern)
                    {
                        # The entry may use the short form of the bundle's signed product name.
                        $short = $product -replace ' (Installer|Setup)(?= +(?:\d|\()|$)', ''
                        if ($short -notmatch $Rule.Pattern) { continue }
                    }
                    $signature = Get-AuthenticodeSignature -LiteralPath $file -ErrorAction Stop
                    if ($signature.Status -eq 'Valid' -and $signature.SignerCertificate.GetNameInfo('SimpleName', $false) -match $Rule.Publisher) { return $true }
                }
                catch [System.Management.Automation.ItemNotFoundException] { continue }
                catch { $scanProblems.Add('Could not verify an installer publisher.') }
            }
            return $false
        }

        function Get-InstalledCopy($Hives)
        {
            $places = [System.Collections.Generic.List[object]]::new()
            if ($scope -eq 'All')
            {
                $places.Add([pscustomobject]@{ Root = 'Registry::HKEY_LOCAL_MACHINE'; Hive = $null })
            }
            foreach ($hive in $Hives) { $places.Add([pscustomobject]@{ Root = $hive.Root; Hive = $hive }) }

            foreach ($place in $places)
            {
                $codes = Get-ProductCodes $place.Hive
                foreach ($path in 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', 'SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall')
                {
                    try { $keys = @(Get-ChildItem -LiteralPath "$($place.Root)\$path" -ErrorAction Stop) }
                    catch [System.Management.Automation.ItemNotFoundException] { continue }
                    catch { $scanProblems.Add('Could not enumerate an Installed apps registry location.'); continue }
                    foreach ($key in $keys)
                    {
                        try
                        {
                            $name = [string]$key.GetValue('DisplayName')
                            if (!$name -or $key.GetValue('SystemComponent') -eq 1 -or $key.GetValue('ParentKeyName')) { continue }
                            $msi = $key.GetValue('WindowsInstaller') -eq 1
                            $publisher = ([string]$key.GetValue('Publisher')).Trim()
                            $rule = $null
                            if (!($msi -and $codes.Contains($key.PSChildName)))
                            {
                                foreach ($candidate in $nameRules)
                                {
                                    if ($candidate.Type -and ($candidate.Type -eq 'MSI') -ne $msi) { continue }
                                    if ($name -notmatch $candidate.Pattern) { continue }
                                    if ($candidate.Publisher)
                                    {
                                        if ($publisher -and $publisher -notmatch $candidate.Publisher) { continue }
                                        if (!$publisher -and !(Test-PublisherEvidence $key $candidate $place.Hive)) { continue }
                                    }
                                    $rule = $candidate
                                    break
                                }
                                if (!$rule) { continue }
                            }

                            [pscustomobject]@{
                                Name = $name
                                Version = [string]$key.GetValue('DisplayVersion')
                                Key = $key.PSPath
                                Code = $key.PSChildName
                                Msi = $msi
                                UninstallString = [string]$key.GetValue('UninstallString')
                                QuietUninstallString = [string]$key.GetValue('QuietUninstallString')
                                BundleCachePath = [string]$key.GetValue('BundleCachePath')
                                InstallLocation = ([string]$key.GetValue('InstallLocation')).Trim().Trim('"').TrimEnd('\')
                                Rule = $rule
                                Hive = $place.Hive
                            }
                        }
                        catch { $scanProblems.Add('Could not read an Installed apps entry.') }
                    }
                }
            }
        }

        function Get-CopyName($Copy)
        {
            if ($Copy.Version -and !$Copy.Name.Contains($Copy.Version)) { return "$($Copy.Name) $($Copy.Version)" }
            return $Copy.Name
        }

        """;

    private const string RemoveFunctions = """
        function Write-Log([System.String]$Message)
        {
            $null = New-Item -Path (Split-Path -Path $logFile -Parent) -ItemType Directory -Force -ErrorAction SilentlyContinue
            Add-Content -LiteralPath $logFile -Value ('{0:yyyy-MM-dd HH:mm:ss}  {1}' -f (Get-Date), $Message) -ErrorAction SilentlyContinue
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

        function Test-UserFolder([System.String]$Folder, [System.String]$ProfilePath)
        {
            # The app's own folder in a profile, such as AppData\Local\Programs\Contoso: never the profile, a known folder or one Windows shares.
            if (!$Folder -or !$Folder.StartsWith($ProfilePath + '\', [System.StringComparison]::OrdinalIgnoreCase)) { return $false }
            $relative = $Folder.Substring($ProfilePath.Length + 1).TrimEnd('\')
            $parts = @($relative.Split('\') | Where-Object { $_ })
            if ($relative -notmatch '^AppData\\(Local|LocalLow|Roaming)\\' -or $parts.Count -lt 3 -or $parts -contains '..' -or $parts -contains '.') { return $false }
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
                if ($file -match '^[a-z]:\\' -and $file -notmatch '(^|\\)msiexec(\.exe)?$') { return Split-Path -Path $file -Parent -ErrorAction SilentlyContinue }
            }

            return $null
        }

        function Stop-AppProcess([System.String]$Within, [System.String]$Folder)
        {
            # The processes the package closes, only those running from $Within when it's given, and anything running from $Folder.
            foreach ($process in @(Get-Process -ErrorAction SilentlyContinue))
            {
                $path = [System.String]$process.Path
                $named = $processNames -contains $process.ProcessName -and (!$Within -or $path.StartsWith($Within + '\', [System.StringComparison]::OrdinalIgnoreCase))
                $inFolder = $Folder -and $path.StartsWith($Folder + '\', [System.StringComparison]::OrdinalIgnoreCase)
                if ($named -or $inFolder)
                {
                    Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
                }
            }
        }

        function Start-Uninstaller([System.String]$FilePath, [System.String]$Arguments)
        {
            Write-Log "Running $FilePath"
            $params = @{ FilePath = $FilePath; WindowStyle = 'Hidden'; PassThru = $true }
            if ($Arguments) { $params.ArgumentList = $Arguments }
            try { $process = Start-Process @params -ErrorAction Stop }
            catch
            {
                Write-Log "Could not start the uninstaller. $($_.Exception.Message)"
                return $null
            }

            $null = $process.Handle
            if (!$process.WaitForExit($uninstallMinutes * 60000))
            {
                Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
                Write-Log "Stopped it: still running after $uninstallMinutes minutes."
                return 1460
            }

            Write-Log "It finished with exit code $($process.ExitCode)."
            # Only Windows Installer defines these as already absent. Still verify the key.
            if ($FilePath -eq "$env:WINDIR\System32\msiexec.exe" -and $process.ExitCode -in 1605, 1614) { return 0 }
            return $process.ExitCode
        }

        function Test-MachineExecutable([string]$File)
        {
            # Require a local executable whose contents and containing directory ordinary users cannot replace.
            if ($File -notmatch '^[a-z]:\\[^:]+\.exe$' -or $File -match '\\\.\.?(\\|$)') { return $false }
            $trusted = 'S-1-5-18', 'S-1-5-32-544', 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464'
            try
            {
                $sidType = [System.Security.Principal.SecurityIdentifier]
                $item = Get-Item -LiteralPath $File -Force -ErrorAction Stop
                $depth = 0
                while ($item)
                {
                    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { return $false }
                    $acl = Get-Acl -LiteralPath $item.FullName -ErrorAction Stop
                    if ($acl.GetOwner($sidType).Value -notin $trusted) { return $false }
                    # Delete, delete children, write ACL and take ownership. Also check write access at the file and its parent.
                    $mask = 0xD0040
                    if ($depth -lt 2) { $mask = $mask -bor 0x116 }
                    foreach ($ace in $acl.GetAccessRules($true, $true, $sidType))
                    {
                        if ($ace.AccessControlType -ne 'Allow' -or ($ace.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly)) { continue }
                        if (($ace.FileSystemRights -band $mask) -and $ace.IdentityReference.Value -notin $trusted) { return $false }
                    }
                    $item = if ($depth -eq 0) { $item.Directory } else { $item.Parent }
                    $depth++
                }
                return $true
            }
            catch { return $false }
        }

        function Get-BundleFolder($Copy)
        {
            if (!$Copy.Hive -and !$Copy.Msi -and $Copy.Code -match '^\{[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}\}$')
            {
                return Join-Path -Path $env:ProgramData -ChildPath "Package Cache\$($Copy.Code)"
            }
        }

        function Invoke-Uninstall($Copy)
        {
            if ($Copy.Hive)
            {
                if (!$ProfileOwner -or $ProfileOwner -ne $Copy.Hive.Sid -or $elevated) { throw 'Profile removal requires the owning user.' }
            }
            elseif ($ProfileOwner) { throw 'A profile task cannot uninstall a machine installation.' }

            $additional = if ($Copy.Rule) { [string]$Copy.Rule.AdditionalArguments } else { '' }
            if ($Copy.Msi -and $Copy.Code -match '^\{[0-9A-Fa-f-]{36}\}$')
            {
                return Start-Uninstaller -FilePath "$env:WINDIR\System32\msiexec.exe" -Arguments ("/x $($Copy.Code) /qn /norestart REBOOT=ReallySuppress $additional").Trim()
            }

            # Prefer the registered quiet command with its own arguments. If unavailable or unsuccessful,
            # fall back to the original command with the package switches, then this installation's own cached bootstrapper.
            $candidates = [System.Collections.Generic.List[object]]::new()
            if ($Copy.QuietUninstallString) { $candidates.Add([pscustomobject]@{ CommandLine = [string]$Copy.QuietUninstallString; PreserveArgs = $true }) }
            if ($Copy.UninstallString) { $candidates.Add([pscustomobject]@{ CommandLine = [string]$Copy.UninstallString; PreserveArgs = $false }) }
            if ($Copy.Rule -and $Copy.Rule.Arguments)
            {
                if ($Copy.BundleCachePath) { $candidates.Add([pscustomobject]@{ CommandLine = '"' + $Copy.BundleCachePath.Trim('"') + '"'; PreserveArgs = $false }) }
                $cache = Get-BundleFolder $Copy
                if ($cache -and $bundleFile -match '^[^\\/:]+\.exe$') { $candidates.Add([pscustomobject]@{ CommandLine = '"' + $cache + '\' + $bundleFile + '"'; PreserveArgs = $false }) }
            }
            $attempted = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
            $last = $null
            foreach ($candidate in $candidates)
            {
                $commandLine = $candidate.CommandLine
                if (!$commandLine) { continue }
                $command = Split-Command $commandLine
                if ($command.FilePath -match '(^|\\)msiexec(\.exe)?$' -and $commandLine -match '\{[0-9A-Fa-f-]{36}\}')
                {
                    $file = "$env:WINDIR\System32\msiexec.exe"
                    $arguments = ("/x $($Matches[0]) /qn /norestart REBOOT=ReallySuppress $additional").Trim()
                }
                else
                {
                    $file = Expand-CopyPath -Path $command.FilePath -Hive $Copy.Hive
                    if (!$file -or $file -notmatch '^[a-z]:\\[^:]+\.exe$') { continue }
                    if (!(Test-Path -LiteralPath $file -PathType Leaf -ErrorAction SilentlyContinue)) { continue }
                    if (!$Copy.Hive -and !(Test-MachineExecutable $file))
                    {
                        Write-Log "Skipped an unprotected or unreadable uninstaller: $file"
                        continue
                    }
                    $arguments = if (!$candidate.PreserveArgs -and $Copy.Rule -and $null -ne $Copy.Rule.Arguments) { [string]$Copy.Rule.Arguments } else { $command.Arguments }
                    $arguments = "$arguments $additional".Trim()
                }
                if (!$attempted.Add("$file|$arguments")) { continue }
                $last = Start-Uninstaller -FilePath $file -Arguments $arguments
                if ($null -ne $last -and ($doneExitCodes -contains $last -or $last -in 1460, 1618)) { return $last }
                if ($Copy.Key -and !(Test-Path -LiteralPath $Copy.Key -ErrorAction Stop)) { break }
            }
            if (!$attempted.Count) { Write-Log 'No suitable uninstaller was found.' }
            return $last
        }

        function Get-CleanupItem([string]$Path)
        {
            # A normal-looking directory can sit underneath a junction. Never follow it during cleanup.
            if ($Path -notmatch '^[a-z]:\\[^:]+$' -or $Path -match '\\\.\.?(\\|$)') { throw 'Invalid cleanup path.' }
            $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
            if ($item.PSIsContainer -and $null -eq $item.Parent) { throw 'Refusing to remove a drive.' }
            $current = $item
            while ($current)
            {
                if ($current.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Refusing to follow a link.' }
                $current = if ($current -is [IO.FileInfo]) { $current.Directory } else { $current.Parent }
            }
            return $item
        }

        function Remove-Leftover([string]$Path)
        {
            try
            {
                if (!(Test-Path -LiteralPath $Path -ErrorAction Stop)) { return }
                if ($Path -notmatch '^(Registry::HKEY_(LOCAL_MACHINE|CURRENT_USER|USERS|CLASSES_ROOT)|HKLM:|HKCU:)\\')
                {
                    $null = Get-CleanupItem $Path
                }
                Remove-Item -LiteralPath $Path -Recurse -Force -ErrorAction Stop
                if (Test-Path -LiteralPath $Path -ErrorAction Stop) { throw 'Still present.' }
                Write-Log "Deleted $Path"
            }
            catch
            {
                $cleanupProblems.Add("Could not remove $Path. $($_.Exception.Message)")
            }
        }

        function Remove-EmptyDirectory([string]$Path)
        {
            try
            {
                if (!(Test-Path -LiteralPath $Path -PathType Container -ErrorAction Stop)) { return }
                $folder = Get-CleanupItem $Path
                if (!(Get-ChildItem -LiteralPath $Path -Force -ErrorAction Stop))
                {
                    # A non-recursive delete also protects files added after the check.
                    [IO.Directory]::Delete($folder.FullName, $false)
                }
            }
            catch { $cleanupProblems.Add("Could not check or remove empty folder $Path.") }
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
                if (!(Test-Path -LiteralPath $place -PathType Container)) { continue }
                foreach ($link in @(Get-ChildItem -LiteralPath $place -Filter '*.lnk' -File -Recurse))
                {
                    try { $target = [System.String]$shell.CreateShortcut($link.FullName).TargetPath } catch { continue }
                    if (!$target.StartsWith($Folder + '\', [System.StringComparison]::OrdinalIgnoreCase)) { continue }
                    Remove-Leftover -Path $link.FullName
                    $parent = $link.DirectoryName
                    if ($parent.StartsWith($startMenu + '\', [System.StringComparison]::OrdinalIgnoreCase))
                    {
                        Remove-EmptyDirectory -Path $parent
                    }
                }
            }
        }

        function Remove-StartupEntry($Hive, [System.String]$Folder)
        {
            $run = "$($Hive.Root)\Software\Microsoft\Windows\CurrentVersion\Run"
            if (!(Test-Path -LiteralPath $run)) { return }
            $runKey = Get-Item -LiteralPath $run
            if (!$runKey) { return }
            try
            {
                foreach ($valueName in $runKey.GetValueNames())
                {
                    $data = [System.String]$runKey.GetValue($valueName)
                    if ((Split-Command $data).FilePath.StartsWith($Folder + '\', [System.StringComparison]::OrdinalIgnoreCase))
                    {
                        Remove-ItemProperty -LiteralPath $run -Name ([System.Management.Automation.WildcardPattern]::Escape($valueName))
                        Write-Log "Removed the startup entry $valueName"
                    }
                }
            }
            finally { $runKey.Close() }
        }

        function Remove-Copy($Copy)
        {
            if ($Copy.Hive -and (!$ProfileOwner -or $ProfileOwner -ne $Copy.Hive.Sid -or $elevated)) { throw 'Profile removal requires the owning user.' }
            if (!$Copy.Hive -and $ProfileOwner) { throw 'A profile task cannot uninstall a machine installation.' }
            if (!(Test-Path -LiteralPath $Copy.Key -ErrorAction Stop)) { return $true }

            $where = if ($Copy.Hive) { $Copy.Hive.ProfilePath } else { 'the PC' }
            Write-Log "Removing $(Get-CopyName $Copy) from $where"
            $folder = Get-AppFolder $Copy
            $ownFolder = if ($Copy.Hive) { Test-UserFolder -Folder $folder -ProfilePath $Copy.Hive.ProfilePath } else { Test-MachineFolder -Folder $folder }
            $within = if ($Copy.Hive) { $Copy.Hive.ProfilePath } else { $null }
            Stop-AppProcess -Within $within -Folder $(if ($ownFolder) { $folder } else { $null })

            for ($attempt = 1; $attempt -le 3; $attempt++)
            {
                $exitCode = Invoke-Uninstall -Copy $Copy
                if ($exitCode -ne 1618 -or $attempt -eq 3) { break }
                Write-Log 'Windows Installer is busy. Retrying in ten seconds.'
                Start-Sleep -Seconds 10
            }
            if ($null -eq $exitCode -or $doneExitCodes -notcontains $exitCode)
            {
                Write-Log "Uninstall did not succeed for $(Get-CopyName $Copy). Leaving cleanup for a later run."
                return $false
            }

            # A bootstrapper may return before its child finishes. Never delete the registration to force success.
            for ($waited = 0; $waited -lt 120 -and (Test-Path -LiteralPath $Copy.Key -ErrorAction Stop); $waited += 5) { Start-Sleep -Seconds 5 }
            if (Test-Path -LiteralPath $Copy.Key -ErrorAction Stop)
            {
                Write-Log "Still in Installed apps: $(Get-CopyName $Copy)"
                return $false
            }

            $cache = Get-BundleFolder $Copy
            if ($cache -and ($bundleFile -or $Copy.BundleCachePath)) { Remove-EmptyDirectory -Path $cache }
            Write-Log "Removed $(Get-CopyName $Copy)"
            return $true
        }

        function Remove-ProfileAppFolder($Copy)
        {
            # Wait until every version in the profile has gone before touching a shared app folder.
            $folder = Get-AppFolder $Copy
            if (!(Test-UserFolder -Folder $folder -ProfilePath $Copy.Hive.ProfilePath)) { return }
            $leaf = Split-Path -Path $folder -Leaf
            if (!($nameRules | Where-Object { $leaf -match $_.Pattern })) { return }
            Stop-AppProcess -Within $Copy.Hive.ProfilePath -Folder $folder
            Remove-Leftover -Path $folder
            Remove-Shortcut -ProfilePath $Copy.Hive.ProfilePath -Folder $folder
            Remove-StartupEntry -Hive $Copy.Hive -Folder $folder
        }


        """;
}
