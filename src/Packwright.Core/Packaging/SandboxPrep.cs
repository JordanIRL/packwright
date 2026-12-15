using System.Text;

namespace Packwright.Core.Packaging;

/// <summary>
/// The part every Windows Sandbox run shares: it makes the sandbox fit for installing apps, checks that it can, and
/// copies out the logs installers write. Written next to the run's own script and dot-sourced by it.
/// </summary>
public static class SandboxPrep
{
    public const string ScriptFileName = "Prepare-Sandbox.ps1";

    public const string CheckMsiFileName = "Packwright-Sandbox-Check.msi";

    /// <summary>Product code of the small package installed and removed to check the sandbox can install apps.</summary>
    public const string CheckProductCode = "{5C0F4D2A-7E1B-4B8C-9A63-2F1E0D9C8B71}";

    /// <summary>Writes the shared script and the check package into <paramref name="folder"/>.</summary>
    public static void WriteTo(string folder)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, ScriptFileName), Script, new UTF8Encoding(true));
        using var msi = typeof(SandboxPrep).Assembly.GetManifestResourceStream("Packwright.Core.Resources.sandbox-check.msi")
            ?? throw new InvalidOperationException("The sandbox check package is missing from Packwright.");
        using var file = File.Create(Path.Combine(folder, CheckMsiFileName));
        msi.CopyTo(file);
    }

    public const string Script =
        """
        <#
        .SYNOPSIS
        Prepares Windows Sandbox for installing apps, checks that it can, and collects installer logs.

        .DESCRIPTION
        Dot-sourced by Packwright's Windows Sandbox scripts.

        Initialize-Sandbox turns off the Smart App Control check that makes every Windows Installer package wait for
        minutes in Windows Sandbox on current Windows 11 builds (github.com/microsoft/Windows-Sandbox/issues/68) and
        Microsoft Defender's scanning of every file an installer writes, turns on Windows Installer logging, and records
        what the sandbox is like. It changes nothing outside Windows Sandbox.

        Test-SandboxInstall installs and removes a tiny package, to show the sandbox can install apps at all.

        Save-InstallerLogs copies the logs installers write to the temporary folders into the results.
        #>

        $script:LogRoots = @(@($env:TEMP, (Join-Path -Path $env:SystemRoot -ChildPath 'Temp')) | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | ForEach-Object { (Get-Item -LiteralPath $_).FullName.TrimEnd([System.IO.Path]::DirectorySeparatorChar) } | Select-Object -Unique)

        function Initialize-Sandbox
        {
            param
            (
                # Windows version and build of the PC running the sandbox, as Packwright saw it.
                [System.String]$HostWindows = ''
            )

            $info = [ordered]@{
                windows = ''
                host = [System.String]$HostWindows
                user = [string]$env:USERNAME
                isSandbox = ($env:USERNAME -eq 'WDAGUtilityAccount')
                isAdmin = $false
                smartAppControl = ''
                realtimeScanning = ''
                msiLogging = $false
                internet = ''
                webView2 = ''
                selfTest = $null
            }

            try
            {
                $cv = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
                $info.windows = '{0}, build {1}.{2}' -f $cv.DisplayVersion, $cv.CurrentBuild, $cv.UBR
            }
            catch { }

            try
            {
                $principal = [System.Security.Principal.WindowsPrincipal][System.Security.Principal.WindowsIdentity]::GetCurrent()
                $info.isAdmin = $principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)
            }
            catch { }

            # Installers started from here skip the "Open File - Security Warning" prompt for downloaded files.
            $env:SEE_MASK_NOZONECHECKS = '1'

            if ($info.isSandbox)
            {
                $info.smartAppControl = Disable-SlowPackageCheck
                $info.realtimeScanning = Disable-RealtimeScanning
                $info.msiLogging = Enable-InstallerLogging
            }
            else
            {
                $info.smartAppControl = 'NotSandbox'
            }

            $info.internet = Test-Internet
            $info.webView2 = Get-WebView2Version
            return $info
        }

        function Disable-SlowPackageCheck
        {
            $policy = 'HKLM:\SYSTEM\CurrentControlSet\Control\CI\Policy'
            if (-not (Test-Path -LiteralPath $policy)) { return 'NotPresent' }
            $value = (Get-ItemProperty -LiteralPath $policy -Name 'VerifiedAndReputablePolicyState' -ErrorAction SilentlyContinue).VerifiedAndReputablePolicyState
            if ($null -ne $value -and [System.Int32]$value -eq 0) { return 'AlreadyOff' }
            try
            {
                $null = New-ItemProperty -LiteralPath $policy -Name 'VerifiedAndReputablePolicyState' -Value 0 -PropertyType DWord -Force
            }
            catch
            {
                return "Failed: $($_.Exception.Message)"
            }

            # The policy takes effect once Code Integrity reloads it.
            $ciTool = Join-Path -Path $env:SystemRoot -ChildPath 'System32\CiTool.exe'
            if (-not (Test-Path -LiteralPath $ciTool)) { return 'TurnedOff' }
            try
            {
                $empty = Join-Path -Path $env:TEMP -ChildPath 'packwright-empty.txt'
                [System.IO.File]::WriteAllText($empty, '')
                $output = Join-Path -Path $env:TEMP -ChildPath 'packwright-citool.txt'
                $process = Start-Process -FilePath $ciTool -ArgumentList '--refresh', '--json' -RedirectStandardInput $empty -RedirectStandardOutput $output -NoNewWindow -PassThru
                $null = $process.Handle
                if (-not $process.WaitForExit(60000))
                {
                    try { $process.Kill() } catch { }
                    return 'TurnedOffNotRefreshed'
                }
                return 'TurnedOff'
            }
            catch
            {
                return 'TurnedOffNotRefreshed'
            }
        }

        # Microsoft Defender scans every file an installer writes, which adds minutes to a large install. The sandbox is
        # thrown away after the test, so the scanning only costs time here.
        function Disable-RealtimeScanning
        {
            if (-not (Get-Command -Name 'Set-MpPreference' -ErrorAction SilentlyContinue)) { return 'NotPresent' }
            try
            {
                if (-not (Get-MpComputerStatus -ErrorAction Stop).RealTimeProtectionEnabled) { return 'AlreadyOff' }
                Set-MpPreference -DisableRealtimeMonitoring $true -ErrorAction Stop
                if (-not (Get-MpComputerStatus -ErrorAction Stop).RealTimeProtectionEnabled) { return 'TurnedOff' }

                # Tamper Protection keeps scanning on. Leaving the system drive out of it saves nearly as much.
                Add-MpPreference -ExclusionPath "$env:SystemDrive\" -ErrorAction Stop
                return 'Excluded'
            }
            catch
            {
                return "Failed: $($_.Exception.Message)"
            }
        }

        function Enable-InstallerLogging
        {
            $key = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Installer'
            try
            {
                if (-not (Test-Path -LiteralPath $key)) { $null = New-Item -Path $key -Force }
                $null = New-ItemProperty -LiteralPath $key -Name 'Logging' -Value 'voicewarmup' -PropertyType String -Force

                # A restore point before every package only adds waiting in a sandbox that's thrown away.
                $null = New-ItemProperty -LiteralPath $key -Name 'LimitSystemRestoreCheckpointing' -Value 1 -PropertyType DWord -Force
                return $true
            }
            catch
            {
                return $false
            }
        }

        function Test-Internet
        {
            try
            {
                $null = Invoke-WebRequest -Uri 'http://www.msftconnecttest.com/connecttest.txt' -UseBasicParsing -TimeoutSec 10
                return 'Reachable'
            }
            catch
            {
                return "NotReachable: $($_.Exception.Message)"
            }
        }

        function Get-WebView2Version
        {
            foreach ($key in 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'HKLM:\SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}')
            {
                $version = (Get-ItemProperty -LiteralPath $key -Name 'pv' -ErrorAction SilentlyContinue).pv
                if ($version -and $version -ne '0.0.0.0') { return [string]$version }
            }
            return ''
        }

        # Runs msiexec and waits for it, calling OnWait every few seconds while it runs.
        function Invoke-Msiexec([System.String]$Arguments, [System.Int32]$TimeoutSeconds, [System.Management.Automation.ScriptBlock]$OnWait)
        {
            $watch = [System.Diagnostics.Stopwatch]::StartNew()
            $process = Start-Process -FilePath 'msiexec.exe' -ArgumentList $Arguments -PassThru
            $null = $process.Handle
            $done = $false
            while (-not $done -and $watch.Elapsed.TotalSeconds -lt $TimeoutSeconds)
            {
                $done = $process.WaitForExit(5000)
                if (-not $done -and $null -ne $OnWait) { try { & $OnWait } catch { } }
            }
            if (-not $done) { try { $process.Kill() } catch { } }
            return [pscustomobject]@{
                seconds = [System.Math]::Round($watch.Elapsed.TotalSeconds, 1)
                exitCode = $(if ($done) { $process.ExitCode } else { $null })
                timedOut = -not $done
            }
        }

        # Installs and removes a tiny package. Passed, Slow (it took over a minute), Failed, TimedOut, NotRegistered or Missing.
        function Test-SandboxInstall([System.String]$MsiPath, [System.String]$ProductCode, [System.Management.Automation.ScriptBlock]$OnWait)
        {
            $result = [ordered]@{ outcome = 'Missing'; installSeconds = $null; uninstallSeconds = $null; exitCode = $null; detail = '' }
            if (-not (Test-Path -LiteralPath $MsiPath)) { return $result }
            try
            {
                $local = Join-Path -Path $env:TEMP -ChildPath (Split-Path -Path $MsiPath -Leaf)
                Copy-Item -LiteralPath $MsiPath -Destination $local -Force
                $install = Invoke-Msiexec -Arguments ('/i "{0}" ALLUSERS=1 /qn /norestart' -f $local) -TimeoutSeconds 600 -OnWait $OnWait
                $result.installSeconds = $install.seconds
                $result.exitCode = $install.exitCode
                if ($install.timedOut) { $result.outcome = 'TimedOut'; return $result }
                if (@(0, 3010) -notcontains $install.exitCode) { $result.outcome = 'Failed'; return $result }

                $registered = (Test-Path -LiteralPath "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\$ProductCode") -or
                    (Test-Path -LiteralPath "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$ProductCode")
                $uninstall = Invoke-Msiexec -Arguments ('/x {0} /qn /norestart' -f $ProductCode) -TimeoutSeconds 600 -OnWait $OnWait
                $result.uninstallSeconds = $uninstall.seconds
                if ($uninstall.timedOut) { $result.outcome = 'TimedOut'; return $result }
                if (@(0, 3010) -notcontains $uninstall.exitCode) { $result.outcome = 'Failed'; $result.exitCode = $uninstall.exitCode; return $result }
                if (-not $registered) { $result.outcome = 'NotRegistered'; return $result }
                $result.outcome = if ($result.installSeconds -gt 60) { 'Slow' } else { 'Passed' }
            }
            catch
            {
                $result.outcome = 'Failed'
                $result.detail = $_.Exception.Message
            }
            return $result
        }

        function Get-LogRootLabel([System.String]$Root)
        {
            if ($Root -eq ((Get-Item -LiteralPath $env:TEMP).FullName.TrimEnd([System.IO.Path]::DirectorySeparatorChar))) { return 'Temp' }
            return 'Windows Temp'
        }

        # Log files written to the temporary folders since a time: *.log, and text files named like logs.
        function Get-InstallerLogFiles([System.DateTime]$Since)
        {
            foreach ($root in $script:LogRoots)
            {
                Get-ChildItem -LiteralPath $root -Recurse -File -Force -ErrorAction SilentlyContinue | Where-Object {
                    $_.LastWriteTime -ge $Since -and $_.Length -gt 0 -and
                    ($_.Extension -eq '.log' -or ($_.Extension -eq '.txt' -and $_.Name -match '(?i)log|install|setup|error')) -and
                    $_.Name -notlike 'packwright-*'
                }
            }
        }

        function Copy-SharedFile([System.String]$Source, [System.String]$Target, [System.Int64]$MaxBytes)
        {
            try
            {
                $in = [System.IO.File]::Open($Source, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]'ReadWrite, Delete')
                try
                {
                    if ($in.Length -gt $MaxBytes) { $null = $in.Seek(-$MaxBytes, [System.IO.SeekOrigin]::End) }
                    $out = [System.IO.File]::Create($Target)
                    try { $in.CopyTo($out) } finally { $out.Dispose() }
                }
                finally
                {
                    $in.Dispose()
                }
                return $true
            }
            catch
            {
                return $false
            }
        }

        # Copies new and changed logs into Destination\Temp and Destination\Windows Temp. Copied remembers what was copied.
        function Save-InstallerLogs([System.DateTime]$Since, [System.String]$Destination, [System.Collections.Hashtable]$Copied)
        {
            foreach ($file in @(Get-InstallerLogFiles -Since $Since))
            {
                $stamp = '{0}|{1}' -f $file.LastWriteTimeUtc.Ticks, $file.Length
                if ($Copied.ContainsKey($file.FullName) -and $Copied[$file.FullName] -eq $stamp) { continue }
                $root = $script:LogRoots | Where-Object { $file.FullName.StartsWith($_ + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase) } | Select-Object -First 1
                if (-not $root) { continue }
                $target = Join-Path -Path (Join-Path -Path $Destination -ChildPath (Get-LogRootLabel -Root $root)) -ChildPath $file.FullName.Substring($root.Length + 1)
                $null = New-Item -Path (Split-Path -Path $target -Parent) -ItemType Directory -Force
                if (Copy-SharedFile -Source $file.FullName -Target $target -MaxBytes 32MB) { $Copied[$file.FullName] = $stamp }
            }
        }

        # Windows Installer's own record of each package it installed or removed since a time.
        function Save-InstallerEvents([System.DateTime]$Since, [System.String]$Destination)
        {
            try
            {
                $events = @(Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'MsiInstaller'; StartTime = $Since } -ErrorAction Stop | Sort-Object -Property TimeCreated)
                $null = New-Item -Path $Destination -ItemType Directory -Force
                $events | ForEach-Object { '{0:HH:mm:ss}  {1}  {2}' -f $_.TimeCreated, $_.Id, ($_.Message -replace '\s+', ' ') } |
                    Set-Content -LiteralPath (Join-Path -Path $Destination -ChildPath 'Windows Installer events.txt') -Encoding UTF8
            }
            catch { }
        }

        # Total size of the *.log files written since a time, and the newest of them, to see whether installers are still writing.
        function Get-LogState([System.DateTime]$Since)
        {
            $bytes = 0
            $newest = $null
            foreach ($root in $script:LogRoots)
            {
                foreach ($file in @(Get-ChildItem -LiteralPath $root -Recurse -File -Filter '*.log' -Force -ErrorAction SilentlyContinue))
                {
                    if ($file.LastWriteTime -lt $Since -or $file.Name -like 'packwright-*') { continue }
                    $bytes += $file.Length
                    if ($null -eq $newest -or $file.LastWriteTime -gt $newest.LastWriteTime) { $newest = $file }
                }
            }
            return [pscustomobject]@{ bytes = $bytes; newest = $newest }
        }

        # The last line written to a log file, read without disturbing the installer writing it.
        function Get-LastLogLine([System.IO.FileInfo]$File)
        {
            if ($null -eq $File) { return $null }
            try
            {
                $stream = [System.IO.File]::Open($File.FullName, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]'ReadWrite, Delete')
                try
                {
                    $head = New-Object -TypeName byte[] -ArgumentList 2
                    $null = $stream.Read($head, 0, 2)
                    $unicode = $head[0] -eq 0xFF -and $head[1] -eq 0xFE
                    $length = [System.Math]::Min($stream.Length, 8192)
                    $startPos = $stream.Length - $length
                    if ($unicode -and ($startPos % 2) -ne 0) { $startPos++; $length-- }
                    if ($length -le 0) { return $null }
                    $null = $stream.Seek($startPos, [System.IO.SeekOrigin]::Begin)
                    $buffer = New-Object -TypeName byte[] -ArgumentList $length
                    $read = $stream.Read($buffer, 0, $length)
                    if ($unicode -and ($read % 2) -ne 0) { $read-- }
                }
                finally
                {
                    $stream.Dispose()
                }

                if ($read -le 0) { return $null }
                $encoding = if ($unicode) { [System.Text.Encoding]::Unicode } else { [System.Text.Encoding]::UTF8 }
                $text = $encoding.GetString($buffer, 0, $read)
                $line = @($text -split "`r?`n" | ForEach-Object { $_.Trim([char[]]@([char]0, [char]32, [char]9)) } | Where-Object { $_ }) | Select-Object -Last 1
                if (-not $line) { return $null }
                if ($line.Length -gt 300) { $line = $line.Substring(0, 300) }
                return [ordered]@{ file = $File.Name; line = $line; at = $File.LastWriteTime.ToString('o') }
            }
            catch
            {
                return $null
            }
        }
        """;
}
