namespace Packwright.Core.Generation;

/// <summary>Runs the profile branch of Remediate.ps1 as its owner, never as the Intune service. That takes them being signed in.</summary>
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
                        if ($task.Name -notmatch '\APackwright-Remove-[0-9a-f]{32}\z') { continue }
                        if ($task.State -eq 4) { continue }
                        $stageDir = Join-Path $programFiles $task.Name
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

            # Windows runs something as someone else without their password only while they're signed in. Their part of the
            # registry is loaded then, so without it there's nothing to try.
            $waiting = if ($CleanupOnly) { "User $sid isn't signed in, so what the app left in their profile stays." }
            else { "Waiting for user $sid to sign in. The next run while they're signed in removes their copy." }
            if (!(Test-Path -LiteralPath "Registry::HKEY_USERS\$sid"))
            {
                Write-Log $waiting
                Add-FailureReason $waiting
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
                $limitMinutes = [Math]::Min(55, (($uninstallMinutes + $removalWaitMinutes + $msiBusyWaitMinutes) * $copiesForBudget) + 3)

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

                # Demand-start only, in the person's own session. Never retry a failed uninstall here.
                $notSignedIn = @(0x80041320L, 0x80070520L, 0x800704DDL)
                $task = $null
                try
                {
                    $definition.Principal.LogonType = 3  # TASK_LOGON_INTERACTIVE_TOKEN
                    # TASK_CREATE | TASK_DONT_ADD_PRINCIPAL_ACE. Only System and admins can change the task.
                    $task = $root.RegisterTaskDefinition($id, $definition, 18, $sid, $null, 3, 'D:P(A;;GA;;;SY)(A;;GA;;;BA)')
                    $before = $task.LastRunTime
                    $running = $task.Run($null)
                    if ($running -and [System.Runtime.InteropServices.Marshal]::IsComObject($running))
                    {
                        try { $null = [System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($running) } catch { }
                    }
                    $timer = [System.Diagnostics.Stopwatch]::StartNew()
                    do
                    {
                        Start-Sleep -Milliseconds 500
                        $state = $task.State
                        if ($state -in 0, 1) { throw "The profile task can't start (state $state)." }
                        if ($state -eq 3)  # Ready again
                        {
                            $started = $task.LastRunTime -gt $before
                            $status = $task.LastTaskResult
                            if ($null -eq $status) { throw 'No task result was available.' }
                            $result = [long]$status -band 4294967295L
                            if ($result -in $notSignedIn) { break }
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
                            # The registry can be loaded without a session, for a service or a task of theirs.
                            if (!$started -and $timer.Elapsed.TotalSeconds -ge 15) { break }
                        }
                    } while ($timer.Elapsed.TotalMinutes -lt $limitMinutes)

                    $stillRunning = $task.State -in 2, 4
                    if ($stillRunning -or $timer.Elapsed.TotalMinutes -ge $limitMinutes)
                    {
                        if ($stillRunning)
                        {
                            $null = $task.Stop(0)
                            Start-Sleep -Milliseconds 500
                        }
                        Write-Log "Profile task for $sid timed out after $limitMinutes minutes."
                        Add-FailureReason "Profile task for $sid timed out after $limitMinutes minutes."
                        return $false
                    }
                }
                catch
                {
                    if (([long]$_.Exception.GetBaseException().HResult -band 4294967295L) -notin $notSignedIn) { throw }
                }
                finally
                {
                    if ($task)
                    {
                        try { $null = $root.DeleteTask($id, 0) } catch { }
                        try { $null = [System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($task) } catch { }
                    }
                }

                Write-Log $waiting
                Add-FailureReason $waiting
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
                            if ([System.IO.File]::Exists($stagedFile))
                            {
                                $stagedAttrs = [System.IO.File]::GetAttributes($stagedFile)
                                if ($stagedAttrs -band [IO.FileAttributes]::ReadOnly)
                                {
                                    [System.IO.File]::SetAttributes($stagedFile, ($stagedAttrs -band (-bnot [IO.FileAttributes]::ReadOnly)))
                                }
                                [System.IO.File]::Delete($stagedFile)
                            }
                            if ([System.IO.Directory]::Exists($stage.FullName))
                            {
                                $dirAttrs = [System.IO.File]::GetAttributes($stage.FullName)
                                if ($dirAttrs -band [IO.FileAttributes]::ReadOnly)
                                {
                                    [System.IO.File]::SetAttributes($stage.FullName, ($dirAttrs -band (-bnot [IO.FileAttributes]::ReadOnly)))
                                }
                                [System.IO.Directory]::Delete($stage.FullName)
                            }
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
