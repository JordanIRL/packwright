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

    /// <summary>How long the remediation then waits for the app to go, as many uninstallers end before that.</summary>
    public const int RemovalWaitMinutes = 5;

    /// <summary>Microsoft Intune's maximum size in bytes for a remediation detection or remediation script (200 KB).</summary>
    public const int MaxScriptBytes = 204_800;

    /// <summary>Size threshold in bytes (~170 KB) where Packwright warns before reaching Intune's 200 KB limit.</summary>
    public const int WarnScriptBytes = 174_080;

    /// <summary>Even after these success and restart codes the registration must disappear.</summary>
    private const string DoneCodes = "0, 1641, 3010";

    /// <summary>The four files written by <see cref="WriteTo"/> and <see cref="Export"/>.</summary>
    public static readonly string[] OutputFiles = [DetectionFile, RemediationFile, PublishFile, ReadmeFile];

    /// <summary>True when <paramref name="folder"/> already holds any generated remediation file.</summary>
    public static bool HasExistingFiles(string folder) =>
        Directory.Exists(folder) && OutputFiles.Any(name => File.Exists(Path.Combine(folder, name)));

    /// <summary>
    /// Generates and writes Detect.ps1, Remediate.ps1, Publish-Remediation.ps1 and README.txt to
    /// <paramref name="folder"/> without requiring PSAppDeployToolkit or a full package build. Scripts the project
    /// wants signed are signed and checked before any file in the folder is replaced.
    /// </summary>
    public static RemediationExportResult Export(string folder, PackageProject project, TestReport? test = null, IScriptSigner? signer = null)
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

        var toSign = SigningPlan.InExport(project);
        signer ??= new WindowsScriptSigner();
        var certificate = toSign.Count > 0 ? ScriptSigning.FindCertificate(project.Signing, signer) : null;

        Directory.CreateDirectory(target);
        var stage = Directory.CreateDirectory(Path.Combine(target, $".packwright-{Guid.NewGuid():N}")).FullName;
        try
        {
            WriteTo(stage, project, plan);
            if (certificate is not null)
            {
                ScriptSigning.Sign(stage, toSign, certificate, project.Signing, signer);
            }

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
        s.Raw(DetectPreamble);
        s.Raw(FindFunctions);
        s.Raw("""
            $hives = @(Get-UserHive)
            try
            {
                $copies = @(Get-InstalledCopy -Hives $hives)
                $msix = @(Get-InstalledMsix)
            }
            finally { Dismount-UserHive -Hives $hives }

            if ($copies.Count -eq 0 -and $msix.Count -eq 0)
            {
                if ($scanProblems.Count)
                {
                    $incomplete = "Incomplete scan of $appName. $($scanProblems[0])"
                    if ($incomplete.Length -gt 2000) { $incomplete = $incomplete.Substring(0, 1997) + '...' }
                    Write-Output $incomplete
                    exit 2
                }
                Write-Output "No copies of $appName found."
                exit 0
            }

            $foundItems = [System.Collections.Generic.List[string]]::new()
            foreach ($copy in $copies)
            {
                $foundItems.Add(('{0} ({1})' -f (Get-CopyName $copy), $(if ($copy.Hive) { 'installed by a user' } else { 'installed for the PC' })))
            }
            foreach ($pkg in $msix)
            {
                $foundItems.Add(('{0} (MSIX)' -f (Get-CopyName $pkg)))
            }
            $totalFound = $copies.Count + $msix.Count
            $found = $foundItems -join '; '
            $warning = if ($scanProblems.Count) { 'Some locations could not be checked. ' } else { '' }
            $message = "$($warning)Found $totalFound $(if ($totalFound -eq 1) { 'copy' } else { 'copies' }): $found"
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
            s.Line("re-evaluation/GRS timers for the removed app while IME is stopped so Required app assignments reinstall");
            s.Line("promptly, then removes the temporary scheduled task and staged script automatically.");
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
        s.Raw(RemediatePreamble);
        s.Raw(FindFunctions);
        s.Line("$localAppData = [Environment]::GetFolderPath('LocalApplicationData')");
        s.Line("if (!$localAppData) { $localAppData = $env:LOCALAPPDATA }");
        s.Line("if (!$localAppData -and $env:USERPROFILE) { $localAppData = Join-Path $env:USERPROFILE 'AppData\\Local' }");
        s.Line("if (!$localAppData) { $localAppData = [System.IO.Path]::GetTempPath() }");
        s.Line("$commonAppData = [Environment]::GetFolderPath('CommonApplicationData')");
        s.Line("if (!$commonAppData) { $commonAppData = $env:ProgramData }");
        s.Line($"$logFile = if ($ProfileOwner) {{ Join-Path $localAppData {Ps.SingleQuote("Packwright\\Logs\\" + LogName(plan))} }}");
        s.Line($"    else {{ Join-Path $commonAppData {Ps.SingleQuote("Microsoft\\IntuneManagementExtension\\Logs\\" + LogName(plan))} }}");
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
                $profileDir = ([string]$env:USERPROFILE).TrimEnd('\')
                if (!$profileDir) { $profileDir = ([Environment]::GetFolderPath('UserProfile')).TrimEnd('\') }
                if (!$profileDir)
                {
                    Write-Output "Profile removal blocked: user profile folder is unavailable for $ProfileOwner."
                    exit 2
                }
                try
                {
                    $profileInfo = Get-ItemProperty -LiteralPath "Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\$ProfileOwner" -Name 'ProfileImagePath' -ErrorAction SilentlyContinue
                    if ($profileInfo -and $profileInfo.ProfileImagePath)
                    {
                        $expectedProfile = ([string]$profileInfo.ProfileImagePath).TrimEnd('\')
                        if ($expectedProfile -and !$profileDir.Equals($expectedProfile, [System.StringComparison]::OrdinalIgnoreCase))
                        {
                            Write-Output "Profile removal skipped for $ProfileOwner because the task did not load the user's profile ($profileDir vs $expectedProfile)."
                            exit 2
                        }
                    }
                }
                catch { }
                $hives = @([pscustomobject]@{ Sid = $ProfileOwner; Root = 'Registry::HKEY_CURRENT_USER'; ProfilePath = $profileDir; Loaded = $false })
            }
            else
            {
                Clear-StaleProfileRunnerStage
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
                # Uninstall non-MSI bundles before inner MSIs so bundles remove their own components cleanly.
                $orderedCopies = @($copies | Sort-Object @{ Expression = { if ($_.Msi) { 1 } else { 0 } } })
                Write-Log "Found $($orderedCopies.Count) copies of $appName."
                foreach ($copy in $orderedCopies)
                {
                    if ($CleanupOnly -or ($copy.Hive -and !$ProfileOwner)) { continue }
                    try
                    {
                        $ok = Remove-Copy -Copy $copy
                    }
                    catch
                    {
                        Write-Log "Could not remove $($copy.Name): $($_.Exception.Message)"
                        Add-FailureReason "Could not remove $(Get-CopyName $copy): $($_.Exception.Message)"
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

                if (!$CleanupOnly -and !$ProfileOwner -and $msixPackages.Count -gt 0)
                {
                    $msixList = @(Get-InstalledMsix)
                    if ($msixList.Count -gt 0)
                    {
                        Write-Log "Found $($msixList.Count) MSIX package(s) of $appName."
                        Stop-AppProcess -Within $null -Folder $null
                    }
                    foreach ($pkg in $msixList)
                    {
                        if (Remove-MsixPackage -Package $pkg)
                        {
                            $removed++
                            if ($pkg.Scope -ne 'User') { $machineRemoved++ }
                        }
                        else
                        {
                            $failed++
                            if ($pkg.Scope -ne 'User') { $machineFailed++ }
                        }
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

                    $ranOfflineProfile = $false
                    foreach ($hive in $hives)
                    {
                        $inProfile = @($copies | Where-Object { $_.Hive -and $_.Hive.Sid -eq $hive.Sid })
                        $onlyCleanup = !$inProfile.Count
                        $hasProfileLeftover = if ($hive.Root)
                        {
                            Test-ProfileLeftover $hive
                        }
                        else
                        {
                            [bool]($hive.PSObject.Properties['HasLeftovers'] -and $hive.HasLeftovers)
                        }
                        if ($onlyCleanup -and (!$cleanMachine -or !$hasProfileLeftover)) { continue }
                        if ($hive.Loaded)
                        {
                            Dismount-UserHive -Hives @($hive)
                            if ($hive.Loaded) { $failed += $inProfile.Count; continue }
                        }
                        $wasOffline = !$hive.Root
                        $ok = if ($inProfile.Count -gt 1)
                        {
                            Invoke-ProfileRemoval -Hive $hive -CleanupOnly:$onlyCleanup -CopyCount $inProfile.Count
                        }
                        else
                        {
                            Invoke-ProfileRemoval -Hive $hive -CleanupOnly:$onlyCleanup
                        }
                        if ($wasOffline) { $ranOfflineProfile = $true }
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
                    if ($ranOfflineProfile)
                    {
                        # Allow the User Profile Service a brief pause to finish unloading an S4U hive before rescanning.
                        Start-Sleep -Seconds 2
                    }
                    $remaining = @(Get-InstalledCopy -Hives $hives)
                    if ($msixPackages.Count -gt 0)
                    {
                        $remaining = @($remaining) + @(Get-InstalledMsix)
                    }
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
                $details = [System.Collections.Generic.List[string]]::new()
                foreach ($reason in @($failureReasons) + @($scanProblems) + @($cleanupProblems))
                {
                    if ($reason -and !$details.Contains($reason)) { $details.Add($reason) }
                }
                if ($remaining.Count -and !$details.Count)
                {
                    $stillNames = ($remaining | ForEach-Object { Get-CopyName $_ }) -join ', '
                    $details.Add("Still detected: $stillNames.")
                }
                $summary = "$appName removal incomplete. Failed or pending: $failed. Still detected: $($remaining.Count). Scan errors: $($scanProblems.Count). Cleanup errors: $($cleanupProblems.Count)."
                if ($details.Count)
                {
                    $summary += ' Details: ' + (($details | Select-Object -First 3) -join ' | ')
                }
                if ($summary.Length -gt 2000) { $summary = $summary.Substring(0, 1997) + '...' }
                Write-Output $summary
                exit 1
            }

            """);
        if (plan.RestartIntuneAfterRemoval)
        {
            s.Raw("""
                if (!$ProfileOwner -and $removed -gt 0)
                {
                    Register-IntuneSyncTask
                }

                """);
        }

        s.Raw("""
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

        var publisher = !string.IsNullOrWhiteSpace(project.Intune.Developer)
            ? project.Intune.Developer.Trim()
            : !string.IsNullOrWhiteSpace(project.Toolkit.CompanyName)
                ? project.Toolkit.CompanyName.Trim()
                : "Packwright";

        s.Line(GraphSignIn.Requires);
        s.Line("<#");
        s.Line(".SYNOPSIS");
        s.Line($"Adds the remediation \"{Ascii(plan.DisplayName)}\" to Microsoft Intune.");
        s.Line();
        s.Line(".DESCRIPTION");
        s.Line($"Uploads {DetectionFile} and {RemediationFile} as a script package that runs as System in 64-bit PowerShell. With");
        s.Line("-UpdateScriptId it replaces the scripts of that remediation instead, which keeps its assignments. A new remediation");
        s.Line("isn't assigned to anyone: assign it in the Intune admin center under Devices > Scripts and remediations.");
        var scopeTags = Ps.SplitCsvKeepSpaces(project.Intune.ScopeTags).ToList();
        string[] permissions = scopeTags.Count > 0 ? [Permission, IntuneArtifacts.ScopeTagPermission] : [Permission];
        foreach (var line in GraphSignIn.Help(permissions))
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
        foreach (var line in GraphSignIn.Connect(permissions))
        {
            s.Line(line);
        }

        s.Line("$mgContext = Get-MgContext");
        s.Line("if (!$mgContext -or !$mgContext.TenantId) { throw 'Not signed in to Microsoft Graph.' }");
        s.Line("$result.tenantId = [System.String]$mgContext.TenantId");
        s.Raw($$"""

            function Get-ScriptContent([System.String]$FileName)
            {
                $path = Join-Path -Path $PSScriptRoot -ChildPath $FileName
                $bytes = [System.IO.File]::ReadAllBytes($path)
                if ($bytes.Length -eq 0) { throw "$FileName is empty." }
                if ($bytes.Length -gt {{MaxScriptBytes}})
                {
                    throw "$FileName is $($bytes.Length) bytes, which exceeds Intune's 200 KB ({{MaxScriptBytes}}-byte) remediation script limit."
                }
                [System.Convert]::ToBase64String($bytes)
            }

            """);
        s.Line("$scriptPackage = @{");
        s.Line("    '@odata.type' = '#microsoft.graph.deviceHealthScript'");
        s.Line($"    displayName = {Lit(plan.DisplayName)}");
        s.Line($"    description = {Lit(plan.Description)}");
        s.Line($"    publisher = {Lit(publisher)}");
        s.Line("    runAsAccount = 'system'");
        s.Line("    runAs32Bit = $false");
        s.Line("    enforceSignatureCheck = $false");
        s.Line($"    detectionScriptContent = Get-ScriptContent {Ps.SingleQuote(DetectionFile)}");
        s.Line($"    remediationScriptContent = Get-ScriptContent {Ps.SingleQuote(RemediationFile)}");
        s.Line("}");
        s.Raw("""

            $scripts = 'https://graph.microsoft.com/beta/deviceManagement/deviceHealthScripts'

            # The remediation published before, if it's in this tenant.
            $candidates = @($UpdateScriptId -split '[,;\s]+' | Where-Object { $_ -match '^[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}$' })
            $existing = $null
            foreach ($candidate in $candidates)
            {
                try
                {
                    $existing = Invoke-MgGraphRequest -Method GET -Uri "$scripts/$candidate"
                    break
                }
                catch
                {
                    if (Test-GraphNotFoundError $_)
                    {
                        # Not in this tenant, or deleted.
                        $existing = $null
                        continue
                    }
                    throw
                }
            }

            if ($candidates.Count -gt 0 -and !$existing)
            {
                Add-PublishWarning "The remediation published before isn't in this tenant any more, so a new one is added."
            }

            """);
        if (scopeTags.Count > 0)
        {
            s.Line("# The package's scope tags, found by name. A remediation that's updated keeps the ones it has.");
            s.Line("if (!$existing)");
            s.Line("{");
            s.Line("    $scopeTags = @()");
            s.Line("    $next = 'https://graph.microsoft.com/beta/deviceManagement/roleScopeTags'");
            s.Raw("""
                    while ($next)
                    {
                        $page = Invoke-MgGraphRequest -Method GET -Uri $next
                        $scopeTags += @($page.value)
                        $next = $page['@odata.nextLink']
                    }
                """);
            s.Line($"    $scriptPackage.roleScopeTagIds = @(foreach ($name in @({string.Join(", ", scopeTags.Select(t => Lit(t)))}))");
            s.Raw("""
                    {
                        $tag = $scopeTags | Where-Object { $_.displayName -eq $name } | Select-Object -First 1
                        if (!$tag) { throw "Intune has no scope tag named '$name'." }
                        [System.String]$tag.id
                    })
                }

                """);
        }

        s.Raw("""
            if ($existing)
            {
                $null = Invoke-MgGraphRequest -Method PATCH -Uri "$scripts/$($existing.id)" -Body ($scriptPackage | ConvertTo-Json) -ContentType 'application/json; charset=utf-8'
                $result.scriptId = $existing.id
                $result.updated = $true
                Write-PublishResult
                Write-Host "Updated '$($scriptPackage.displayName)' with ID $($existing.id). It keeps its assignments, so devices run the new scripts at their next check."
            }
            else
            {
                $created = Invoke-MgGraphRequest -Method POST -Uri $scripts -Body ($scriptPackage | ConvertTo-Json) -ContentType 'application/json; charset=utf-8'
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
            sb.AppendLine("  Win32 app re-evaluation/GRS timers for the removed app only (leaving unrelated apps untouched), starts");
            sb.AppendLine("  the service again so Required assignments reinstall promptly, and deletes its temporary task and file.");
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
                var arguments = rule.Arguments is null ? "$null" : Lit(Ps.UnescapeVariables(rule.Arguments));
                s.Line($"    @{{ Pattern = {Lit(rule.Pattern)}; Publisher = {Lit(rule.Publisher)}; Type = {Lit(rule.Type)}; Arguments = {arguments}; AdditionalArguments = {Lit(Ps.UnescapeVariables(rule.AdditionalArguments))} }}");
            }

            s.Line(")");
        }

        s.Line();
        s.Line("# Windows Installer product codes, and upgrade codes in the packed form Windows Installer keeps them in.");
        s.Line($"$productCodes = {List(plan.ProductCodes)}");
        s.Line($"$upgradeCodes = {List(plan.UpgradeCodes)}");
        s.Line($"$msixPackages = {List(plan.MsixPackages)}");
        s.Line($"$bundleFile = {Lit(plan.BundleFile)}");
        s.Line("# The app's own key under Uninstall, when its installer writes no publisher there. Empty otherwise.");
        s.Line($"$entryKey = {Lit(plan.EntryKey)}");
        s.Line("$scanProblems = [System.Collections.Generic.List[string]]::new()");
        if (remediation)
        {
            s.Line("$cleanupProblems = [System.Collections.Generic.List[string]]::new()");
            s.Line("$failureReasons = [System.Collections.Generic.List[string]]::new()");
            if (plan.RestartIntuneAfterRemoval)
            {
                s.Line($"$knownIntuneAppIds = {List(plan.IntuneAppIds)}");
            }

            s.Line();
            s.Line("# Processes the package closes before it uninstalls.");
            s.Line($"$processNames = {List(plan.Processes)}");
            s.Line($"$protectedProcesses = {List([.. Analysis.ProcessSuggestions.Protected, .. plan.ExcludedProcesses])}");
            s.Line($"$uninstallMinutes = {UninstallMinutes}");
            s.Line($"$removalWaitMinutes = {RemovalWaitMinutes}");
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
        s.Line("# Folders and keys other apps may share go only once they're empty.");
        s.Line($"$sharedProfileFolders = {List(c.EmptyProfilePaths)}");
        s.Line($"$sharedUserKeys = {List(c.EmptyUserKeys)}");
        s.Line($"$childlessUserKeys = {List(c.ChildlessUserKeys)}");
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

                foreach ($leftover in $sharedProfileFolders)
                {
                    if ($leftover -match '(^|[\\/])\.\.([\\/]|$)|:|^[\\/]') { $cleanupProblems.Add('Invalid profile cleanup path.'); continue }
                    Remove-EmptyDirectory -Path (Join-Path -Path $Hive.ProfilePath -ChildPath $leftover)
                }

                foreach ($leftover in (@($sharedUserKeys) + @($childlessUserKeys)))
                {
                    $keyItem = $null
                    $isEmpty = $false
                    try
                    {
                        $keyItem = Get-Item -LiteralPath "$($Hive.Root)\$leftover" -ErrorAction SilentlyContinue
                        $isEmpty = $keyItem -and !$keyItem.SubKeyCount -and (!$keyItem.ValueCount -or $childlessUserKeys -contains $leftover)
                    }
                    finally
                    {
                        if ($keyItem -is [System.IDisposable]) { try { $keyItem.Dispose() } catch { } }
                    }
                    if ($isEmpty) { Remove-Leftover -Path "$($Hive.Root)\$leftover" }
                }
            }

            function Test-ProfileLeftover($Hive)
            {
                try
                {
                    foreach ($leftover in $profileLeftovers)
                    {
                        if ($leftover -match '(^|[\\/])\.\.([\\/]|$)|:|^[\\/]') { continue }
                        if (Test-Path -LiteralPath (Join-Path -Path $Hive.ProfilePath -ChildPath $leftover) -ErrorAction Stop) { return $true }
                    }
                    foreach ($leftover in $userKeyLeftovers)
                    {
                        if (Test-Path -LiteralPath "$($Hive.Root)\$leftover" -ErrorAction Stop) { return $true }
                    }
                    foreach ($leftover in $sharedProfileFolders)
                    {
                        if ($leftover -match '(^|[\\/])\.\.([\\/]|$)|:|^[\\/]') { continue }
                        $sharedDir = Join-Path -Path $Hive.ProfilePath -ChildPath $leftover
                        if ((Test-Path -LiteralPath $sharedDir -PathType Container -ErrorAction Stop) -and !(Get-ChildItem -LiteralPath $sharedDir -Force -ErrorAction Stop)) { return $true }
                    }
                    foreach ($leftover in (@($sharedUserKeys) + @($childlessUserKeys)))
                    {
                        $keyItem = $null
                        try
                        {
                            $keyItem = Get-Item -LiteralPath "$($Hive.Root)\$leftover" -ErrorAction SilentlyContinue
                            if ($keyItem -and !$keyItem.SubKeyCount -and (!$keyItem.ValueCount -or $childlessUserKeys -contains $leftover)) { return $true }
                        }
                        finally
                        {
                            if ($keyItem -is [System.IDisposable]) { try { $keyItem.Dispose() } catch { } }
                        }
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
            s.Line($"        $svcPattern = [System.Management.Automation.WildcardPattern]::Escape({name})");
            s.Line("        $foundServices = @(Get-Service -Name $svcPattern -ErrorAction SilentlyContinue)");
            s.Line("        $hasService = $foundServices.Count -gt 0");
            s.Line("        foreach ($svcObj in $foundServices) { if ($svcObj -is [System.IDisposable]) { try { $svcObj.Dispose() } catch { } } }");
            s.Line("        if ($hasService)");
            s.Line("        {");
            s.Line("            Stop-Service -Name $svcPattern -Force -ErrorAction SilentlyContinue");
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
            var taskPath = Lit(task[..(cut + 1)]);
            var taskName = Lit(task[(cut + 1)..]);
            s.Line($"    try {{ Get-ScheduledTask -TaskPath ([System.Management.Automation.WildcardPattern]::Escape({taskPath})) -TaskName ([System.Management.Automation.WildcardPattern]::Escape({taskName})) -ErrorAction SilentlyContinue | Unregister-ScheduledTask -Confirm:$false }}");
            s.Line("    catch { $cleanupProblems.Add($_.Exception.Message) }");
        }

        var fileItems = c.Folders.Concat(c.Files).ToList();
        if (fileItems.Count > 0)
        {
            s.Line("    foreach ($leftover in @(");
            foreach (var item in fileItems)
            {
                s.Line("        " + Lit(item, expand: true));
            }

            s.Line("    ))");
            s.Line("    {");
            s.Line("        Remove-Leftover -Path $leftover");
            s.Line("    }");
        }

        if (c.RegistryKeys.Count > 0)
        {
            s.Line("    foreach ($leftover in @(");
            foreach (var item in c.RegistryKeys)
            {
                s.Line("        " + Lit(item, expand: false));
            }

            s.Line("    ))");
            s.Line("    {");
            s.Line("        Remove-Leftover -Path $leftover");
            s.Line("    }");
        }

        if (c.Services.Count + c.Tasks.Count + fileItems.Count + c.RegistryKeys.Count == 0)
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

        foreach (var key in c.EmptyKeys.Concat(c.ChildlessKeys))
        {
            s.Line($"    $leftover = {Lit(key)}");
            s.Line("    $keyItem = $null");
            s.Line("    $isEmpty = $false");
            s.Line("    try {");
            s.Line("        $keyItem = Get-Item -LiteralPath $leftover -ErrorAction Stop");
            s.Line(c.ChildlessKeys.Contains(key) ? "        $isEmpty = !$keyItem.SubKeyCount" : "        $isEmpty = !$keyItem.SubKeyCount -and !$keyItem.ValueCount");
            s.Line("    }");
            s.Line("    catch [System.Management.Automation.ItemNotFoundException] { }");
            s.Line("    catch { $cleanupProblems.Add($_.Exception.Message) }");
            s.Line("    finally { if ($keyItem -is [System.IDisposable]) { try { $keyItem.Dispose() } catch { } } }");
            s.Line("    if ($isEmpty) { Remove-Leftover -Path $leftover }");
        }

        if (c.EmptyFolders.Count + c.EmptyKeys.Count + c.ChildlessKeys.Count == 0)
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
        string Quote(string text) => expand ? Ps.Quote(text) : Ps.Literal(text);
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

    private const string DetectPreamble = """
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
        if (!$elevated)
        {
            Write-Output 'Not checked: run this script as System. In Intune, turn off "Run this script using the logged-on credentials".'
            exit 2
        }

        """;

    private const string RemediatePreamble = """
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

        function Invoke-RegUtility([System.String]$Arguments)
        {
            $psi = [System.Diagnostics.ProcessStartInfo]::new("$env:WINDIR\System32\reg.exe", $Arguments)
            $psi.UseShellExecute = $false
            $psi.CreateNoWindow = $true
            $psi.WindowStyle = [System.Diagnostics.ProcessWindowStyle]::Hidden
            $proc = $null
            try
            {
                $proc = [System.Diagnostics.Process]::Start($psi)
                if (!$proc) { return -1 }
                if (!$proc.WaitForExit(30000))
                {
                    try { $proc.Kill() } catch { }
                    return 1460
                }
                return $proc.ExitCode
            }
            finally
            {
                if ($proc) { $proc.Dispose() }
            }
        }

        function Clear-StaleUserHiveMount
        {
            try
            {
                $hku = [Microsoft.Win32.Registry]::Users
                foreach ($sub in @($hku.GetSubKeyNames()))
                {
                    if ($sub -notmatch '\APackwrightScan_[0-9a-f]{32}\z') { continue }
                    try { $null = Invoke-RegUtility -Arguments "unload `"HKU\$sub`"" } catch { }
                }
            }
            catch { }
        }

        function Get-UserHive
        {
            Clear-StaleUserHiveMount
            $profileList = 'Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList'
            $profiles = @()
            try { $profiles = @(Get-ChildItem -LiteralPath $profileList -ErrorAction Stop) }
            catch { $scanProblems.Add('Could not read the Windows profile list.'); return }
            $canLog = $null -ne (Get-Command -Name 'Write-Log' -ErrorAction SilentlyContinue)
            try
            {
                foreach ($profileKey in $profiles)
                {
                    $sid = $profileKey.PSChildName
                    if ($sid -notmatch '^S-1-(5-21|12-1)(-\d+){4}$') { continue }
                    try
                    {
                        # Skip temporary (0x80), pending-delete (0x20), and corrupt (0x800) profile entries.
                        $state = $profileKey.GetValue('State')
                        if ($null -ne $state -and (([int]$state) -band 0x08A0)) { continue }

                        $profilePath = ([string]$profileKey.GetValue('ProfileImagePath')).TrimEnd('\')
                        if (!$profilePath) { continue }
                        if (!(Test-Path -LiteralPath $profilePath -PathType Container -ErrorAction Stop)) { continue }

                        $liveRoot = "Registry::HKEY_USERS\$sid"
                        if (Test-Path -LiteralPath $liveRoot -ErrorAction Stop)
                        {
                            [pscustomobject]@{ Sid = $sid; ProfilePath = $profilePath; Root = $liveRoot; HiveFile = $null; Loaded = $false; MountName = $null; HasLeftovers = $false }
                        }
                        else
                        {
                            $hiveFile = Join-Path -Path $profilePath -ChildPath 'NTUSER.DAT'
                            if (!(Test-Path -LiteralPath $hiveFile -PathType Leaf -ErrorAction Stop))
                            {
                                if ($canLog) { Write-Log "Skipped profile $sid because NTUSER.DAT is missing in $profilePath." }
                                continue
                            }
                            [pscustomobject]@{ Sid = $sid; ProfilePath = $profilePath; Root = $null; HiveFile = $hiveFile; Loaded = $false; MountName = $null; HasLeftovers = $false }
                        }
                    }
                    catch { $scanProblems.Add("Could not inspect Windows user profile ${sid}: $($_.Exception.Message)") }
                }
            }
            finally
            {
                foreach ($profileKey in $profiles)
                {
                    if ($profileKey -is [System.IDisposable]) { try { $profileKey.Dispose() } catch { } }
                }
            }
        }

        function Mount-UserHive($Hive)
        {
            if (!$Hive) { return $false }
            if ($Hive.Root) { return $true }
            $liveRoot = "Registry::HKEY_USERS\$($Hive.Sid)"
            if (Test-Path -LiteralPath $liveRoot -ErrorAction SilentlyContinue)
            {
                $Hive.Root = $liveRoot
                $Hive.Loaded = $false
                $Hive.MountName = $null
                return $true
            }
            if (!$Hive.HiveFile -or !(Test-Path -LiteralPath $Hive.HiveFile -PathType Leaf -ErrorAction SilentlyContinue)) { return $false }

            $mountName = 'PackwrightScan_' + [guid]::NewGuid().ToString('N')
            for ($attempt = 1; $attempt -le 3; $attempt++)
            {
                $code = Invoke-RegUtility -Arguments "load `"HKU\$mountName`" `"$($Hive.HiveFile)`""
                if ($code -eq 0)
                {
                    $Hive.Root = "Registry::HKEY_USERS\$mountName"
                    $Hive.MountName = $mountName
                    $Hive.Loaded = $true
                    return $true
                }
                if (Test-Path -LiteralPath $liveRoot -ErrorAction SilentlyContinue)
                {
                    $Hive.Root = $liveRoot
                    $Hive.MountName = $null
                    $Hive.Loaded = $false
                    return $true
                }
                if ($attempt -lt 3) { Start-Sleep -Milliseconds (500 * $attempt) }
            }
            $scanProblems.Add("Could not load offline user registry for $($Hive.Sid).")
            return $false
        }

        function Dismount-UserHive($Hives)
        {
            foreach ($hive in @($Hives | Where-Object { $_ -and $_.Loaded }))
            {
                $keyName = if ($hive.PSObject.Properties['MountName'] -and $hive.MountName) { $hive.MountName } else { $hive.Sid }
                $unloaded = $false
                for ($attempt = 1; $attempt -le 5; $attempt++)
                {
                    try
                    {
                        [System.GC]::Collect()
                        [System.GC]::WaitForPendingFinalizers()
                        [System.GC]::Collect()
                        [System.GC]::WaitForPendingFinalizers()
                        $code = Invoke-RegUtility -Arguments "unload `"HKU\$keyName`""
                        if ($code -eq 0 -or !(Test-Path -LiteralPath "Registry::HKEY_USERS\$keyName" -ErrorAction SilentlyContinue))
                        {
                            $unloaded = $true
                            break
                        }
                    }
                    catch { }
                    if ($attempt -lt 5) { Start-Sleep -Milliseconds (250 + (250 * $attempt)) }
                }
                if ($unloaded)
                {
                    $hive.Loaded = $false
                    if ($hive.PSObject.Properties['MountName'] -and $hive.MountName)
                    {
                        $hive.Root = $null
                        $hive.MountName = $null
                    }
                }
                else
                {
                    $scanProblems.Add("Could not unload temporary user registry for $($hive.Sid).")
                }
            }
        }

        function Get-RegistryStringValue($Key, [System.String]$Name, [switch]$DoNotExpand)
        {
            if ($DoNotExpand -and $Key -is [Microsoft.Win32.RegistryKey])
            {
                return [string]$Key.GetValue($Name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
            }
            return [string]$Key.GetValue($Name)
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
                    $related = $null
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
                    finally
                    {
                        if ($related -is [System.IDisposable]) { try { $related.Dispose() } catch { } }
                    }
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
                $safeMachine = @{
                    '%ProgramFiles%' = [Environment]::GetFolderPath('ProgramFiles')
                    '%ProgramFiles(x86)%' = [Environment]::GetFolderPath('ProgramFilesX86')
                    '%ProgramData%' = [Environment]::GetFolderPath('CommonApplicationData')
                    '%ALLUSERSPROFILE%' = $env:ALLUSERSPROFILE
                    '%CommonProgramFiles%' = [Environment]::GetFolderPath('CommonProgramFiles')
                    '%CommonProgramFiles(x86)%' = [Environment]::GetFolderPath('CommonProgramFilesX86')
                    '%SystemRoot%' = $env:SystemRoot
                    '%WINDIR%' = $env:WINDIR
                    '%SystemDrive%' = $env:SystemDrive
                    '%PUBLIC%' = $env:PUBLIC
                }
                foreach ($entry in $safeMachine.GetEnumerator())
                {
                    if ($entry.Value)
                    {
                        $Path = $Path -replace [regex]::Escape($entry.Key), $entry.Value.Replace('$', '$$')
                    }
                }
                # Reject remaining unknown per-user environment variables (such as %TEMP%) without breaking literal percent signs.
                if ($Path -match '%[A-Za-z_][A-Za-z0-9_()\-\.]*%') { return $null }
                return $Path
            }

            return [System.Environment]::ExpandEnvironmentVariables($Path)
        }

        function Test-PublisherEvidence($Key, $Rule, $Hive)
        {
            # Some bundles omit Publisher. Require a signed installer for this product instead.
            $isProfileTask = [bool](Get-Variable -Name ProfileOwner -ValueOnly -ErrorAction SilentlyContinue)
            foreach ($field in 'BundleCachePath', 'QuietUninstallString', 'UninstallString', 'CachedInstaller')
            {
                $command = if ($field -eq 'CachedInstaller')
                {
                    if (!$bundleFile -or $Key.PSChildName -notmatch '^\{[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}\}$') { continue }
                    if ($Hive)
                    {
                        Join-Path -Path $Hive.ProfilePath -ChildPath "AppData\Local\Package Cache\$($Key.PSChildName)\$bundleFile"
                    }
                    else
                    {
                        "$env:ProgramData\Package Cache\$($Key.PSChildName)\$bundleFile"
                    }
                }
                else
                {
                    Get-RegistryStringValue -Key $Key -Name $field -DoNotExpand:([bool]$Hive)
                }
                $command = Expand-CopyPath -Path $command -Hive $Hive
                if ($command -notmatch '^\s*"?([a-z]:\\[^":]+?\.exe)(?:"|\s|/|-|$)') { continue }
                $file = $Matches[1]
                if ($file -match '\\\.\.?(\\|$)') { continue }
                if ($Hive -and !$isProfileTask)
                {
                    $inOwnProfile = $file.StartsWith($Hive.ProfilePath + '\', [System.StringComparison]::OrdinalIgnoreCase)
                    $inProgramFiles = $false
                    foreach ($pfRoot in @([Environment]::GetFolderPath('ProgramFiles'), [Environment]::GetFolderPath('ProgramFilesX86')))
                    {
                        if ($pfRoot -and $file.StartsWith($pfRoot.TrimEnd('\') + '\', [System.StringComparison]::OrdinalIgnoreCase)) { $inProgramFiles = $true; break }
                    }
                    if (!$inOwnProfile -and !$inProgramFiles) { continue }
                }
                try
                {
                    $item = Get-Item -LiteralPath $file -Force -ErrorAction Stop
                    $product = $item.VersionInfo.ProductName
                    if (!$product) { continue }
                    if ($product -notmatch $Rule.Pattern)
                    {
                        # The entry may use the short form of the bundle's signed product name.
                        $short = $product -replace ' (Installer|Setup)(?= +(?:\d|\()|$)', ''
                        if ($short -notmatch $Rule.Pattern) { continue }
                    }
                    $signature = Get-AuthenticodeSignature -LiteralPath $file -ErrorAction Stop
                    if ($signature.Status -eq 'Valid' -and $signature.SignerCertificate -and $signature.SignerCertificate.GetNameInfo('SimpleName', $false) -match $Rule.Publisher) { return $true }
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

                # Some installers, such as Python's, register an install for the whole PC under the account that ran them. For
                # a package from Intune that's the System account.
                $places.Add([pscustomobject]@{ Root = 'Registry::HKEY_USERS\S-1-5-18'; Hive = $null })
            }
            foreach ($hive in @($Hives))
            {
                if ($hive) { $places.Add([pscustomobject]@{ Root = $hive.Root; Hive = $hive }) }
            }

            $isProfileTask = [bool](Get-Variable -Name ProfileOwner -ValueOnly -ErrorAction SilentlyContinue)
            $hasLeftoverCheck = !$isProfileTask -and ($null -ne (Get-Command -Name 'Test-ProfileLeftover' -ErrorAction SilentlyContinue))

            foreach ($place in $places)
            {
                $hive = $place.Hive
                $root = $place.Root
                $mountedHere = $false
                if ($hive -and !$root)
                {
                    if (!(Mount-UserHive -Hive $hive)) { continue }
                    $root = $hive.Root
                    $mountedHere = [bool]$hive.Loaded
                }
                if (!$root) { continue }

                try
                {
                    $codes = Get-ProductCodes $hive
                    foreach ($path in 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', 'SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall')
                    {
                        $keys = @()
                        try { $keys = @(Get-ChildItem -LiteralPath "$root\$path" -ErrorAction Stop) }
                        catch [System.Management.Automation.ItemNotFoundException] { continue }
                        catch { $scanProblems.Add('Could not enumerate an Installed apps registry location.'); continue }
                        try
                        {
                            foreach ($key in $keys)
                            {
                                try
                                {
                                    $name = [string]$key.GetValue('DisplayName')
                                    if (!$name -or $key.GetValue('SystemComponent') -eq 1 -or $key.GetValue('ParentKeyName')) { continue }
                                    $msi = $key.GetValue('WindowsInstaller') -eq 1
                                    $publisher = ([string]$key.GetValue('Publisher')).Trim()
                                    $matchedByCode = $msi -and $codes.Contains($key.PSChildName)
                                    $rule = $null
                                    foreach ($candidate in $nameRules)
                                    {
                                        if ($candidate.Type -and ($candidate.Type -eq 'MSI') -ne $msi) { continue }
                                        if ($name -notmatch $candidate.Pattern) { continue }
                                        if (!$matchedByCode -and $candidate.Publisher)
                                        {
                                            if ($publisher -and $publisher -notmatch $candidate.Publisher) { continue }
                                            if (!$publisher -and !($entryKey -and $key.PSChildName -eq $entryKey) -and !(Test-PublisherEvidence $key $candidate $hive)) { continue }
                                        }
                                        $rule = $candidate
                                        break
                                    }
                                    if (!$matchedByCode -and !$rule) { continue }

                                    $doNotExpand = [bool]$hive
                                    [pscustomobject]@{
                                        Name = $name
                                        Version = [string]$key.GetValue('DisplayVersion')
                                        Key = $key.PSPath
                                        Code = $key.PSChildName
                                        Msi = $msi
                                        UninstallString = Get-RegistryStringValue -Key $key -Name 'UninstallString' -DoNotExpand:$doNotExpand
                                        QuietUninstallString = Get-RegistryStringValue -Key $key -Name 'QuietUninstallString' -DoNotExpand:$doNotExpand
                                        BundleCachePath = Get-RegistryStringValue -Key $key -Name 'BundleCachePath' -DoNotExpand:$doNotExpand
                                        InstallLocation = (Get-RegistryStringValue -Key $key -Name 'InstallLocation' -DoNotExpand:$doNotExpand).Trim().Trim('"').TrimEnd('\')
                                        Rule = $rule
                                        Hive = $hive
                                    }
                                }
                                catch { $scanProblems.Add('Could not read an Installed apps entry.') }
                            }
                        }
                        finally
                        {
                            foreach ($key in $keys)
                            {
                                if ($key -is [System.IDisposable]) { try { $key.Dispose() } catch { } }
                            }
                        }
                    }

                    if ($hive -and $hasLeftoverCheck -and $hive.PSObject.Properties['HasLeftovers'])
                    {
                        $hive.HasLeftovers = [bool](Test-ProfileLeftover $hive)
                    }
                }
                finally
                {
                    if ($mountedHere)
                    {
                        Dismount-UserHive -Hives @($hive)
                    }
                }
            }
        }

        function Get-InstalledMsix
        {
            $targets = Get-Variable -Name msixPackages -ValueOnly -ErrorAction SilentlyContinue
            if (!$targets -or @($targets).Count -eq 0) { return }

            $isProfileTask = [bool](Get-Variable -Name ProfileOwner -ValueOnly -ErrorAction SilentlyContinue)
            $provisionedList = $null
            $provisionedFamilies = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
            if (!$isProfileTask)
            {
                try
                {
                    $provisionedList = @(Get-AppxProvisionedPackage -Online -ErrorAction Stop)
                    foreach ($provItem in $provisionedList)
                    {
                        # A provisioned bundle has another version and architecture in its name than the copies people get, so
                        # only the parts that make up the package family are compared: the name and the publisher's ID.
                        $parts = ([string]$provItem.PackageName).Split('_')
                        if ($parts.Count -ge 2) { $null = $provisionedFamilies.Add("$($parts[0])_$($parts[-1])") }
                    }
                }
                catch
                {
                    if ($scope -eq 'All')
                    {
                        $scanProblems.Add("Could not enumerate provisioned MSIX packages: $($_.Exception.Message)")
                    }
                }
            }

            try
            {
                $installed = if ($isProfileTask) { @(Get-AppxPackage -ErrorAction Stop) } else { @(Get-AppxPackage -AllUsers -ErrorAction Stop) }
                foreach ($pkg in $installed)
                {
                    $matched = $false
                    foreach ($pattern in $targets)
                    {
                        if ($pkg.Name -like $pattern -or $pkg.PackageFamilyName -like $pattern) { $matched = $true; break }
                    }
                    if (!$matched) { continue }

                    if ($scope -eq 'User' -and !$isProfileTask)
                    {
                        if ($pkg.PackageFamilyName -and $provisionedFamilies.Contains([string]$pkg.PackageFamilyName)) { continue }
                        foreach ($userInfo in @($pkg.PackageUserInformation))
                        {
                            if (!$userInfo) { continue }
                            if ($userInfo.PSObject.Properties['InstallState'] -and ([string]$userInfo.InstallState -in 'Staged', 'NotInstalled')) { continue }
                            $sid = if ($userInfo.UserSecurityId) { [string]$userInfo.UserSecurityId.Sid } else { '' }
                            if ($sid -notmatch '^S-1-(5-21|12-1)(-\d+){4}$') { continue }
                            [pscustomobject]@{
                                Name = [string]$pkg.Name
                                Version = [string]$pkg.Version
                                PackageFullName = [string]$pkg.PackageFullName
                                Kind = 'Appx'
                                Scope = 'User'
                                UserSid = $sid
                            }
                        }
                    }
                    else
                    {
                        $userSids = [System.Collections.Generic.List[string]]::new()
                        if (!$isProfileTask -and $pkg.PSObject.Properties['PackageUserInformation'])
                        {
                            foreach ($userInfo in @($pkg.PackageUserInformation))
                            {
                                if (!$userInfo) { continue }
                                if ($userInfo.PSObject.Properties['InstallState'] -and ([string]$userInfo.InstallState -in 'Staged', 'NotInstalled')) { continue }
                                $sid = if ($userInfo.UserSecurityId) { [string]$userInfo.UserSecurityId.Sid } else { '' }
                                if ($sid -match '^S-1-(5-21|12-1)(-\d+){4}$' -and !$userSids.Contains($sid)) { $userSids.Add($sid) }
                            }
                        }
                        [pscustomobject]@{
                            Name = [string]$pkg.Name
                            Version = [string]$pkg.Version
                            PackageFullName = [string]$pkg.PackageFullName
                            Kind = 'Appx'
                            Scope = if ($isProfileTask) { 'User' } else { 'AllUsers' }
                            UserSid = $null
                            UserSids = $userSids.ToArray()
                        }
                    }
                }
            }
            catch { $scanProblems.Add("Could not enumerate MSIX packages: $($_.Exception.Message)") }

            if ($scope -eq 'All' -and !$isProfileTask -and $null -ne $provisionedList)
            {
                foreach ($prov in $provisionedList)
                {
                    $matched = $false
                    foreach ($pattern in $targets)
                    {
                        if ($prov.DisplayName -like $pattern -or $prov.PackageName -like $pattern) { $matched = $true; break }
                    }
                    if (!$matched) { continue }
                    [pscustomobject]@{
                        Name = [string]$prov.DisplayName
                        Version = [string]$prov.Version
                        PackageFullName = [string]$prov.PackageName
                        Kind = 'Provisioned'
                        Scope = 'Machine'
                        UserSid = $null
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
            try
            {
                $dir = Split-Path -Path $logFile -Parent
                if ($dir -and !(Test-Path -LiteralPath $dir -PathType Container -ErrorAction SilentlyContinue))
                {
                    $null = New-Item -Path $dir -ItemType Directory -Force -ErrorAction SilentlyContinue
                }
                if ([System.IO.File]::Exists($logFile))
                {
                    $info = [System.IO.FileInfo]::new($logFile)
                    if ($info.Length -ge 1048576)
                    {
                        $backup = [System.IO.Path]::ChangeExtension($logFile, '.lo_')
                        if ([System.IO.File]::Exists($backup)) { [System.IO.File]::Delete($backup) }
                        [System.IO.File]::Move($logFile, $backup)
                    }
                }
                Add-Content -LiteralPath $logFile -Value ('{0:yyyy-MM-dd HH:mm:ss}  {1}' -f (Get-Date), $Message) -Encoding UTF8 -ErrorAction SilentlyContinue
            }
            catch { }
        }

        function Add-FailureReason([System.String]$Reason)
        {
            if ([string]::IsNullOrWhiteSpace($Reason)) { return }
            $list = Get-Variable -Name failureReasons -ValueOnly -ErrorAction SilentlyContinue
            if ($null -ne $list -and !$list.Contains($Reason)) { $list.Add($Reason) }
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

            $match = [System.Text.RegularExpressions.Regex]::Match($text, '^([^"\r\n]+?\.exe)(?=$|\s|/|-)(\s*(.*))?$', 'IgnoreCase')
            if ($match.Success)
            {
                $candidate = $match.Groups[1].Value
                $rest = $match.Groups[3].Value.Trim()
                if ($rest -and $candidate -notmatch '(^|\\)(?:rundll32|cmd|powershell|msiexec)\.exe$' -and $rest -match '^[^:/-][^:"\r\n]*\\[^:"\r\n]*\.exe(?=$|\s|/|-)')
                {
                    $greedy = [System.Text.RegularExpressions.Regex]::Match($text, '^([^"\r\n]+\.exe)(?=$|\s|/|-)(\s*(.*))?$', 'IgnoreCase')
                    if ($greedy.Success)
                    {
                        return [pscustomobject]@{ FilePath = $greedy.Groups[1].Value; Arguments = $greedy.Groups[3].Value.Trim() }
                    }
                }
                return [pscustomobject]@{ FilePath = $candidate; Arguments = $rest }
            }
            $parts = [System.Text.RegularExpressions.Regex]::Split($text, '\s+', 2)
            return [pscustomobject]@{ FilePath = $parts[0]; Arguments = $(if ($parts.Count -gt 1) { $parts[1].Trim() } else { '' }) }
        }

        function Test-HasSilentSwitch([System.String]$Arguments)
        {
            if ([string]::IsNullOrWhiteSpace($Arguments)) { return $false }
            return $Arguments -match '(?i)(?:^|\s)(?:/(?:s|q|qn|qb[!-]*|quiet|silent|verysilent|passive|unattended)\b|--?(?:silent|quiet|verysilent|unattended|force-uninstall|uninstall-silent)\b|-[sq]\b|--mode\s+unattended\b)'
        }

        function Split-ArgumentTokens([System.String]$Arguments)
        {
            if ([string]::IsNullOrWhiteSpace($Arguments)) { return @() }
            $tokens = [System.Collections.Generic.List[string]]::new()
            foreach ($m in [regex]::Matches($Arguments, '(?:[^\s"]+|"[^"]*")+(?=\s|$)'))
            {
                if ($m.Value) { $tokens.Add($m.Value) }
            }
            return @($tokens)
        }

        function Merge-UninstallArguments([System.String]$ExistingArgs, [System.String]$RuleArgs, [switch]$UserScope)
        {
            $ruleTokens = @(Split-ArgumentTokens $RuleArgs | Where-Object { !$UserScope -or ($_ -notmatch '(?i)^(?:/allusers|--system-level)$') })
            $existingTokens = @(Split-ArgumentTokens $ExistingArgs)
            $preserved = [System.Collections.Generic.List[string]]::new()
            $seen = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)

            foreach ($tok in $existingTokens)
            {
                if ($UserScope -and $tok -match '(?i)^(?:/allusers|--system-level)$') { continue }
                if ($tok -match '(?i)^(?:/currentuser|/allusers|--user-level|--system-level|--uninstall|/uninstall|uninstall|--remove|/remove|-removeonly|/removeonly|/cleanup|-cleanup|-runfromtemp|/runfromtemp|-uninst|/uninst|--force-uninstall|--multi-install|--chrome|--brave|--vivaldi|--verbose-logging|[-/][xu]|[-/]l0x[0-9a-f]+)$')
                {
                    if ($seen.Add($tok)) { $preserved.Add($tok) }
                }
            }

            foreach ($tok in $ruleTokens)
            {
                if ($seen.Add($tok)) { $preserved.Add($tok) }
            }

            return [pscustomobject]@{
                Merged = ($preserved -join ' ').Trim()
                PlainRule = ($ruleTokens -join ' ').Trim()
            }
        }

        function Test-UserFolder([System.String]$Folder, [System.String]$ProfilePath)
        {
            # The app's own folder in a profile, such as AppData\Local\Programs\Contoso: never the profile, a known folder or one Windows shares.
            if (!$Folder -or !$Folder.StartsWith($ProfilePath + '\', [System.StringComparison]::OrdinalIgnoreCase)) { return $false }
            $relative = $Folder.Substring($ProfilePath.Length + 1).TrimEnd('\')
            $parts = @($relative.Split('\') | Where-Object { $_ })
            if ($relative -notmatch '^AppData\\(Local|LocalLow|Roaming)\\' -or $parts.Count -lt 3 -or $parts -contains '..' -or $parts -contains '.') { return $false }
            if ($relative -match '^AppData\\(Local|LocalLow|Roaming)\\(Programs|Microsoft|Packages|Temp)$') { return $false }
            if ($relative -match '^AppData\\(Local|LocalLow|Roaming)\\Microsoft\\(WindowsApps|Windows)(\\|$)') { return $false }
            if ($relative -match '^AppData\\Local\\Programs\\Common$') { return $false }
            return $true
        }

        function Test-MachineFolder([System.String]$Folder)
        {
            if (!$Folder -or $Folder -match '\\\.\.?(\\|$)') { return $false }
            foreach ($root in @($env:ProgramFiles, ${env:ProgramFiles(x86)}, $env:ProgramData))
            {
                if (!$root) { continue }
                $prefix = $root.TrimEnd('\') + '\'
                if (!$Folder.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)) { continue }
                $relative = $Folder.Substring($prefix.Length).TrimEnd('\')
                if (!$relative) { return $false }
                if ($relative -match '^(Common Files|Microsoft|Package Cache|Reference Assemblies|Uninstall Information)$') { return $false }
                if ($relative -match '^(WindowsApps|Windows Defender|Windows Defender Advanced Threat Protection|Windows NT|WindowsPowerShell|ModifiableWindowsApps|Windows Security)(\\|$)') { return $false }
                return $true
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
                if ($file -match '^[a-z]:\\' -and $file -notmatch '(^|\\)(?:msiexec|rundll32|cmd|powershell)(\.exe)?$') { return Split-Path -Path $file -Parent -ErrorAction SilentlyContinue }
            }

            return $null
        }

        function Stop-AppProcess([System.String]$Within, [System.String]$Folder)
        {
            # The processes the package closes, only those running from $Within when it's given, and anything running from $Folder.
            $allProcesses = @(Get-Process -ErrorAction SilentlyContinue)
            $stopped = [System.Collections.Generic.List[object]]::new()
            try
            {
                foreach ($process in $allProcesses)
                {
                    if (!$process -or $process.Id -eq $PID) { continue }
                    if ($protectedProcesses -contains $process.ProcessName) { continue }
                    $path = [System.String]$process.Path
                    $named = $processNames -contains $process.ProcessName -and (!$Within -or $path.StartsWith($Within + '\', [System.StringComparison]::OrdinalIgnoreCase))
                    $inFolder = $Folder -and $path.StartsWith($Folder + '\', [System.StringComparison]::OrdinalIgnoreCase)
                    if ($named -or $inFolder)
                    {
                        Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
                        $stopped.Add($process)
                    }
                }
                if ($stopped.Count -gt 0)
                {
                    $deadline = [System.Diagnostics.Stopwatch]::StartNew()
                    foreach ($proc in $stopped)
                    {
                        $remainingMs = [int](3000 - $deadline.ElapsedMilliseconds)
                        if ($remainingMs -le 0) { break }
                        try { $null = $proc.WaitForExit([Math]::Min(1000, $remainingMs)) } catch { }
                    }
                }
            }
            finally
            {
                foreach ($process in $allProcesses)
                {
                    if ($process -is [System.IDisposable]) { try { $process.Dispose() } catch { } }
                }
            }
        }

        function Start-Uninstaller([System.String]$FilePath, [System.String]$Arguments)
        {
            Write-Log "Running $FilePath $(if ($Arguments) { $Arguments } else { '(no arguments)' })"
            $psi = [System.Diagnostics.ProcessStartInfo]::new()
            $psi.FileName = $FilePath
            if ($Arguments) { $psi.Arguments = $Arguments }
            $psi.UseShellExecute = $false
            $psi.CreateNoWindow = $true
            $psi.WindowStyle = [System.Diagnostics.ProcessWindowStyle]::Hidden
            $workDir = Split-Path -Path $FilePath -Parent
            if ($workDir -and (Test-Path -LiteralPath $workDir -PathType Container -ErrorAction SilentlyContinue))
            {
                $psi.WorkingDirectory = $workDir
            }

            $process = $null
            try
            {
                $process = [System.Diagnostics.Process]::Start($psi)
                if (!$process) { throw 'Process did not start.' }
            }
            catch
            {
                Write-Log "Could not start the uninstaller. $($_.Exception.Message)"
                Add-FailureReason "Could not start uninstaller ($(Split-Path -Path $FilePath -Leaf)): $($_.Exception.Message)"
                return $null
            }

            try
            {
                if (!$process.WaitForExit($uninstallMinutes * 60000))
                {
                    try
                    {
                        $killPsi = [System.Diagnostics.ProcessStartInfo]::new("$env:WINDIR\System32\taskkill.exe", "/PID $($process.Id) /T /F")
                        $killPsi.UseShellExecute = $false
                        $killPsi.CreateNoWindow = $true
                        $killProc = [System.Diagnostics.Process]::Start($killPsi)
                        if ($killProc) { $null = $killProc.WaitForExit(15000); $killProc.Dispose() }
                    }
                    catch { }
                    Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
                    Write-Log "Stopped it: still running after $uninstallMinutes minutes."
                    Add-FailureReason "Uninstaller timed out after $uninstallMinutes minutes (exit 1460)."
                    return 1460
                }

                $code = $process.ExitCode
                Write-Log "It finished with exit code $code."
                # Only Windows Installer defines these as already absent. Still verify the key.
                if ($FilePath -eq "$env:WINDIR\System32\msiexec.exe" -and $code -in 1605, 1614) { return 0 }
                # Map WiX Burn HRESULT forms of 1618 (busy) and 3010 (reboot required).
                if ($code -eq -2147023278) { return 1618 }
                if ($code -eq -2147021886) { return 3010 }
                return $code
            }
            finally
            {
                if ($process) { $process.Dispose() }
            }
        }

        function Test-MachineExecutable([string]$File, $Rule = $null)
        {
            # Require a local executable whose contents and containing directory ordinary users cannot replace.
            if ($File -notmatch '^[a-z]:\\[^:]+\.exe$' -or $File -match '\\\.\.?(\\|$)')
            {
                Write-Log "Rejected uninstaller '$File': not a local .exe path."
                return $false
            }
            $trusted = 'S-1-5-18', 'S-1-5-32-544', 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464'
            try
            {
                $sidType = [System.Security.Principal.SecurityIdentifier]
                $item = Get-Item -LiteralPath $File -Force -ErrorAction Stop
                if ($item -isnot [System.IO.FileInfo])
                {
                    Write-Log "Rejected uninstaller '$File': target is not a file."
                    return $false
                }
                $needsSignedOwnerCheck = $false
                $untrustedOwnerSid = $null
                $untrustedOwnerPath = $null
                $userOwned = $false
                $depth = 0
                while ($item)
                {
                    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)
                    {
                        Write-Log "Rejected uninstaller '$File': reparse point at '$($item.FullName)'."
                        return $false
                    }
                    $acl = Get-Acl -LiteralPath $item.FullName -ErrorAction Stop
                    $ownerSid = $acl.GetOwner($sidType).Value
                    if ($ownerSid -notin $trusted)
                    {
                        # Under CIS/STIG Object-Creator policy (nodefaultadminowner=1), admin installs are owned by an individual user SID.
                        # Allow this only when the DACL chain is fully locked down AND the file has a valid Authenticode signature matching the publisher.
                        if ($ownerSid -match '\AS-1-(?:5-21|12-1)(?:-[0-9]{1,10}){4}\z')
                        {
                            $needsSignedOwnerCheck = $true
                            if (!$untrustedOwnerSid) { $untrustedOwnerSid = $ownerSid; $untrustedOwnerPath = $item.FullName }
                        }
                        else
                        {
                            Write-Log "Rejected uninstaller '$File': untrusted owner $ownerSid on '$($item.FullName)'."
                            return $false
                        }
                    }
                    $rules = @($acl.GetAccessRules($true, $true, $sidType))
                    if ($rules.Count -eq 0)
                    {
                        Write-Log "Rejected uninstaller '$File': empty or null DACL on '$($item.FullName)'."
                        return $false
                    }
                    # Delete, delete children, write ACL, take ownership, and unmapped GENERIC_ALL (0x10000000).
                    # Also check write access and unmapped GENERIC_WRITE (0x40000000) at the file and its parent.
                    # A drive's root can't be deleted, and a freshly formatted drive gives everyone who signs in that right.
                    $mask = if ($depth -gt 0 -and !$item.Parent) { 0x100C0040 } else { 0x100D0040 }
                    if ($depth -lt 2) { $mask = $mask -bor 0x40000116 }
                    # What a user owns may be something they made themselves, unless users can't add anything to the folder it's in.
                    if ($userOwned) { $mask = $mask -bor 0x40000006 }
                    foreach ($ace in $rules)
                    {
                        if ($ace.AccessControlType -ne 'Allow' -or ($ace.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly)) { continue }
                        if (([int]$ace.FileSystemRights -band $mask) -and $ace.IdentityReference.Value -notin $trusted)
                        {
                            Write-Log "Rejected uninstaller '$File': untrusted principal $($ace.IdentityReference.Value) has rights 0x$(([int]$ace.FileSystemRights).ToString('X')) on '$($item.FullName)'."
                            return $false
                        }
                    }
                    $userOwned = $ownerSid -notin $trusted
                    $item = if ($depth -eq 0) { $item.Directory } else { $item.Parent }
                    $depth++
                }
                if ($needsSignedOwnerCheck)
                {
                    $publisherPattern = if ($Rule -and $Rule.Publisher) { [string]$Rule.Publisher } else { '' }
                    if (!$publisherPattern)
                    {
                        Write-Log "Rejected uninstaller '$File': individual owner $untrustedOwnerSid on '$untrustedOwnerPath' with no publisher rule to verify signature."
                        return $false
                    }
                    $sig = Get-AuthenticodeSignature -LiteralPath $File -ErrorAction Stop
                    if ($sig.Status -ne 'Valid' -or !$sig.SignerCertificate -or ($sig.SignerCertificate.GetNameInfo('SimpleName', $false) -notmatch $publisherPattern))
                    {
                        Write-Log "Rejected uninstaller '$File': individual owner $untrustedOwnerSid on '$untrustedOwnerPath' and signature did not match publisher (status: $($sig.Status))."
                        return $false
                    }
                }
                return $true
            }
            catch
            {
                Write-Log "Rejected uninstaller '$File': could not inspect permissions ($($_.Exception.Message))."
                return $false
            }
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
            $msiAdditional = if ($Copy.Rule -and $Copy.Rule.Type -ne 'EXE') { [string]$Copy.Rule.AdditionalArguments } else { '' }
            if ($Copy.Msi -and $Copy.Code -match '^\{[0-9A-Fa-f]{8}(?:-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}\}$')
            {
                return Start-Uninstaller -FilePath "$env:WINDIR\System32\msiexec.exe" -Arguments ("/x $($Copy.Code) /qn /norestart REBOOT=ReallySuppress $msiAdditional").Trim()
            }

            # Prefer the registered quiet command with its own arguments. If unavailable or unsuccessful,
            # fall back to the original command preserving context-critical flags merged with package silent switches,
            # then plain package switches, then this installation's own cached bootstrapper.
            $candidates = [System.Collections.Generic.List[object]]::new()
            if ($Copy.QuietUninstallString) { $candidates.Add([pscustomobject]@{ CommandLine = [string]$Copy.QuietUninstallString; Mode = 'Quiet' }) }
            if ($Copy.UninstallString)
            {
                $candidates.Add([pscustomobject]@{ CommandLine = [string]$Copy.UninstallString; Mode = 'Merge' })
                if ($Copy.Rule -and $Copy.Rule.Arguments)
                {
                    $candidates.Add([pscustomobject]@{ CommandLine = [string]$Copy.UninstallString; Mode = 'Replace' })
                }
            }
            if ($Copy.Rule -and $Copy.Rule.Arguments)
            {
                if ($Copy.BundleCachePath) { $candidates.Add([pscustomobject]@{ CommandLine = '"' + $Copy.BundleCachePath.Trim('"') + '"'; Mode = 'Replace' }) }
                $cache = Get-BundleFolder $Copy
                if ($cache -and $bundleFile -match '^[^\\/:]+\.exe$') { $candidates.Add([pscustomobject]@{ CommandLine = '"' + $cache + '\' + $bundleFile + '"'; Mode = 'Replace' }) }
            }
            $attempted = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
            $last = $null
            $skippedInteractive = $false
            $skippedUnprotected = $false
            foreach ($candidate in $candidates)
            {
                $commandLine = $candidate.CommandLine
                if (!$commandLine) { continue }
                $command = Split-Command $commandLine
                if ($command.FilePath -match '(^|\\)msiexec(\.exe)?$' -and $commandLine -match '\{[0-9A-Fa-f]{8}(?:-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}\}')
                {
                    $file = "$env:WINDIR\System32\msiexec.exe"
                    $arguments = ("/x $($Matches[0]) /qn /norestart REBOOT=ReallySuppress $msiAdditional").Trim()
                }
                else
                {
                    $file = Expand-CopyPath -Path $command.FilePath -Hive $Copy.Hive
                    if (!$file -or $file -notmatch '^[a-z]:\\[^:]+\.exe$') { continue }
                    if (!(Test-Path -LiteralPath $file -PathType Leaf -ErrorAction SilentlyContinue))
                    {
                        # A 32-bit installer that ran as System wrote System32, but Windows put its files in SysWOW64.
                        $redirected = $file -replace '\\system32\\(?=config\\systemprofile\\)', '\SysWOW64\'
                        if ($redirected -eq $file -or !(Test-Path -LiteralPath $redirected -PathType Leaf -ErrorAction SilentlyContinue)) { continue }
                        $file = $redirected
                    }
                    if (!$Copy.Hive -and !(Test-MachineExecutable $file $Copy.Rule))
                    {
                        Write-Log "Skipped an unprotected or unreadable uninstaller: $file"
                        $skippedUnprotected = $true
                        continue
                    }

                    $isRundll = $file -match '(^|\\)rundll32\.exe$'
                    $hasRuleArgs = $Copy.Rule -and $null -ne $Copy.Rule.Arguments -and ![string]::IsNullOrWhiteSpace([string]$Copy.Rule.Arguments)
                    if ($candidate.Mode -eq 'Quiet' -or $isRundll)
                    {
                        $baseArgs = $command.Arguments
                        if ($isRundll -and $candidate.Mode -ne 'Quiet' -and !(Test-HasSilentSwitch $baseArgs))
                        {
                            Write-Log "Skipped interactive rundll32 uninstaller without silent switches: $file"
                            $skippedInteractive = $true
                            continue
                        }
                    }
                    elseif ($hasRuleArgs)
                    {
                        $merged = Merge-UninstallArguments -ExistingArgs $command.Arguments -RuleArgs ([string]$Copy.Rule.Arguments) -UserScope:([bool]$Copy.Hive)
                        $baseArgs = if ($candidate.Mode -eq 'Merge') { $merged.Merged } else { $merged.PlainRule }
                    }
                    else
                    {
                        # Never invoke an interactive UninstallString with no silent switch (would hang 15 minutes in Session 0).
                        if (!(Test-HasSilentSwitch $command.Arguments) -and !(Test-HasSilentSwitch $additional))
                        {
                            Write-Log "Skipped interactive uninstaller without silent switches: $file"
                            $skippedInteractive = $true
                            continue
                        }
                        $baseArgs = $command.Arguments
                    }
                    $arguments = "$baseArgs $additional".Trim()
                }
                if (!$attempted.Add("$file|$arguments")) { continue }
                $last = Start-Uninstaller -FilePath $file -Arguments $arguments
                if ($null -ne $last -and ($doneExitCodes -contains $last -or $last -in 1460, 1618)) { return $last }
                if ($Copy.Key -and !(Test-Path -LiteralPath $Copy.Key -ErrorAction Stop)) { break }
            }
            if (!$attempted.Count)
            {
                if ($skippedInteractive)
                {
                    Add-FailureReason "No silent uninstall switches available for $(Get-CopyName $Copy)."
                }
                elseif ($skippedUnprotected)
                {
                    Add-FailureReason "Uninstaller rejected as unprotected for $(Get-CopyName $Copy)."
                }
                else
                {
                    Add-FailureReason "No suitable uninstaller found for $(Get-CopyName $Copy)."
                }
                Write-Log 'No suitable uninstaller was found.'
            }
            return $last
        }

        function Remove-MsixPackage($Package)
        {
            if (!$Package -or !$Package.PackageFullName) { return $false }
            try
            {
                if ($Package.Kind -eq 'Provisioned')
                {
                    Write-Log "Removing provisioned MSIX package $($Package.PackageFullName)"
                    $null = Remove-AppxProvisionedPackage -Online -PackageName $Package.PackageFullName -ErrorAction Stop
                }
                elseif ($Package.Scope -eq 'AllUsers')
                {
                    Write-Log "Removing MSIX package $($Package.PackageFullName) for all users"
                    try
                    {
                        $null = Remove-AppxPackage -Package $Package.PackageFullName -AllUsers -ErrorAction Stop
                    }
                    catch
                    {
                        $fallbackSids = if ($Package.PSObject.Properties['UserSids']) { @($Package.UserSids | Where-Object { $_ }) } else { @() }
                        if ($fallbackSids.Count -eq 0) { throw }
                        foreach ($uSid in $fallbackSids)
                        {
                            Write-Log "Retrying MSIX removal of $($Package.PackageFullName) for user $uSid"
                            $null = Remove-AppxPackage -Package $Package.PackageFullName -User $uSid -ErrorAction Stop
                        }
                    }
                }
                elseif ($Package.UserSid)
                {
                    Write-Log "Removing MSIX package $($Package.PackageFullName) for user $($Package.UserSid)"
                    $null = Remove-AppxPackage -Package $Package.PackageFullName -User $Package.UserSid -ErrorAction Stop
                }
                else
                {
                    Write-Log "Removing MSIX package $($Package.PackageFullName)"
                    $null = Remove-AppxPackage -Package $Package.PackageFullName -ErrorAction Stop
                }
                return $true
            }
            catch
            {
                Write-Log "Could not remove MSIX package $($Package.PackageFullName): $($_.Exception.Message)"
                Add-FailureReason "MSIX removal failed for $($Package.Name): $($_.Exception.Message)"
                return $false
            }
        }

        function Get-CleanupItem([string]$Path)
        {
            # A normal-looking directory can sit underneath a junction. Never follow it during cleanup.
            if ($Path -match '%[A-Za-z_][A-Za-z0-9_()\-\.]*%')
            {
                $Path = [System.Environment]::ExpandEnvironmentVariables($Path)
            }
            if ($Path -notmatch '^[a-z]:\\[^:]+$' -or $Path -match '\\\.\.?(\\|$)') { throw 'Invalid cleanup path.' }
            $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
            if ($item.PSIsContainer)
            {
                if ($null -eq $item.Parent) { throw 'Refusing to remove a drive.' }
                $cleanFull = $item.FullName.TrimEnd('\')
                $usersRoot = if ($env:PUBLIC) { Split-Path -Path $env:PUBLIC -Parent } else { '' }
                $protectedRoots = @(
                    $env:WINDIR, $env:SystemRoot,
                    $(if ($env:WINDIR) { Join-Path $env:WINDIR 'System32' }),
                    $(if ($env:WINDIR) { Join-Path $env:WINDIR 'SysWOW64' }),
                    $env:ProgramFiles, ${env:ProgramFiles(x86)}, $env:CommonProgramFiles, ${env:CommonProgramFiles(x86)},
                    $env:ProgramData, $env:ALLUSERSPROFILE, $env:PUBLIC, $usersRoot,
                    ([System.IO.Path]::GetTempPath()),
                    $(if ($env:ProgramData) { Join-Path $env:ProgramData 'Microsoft' }),
                    $(if ($env:ProgramData) { Join-Path $env:ProgramData 'Package Cache' }),
                    $(if ($env:ProgramFiles) { Join-Path $env:ProgramFiles 'Common Files' }),
                    $(if ($env:ProgramFiles) { Join-Path $env:ProgramFiles 'Microsoft' }),
                    $(if ($env:ProgramFiles) { Join-Path $env:ProgramFiles 'WindowsApps' }),
                    $(if ($env:ProgramFiles) { Join-Path $env:ProgramFiles 'Windows Defender' }),
                    $(if (${env:ProgramFiles(x86)}) { Join-Path ${env:ProgramFiles(x86)} 'Common Files' }),
                    $(if (${env:ProgramFiles(x86)}) { Join-Path ${env:ProgramFiles(x86)} 'Microsoft' }),
                    $(if (${env:ProgramFiles(x86)}) { Join-Path ${env:ProgramFiles(x86)} 'Microsoft Intune Management Extension' })
                )
                foreach ($pRoot in $protectedRoots)
                {
                    if ($pRoot -and $cleanFull.Equals($pRoot.TrimEnd('\'), [System.StringComparison]::OrdinalIgnoreCase))
                    {
                        throw 'Refusing to remove a protected system root.'
                    }
                }
                if ($usersRoot -and $cleanFull.StartsWith($usersRoot.TrimEnd('\') + '\', [System.StringComparison]::OrdinalIgnoreCase))
                {
                    $relUser = $cleanFull.Substring($usersRoot.TrimEnd('\').Length + 1)
                    if ($relUser -match '^[^\\]+(?:\\(?:AppData(?:\\(?:Local(?:\\(?:Programs|Microsoft|Packages|Temp))?|LocalLow|Roaming(?:\\Microsoft)?))?|Desktop|Documents|Downloads|Pictures|Music|Videos|OneDrive[^\\]*))?$')
                    {
                        throw 'Refusing to remove a protected user profile folder.'
                    }
                }
            }
            $current = $item
            while ($current)
            {
                if ($current.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Refusing to follow a link.' }
                $current = if ($current -is [IO.FileInfo]) { $current.Directory } else { $current.Parent }
            }
            return $item
        }

        function Remove-SafeFileSystemItem([System.IO.FileSystemInfo]$Item)
        {
            if ($Item -is [System.IO.FileInfo])
            {
                if ($Item.Attributes -band [IO.FileAttributes]::ReadOnly)
                {
                    $Item.Attributes = $Item.Attributes -band (-bnot [IO.FileAttributes]::ReadOnly)
                }
                [System.IO.File]::Delete($Item.FullName)
                return
            }

            if ($Item.Attributes -band [IO.FileAttributes]::ReparsePoint)
            {
                # Never recurse into nested junctions or directory symlinks: remove only the reparse point itself.
                [System.IO.Directory]::Delete($Item.FullName, $false)
                return
            }

            foreach ($child in $Item.EnumerateFileSystemInfos())
            {
                Remove-SafeFileSystemItem -Item $child
            }
            if ($Item.Attributes -band [IO.FileAttributes]::ReadOnly)
            {
                $Item.Attributes = $Item.Attributes -band (-bnot [IO.FileAttributes]::ReadOnly)
            }
            [System.IO.Directory]::Delete($Item.FullName, $false)
        }

        function Remove-Leftover([string]$Path)
        {
            try
            {
                if ($Path -notmatch '^(Registry::HKEY_(LOCAL_MACHINE|CURRENT_USER|USERS|CLASSES_ROOT)|HKLM:|HKCU:)\\')
                {
                    if ($Path -match '%[A-Za-z_][A-Za-z0-9_()\-\.]*%')
                    {
                        $Path = [System.Environment]::ExpandEnvironmentVariables($Path)
                    }
                    if (!(Test-Path -LiteralPath $Path -ErrorAction Stop)) { return }
                    $item = Get-CleanupItem $Path
                    Remove-SafeFileSystemItem -Item $item
                }
                else
                {
                    if ($Path -match '^(?i)(?:Registry::HKEY_(?:LOCAL_MACHINE|CURRENT_USER|CLASSES_ROOT|USERS\\[^\\]+)|HKLM:|HKCU:)\\(?:SOFTWARE|SYSTEM|SAM|SECURITY|HARDWARE)(?:\\(?:Classes|Clients|Microsoft(?:\\Windows(?:\\CurrentVersion)?)?|Policies|RegisteredApplications|WOW6432Node(?:\\Microsoft(?:\\Windows(?:\\CurrentVersion)?)?)?))?\\?$')
                    {
                        throw 'Refusing to remove a protected registry key.'
                    }
                    if (!(Test-Path -LiteralPath $Path -ErrorAction Stop)) { return }
                    Remove-Item -LiteralPath $Path -Recurse -Force -ErrorAction Stop
                }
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
                if ($Path -match '%[A-Za-z_][A-Za-z0-9_()\-\.]*%')
                {
                    $Path = [System.Environment]::ExpandEnvironmentVariables($Path)
                }
                if (!(Test-Path -LiteralPath $Path -PathType Container -ErrorAction Stop)) { return }
                $folder = Get-CleanupItem $Path
                if (!(Get-ChildItem -LiteralPath $Path -Force -ErrorAction Stop))
                {
                    if ($folder.Attributes -band [IO.FileAttributes]::ReadOnly)
                    {
                        $folder.Attributes = $folder.Attributes -band (-bnot [IO.FileAttributes]::ReadOnly)
                    }
                    # A non-recursive delete also protects files added after the check.
                    [IO.Directory]::Delete($folder.FullName, $false)
                }
            }
            catch { $cleanupProblems.Add("Could not check or remove empty folder $Path. $($_.Exception.Message)") }
        }

        function Remove-Shortcut([System.String]$ProfilePath, [System.String]$Folder)
        {
            # Shortcuts in the profile that open something in the app's folder.
            $shell = New-Object -ComObject WScript.Shell
            try
            {
                $startMenu = Join-Path -Path $ProfilePath -ChildPath 'AppData\Roaming\Microsoft\Windows\Start Menu\Programs'
                $desktops = [System.Collections.Generic.List[string]]::new()
                $seenDesktops = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
                $shellDesktop = $null
                try
                {
                    $usfKey = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders', $false)
                    if ($usfKey)
                    {
                        try
                        {
                            $rawDesk = [string]$usfKey.GetValue('Desktop', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
                            if ($rawDesk)
                            {
                                $shellDesktop = [System.Environment]::ExpandEnvironmentVariables(($rawDesk -replace '(?i)%USERPROFILE%', $ProfilePath.Replace('$', '$$')))
                            }
                        }
                        finally { $usfKey.Dispose() }
                    }
                }
                catch { }
                foreach ($desk in @(
                    (Join-Path -Path $ProfilePath -ChildPath 'Desktop'),
                    $shellDesktop,
                    ([Environment]::GetFolderPath('DesktopDirectory'))
                ))
                {
                    if ($desk -and $desk.StartsWith($ProfilePath + '\', [System.StringComparison]::OrdinalIgnoreCase) -and $seenDesktops.Add($desk.TrimEnd('\')))
                    {
                        $desktops.Add($desk)
                    }
                }

                $places = [System.Collections.Generic.List[object]]::new()
                foreach ($desk in $desktops) { $places.Add([pscustomobject]@{ Path = $desk; Recurse = $false }) }
                $places.Add([pscustomobject]@{ Path = $startMenu; Recurse = $true })
                $places.Add([pscustomobject]@{ Path = (Join-Path -Path $ProfilePath -ChildPath 'AppData\Roaming\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar'); Recurse = $false })

                foreach ($place in $places)
                {
                    if (!(Test-Path -LiteralPath $place.Path -PathType Container -ErrorAction SilentlyContinue)) { continue }
                    $links = if ($place.Recurse)
                    {
                        @(Get-ChildItem -LiteralPath $place.Path -Filter '*.lnk' -File -Recurse -ErrorAction SilentlyContinue)
                    }
                    else
                    {
                        @(Get-ChildItem -LiteralPath $place.Path -Filter '*.lnk' -File -ErrorAction SilentlyContinue)
                    }
                    foreach ($link in $links)
                    {
                        try { $target = [System.String]$shell.CreateShortcut($link.FullName).TargetPath } catch { continue }
                        if (!$target.StartsWith($Folder + '\', [System.StringComparison]::OrdinalIgnoreCase)) { continue }
                        if ($link.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
                        try
                        {
                            if ($link.Attributes -band [IO.FileAttributes]::ReadOnly)
                            {
                                $link.Attributes = $link.Attributes -band (-bnot [IO.FileAttributes]::ReadOnly)
                            }
                            [System.IO.File]::Delete($link.FullName)
                            Write-Log "Deleted $($link.FullName)"
                        }
                        catch { $cleanupProblems.Add("Could not remove $($link.FullName). $($_.Exception.Message)") }
                        $parent = $link.DirectoryName
                        if ($parent.StartsWith($startMenu + '\', [System.StringComparison]::OrdinalIgnoreCase))
                        {
                            Remove-EmptyDirectory -Path $parent
                        }
                    }
                }
            }
            finally
            {
                if ($shell) { try { $null = [System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell) } catch { } }
            }
        }

        function Remove-StartupEntry($Hive, [System.String]$Folder)
        {
            $run = "$($Hive.Root)\Software\Microsoft\Windows\CurrentVersion\Run"
            if (!(Test-Path -LiteralPath $run -ErrorAction SilentlyContinue)) { return }
            $runKey = $null
            $writableKey = $false
            if ($Hive.Root -eq 'Registry::HKEY_CURRENT_USER')
            {
                $runKey = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Run', $true)
                $writableKey = $null -ne $runKey
            }
            elseif ($Hive.Root -match '^Registry::HKEY_USERS\\(.+)$')
            {
                $runKey = [Microsoft.Win32.Registry]::Users.OpenSubKey("$($Matches[1])\Software\Microsoft\Windows\CurrentVersion\Run", $true)
                $writableKey = $null -ne $runKey
            }
            else
            {
                $runKey = Get-Item -LiteralPath $run -ErrorAction SilentlyContinue
            }
            if (!$runKey) { return }
            try
            {
                foreach ($valueName in @($runKey.GetValueNames()))
                {
                    if ([string]::IsNullOrEmpty($valueName)) { continue }
                    try
                    {
                        $data = Get-RegistryStringValue -Key $runKey -Name $valueName -DoNotExpand
                        $exePath = Expand-CopyPath -Path (Split-Command $data).FilePath -Hive $Hive
                        if ($exePath -and $exePath.StartsWith($Folder + '\', [System.StringComparison]::OrdinalIgnoreCase))
                        {
                            if ($writableKey -and $runKey -is [Microsoft.Win32.RegistryKey])
                            {
                                $runKey.DeleteValue($valueName, $false)
                            }
                            else
                            {
                                Remove-ItemProperty -LiteralPath $run -Name $valueName -ErrorAction Stop
                            }
                            Write-Log "Removed the startup entry $valueName"
                        }
                    }
                    catch { $cleanupProblems.Add("Could not remove startup entry $valueName. $($_.Exception.Message)") }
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
                Write-Log "Uninstall did not succeed for $(Get-CopyName $Copy) (exit code: $exitCode). Leaving cleanup for a later run."
                if ($null -ne $exitCode) { Add-FailureReason "$(Get-CopyName $Copy) uninstaller exited with code $exitCode." }
                return $false
            }

            # A bootstrapper may return before its child finishes, which can take minutes for a big app. Never delete the registration to force success.
            # A copy of the uninstaller in the temporary folder may still delete files when the app is no longer listed.
            for ($waited = 0; $waited -lt ($removalWaitMinutes * 60) -and ((Test-Path -LiteralPath $Copy.Key -ErrorAction Stop) -or (!$Copy.Msi -and (Get-Process | Where-Object { $_.Path -match '\\(~nsu[^\\]*\.tmp|_uninstall[0-9A-F]+)\\' }))); $waited += 5) { Start-Sleep -Seconds 5 }
            if (Test-Path -LiteralPath $Copy.Key -ErrorAction Stop)
            {
                Write-Log "Still in Installed apps: $(Get-CopyName $Copy)"
                Add-FailureReason "$(Get-CopyName $Copy) remained registered after uninstall (exit $exitCode)."
                return $false
            }

            # Brief settle pause after an EXE registration disappears so async child uninstallers (such as NSIS Au_.exe) release file locks.
            if (!$Copy.Msi) { Start-Sleep -Seconds 2 }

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
            $parentLeaf = Split-Path -Path (Split-Path -Path $folder -Parent) -Leaf
            $matchesName = $false
            foreach ($rule in $nameRules)
            {
                if ($leaf -match $rule.Pattern) { $matchesName = $true; break }
                if ($leaf -match '^(?i)(?:bin|app)$' -and $parentLeaf -match $rule.Pattern) { $matchesName = $true; break }
            }
            if (!$matchesName) { return }
            Stop-AppProcess -Within $Copy.Hive.ProfilePath -Folder $folder
            Remove-Leftover -Path $folder
            Remove-Shortcut -ProfilePath $Copy.Hive.ProfilePath -Folder $folder
            Remove-StartupEntry -Hive $Copy.Hive -Folder $folder
        }


        """;
}
