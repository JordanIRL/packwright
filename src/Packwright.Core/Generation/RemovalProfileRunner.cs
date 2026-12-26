namespace Packwright.Core.Generation;

/// <summary>Runs the profile branch of Remediate.ps1 as its owner, never as the Intune service.</summary>
internal static class RemovalProfileRunner
{
    public const string Script = """
        function Clear-StaleProfileRunnerStage
        {
            $cutoff = (Get-Date).ToUniversalTime().AddMinutes(-60)
            $programFiles = [Environment]::GetFolderPath('ProgramFiles')
            try
            {
                foreach ($dir in @(Get-ChildItem -LiteralPath $programFiles -Directory -Filter 'Packwright-Remove-*' -ErrorAction SilentlyContinue))
                {
                    if ($dir.Name -notmatch '\APackwright-Remove-[0-9a-f]{32}\z') { continue }
                    if ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
                    if ($dir.LastWriteTimeUtc -lt $cutoff)
                    {
                        try
                        {
                            $staleScript = Join-Path $dir.FullName 'Remediate.ps1'
                            if ([System.IO.File]::Exists($staleScript))
                            {
                                $scriptAttrs = [System.IO.File]::GetAttributes($staleScript)
                                if ($scriptAttrs -band [IO.FileAttributes]::ReadOnly)
                                {
                                    [System.IO.File]::SetAttributes($staleScript, ($scriptAttrs -band (-bnot [IO.FileAttributes]::ReadOnly)))
                                }
                                [System.IO.File]::Delete($staleScript)
                            }
                            if ($dir.Attributes -band [IO.FileAttributes]::ReadOnly)
                            {
                                $dir.Attributes = $dir.Attributes -band (-bnot [IO.FileAttributes]::ReadOnly)
                            }
                            [System.IO.Directory]::Delete($dir.FullName)
                        }
                        catch { }
                    }
                }
            }
            catch { }

            $scheduler = $null
            $root = $null
            $tasks = $null
            try
            {
                $scheduler = New-Object -ComObject 'Schedule.Service'
                $null = $scheduler.Connect()
                $root = $scheduler.GetFolder('\')
                $tasks = $root.GetTasks(1)
                foreach ($task in @($tasks))
                {
                    try
                    {
                        if ($task.Name -notmatch '\A(Packwright-Remove-[0-9a-f]{32})-[23]\z') { continue }
                        if ($task.State -eq 4) { continue }
                        $stageDir = Join-Path $programFiles $Matches[1]
                        $stageItem = Get-Item -LiteralPath $stageDir -Force -ErrorAction SilentlyContinue
                        if (!$stageItem -or $stageItem.LastWriteTimeUtc -lt $cutoff)
                        {
                            try { $null = $root.DeleteTask($task.Name, 0) } catch { }
                        }
                    }
                    finally
                    {
                        if ($task -and [System.Runtime.InteropServices.Marshal]::IsComObject($task))
                        {
                            try { $null = [System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($task) } catch { }
                        }
                    }
                }
            }
            catch { }
            finally
            {
                foreach ($com in @($tasks, $root, $scheduler))
                {
                    if ($com -and [System.Runtime.InteropServices.Marshal]::IsComObject($com))
                    {
                        try { $null = [System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($com) } catch { }
                    }
                }
            }
        }

        function Invoke-ProfileRemoval($Hive, [switch]$CleanupOnly, [int]$CopyCount = 1)
        {
            $sid = [string]$Hive.Sid
            if ($sid -notmatch '\AS-1-(?:5-21|12-1)(?:-[0-9]{1,10}){4}\z')
            {
                Write-Log "Profile removal skipped: invalid user SID '$sid'."
                return $false
            }
            if (![System.Security.Principal.WindowsIdentity]::GetCurrent().IsSystem)
            {
                $who = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
                Write-Log "Profile removal for $sid requires SYSTEM (currently running as $who)."
                Add-FailureReason "Profile removal for $sid requires SYSTEM (running as $who)."
                return $false
            }

            Clear-StaleProfileRunnerStage

            $ErrorActionPreference = 'Stop'
            $stage = $null
            $scheduler = $null
            $root = $null
            $definition = $null
            $action = $null
            try
            {
                # The user can read this copy but cannot replace it. Pass only the SID and mode.
                # The child independently checks its identity and reads its own registration.
                $id = 'Packwright-Remove-' + [guid]::NewGuid().ToString('N')
                $stage = New-Item -ItemType Directory -Path (Join-Path ([Environment]::GetFolderPath('ProgramFiles')) $id)
                $acl = [System.Security.AccessControl.DirectorySecurity]::new()
                $acl.SetSecurityDescriptorSddlForm("D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FRFX;;;$sid)")
                Set-Acl -LiteralPath $stage.FullName -AclObject $acl
                $helper = Join-Path $stage.FullName 'Remediate.ps1'
                [System.IO.File]::WriteAllBytes($helper, [System.IO.File]::ReadAllBytes($PSCommandPath))

                $copiesForBudget = [Math]::Max(1, $CopyCount)
                $limitMinutes = [Math]::Min(55, (($uninstallMinutes + $removalWaitMinutes) * $copiesForBudget) + 3)

                $scheduler = New-Object -ComObject 'Schedule.Service'
                $null = $scheduler.Connect()
                $root = $scheduler.GetFolder('\')
                $definition = $scheduler.NewTask(0)
                $definition.Principal.UserId = $sid
                $definition.Principal.RunLevel = 0  # TASK_RUNLEVEL_LUA
                $definition.Settings.DisallowStartIfOnBatteries = $false
                $definition.Settings.StopIfGoingOnBatteries = $false
                $definition.Settings.ExecutionTimeLimit = "PT${limitMinutes}M"
                $action = $definition.Actions.Create(0)
                $action.Path = "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe"
                $arguments = '-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File "{0}" -ProfileOwner {1}' -f $helper, $sid
                if ($CleanupOnly) { $arguments += ' -CleanupOnly' }
                $action.Arguments = $arguments

                # Demand-start only. Try the interactive session first, then a passwordless
                # local S4U logon if no session was available. Never retry a failed uninstall here.
                $sessionErrors = @(0x80041320L, 0x80070520L, 0x800704DDL, 0x80070569L, 0x80070533L, 0x80070534L, 0x80070775L)
                $lastSessionError = $null
                foreach ($mode in 3, 2)
                {
                    $task = $null
                    $submitted = $false
                    $name = "$id-$mode"
                    try
                    {
                        $definition.Principal.LogonType = $mode
                        # TASK_CREATE | TASK_DONT_ADD_PRINCIPAL_ACE. Only System and admins can change the task.
                        $task = $root.RegisterTaskDefinition($name, $definition, 18, $sid, $null, $mode, 'D:P(A;;GA;;;SY)(A;;GA;;;BA)')
                        $before = $task.LastRunTime
                        $running = $task.Run($null)
                        if ($running -and [System.Runtime.InteropServices.Marshal]::IsComObject($running))
                        {
                            try { $null = [System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($running) } catch { }
                        }
                        $submitted = $true
                        $timer = [System.Diagnostics.Stopwatch]::StartNew()
                        do
                        {
                            Start-Sleep -Milliseconds 500
                            $state = $task.State
                            if ($state -in 0, 1) { break }  # Unknown or Disabled
                            if ($state -eq 3)  # Ready again
                            {
                                $started = $task.LastRunTime -gt $before
                                $status = $task.LastTaskResult
                                if ($null -eq $status) { throw 'No task result was available.' }
                                $result = [long]$status -band 4294967295L
                                if ($result -in $sessionErrors)
                                {
                                    $lastSessionError = '0x{0:X8}' -f $result
                                    Write-Log "Profile task for $sid (logon type $mode) could not start session ($lastSessionError)."
                                    break
                                }
                                if ($started -and $result -notin 0x41301, 0x41303, 0x41325)
                                {
                                    if ($result -eq 3)
                                    {
                                        $msg = "Profile task for $sid did not run because the user's token is still elevated (for example UAC is disabled or this is the built-in Administrator account)."
                                        Write-Log $msg
                                        Add-FailureReason $msg
                                    }
                                    else
                                    {
                                        Write-Log "Profile task for $sid finished with code $result."
                                        if ($result -ne 0) { Add-FailureReason "Profile task for $sid exited with code $result." }
                                    }
                                    return ($result -eq 0)
                                }
                                if (!$started -and $timer.Elapsed.TotalSeconds -ge 15) { break }
                            }
                        } while ($timer.Elapsed.TotalMinutes -lt $limitMinutes)

                        if ($task.State -in 2, 4)
                        {
                            $null = $task.Stop(0)
                            Start-Sleep -Milliseconds 500
                            Write-Log "Profile task for $sid timed out after $limitMinutes minutes."
                            Add-FailureReason "Profile task for $sid timed out after $limitMinutes minutes."
                            return $false
                        }
                    }
                    catch
                    {
                        Write-Log "Profile task for $sid (logon type $mode) failed: $($_.Exception.Message)"
                        if ($submitted)
                        {
                            Add-FailureReason "Profile task for $sid failed: $($_.Exception.Message)"
                            return $false
                        }
                        $lastSessionError = if ($_.Exception -and $_.Exception.HResult)
                        {
                            '0x{0:X8}' -f ([long]$_.Exception.HResult -band 4294967295L)
                        }
                        else
                        {
                            $_.Exception.Message
                        }
                    }
                    finally
                    {
                        if ($task)
                        {
                            try { $null = $root.DeleteTask($name, 0) } catch { }
                            try { $null = [System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($task) } catch { }
                        }
                    }
                }

                if ($sid -like 'S-1-12-1-*')
                {
                    $msg = "Could not start a limited session for Entra ID user $sid while signed out (last error: $lastSessionError). Retry when the user is signed in."
                    Write-Log $msg
                    Add-FailureReason $msg
                }
                else
                {
                    $msg = "Could not start a limited session for $sid$(if ($lastSessionError) { " ($lastSessionError)" }). Retry at the next check."
                    Write-Log $msg
                    Add-FailureReason $msg
                }
                return $false
            }
            catch
            {
                Write-Log "Could not run profile removal for $sid. $($_.Exception.Message)"
                Add-FailureReason "Could not run profile removal for ${sid}: $($_.Exception.Message)"
                return $false
            }
            finally
            {
                foreach ($com in @($action, $definition, $root, $scheduler))
                {
                    if ($com) { try { $null = [System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($com) } catch { } }
                }
                if ($stage)
                {
                    for ($attempt = 1; $attempt -le 3; $attempt++)
                    {
                        try
                        {
                            $stagedFile = Join-Path $stage.FullName 'Remediate.ps1'
                            if ([System.IO.File]::Exists($stagedFile)) { [System.IO.File]::Delete($stagedFile) }
                            if ([System.IO.Directory]::Exists($stage.FullName)) { [System.IO.Directory]::Delete($stage.FullName) }
                            break
                        }
                        catch
                        {
                            if ($attempt -eq 3) { Write-Log "Could not remove the temporary script. $($_.Exception.Message)" }
                            else { Start-Sleep -Milliseconds 300 }
                        }
                    }
                }
            }
        }

        """;
}
