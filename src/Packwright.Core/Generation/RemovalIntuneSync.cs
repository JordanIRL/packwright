namespace Packwright.Core.Generation;

/// <summary>
/// Schedules a delayed, self-cleaning Intune Management Extension check-in after verified removal:
/// waits for Intune's delayed HealthScripts report upload and any active Intune workloads to finish,
/// then stops IME, clears stale Win32 app re-evaluation/GRS timers for the removed app only, and starts
/// IME so active Required Win32 app assignments reinstall promptly.
/// </summary>
internal static class RemovalIntuneSync
{
    public const string Script = """
        function Read-LogTailText([string]$Path, [int]$MaxBytes = 262144)
        {
            if ([string]::IsNullOrWhiteSpace($Path) -or ![System.IO.File]::Exists($Path))
            {
                return ''
            }

            $stream = $null
            $reader = $null
            try
            {
                $share = [System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete
                $stream = [System.IO.FileStream]::new($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, $share)
                if ($stream.Length -gt $MaxBytes)
                {
                    $null = $stream.Seek($stream.Length - $MaxBytes, [System.IO.SeekOrigin]::Begin)
                }
                $reader = [System.IO.StreamReader]::new($stream, [System.Text.Encoding]::UTF8, $true)
                return $reader.ReadToEnd()
            }
            catch { return '' }
            finally
            {
                if ($reader) { $reader.Dispose() }
                if ($stream) { $stream.Dispose() }
            }
        }

        function ConvertFrom-CmTraceTimestamp([string]$TimeText, [string]$DateText)
        {
            if ([string]::IsNullOrWhiteSpace($TimeText) -or [string]::IsNullOrWhiteSpace($DateText)) { return $null }
            $shortTime = ($TimeText -split '\.')[0]
            $parsed = [datetime]::MinValue
            if ([datetime]::TryParseExact("$DateText $shortTime", 'M-d-yyyy H:mm:ss', [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::None, [ref]$parsed))
            {
                return [datetime]::SpecifyKind($parsed, [System.DateTimeKind]::Local).ToUniversalTime()
            }
            return $null
        }

        function ConvertTo-IntuneSyncTimeText([datetime]$Utc)
        {
            # Task Scheduler and -SyncSinceUtc need ':' between hours, minutes and seconds whatever the device's time separator.
            return $Utc.ToString('yyyy-MM-ddTHH:mm:ssZ', [System.Globalization.CultureInfo]::InvariantCulture)
        }

        function ConvertFrom-IntuneSyncTimeText([string]$Text)
        {
            if ([string]::IsNullOrWhiteSpace($Text)) { return $null }
            $dt = [datetime]::MinValue
            $styles = [System.Globalization.DateTimeStyles]::AdjustToUniversal -bor [System.Globalization.DateTimeStyles]::AssumeUniversal
            if ([datetime]::TryParseExact($Text, 'yyyy-MM-ddTHH:mm:ssZ', [System.Globalization.CultureInfo]::InvariantCulture, $styles, [ref]$dt))
            {
                return $dt
            }
            return $null
        }

        function Get-IntuneSyncStatePath
        {
            $commonData = [Environment]::GetFolderPath('CommonApplicationData')
            if (!$commonData) { $commonData = $env:ProgramData }
            return Join-Path $commonData 'Packwright\ImeSync.json'
        }

        function Invoke-WithIntuneSyncStateLock([scriptblock]$Action)
        {
            $mutex = $null
            $acquired = $false
            try
            {
                $mutex = [System.Threading.Mutex]::new($false, 'Global\PackwrightImeSyncState')
                try { $acquired = $mutex.WaitOne(10000) }
                catch [System.Threading.AbandonedMutexException] { $acquired = $true }
                if (!$acquired) { return $null }
                return (& $Action)
            }
            catch { return $null }
            finally
            {
                if ($acquired -and $mutex) { try { $mutex.ReleaseMutex() } catch { } }
                if ($mutex) { $mutex.Dispose() }
            }
        }

        function Read-IntuneSyncPendingItems([string]$StatePath = (Get-IntuneSyncStatePath))
        {
            if (![System.IO.File]::Exists($StatePath)) { return @() }
            return @(Invoke-WithIntuneSyncStateLock {
                if (![System.IO.File]::Exists($StatePath)) { return @() }
                try
                {
                    $raw = [System.IO.File]::ReadAllText($StatePath, [System.Text.Encoding]::UTF8)
                    if ([string]::IsNullOrWhiteSpace($raw)) { return @() }
                    $parsed = $raw | ConvertFrom-Json
                    if (!$parsed -or !$parsed.items) { return @() }
                    $cutoff = (Get-Date).ToUniversalTime().AddMinutes(-30)
                    $fresh = [System.Collections.Generic.List[object]]::new()
                    foreach ($item in @($parsed.items))
                    {
                        $dt = ConvertFrom-IntuneSyncTimeText -Text ([string]$item.sinceUtc)
                        if ($null -ne $dt -and $dt -ge $cutoff) { $fresh.Add($item) }
                    }
                    return @($fresh)
                }
                catch { return @() }
            })
        }

        function Add-IntuneSyncPendingItem(
            [string]$PolicyId,
            [string]$SinceUtc,
            [string]$StatePath = (Get-IntuneSyncStatePath))
        {
            $null = Invoke-WithIntuneSyncStateLock {
                try
                {
                    $dir = Split-Path -Path $StatePath -Parent
                    if ($dir -and ![System.IO.Directory]::Exists($dir))
                    {
                        $createdDir = New-Item -ItemType Directory -Path $dir -Force -ErrorAction Stop
                        $acl = [System.Security.AccessControl.DirectorySecurity]::new()
                        $acl.SetSecurityDescriptorSddlForm('D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)')
                        Set-Acl -LiteralPath $createdDir.FullName -AclObject $acl
                    }
                    $items = [System.Collections.Generic.List[object]]::new()
                    $cutoff = (Get-Date).ToUniversalTime().AddMinutes(-30)
                    if ([System.IO.File]::Exists($StatePath))
                    {
                        try
                        {
                            $existing = ([System.IO.File]::ReadAllText($StatePath, [System.Text.Encoding]::UTF8)) | ConvertFrom-Json
                            if ($existing -and $existing.items)
                            {
                                foreach ($entry in @($existing.items))
                                {
                                    $dt = ConvertFrom-IntuneSyncTimeText -Text ([string]$entry.sinceUtc)
                                    if ($null -eq $dt -or $dt -lt $cutoff) { continue }
                                    if ($PolicyId -and [string]$entry.policyId -eq $PolicyId) { continue }
                                    $items.Add($entry)
                                }
                            }
                        }
                        catch { }
                    }

                    $patterns = @($nameRules | Where-Object { $_.Pattern } | ForEach-Object { [string]$_.Pattern } | Select-Object -Unique)
                    $knownIds = @()
                    $knownVar = Get-Variable -Name knownIntuneAppIds -ValueOnly -ErrorAction SilentlyContinue
                    if ($knownVar) { $knownIds = @($knownVar | Where-Object { $_ } | Select-Object -Unique) }

                    $items.Add([pscustomobject]@{
                        id = [guid]::NewGuid().ToString('N')
                        policyId = [string]$PolicyId
                        sinceUtc = [string]$SinceUtc
                        appName = [string]$appName
                        patterns = [string[]]$patterns
                        appIds = [string[]]$knownIds
                    })
                    $payload = @{ items = @($items) } | ConvertTo-Json -Depth 5 -Compress
                    [System.IO.File]::WriteAllText($StatePath, $payload, [System.Text.UTF8Encoding]::new($false))
                }
                catch { }
            }
        }

        function Clear-IntuneSyncPendingItems([string[]]$ProcessedIds, [string]$StatePath = (Get-IntuneSyncStatePath))
        {
            $null = Invoke-WithIntuneSyncStateLock {
                if (![System.IO.File]::Exists($StatePath)) { return }
                try
                {
                    $raw = [System.IO.File]::ReadAllText($StatePath, [System.Text.Encoding]::UTF8)
                    $parsed = if (![string]::IsNullOrWhiteSpace($raw)) { $raw | ConvertFrom-Json } else { $null }
                    $handled = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
                    foreach ($pidItem in @($ProcessedIds)) { if ($pidItem) { $null = $handled.Add($pidItem) } }

                    $remaining = [System.Collections.Generic.List[object]]::new()
                    $cutoff = (Get-Date).ToUniversalTime().AddMinutes(-30)
                    if ($parsed -and $parsed.items)
                    {
                        foreach ($entry in @($parsed.items))
                        {
                            if ($entry.id -and $handled.Contains([string]$entry.id)) { continue }
                            $dt = ConvertFrom-IntuneSyncTimeText -Text ([string]$entry.sinceUtc)
                            if ($null -ne $dt -and $dt -ge $cutoff) { $remaining.Add($entry) }
                        }
                    }

                    if ($remaining.Count -eq 0)
                    {
                        [System.IO.File]::Delete($StatePath)
                    }
                    else
                    {
                        $payload = @{ items = @($remaining) } | ConvertTo-Json -Depth 5 -Compress
                        [System.IO.File]::WriteAllText($StatePath, $payload, [System.Text.UTF8Encoding]::new($false))
                    }
                }
                catch { }
            }
        }

        function Get-RemediationReportWaitReason(
            [string]$PolicyId,
            $SinceUtc = $null,
            [int]$MinFallbackSeconds = 210,
            [int]$SettleSeconds = 15,
            [string]$HealthLogPath = (Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'Microsoft\IntuneManagementExtension\Logs\HealthScripts.log'))
        {
            if ($SinceUtc -isnot [datetime]) { return $null }

            $nowUtc = (Get-Date).ToUniversalTime()
            $windowStartUtc = $SinceUtc.AddSeconds(-10)
            $hasPolicy = $PolicyId -match '\A[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\z'
            $escapedPolicy = if ($hasPolicy) { [regex]::Escape($PolicyId) } else { '' }

            $sawDelayAtUtc = $null
            $delaySecs = 0
            $sawPolicySent = $false
            $completedAtUtc = $null

            $logFiles = [System.Collections.Generic.List[string]]::new()
            if (![string]::IsNullOrWhiteSpace($HealthLogPath))
            {
                try
                {
                    $logDir = Split-Path -Path $HealthLogPath -Parent
                    $baseName = [System.IO.Path]::GetFileNameWithoutExtension($HealthLogPath)
                    if ($logDir -and [System.IO.Directory]::Exists($logDir) -and $baseName)
                    {
                        $dirInfo = [System.IO.DirectoryInfo]::new($logDir)
                        foreach ($rotated in @($dirInfo.GetFiles("$baseName-*.log") | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1))
                        {
                            $logFiles.Add($rotated.FullName)
                        }
                    }
                }
                catch { }
                if ([System.IO.File]::Exists($HealthLogPath)) { $logFiles.Add($HealthLogPath) }
            }

            $entryPattern = '(?s)<!\[LOG\[(.*?)\]LOG\]!><time="([^"]+)"\s+date="([^"]+)"'
            foreach ($logFilePath in $logFiles)
            {
                $text = Read-LogTailText -Path $logFilePath -MaxBytes 262144
                if (!$text) { continue }
                foreach ($m in [regex]::Matches($text, $entryPattern))
                {
                    $entryUtc = ConvertFrom-CmTraceTimestamp -TimeText $m.Groups[2].Value -DateText $m.Groups[3].Value
                    if ($null -eq $entryUtc -or $entryUtc -lt $windowStartUtc) { continue }
                    $msg = $m.Groups[1].Value

                    if ($msg -match 'Policy Result workload is delayed for (\d+) secs')
                    {
                        $sawDelayAtUtc = $entryUtc
                        $delaySecs = [int]$Matches[1]
                        $completedAtUtc = $null
                    }
                    if ($hasPolicy -and $msg -match 'data in request\s*=' -and $msg -match ('"PolicyId"\s*:\s*"' + $escapedPolicy + '"'))
                    {
                        $sawPolicySent = $true
                    }
                    if ($msg -match '\[HS\]\s+(?:Saving policy results|Runner-+.*policy poller stopped\.)')
                    {
                        $afterDelay = if ($null -eq $sawDelayAtUtc)
                        {
                            $true
                        }
                        elseif ($hasPolicy)
                        {
                            $entryUtc -ge $sawDelayAtUtc
                        }
                        else
                        {
                            # Without a PolicyId, another policy finishing mid-delay must not cut short the delay window.
                            $entryUtc -ge $sawDelayAtUtc.AddSeconds($delaySecs)
                        }
                        $matchesPolicy = (!$hasPolicy) -or $sawPolicySent
                        if ($afterDelay -and $matchesPolicy)
                        {
                            $completedAtUtc = $entryUtc
                        }
                    }
                }
            }

            if ($null -ne $completedAtUtc)
            {
                if ($SettleSeconds -gt 0 -and $nowUtc -lt $completedAtUtc.AddSeconds($SettleSeconds))
                {
                    return 'Intune Management Extension is finishing remediation reporting'
                }
                return $null
            }

            if ($null -ne $sawDelayAtUtc)
            {
                $dueUtc = $sawDelayAtUtc.AddSeconds($delaySecs + 45)
                if ($nowUtc -lt $dueUtc)
                {
                    return "Intune Management Extension is waiting to upload remediation results (delayed ${delaySecs}s)"
                }
                return $null
            }

            if ($MinFallbackSeconds -gt 0 -and $nowUtc -lt $SinceUtc.AddSeconds($MinFallbackSeconds))
            {
                return 'Intune Management Extension may still be reporting remediation results'
            }

            return $null
        }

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
                        Where-Object { $_.ProcessId -ne $PID -and $_.Name -ne 'conhost.exe' })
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

        function Test-RemovedAppTitleMatch([string]$Title, [string[]]$ExtraPatterns = @(), [string[]]$ExtraAppNames = @())
        {
            if ([string]::IsNullOrWhiteSpace($Title)) { return $false }
            foreach ($rule in $nameRules)
            {
                if ($rule.Pattern -and $Title -match $rule.Pattern) { return $true }
            }
            foreach ($pattern in @($ExtraPatterns))
            {
                if ($pattern -and $Title -match $pattern) { return $true }
            }
            $namesToCheck = [System.Collections.Generic.List[string]]::new()
            if ($appName) { $namesToCheck.Add($appName) }
            foreach ($extraName in @($ExtraAppNames)) { if ($extraName) { $namesToCheck.Add($extraName) } }
            foreach ($candidateName in $namesToCheck)
            {
                if (([regex]::Matches($candidateName, '[A-Za-z0-9]').Count -ge 3) -and $candidateName -ne 'the app')
                {
                    if ($Title -match "(?i)(?:^|\b)$([regex]::Escape($candidateName))(?:\b|$)") { return $true }
                }
            }
            return $false
        }

        function Get-MatchingIntuneWin32AppInfo(
            [string]$LogDirectory = (Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'Microsoft\IntuneManagementExtension\Logs'),
            [string[]]$ExtraAppIds = @(),
            [string[]]$ExtraPatterns = @(),
            [string[]]$ExtraAppNames = @())
        {
            $guidPattern = '\A[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}\z'
            $appIds = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
            $hashes = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
            $appHashes = @{}

            $knownVar = Get-Variable -Name knownIntuneAppIds -ValueOnly -ErrorAction SilentlyContinue
            foreach ($seedId in (@($knownVar) + @($ExtraAppIds)))
            {
                if ($seedId -and [string]$seedId -match $guidPattern)
                {
                    $null = $appIds.Add([string]$seedId)
                }
            }

            if ([string]::IsNullOrWhiteSpace($LogDirectory) -or ![System.IO.Directory]::Exists($LogDirectory))
            {
                return [pscustomobject]@{ AppIds = $appIds; Hashes = $hashes }
            }

            $files = [System.Collections.Generic.List[string]]::new()
            $current = [System.IO.Path]::Combine($LogDirectory, 'AppWorkload.log')
            if ([System.IO.File]::Exists($current)) { $files.Add($current) }
            try
            {
                $dirInfo = [System.IO.DirectoryInfo]::new($LogDirectory)
                foreach ($rotated in @($dirInfo.GetFiles('AppWorkload-*.log') | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 2))
                {
                    $files.Add($rotated.FullName)
                }
            }
            catch { }

            foreach ($file in $files)
            {
                $text = Read-LogTailText -Path $file -MaxBytes 3145728
                if (!$text) { continue }

                foreach ($m in [regex]::Matches($text, '"Id":"([0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12})","Name":"((?:\\.|[^"\\])+)"'))
                {
                    $id = $m.Groups[1].Value
                    $name = $m.Groups[2].Value
                    try { $name = [regex]::Unescape($name) } catch { }
                    if (Test-RemovedAppTitleMatch -Title $name -ExtraPatterns $ExtraPatterns -ExtraAppNames $ExtraAppNames)
                    {
                        $null = $appIds.Add($id)
                    }
                }

                foreach ($m in [regex]::Matches($text, 'App with id:\s*([0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12})[^\r\n]*\r?\nHash\s*=\s*([A-Za-z0-9+/=]+)'))
                {
                    $id = $m.Groups[1].Value.ToLowerInvariant()
                    $hash = $m.Groups[2].Value
                    if (!$appHashes.ContainsKey($id)) { $appHashes[$id] = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal) }
                    $null = $appHashes[$id].Add($hash)
                }

                foreach ($m in [regex]::Matches($text, '\\GRS\\([A-Za-z0-9+/=]+)\\([0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12})'))
                {
                    $hash = $m.Groups[1].Value
                    $id = $m.Groups[2].Value.ToLowerInvariant()
                    if (!$appHashes.ContainsKey($id)) { $appHashes[$id] = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal) }
                    $null = $appHashes[$id].Add($hash)
                }
            }

            foreach ($id in $appIds)
            {
                $key = $id.ToLowerInvariant()
                if ($appHashes.ContainsKey($key))
                {
                    foreach ($h in $appHashes[$key]) { $null = $hashes.Add($h) }
                }
            }

            return [pscustomobject]@{ AppIds = $appIds; Hashes = $hashes }
        }

        function Test-IntuneAppFailed($Win32Key, [string]$ScopeName, [string]$AppId)
        {
            # Check IME Reporting and per-app EnforcementStateMessage (including JSON-escaped values).
            $scopes = [System.Collections.Generic.List[string]]::new()
            $scopes.Add($ScopeName)
            if ($ScopeName -ne '00000000-0000-0000-0000-000000000000') { $scopes.Add('00000000-0000-0000-0000-000000000000') }

            foreach ($scope in $scopes)
            {
                $reportKey = $null
                try
                {
                    $reportKey = $Win32Key.OpenSubKey("Reporting\$scope\$AppId", $false)
                    if ($reportKey)
                    {
                        $json = [string]$reportKey.GetValue('ReportingState')
                        if ($json)
                        {
                            if ($json -match '\\?"EnforcementState\\?"\s*:\s*5\d{3}\b') { return $true }
                            if ($json -match '\\?"EnforcementErrorCode\\?"\s*:\s*(-?[1-9]\d*)') { return $true }
                        }
                    }
                }
                catch { }
                finally { if ($reportKey) { $reportKey.Dispose() } }

                $scopeKey = $null
                try
                {
                    $scopeKey = $Win32Key.OpenSubKey($scope, $false)
                    if ($scopeKey)
                    {
                        $prefix = $AppId + '_'
                        foreach ($subName in @($scopeKey.GetSubKeyNames()))
                        {
                            if (!$subName.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)) { continue }
                            $enfKey = $null
                            try
                            {
                                $enfKey = $scopeKey.OpenSubKey("$subName\EnforcementStateMessage", $false)
                                if ($enfKey)
                                {
                                    $json = [string]$enfKey.GetValue('EnforcementStateMessage')
                                    if ($json)
                                    {
                                        if ($json -match '\\?"EnforcementState\\?"\s*:\s*5\d{3}\b') { return $true }
                                        if ($json -match '\\?"(?:Enforcement)?ErrorCode\\?"\s*:\s*(-?[1-9]\d*)') { return $true }
                                    }
                                }
                            }
                            catch { }
                            finally { if ($enfKey) { $enfKey.Dispose() } }
                        }
                    }
                }
                catch { }
                finally { if ($scopeKey) { $scopeKey.Dispose() } }
            }

            return $false
        }

        function Reset-IntuneWin32Reevaluation(
            [Microsoft.Win32.RegistryHive]$RegistryHive = [Microsoft.Win32.RegistryHive]::LocalMachine,
            [string]$SubKeyPath = 'SOFTWARE\Microsoft\IntuneManagementExtension\Win32Apps',
            [string]$LogDirectory = (Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'Microsoft\IntuneManagementExtension\Logs'),
            [string[]]$ExtraAppIds = @(),
            [string[]]$ExtraPatterns = @(),
            [string[]]$ExtraAppNames = @())
        {
            # Clear stale V3 subgraph re-evaluation (8h SubgraphEvaluationTimeUTC) and GRS (24h) timers ONLY for matched
            # apps while IME is stopped. Never wipe unrelated apps or failed-app backoff schedules.
            # Use Microsoft.Win32.RegistryKey directly because Base64 subgraph hashes contain '/'.
            $guidPattern = '\A[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\z'
            $matched = Get-MatchingIntuneWin32AppInfo -LogDirectory $LogDirectory -ExtraAppIds $ExtraAppIds -ExtraPatterns $ExtraPatterns -ExtraAppNames $ExtraAppNames
            $hasMatchedTarget = ($matched.AppIds.Count -gt 0) -or ($matched.Hashes.Count -gt 0)
            if (!$hasMatchedTarget)
            {
                Write-Log 'No matching Intune Win32 app subgraphs found; leaving other Win32 app schedules untouched.'
                return 0
            }

            $baseKey = $null
            $win32Key = $null
            try
            {
                $baseKey = [Microsoft.Win32.RegistryKey]::OpenBaseKey($RegistryHive, [Microsoft.Win32.RegistryView]::Registry64)
                $win32Key = $baseKey.OpenSubKey($SubKeyPath, $true)
                if (!$win32Key) { return 0 }

                $scopeNames = @($win32Key.GetSubKeyNames() | Where-Object { $_ -match $guidPattern })
                $resetCount = 0

                foreach ($scopeName in $scopeNames)
                {
                    $grsKey = $null
                    try
                    {
                        $grsKey = $win32Key.OpenSubKey("$scopeName\GRS", $true)
                        if (!$grsKey) { continue }
                        foreach ($hashName in @($grsKey.GetSubKeyNames()))
                        {
                            $hashKey = $null
                            try
                            {
                                $hashKey = $grsKey.OpenSubKey($hashName, $true)
                                if (!$hashKey) { continue }
                                $valueNames = @($hashKey.GetValueNames())
                                $matchedValues = @($valueNames | Where-Object { $matched.AppIds.Contains($_) })
                                $isTarget = $matched.Hashes.Contains($hashName) -or ($matchedValues.Count -gt 0)
                                if (!$isTarget) { continue }

                                $changed = $false
                                if ($valueNames -contains 'SubgraphEvaluationTimeUTC')
                                {
                                    $hashKey.DeleteValue('SubgraphEvaluationTimeUTC', $false)
                                    $changed = $true
                                }
                                foreach ($val in $matchedValues)
                                {
                                    $hashKey.DeleteValue($val, $false)
                                    $changed = $true
                                }
                                if ($changed) { $resetCount++ }
                            }
                            finally { if ($hashKey) { $hashKey.Dispose() } }
                        }
                    }
                    finally { if ($grsKey) { $grsKey.Dispose() } }
                }

                if ($resetCount -gt 0)
                {
                    Write-Log "Reset Intune Win32 re-evaluation schedule for $resetCount matched app subgraph(s)."
                }
                else
                {
                    Write-Log 'Matched Intune Win32 app had no cached GRS subgraphs to reset.'
                }
                return $resetCount
            }
            catch
            {
                Write-Log "Could not reset Intune Win32 re-evaluation state: $($_.Exception.Message)"
                return 0
            }
            finally
            {
                if ($win32Key) { $win32Key.Dispose() }
                if ($baseKey) { $baseKey.Dispose() }
            }
        }

        function Remove-IntuneSyncArtifact([string]$TaskName, $RootFolder = $null)
        {
            if ($TaskName -notmatch '\APackwright-ImeSync-[0-9a-f]{32}\z') { return }

            $scheduler = $null
            $folder = $RootFolder
            try
            {
                if ($null -eq $folder)
                {
                    $scheduler = New-Object -ComObject 'Schedule.Service'
                    $null = $scheduler.Connect()
                    $folder = $scheduler.GetFolder('\')
                }
                $null = $folder.DeleteTask($TaskName, 0)
            }
            catch { }
            finally
            {
                if ($null -eq $RootFolder -and $folder) { try { $null = [System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($folder) } catch { } }
                if ($scheduler) { try { $null = [System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($scheduler) } catch { } }
            }

            $stagePath = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) $TaskName
            for ($attempt = 1; $attempt -le 3; $attempt++)
            {
                try
                {
                    $item = Get-Item -LiteralPath $stagePath -Force -ErrorAction SilentlyContinue
                    if ($item -and $item.PSIsContainer -and !($item.Attributes -band [IO.FileAttributes]::ReparsePoint))
                    {
                        $scriptPath = Join-Path $stagePath 'Remediate.ps1'
                        if ([System.IO.File]::Exists($scriptPath)) { [System.IO.File]::Delete($scriptPath) }
                        [System.IO.Directory]::Delete($stagePath)
                    }
                    break
                }
                catch
                {
                    if ($attempt -eq 3) { Write-Log "Could not remove temporary Intune sync files for $TaskName. $($_.Exception.Message)" }
                    else { Start-Sleep -Milliseconds 300 }
                }
            }
        }

        function Clear-StaleIntuneSyncArtifact($RootFolder)
        {
            $activeExisting = $false
            $activeNames = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
            try
            {
                $nowLocal = Get-Date
                foreach ($task in @($RootFolder.GetTasks(1)))
                {
                    if ($task.Name -notmatch '\APackwright-ImeSync-[0-9a-f]{32}\z') { continue }
                    if ($task.State -eq 4)
                    {
                        # Another delayed Intune sync helper is already running and will read merged pending items.
                        $activeExisting = $true
                        $null = $activeNames.Add($task.Name)
                        continue
                    }
                    if ($task.State -eq 3 -and $task.NextRunTime -gt $nowLocal.AddSeconds(-5) -and $task.NextRunTime -lt $nowLocal.AddMinutes(30))
                    {
                        # A valid pending task is already scheduled; keep it so we never drop sibling remediations.
                        $activeExisting = $true
                        $null = $activeNames.Add($task.Name)
                        continue
                    }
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
                    if ($activeNames.Contains($dir.Name)) { continue }
                    if ($dir.LastWriteTimeUtc -lt $cutoff)
                    {
                        Remove-IntuneSyncArtifact -TaskName $dir.Name -RootFolder $RootFolder
                    }
                }
            }
            catch { }

            return $activeExisting
        }

        function Register-IntuneSyncTask([int]$DelaySeconds = 45)
        {
            if ($ProfileOwner -or !$elevated) { return }

            $stagePath = $null
            $taskId = $null
            $scheduler = $null
            $root = $null
            $definition = $null
            $trigger = $null
            $action = $null
            try
            {
                $ime = Get-Service -Name 'IntuneManagementExtension' -ErrorAction SilentlyContinue
                $imeRunning = $ime -and $ime.Status -eq 'Running'
                if ($ime -is [System.IDisposable]) { $ime.Dispose() }
                if (!$imeRunning)
                {
                    Write-Log 'IntuneManagementExtension service is not running. Skipping delayed Intune check-in.'
                    return
                }

                if ([string]::IsNullOrWhiteSpace($PSCommandPath) -or !(Test-Path -LiteralPath $PSCommandPath -PathType Leaf -ErrorAction SilentlyContinue))
                {
                    Write-Log 'Could not locate the running remediation script. Skipping delayed Intune check-in.'
                    return
                }

                $nowUtc = (Get-Date).ToUniversalTime()
                $sinceText = ConvertTo-IntuneSyncTimeText -Utc $nowUtc
                $policyId = ''
                if ($PSCommandPath -match '\\HealthScripts\\([0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})_[^\\]+\\')
                {
                    $policyId = $Matches[1]
                }

                # Record this remediation's policy/app details in the shared state file before checking existing tasks
                # so an already-pending or running sync task waits for our report and resets our Win32 app too.
                Add-IntuneSyncPendingItem -PolicyId $policyId -SinceUtc $sinceText

                $scheduler = New-Object -ComObject 'Schedule.Service'
                $null = $scheduler.Connect()
                $root = $scheduler.GetFolder('\')
                if (Clear-StaleIntuneSyncArtifact -RootFolder $root)
                {
                    Write-Log 'A delayed Intune check-in task is already scheduled or running; merged this remediation into its queue.'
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

                $startUtc = $nowUtc.AddSeconds($DelaySeconds)
                $endUtc = $startUtc.AddMinutes(25)
                $definition = $scheduler.NewTask(0)
                $definition.RegistrationInfo.Description = "Packwright delayed Intune Management Extension check-in after removing $appName."
                $definition.Principal.UserId = 'NT AUTHORITY\SYSTEM'
                $definition.Principal.LogonType = 5  # TASK_LOGON_SERVICE_ACCOUNT
                $definition.Principal.RunLevel = 1   # TASK_RUNLEVEL_HIGHEST
                $definition.Settings.DisallowStartIfOnBatteries = $false
                $definition.Settings.StopIfGoingOnBatteries = $false
                $definition.Settings.StartWhenAvailable = $false
                $definition.Settings.ExecutionTimeLimit = 'PT20M'
                $definition.Settings.MultipleInstances = 2  # TASK_INSTANCES_IGNORE_NEW
                $definition.Settings.DeleteExpiredTaskAfter = 'PT1M'

                $trigger = $definition.Triggers.Create(1)  # TASK_TRIGGER_TIME
                $trigger.StartBoundary = ConvertTo-IntuneSyncTimeText -Utc $startUtc
                $trigger.EndBoundary = ConvertTo-IntuneSyncTimeText -Utc $endUtc

                $policyArg = if ($policyId) { ' -SyncPolicyId ' + $policyId } else { '' }
                $sinceArg = ' -SyncSinceUtc ' + $sinceText

                $action = $definition.Actions.Create(0)  # TASK_ACTION_EXEC
                $action.Path = "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe"
                $action.Arguments = ('-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File "{0}" -SyncIntuneTask {1}{2}{3}' -f $helper, $taskId, $policyArg, $sinceArg)

                # TASK_CREATE | TASK_DONT_ADD_PRINCIPAL_ACE. Only System and admins can change the task.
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
            finally
            {
                foreach ($com in @($action, $trigger, $definition, $root, $scheduler))
                {
                    if ($com) { try { $null = [System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($com) } catch { } }
                }
            }
        }

        function Get-MergedRemediationWaitReason([string]$PolicyId, $SinceParsed, $PendingItems)
        {
            $reason = Get-RemediationReportWaitReason -PolicyId $PolicyId -SinceUtc $SinceParsed
            if ($reason) { return $reason }
            foreach ($item in @($PendingItems))
            {
                $itemSince = ConvertFrom-IntuneSyncTimeText -Text ([string]$item.sinceUtc)
                if ($null -eq $itemSince) { continue }
                $itemPolicy = [string]$item.policyId
                if ($PolicyId -and $itemPolicy -eq $PolicyId -and $SinceParsed -is [datetime] -and $itemSince -le $SinceParsed) { continue }
                $itemReason = Get-RemediationReportWaitReason -PolicyId $itemPolicy -SinceUtc $itemSince
                if ($itemReason) { return $itemReason }
            }
            return $null
        }

        function Invoke-IntuneSyncTask(
            [string]$TaskName,
            [string]$PolicyId = $null,
            [string]$SinceUtc = $null,
            [int]$MaxWaitSeconds = 900,
            [int]$PollSeconds = 15)
        {
            if ($ProfileOwner -or !$elevated -or $TaskName -notmatch '\APackwright-ImeSync-[0-9a-f]{32}\z') { return }

            $sinceParsed = ConvertFrom-IntuneSyncTimeText -Text $SinceUtc
            $pendingItems = @()
            $processedIds = [System.Collections.Generic.List[string]]::new()

            try
            {
                $ime = Get-Service -Name 'IntuneManagementExtension' -ErrorAction SilentlyContinue
                $imeRunning = $ime -and $ime.Status -eq 'Running'
                if ($ime -is [System.IDisposable]) { $ime.Dispose() }
                if (!$imeRunning)
                {
                    Write-Log 'IntuneManagementExtension service is not running. Skipping restart.'
                    return
                }

                $waitedForBusy = $false
                $lastReason = ''
                $timer = [System.Diagnostics.Stopwatch]::StartNew()
                while ($true)
                {
                    $pendingItems = @(Read-IntuneSyncPendingItems)
                    $busy = Get-MergedRemediationWaitReason -PolicyId $PolicyId -SinceParsed $sinceParsed -PendingItems $pendingItems
                    if (!$busy) { $busy = Get-IntuneBusyReason }
                    if (!$busy)
                    {
                        if ($waitedForBusy -and $PollSeconds -gt 0)
                        {
                            # Allow IME a brief settle window after active work finishes to report its results.
                            Start-Sleep -Seconds $PollSeconds
                            $pendingItems = @(Read-IntuneSyncPendingItems)
                            $busy = Get-MergedRemediationWaitReason -PolicyId $PolicyId -SinceParsed $sinceParsed -PendingItems $pendingItems
                            if (!$busy) { $busy = Get-IntuneBusyReason }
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

                    if ($busy -ne $lastReason)
                    {
                        Write-Log "Waiting for Intune activity to finish before restarting IME ($busy)."
                        $lastReason = $busy
                    }
                    if ($PollSeconds -gt 0) { Start-Sleep -Seconds $PollSeconds }
                    else { Start-Sleep -Milliseconds 50 }
                }

                $ime = Get-Service -Name 'IntuneManagementExtension' -ErrorAction SilentlyContinue
                $imeRunning = $ime -and $ime.Status -eq 'Running'
                if ($ime -is [System.IDisposable]) { $ime.Dispose() }
                if (!$imeRunning)
                {
                    Write-Log 'IntuneManagementExtension service is no longer running. Skipping restart.'
                    return
                }

                $extraAppIds = [System.Collections.Generic.List[string]]::new()
                $extraPatterns = [System.Collections.Generic.List[string]]::new()
                $extraAppNames = [System.Collections.Generic.List[string]]::new()
                foreach ($item in $pendingItems)
                {
                    if ($item.id) { $processedIds.Add([string]$item.id) }
                    foreach ($idVal in @($item.appIds)) { if ($idVal) { $extraAppIds.Add([string]$idVal) } }
                    foreach ($patVal in @($item.patterns)) { if ($patVal) { $extraPatterns.Add([string]$patVal) } }
                    if ($item.appName) { $extraAppNames.Add([string]$item.appName) }
                }

                Write-Log 'Restarting IntuneManagementExtension service to trigger an Intune check-in.'
                try
                {
                    Stop-Service -Name 'IntuneManagementExtension' -Force -ErrorAction Stop
                    $ime = Get-Service -Name 'IntuneManagementExtension' -ErrorAction Stop
                    try
                    {
                        if ($ime.PSObject.Methods['WaitForStatus'])
                        {
                            $ime.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Stopped, [TimeSpan]::FromSeconds(60))
                        }
                    }
                    finally { if ($ime -is [System.IDisposable]) { $ime.Dispose() } }

                    if ($extraAppIds.Count -or $extraPatterns.Count -or $extraAppNames.Count)
                    {
                        $null = Reset-IntuneWin32Reevaluation -ExtraAppIds @($extraAppIds) -ExtraPatterns @($extraPatterns) -ExtraAppNames @($extraAppNames)
                    }
                    else
                    {
                        $null = Reset-IntuneWin32Reevaluation
                    }

                    Start-Service -Name 'IntuneManagementExtension' -ErrorAction Stop
                    $ime = Get-Service -Name 'IntuneManagementExtension' -ErrorAction Stop
                    try
                    {
                        if ($ime.PSObject.Methods['WaitForStatus'])
                        {
                            $ime.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Running, [TimeSpan]::FromSeconds(60))
                        }
                    }
                    finally { if ($ime -is [System.IDisposable]) { $ime.Dispose() } }
                    Write-Log 'IntuneManagementExtension service restarted and is running.'
                    if ($processedIds.Count -gt 0) { Clear-IntuneSyncPendingItems -ProcessedIds @($processedIds) }
                }
                catch
                {
                    Write-Log "Could not restart IntuneManagementExtension cleanly: $($_.Exception.Message)"
                    for ($recoverAttempt = 1; $recoverAttempt -le 3; $recoverAttempt++)
                    {
                        try
                        {
                            $ime = Get-Service -Name 'IntuneManagementExtension' -ErrorAction SilentlyContinue
                            $isRunning = $ime -and $ime.Status -eq 'Running'
                            $hasService = $null -ne $ime
                            if ($ime -is [System.IDisposable]) { $ime.Dispose() }
                            if (!$hasService -or $isRunning) { break }
                            Start-Service -Name 'IntuneManagementExtension' -ErrorAction Stop
                            Write-Log 'Recovered IntuneManagementExtension service back to Running.'
                            break
                        }
                        catch
                        {
                            if ($recoverAttempt -eq 3)
                            {
                                Write-Log "Could not recover IntuneManagementExtension service: $($_.Exception.Message)"
                            }
                            elseif ($PollSeconds -gt 0)
                            {
                                Start-Sleep -Seconds 5
                            }
                        }
                    }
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
