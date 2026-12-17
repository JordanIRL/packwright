namespace Packwright.Core.Generation;

/// <summary>Runs the profile branch of Remediate.ps1 as its owner, never as the Intune service.</summary>
internal static class RemovalProfileRunner
{
    public const string Script = """
        function Invoke-ProfileRemoval($Hive, [switch]$CleanupOnly)
        {
            $sid = [string]$Hive.Sid
            if ($sid -notmatch '\AS-1-(?:5-21|12-1)(?:-[0-9]{1,10}){4}\z' -or
                ![System.Security.Principal.WindowsIdentity]::GetCurrent().IsSystem) { return $false }

            $ErrorActionPreference = 'Stop'
            $stage = $null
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

                $scheduler = New-Object -ComObject 'Schedule.Service'
                $null = $scheduler.Connect()
                $root = $scheduler.GetFolder('\')
                $definition = $scheduler.NewTask(0)
                $definition.Principal.UserId = $sid
                $definition.Principal.RunLevel = 0  # TASK_RUNLEVEL_LUA
                $definition.Settings.DisallowStartIfOnBatteries = $false
                $definition.Settings.StopIfGoingOnBatteries = $false
                $definition.Settings.ExecutionTimeLimit = "PT$($uninstallMinutes + 3)M"
                $action = $definition.Actions.Create(0)
                $action.Path = "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe"
                $arguments = '-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy RemoteSigned -File "{0}" -ProfileOwner {1}' -f $helper, $sid
                if ($CleanupOnly) { $arguments += ' -CleanupOnly' }
                $action.Arguments = $arguments

                # Demand-start only. Try the interactive session first, then a passwordless
                # local S4U logon if no session was available. Never retry a failed uninstall here.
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
                        $null = $task.Run($null)
                        $submitted = $true
                        $timer = [System.Diagnostics.Stopwatch]::StartNew()
                        do
                        {
                            Start-Sleep -Milliseconds 500
                            if ($task.State -eq 3)  # Ready again
                            {
                                $started = $task.LastRunTime -gt $before
                                $status = $task.LastTaskResult
                                if ($null -eq $status) { throw 'No task result was available.' }
                                $result = [long]$status -band 4294967295L
                                if ($result -in 0x80041320L, 0x80070520L, 0x800704DDL) { break }
                                if ($started -and $result -notin 0x41301, 0x41303)
                                {
                                    if ($result -eq 3)
                                    {
                                        Write-Log "Profile task for $sid did not run because the user's token is still elevated (for example UAC is disabled or this is the built-in Administrator account)."
                                    }
                                    else
                                    {
                                        Write-Log "Profile task for $sid finished with code $result."
                                    }
                                    return ($result -eq 0)
                                }
                                if (!$started -and $timer.Elapsed.TotalSeconds -ge 15) { break }
                            }
                        } while ($timer.Elapsed.TotalMinutes -lt ($uninstallMinutes + 3))

                        if ($task.State -in 2, 4)
                        {
                            $null = $task.Stop(0)
                            Write-Log "Profile task for $sid timed out."
                            return $false
                        }
                    }
                    catch
                    {
                        Write-Log "Profile task for $sid (logon type $mode) failed: $($_.Exception.Message)"
                        if ($submitted) { return $false }
                    }
                    finally
                    {
                        if ($task) { $null = $root.DeleteTask($name, 0) }
                    }
                }
                Write-Log "Could not start a limited session for $sid. Retry at the next check."
                return $false
            }
            catch
            {
                Write-Log "Could not run profile removal for $sid. $($_.Exception.Message)"
                return $false
            }
            finally
            {
                if ($stage)
                {
                    try
                    {
                        [System.IO.File]::Delete((Join-Path $stage.FullName 'Remediate.ps1'))
                        [System.IO.Directory]::Delete($stage.FullName)
                    }
                    catch { Write-Log "Could not remove the temporary script. $($_.Exception.Message)" }
                }
            }
        }

        """;
}
