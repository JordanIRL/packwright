namespace Packwright.Core.Generation;

/// <summary>
/// Schedules a delayed, self-cleaning Intune Management Extension restart after verified removal
/// so Intune re-evaluates active Required Win32 app assignments promptly without interrupting
/// remediation reporting or other active Intune workloads.
/// </summary>
internal static class RemovalIntuneSync
{
    public const string Script = """
        function Get-IntuneBusyReason
        {
            # Check for active Intune scripts, remediations, Win32 detections, app deployments, MSI transactions or content staging.
            try
            {
                if (@(Get-Process -Name 'AgentExecutor' -ErrorAction SilentlyContinue).Count -gt 0)
                {
                    return 'AgentExecutor is running'
                }
            }
            catch { }

            try
            {
                if (@(Get-Process -Name 'Invoke-AppDeployToolkit' -ErrorAction SilentlyContinue).Count -gt 0)
                {
                    return 'an app deployment is running'
                }
            }
            catch { }

            try
            {
                $msiMutex = [System.Threading.Mutex]::OpenExisting('Global\_MSIExecute')
                try { return 'Windows Installer is busy' }
                finally { $msiMutex.Dispose() }
            }
            catch [System.UnauthorizedAccessException]
            {
                return 'Windows Installer is busy'
            }
            catch [System.Threading.WaitHandleCannotBeOpenedException]
            {
                # No active Windows Installer execute sequence.
            }
            catch { }

            try
            {
                $imeService = Get-CimInstance -ClassName Win32_Service -Filter "Name='IntuneManagementExtension'" -ErrorAction SilentlyContinue
                if ($imeService -and $imeService.ProcessId -gt 0)
                {
                    $children = @(Get-CimInstance -ClassName Win32_Process -Filter "ParentProcessId=$($imeService.ProcessId)" -ErrorAction SilentlyContinue |
                        Where-Object { $_.ProcessId -ne $PID })
                    if ($children.Count -gt 0)
                    {
                        $names = ($children | Select-Object -ExpandProperty Name -Unique) -join ', '
                        return "Intune Management Extension has active child processes ($names)"
                    }
                }
            }
            catch { }

            try
            {
                $imeContent = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Intune Management Extension\Content'
                $cutoff = (Get-Date).ToUniversalTime().AddMinutes(-2)
                foreach ($folder in 'Incoming', 'Staging')
                {
                    $path = Join-Path $imeContent $folder
                    if (!(Test-Path -LiteralPath $path -PathType Container -ErrorAction SilentlyContinue)) { continue }
                    $recent = Get-ChildItem -LiteralPath $path -File -Recurse -ErrorAction SilentlyContinue |
                        Where-Object { $_.LastWriteTimeUtc -gt $cutoff } | Select-Object -First 1
                    if ($recent)
                    {
                        return "Intune Management Extension is staging app content in $folder"
                    }
                }
            }
            catch { }

            return $null
        }

        function Remove-IntuneSyncArtifact([string]$TaskName, $RootFolder = $null)
        {
            if ($TaskName -notmatch '\APackwright-ImeSync-[0-9a-f]{32}\z') { return }

            try
            {
                $folder = $RootFolder
                if ($null -eq $folder)
                {
                    $scheduler = New-Object -ComObject 'Schedule.Service'
                    $null = $scheduler.Connect()
                    $folder = $scheduler.GetFolder('\')
                }
                $null = $folder.DeleteTask($TaskName, 0)
            }
            catch { }

            try
            {
                $stagePath = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) $TaskName
                $item = Get-Item -LiteralPath $stagePath -Force -ErrorAction SilentlyContinue
                if ($item -and $item.PSIsContainer -and !($item.Attributes -band [IO.FileAttributes]::ReparsePoint))
                {
                    $scriptPath = Join-Path $stagePath 'Remediate.ps1'
                    if (Test-Path -LiteralPath $scriptPath -PathType Leaf -ErrorAction SilentlyContinue)
                    {
                        [System.IO.File]::Delete($scriptPath)
                    }
                    [System.IO.Directory]::Delete($stagePath)
                }
            }
            catch { Write-Log "Could not remove temporary Intune sync files for $TaskName. $($_.Exception.Message)" }
        }

        function Clear-StaleIntuneSyncArtifact($RootFolder)
        {
            $runningExisting = $false
            try
            {
                foreach ($task in @($RootFolder.GetTasks(1)))
                {
                    if ($task.Name -notmatch '\APackwright-ImeSync-[0-9a-f]{32}\z') { continue }
                    if ($task.State -eq 4)
                    {
                        # Another delayed Intune sync helper is already running and waiting for idle.
                        $runningExisting = $true
                        continue
                    }
                    # Replace any pending task so this remediation also gets the full reporting window.
                    Remove-IntuneSyncArtifact -TaskName $task.Name -RootFolder $RootFolder
                }
            }
            catch { }

            try
            {
                $cutoff = (Get-Date).ToUniversalTime().AddMinutes(-30)
                $programFiles = [Environment]::GetFolderPath('ProgramFiles')
                foreach ($dir in @(Get-ChildItem -LiteralPath $programFiles -Directory -Filter 'Packwright-ImeSync-*' -ErrorAction SilentlyContinue))
                {
                    if ($dir.Name -notmatch '\APackwright-ImeSync-[0-9a-f]{32}\z') { continue }
                    if ($dir.LastWriteTimeUtc -lt $cutoff)
                    {
                        Remove-IntuneSyncArtifact -TaskName $dir.Name -RootFolder $RootFolder
                    }
                }
            }
            catch { }

            return $runningExisting
        }

        function Register-IntuneSyncTask([int]$DelaySeconds = 90)
        {
            if ($ProfileOwner -or !$elevated) { return }

            $stagePath = $null
            $taskId = $null
            try
            {
                $ime = Get-Service -Name 'IntuneManagementExtension' -ErrorAction SilentlyContinue
                if (!$ime -or $ime.Status -ne 'Running')
                {
                    Write-Log 'IntuneManagementExtension service is not running. Skipping delayed Intune check-in.'
                    return
                }

                if ([string]::IsNullOrWhiteSpace($PSCommandPath) -or !(Test-Path -LiteralPath $PSCommandPath -PathType Leaf -ErrorAction SilentlyContinue))
                {
                    Write-Log 'Could not locate the running remediation script. Skipping delayed Intune check-in.'
                    return
                }

                $scheduler = New-Object -ComObject 'Schedule.Service'
                $null = $scheduler.Connect()
                $root = $scheduler.GetFolder('\')
                if (Clear-StaleIntuneSyncArtifact -RootFolder $root)
                {
                    Write-Log 'A delayed Intune check-in task is already running. Skipping duplicate registration.'
                    return
                }

                $taskId = 'Packwright-ImeSync-' + [guid]::NewGuid().ToString('N')
                $stagePath = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) $taskId
                $stage = New-Item -ItemType Directory -Path $stagePath -ErrorAction Stop
                $acl = [System.Security.AccessControl.DirectorySecurity]::new()
                $acl.SetSecurityDescriptorSddlForm('D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)')
                Set-Acl -LiteralPath $stage.FullName -AclObject $acl
                $helper = Join-Path $stage.FullName 'Remediate.ps1'
                [System.IO.File]::WriteAllBytes($helper, [System.IO.File]::ReadAllBytes($PSCommandPath))

                $startUtc = (Get-Date).ToUniversalTime().AddSeconds($DelaySeconds)
                $endUtc = $startUtc.AddMinutes(20)
                $definition = $scheduler.NewTask(0)
                $definition.RegistrationInfo.Description = "Packwright delayed Intune Management Extension check-in after removing $appName."
                $definition.Principal.UserId = 'NT AUTHORITY\SYSTEM'
                $definition.Principal.LogonType = 5  # TASK_LOGON_SERVICE_ACCOUNT
                $definition.Principal.RunLevel = 1   # TASK_RUNLEVEL_HIGHEST
                $definition.Settings.DisallowStartIfOnBatteries = $false
                $definition.Settings.StopIfGoingOnBatteries = $false
                $definition.Settings.StartWhenAvailable = $false
                $definition.Settings.ExecutionTimeLimit = 'PT15M'
                $definition.Settings.MultipleInstances = 2  # TASK_INSTANCES_IGNORE_NEW
                $definition.Settings.DeleteExpiredTaskAfter = 'PT1M'

                $trigger = $definition.Triggers.Create(1)  # TASK_TRIGGER_TIME
                $trigger.StartBoundary = $startUtc.ToString('yyyy-MM-ddTHH:mm:ssZ')
                $trigger.EndBoundary = $endUtc.ToString('yyyy-MM-ddTHH:mm:ssZ')

                $action = $definition.Actions.Create(0)  # TASK_ACTION_EXEC
                $action.Path = "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe"
                $action.Arguments = '-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File "{0}" -SyncIntuneTask {1}' -f $helper, $taskId

                # TASK_CREATE | TASK_DONT_ADD_PRINCIPAL_ACE. Only System and admins can change or run the task.
                $null = $root.RegisterTaskDefinition($taskId, $definition, 18, 'NT AUTHORITY\SYSTEM', $null, 5, 'D:P(A;;GA;;;SY)(A;;GA;;;BA)')
                Write-Log "Scheduled delayed Intune check-in task $taskId for $($startUtc.ToLocalTime().ToString('HH:mm:ss'))."
            }
            catch
            {
                Write-Log "Could not schedule delayed Intune check-in. $($_.Exception.Message)"
                if ($taskId)
                {
                    Remove-IntuneSyncArtifact -TaskName $taskId
                }
                elseif ($stagePath -and (Test-Path -LiteralPath $stagePath -ErrorAction SilentlyContinue))
                {
                    try { Remove-Item -LiteralPath $stagePath -Recurse -Force -ErrorAction SilentlyContinue } catch { }
                }
            }
        }

        function Invoke-IntuneSyncTask([string]$TaskName, [int]$MaxWaitSeconds = 600, [int]$PollSeconds = 20)
        {
            if ($ProfileOwner -or !$elevated -or $TaskName -notmatch '\APackwright-ImeSync-[0-9a-f]{32}\z') { return }

            try
            {
                $ime = Get-Service -Name 'IntuneManagementExtension' -ErrorAction SilentlyContinue
                if (!$ime -or $ime.Status -ne 'Running')
                {
                    Write-Log 'IntuneManagementExtension service is not running. Skipping restart.'
                    return
                }

                $waitedForBusy = $false
                $timer = [System.Diagnostics.Stopwatch]::StartNew()
                while ($true)
                {
                    $busy = Get-IntuneBusyReason
                    if (!$busy)
                    {
                        if ($waitedForBusy -and $PollSeconds -gt 0)
                        {
                            # Allow IME a brief settle window after active work finishes to report its results.
                            Start-Sleep -Seconds $PollSeconds
                            $busy = Get-IntuneBusyReason
                            if (!$busy) { break }
                        }
                        else
                        {
                            break
                        }
                    }

                    $waitedForBusy = $true
                    if ($timer.Elapsed.TotalSeconds -ge $MaxWaitSeconds)
                    {
                        Write-Log "Skipped IntuneManagementExtension restart after $MaxWaitSeconds seconds because $busy."
                        return
                    }

                    Write-Log "Waiting for Intune activity to finish before restarting IME ($busy)."
                    if ($PollSeconds -gt 0) { Start-Sleep -Seconds $PollSeconds }
                    else { Start-Sleep -Milliseconds 50 }
                }

                $ime = Get-Service -Name 'IntuneManagementExtension' -ErrorAction SilentlyContinue
                if (!$ime -or $ime.Status -ne 'Running')
                {
                    Write-Log 'IntuneManagementExtension service is no longer running. Skipping restart.'
                    return
                }

                Write-Log 'Restarting IntuneManagementExtension service to trigger an Intune check-in.'
                try
                {
                    Restart-Service -Name 'IntuneManagementExtension' -Force -ErrorAction Stop
                    $ime = Get-Service -Name 'IntuneManagementExtension' -ErrorAction Stop
                    if ($ime.PSObject.Methods['WaitForStatus'])
                    {
                        $ime.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Running, [TimeSpan]::FromSeconds(60))
                    }
                    Write-Log 'IntuneManagementExtension service restarted and is running.'
                }
                catch
                {
                    Write-Log "Could not restart IntuneManagementExtension cleanly: $($_.Exception.Message)"
                    try
                    {
                        $ime = Get-Service -Name 'IntuneManagementExtension' -ErrorAction SilentlyContinue
                        if ($ime -and $ime.Status -ne 'Running')
                        {
                            Start-Service -Name 'IntuneManagementExtension' -ErrorAction Stop
                            Write-Log 'Recovered IntuneManagementExtension service back to Running.'
                        }
                    }
                    catch { Write-Log "Could not recover IntuneManagementExtension service: $($_.Exception.Message)" }
                }
            }
            catch
            {
                Write-Log "Delayed Intune check-in failed: $($_.Exception.Message)"
            }
            finally
            {
                Remove-IntuneSyncArtifact -TaskName $TaskName
            }
        }

        """;
}
