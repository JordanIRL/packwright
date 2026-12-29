using Packwright.Core.Generation;

namespace Packwright.Core.Packaging;

/// <summary>
/// Run-UpgradeTest.ps1: installs a previous package in Windows Sandbox, applies the new one over it and checks what became
/// of both. It has its own script and report, so the full lifecycle test and its results stay as they are.
/// </summary>
internal static class UpgradeRunner
{
    public const string Script = Start + "\n" + SandboxConfig.RunnerFunctions + "\n" + UpgradeScript.LookupFunctions + "\n\n" + Functions + "\n\n"
        + SandboxConfig.RunnerSetup + "\n" + Body + "\n" + SandboxConfig.RunnerEnd;

    private const string Start = """
        <#
        .SYNOPSIS
        Tests an upgrade from a previous PSAppDeployToolkit package in Windows Sandbox.

        .DESCRIPTION
        Installs the previous package from C:\PreviousPackage, which is shared read-only, and checks that it's installed.
        Then installs the new package over it as Intune does, and checks detection, the version in Installed apps, what
        became of the previous version, the uninstall and leftovers. When the previous package can't be installed, the
        new one isn't tried. Writes Results\<time>-Upgrade\results.json, with the logs of both packages in Logs, and
        closes Windows Sandbox.

        Start the test from Packwright, which prepares upgrade-config.json and the Previous folder for the two packages.
        #>
        [CmdletBinding()]
        param()

        $ErrorActionPreference = 'Stop'
        $toolsDir = $PSScriptRoot
        $config = Get-Content -LiteralPath (Join-Path -Path $toolsDir -ChildPath 'test-config.json') -Raw | ConvertFrom-Json
        $upgrade = Get-Content -LiteralPath (Join-Path -Path $toolsDir -ChildPath 'upgrade-config.json') -Raw | ConvertFrom-Json
        $package = 'C:\Package\Invoke-AppDeployToolkit.exe'
        $previousPackage = 'C:\PreviousPackage\Invoke-AppDeployToolkit.exe'
        $resultsDir = Join-Path -Path $toolsDir -ChildPath "Results\$(Get-Date -Format 'yyyyMMdd-HHmmss')-Upgrade"
        $null = New-Item -Path $resultsDir -ItemType Directory -Force
        $os = Get-CimInstance -ClassName Win32_OperatingSystem
        $report = [ordered]@{
            buildId = $config.buildId
            scenario = 'Upgrade'
            appName = $config.appName
            previous = $upgrade.previous
            target = $upgrade.target
            expected = $upgrade.expected
            started = (Get-Date).ToString('o')
            finished = $null
            heartbeat = $null
            computer = $env:COMPUTERNAME
            windows = "$($os.Caption) $($os.Version)"
            runs = [System.Collections.Generic.List[System.Object]]::new()
            checks = [System.Collections.Generic.List[System.Object]]::new()
            leftovers = [System.Collections.Generic.List[System.String]]::new()
            previousLeftovers = [System.Collections.Generic.List[System.String]]::new()
            apps = [System.Collections.Generic.List[System.Object]]::new()
            logs = [System.Collections.Generic.List[System.String]]::new()
            sandbox = $null
        }
        """;

    private const string Functions = """
        function Get-Check([System.String]$Id)
        {
            $report.checks | Where-Object { $_.id -eq $Id } | Select-Object -Last 1
        }

        function Test-SameVersion([System.String]$Left, [System.String]$Right)
        {
            $a = ConvertTo-PackwrightVersion $Left
            $b = ConvertTo-PackwrightVersion $Right
            $null -ne $a -and $null -ne $b -and $a -eq $b
        }

        function Get-EntryText($Entries)
        {
            (@($Entries) | ForEach-Object { if ($_.version -and $_.name.IndexOf($_.version, [System.StringComparison]::OrdinalIgnoreCase) -lt 0) { "$($_.name) $($_.version)" } else { $_.name } }) -join ', '
        }

        # The entries that belong to the app the test installs first: by its MSI codes, or by its name and publisher.
        function Select-AppEntry($Entries, $Identity)
        {
            $codes = @(@($Identity.productCodes) + @(if (@($Identity.upgradeCodes).Count -gt 0) { Get-PackwrightRelatedProduct -UpgradeCode $Identity.upgradeCodes }) | Where-Object { $_ })
            @($Entries) | Where-Object {
                $codes -contains $_.id -or
                ($Identity.name -and $_.name -match $Identity.name -and (-not $_.publisher -or -not $Identity.publisher -or $_.publisher -match $Identity.publisher))
            }
        }

        function Add-ReportApps($Entries, $Remaining)
        {
            $left = @($Remaining | ForEach-Object { $_.key })
            foreach ($entry in $Entries)
            {
                $program = Get-MainProgram -Icon $entry.icon
                $report.apps.Add([pscustomobject]@{ key = $entry.id; path = $entry.key; name = $entry.name; version = $entry.version; publisher = $entry.publisher; installLocation = $entry.installLocation; mainFile = [System.String]$program.path; mainFileVersion = [System.String]$program.version; msi = $entry.msi; hidden = $entry.hidden; removed = $(if ($null -eq $Remaining) { $null } else { $left -notcontains $entry.key }); folders = @() })
            }
        }

        function Skip-Uninstall([System.String]$Reason)
        {
            Add-Check -Id 'Uninstall-exit' -Title 'Uninstall skipped' -Status 'skipped' -Detail $Reason -Run 'Uninstall'
        }

        # Everything here reads $config, $package and the detection function of the package it's working on. Setting them in
        # this function is enough, as the functions it calls look them up here first.
        function Invoke-UpgradeTest
        {
            $worked = 'success', 'softReboot', 'hardReboot'
            $clean = Get-Snapshot
            $cleanKeys = @(Get-UninstallEntries | ForEach-Object { $_.key })
            $targetConfig = $config
            $targetPackage = $package

            # 1. The previous version, installed by its own package and checked by its own detection.
            $config = Get-Content -LiteralPath (Join-Path -Path $toolsDir -ChildPath 'Previous\test-config.json') -Raw | ConvertFrom-Json
            . (Join-Path -Path $toolsDir -ChildPath 'Previous\Test-Detection.ps1')
            $package = $previousPackage
            $package = Copy-PackageToSandbox -Folder 'Previous'
            $result = Invoke-Deployment -DeploymentType 'Install' -DeployMode 'Silent' -Run 'Previous install'
            $previousEntries = @(Get-UninstallEntries | Where-Object { $cleanKeys -notcontains $_.key })
            $previousApps = @($previousEntries | Where-Object { -not $_.hidden })
            $tracked = @(Select-AppEntry -Entries $previousApps -Identity $upgrade.identity)
            if ($tracked.Count -eq 0) { $tracked = @($previousApps | Where-Object { Test-SameVersion $_.version $upgrade.previous.version }) }
            if ($tracked.Count -eq 0) { $tracked = $previousApps }

            if ($worked -notcontains $result -or (Get-Check 'Previous install-detect').status -ne 'passed')
            {
                Add-Check -Id 'previous-version' -Title 'Previous version is installed' -Status 'failed' -Detail 'The previous package didn''t install its app, so there was nothing to upgrade. Test that package on its own first.' -Run 'Previous install'
                Add-Check -Id 'Upgrade-exit' -Title 'Upgrade not tried' -Status 'skipped' -Detail 'The previous version isn''t installed.' -Run 'Upgrade'
                Skip-Uninstall 'The upgrade wasn''t tried.'
                Add-ReportApps -Entries $previousEntries -Remaining $null
                return
            }
            if ($tracked.Count -eq 0)
            {
                Add-Check -Id 'previous-version' -Title 'Previous version is installed' -Status 'warning' -Detail 'It added nothing to Installed apps, so only its detection shows that it''s installed.' -Run 'Previous install'
            }
            elseif (-not $upgrade.previous.version -or @($tracked | Where-Object { Test-SameVersion $_.version $upgrade.previous.version }).Count -gt 0)
            {
                Add-Check -Id 'previous-version' -Title 'Previous version is installed' -Status 'passed' -Detail "Installed apps shows $(Get-EntryText $tracked)." -Run 'Previous install'
            }
            else
            {
                Add-Check -Id 'previous-version' -Title 'Previous version is installed' -Status 'warning' -Detail "Installed apps shows $(Get-EntryText $tracked) for a package of version $($upgrade.previous.version)." -Run 'Previous install'
            }

            # 2. The new package over it.
            $config = $targetConfig
            $package = $targetPackage
            . (Join-Path -Path $toolsDir -ChildPath 'Test-Detection.ps1')
            $package = Copy-PackageToSandbox
            $afterPrevious = Get-Snapshot
            $result = Invoke-Deployment -DeploymentType 'Install' -DeployMode 'Silent' -Run 'Upgrade'
            $code = $report.runs[$report.runs.Count - 1].exitCode
            $exit = Get-Check 'Upgrade-exit'
            $why = [System.String]$upgrade.exitCodes."$code"
            if ($why) { $exit.detail = "$($exit.detail) $why" }
            $entries = @(Get-UninstallEntries | Where-Object { $cleanKeys -notcontains $_.key })
            $visible = @($entries | Where-Object { -not $_.hidden })
            $kept = @($tracked | Where-Object { $old = $_; @($visible | Where-Object { $_.key -eq $old.key -and $_.version -eq $old.version }).Count -gt 0 })
            $previousKeys = @($previousEntries | ForEach-Object { $_.key })
            $added = @($visible | Where-Object { $previousKeys -notcontains $_.key })

            if ($upgrade.expected -eq 'Keep' -or $upgrade.expected -eq 'Stop')
            {
                if ($upgrade.expected -eq 'Stop')
                {
                    # The package is meant to report an error here, and Intune then doesn't look for the app.
                    $exit.title = 'Package stopped for the newer version'
                    $exit.status = if ($code -eq $upgrade.stopExitCode) { 'passed' } else { 'failed' }
                    $detect = Get-Check 'Upgrade-detect'
                    if ($detect) { $detect.status = 'info'; $detect.title = 'Detection after the package stopped' }

                    # Stopping on purpose is logged as an error too, so that says nothing about the package.
                    $log = Get-Check 'Upgrade-log'
                    if ($log -and $code -eq $upgrade.stopExitCode -and $log.status -eq 'warning') { $log.status = 'info' }
                }
                if ($kept.Count -eq $tracked.Count -and $added.Count -eq 0)
                {
                    Add-Check -Id 'upgrade-previous' -Title 'The newer version was left alone' -Status 'passed' -Detail "Installed apps still shows $(Get-EntryText $tracked)." -Run 'Upgrade'
                }
                else
                {
                    Add-Check -Id 'upgrade-previous' -Title 'The newer version was left alone' -Status 'failed' -Detail "It showed $(Get-EntryText $tracked) before, and shows $(Get-EntryText $visible) now." -Run 'Upgrade'
                }
                Skip-Uninstall 'The package didn''t install anything, so there''s nothing of its own to uninstall.'
                Add-ReportApps -Entries $entries -Remaining $null
                return
            }

            $current = @($visible | Where-Object { Test-SameVersion $_.version $upgrade.target.version })
            if ($worked -notcontains $result)
            {
                if ($kept.Count -gt 0) { Add-Check -Id 'upgrade-state' -Title 'Previous version after the failed upgrade' -Status 'info' -Detail "$(Get-EntryText $kept) is still installed." -Run 'Upgrade' }
                elseif ($current.Count -gt 0) { Add-Check -Id 'upgrade-state' -Title 'New version after the failed upgrade' -Status 'warning' -Detail "Installed apps shows $(Get-EntryText $current), even though the package reported a failure." -Run 'Upgrade' }
                else { Add-Check -Id 'upgrade-state' -Title 'Neither version is installed' -Status 'failed' -Detail 'The previous version is gone and the new one isn''t there, so people are left without the app.' -Run 'Upgrade' }
                Skip-Uninstall 'The upgrade failed.'
                Add-ReportApps -Entries $entries -Remaining $null
                return
            }

            # What the installer does with a newer version, or one that can't be compared, is up to the installer.
            $open = $upgrade.expected -eq 'Installer' -or $upgrade.expected -eq 'Unknown'
            if ($current.Count -gt 0)
            {
                Add-Check -Id 'upgrade-version' -Title 'New version is installed' -Status 'passed' -Detail "Installed apps shows $(Get-EntryText $current)." -Run 'Upgrade'
            }
            elseif ($open)
            {
                Add-Check -Id 'upgrade-version' -Title 'Version after the install' -Status 'info' -Detail "Installed apps shows $(Get-EntryText $visible)." -Run 'Upgrade'
            }
            elseif ($added.Count -gt 0 -or -not $upgrade.target.version)
            {
                Add-Check -Id 'upgrade-version' -Title 'New version is installed' -Status 'warning' -Detail "Installed apps shows $(Get-EntryText $visible), not version $($upgrade.target.version). Run a full lifecycle test so Packwright knows which version it shows." -Run 'Upgrade'
            }
            else
            {
                Add-Check -Id 'upgrade-version' -Title 'New version is installed' -Status 'failed' -Detail "Installed apps doesn't show version $($upgrade.target.version). It shows $(if ($visible.Count) { Get-EntryText $visible } else { 'nothing new' })." -Run 'Upgrade'
            }

            $names = Get-EntryText $tracked
            if ($tracked.Count -eq 0) { }
            elseif ($open)
            {
                Add-Check -Id 'upgrade-previous' -Title 'Version that was installed first' -Status 'info' -Detail $(if ($kept.Count -gt 0) { "$names is still listed." } else { "$names is no longer listed." }) -Run 'Upgrade'
            }
            elseif ($upgrade.expected -eq 'SideBySide')
            {
                if ($kept.Count -eq $tracked.Count) { Add-Check -Id 'upgrade-previous' -Title 'The other app was left alone' -Status 'passed' -Detail "$names is still installed." -Run 'Upgrade' }
                else { Add-Check -Id 'upgrade-previous' -Title 'The other app was left alone' -Status 'warning' -Detail "$names isn't listed any more, although no upgrade rule removes it." -Run 'Upgrade' }
            }
            elseif ($upgrade.expected -eq 'Reinstall')
            {
                $own = @(Select-AppEntry -Entries $visible -Identity $upgrade.identity)
                if ($own.Count -gt 1) { Add-Check -Id 'upgrade-previous' -Title 'The app is listed once' -Status 'failed' -Detail "Installed apps lists it $($own.Count) times: $(Get-EntryText $own)." -Run 'Upgrade' }
                else { Add-Check -Id 'upgrade-previous' -Title 'The app is listed once' -Status 'passed' -Detail 'Installing the same version again didn''t add a second entry.' -Run 'Upgrade' }
            }
            elseif ($kept.Count -gt 0)
            {
                $fix = if ($upgrade.expected -eq 'RemoveLegacy') { 'An upgrade rule should have removed it.' } else { 'Its installer doesn''t replace older versions. Choose Uninstall older versions first under Deployment, Upgrade.' }
                Add-Check -Id 'upgrade-previous' -Title 'Previous version is gone' -Status 'failed' -Detail "$(Get-EntryText $kept) is still listed next to the new version. $fix" -Run 'Upgrade'
            }
            else
            {
                Add-Check -Id 'upgrade-previous' -Title 'Previous version is gone' -Status 'passed' -Detail "$names is no longer listed." -Run 'Upgrade'
            }

            # 3. The new package's uninstall, and what's left of both versions. Another app that stays isn't a leftover.
            $null = Invoke-Deployment -DeploymentType 'Uninstall' -DeployMode 'Silent' -Run 'Uninstall'
            $final = @(Get-UninstallEntries | Where-Object { $cleanKeys -notcontains $_.key })
            $seen = @($entries) + @($previousEntries | Where-Object { $key = $_.key; @($entries | Where-Object { $_.key -eq $key }).Count -eq 0 })
            $before = $clean
            if ($upgrade.expected -eq 'SideBySide')
            {
                $seen = @($seen | Where-Object { $previousKeys -notcontains $_.key })
                $before = $afterPrevious
            }
            Add-ReportApps -Entries $seen -Remaining $final
            Add-AppFolders
            $remaining = @($seen | Where-Object { $key = $_.key; -not $_.hidden -and @($final | Where-Object { $_.key -eq $key }).Count -gt 0 })
            if ($remaining.Count -eq 0) { Add-Check -Id 'uninstall-apps' -Title 'Removed from Installed apps' -Status 'passed' -Detail $(if ($upgrade.expected -eq 'SideBySide') { 'Every entry this package added is gone.' } else { 'Every entry the two installs added is gone.' }) -Run 'Uninstall' }
            else { Add-Check -Id 'uninstall-apps' -Title 'Removed from Installed apps' -Status 'failed' -Detail "Still listed: $(Get-EntryText $remaining)." -Run 'Uninstall' }

            $leftovers = @(Compare-Snapshot -Before $before -After (Get-Snapshot))
            $leftovers | Select-Object -First 1000 | ForEach-Object { $report.leftovers.Add($_) }
            if ($leftovers.Count -eq 0) { Add-Check -Id 'uninstall-leftovers' -Title 'Uninstall leaves nothing behind' -Status 'passed' -Detail 'No new files, folders, registry keys, services or scheduled tasks remain.' -Run 'Uninstall' }
            else { Add-Check -Id 'uninstall-leftovers' -Title 'Uninstall leaves nothing behind' -Status 'warning' -Detail "$($leftovers.Count) items remain, for example $($leftovers[0])." -Run 'Uninstall' }

            if ($upgrade.expected -ne 'SideBySide')
            {
                $there = [System.Collections.Generic.HashSet[System.String]]::new([System.StringComparer]::OrdinalIgnoreCase)
                foreach ($part in 'files', 'registry', 'services', 'tasks') { foreach ($item in @($afterPrevious.$part)) { $null = $there.Add([System.String]$item) } }
                $old = @($leftovers | Where-Object { $there.Contains($_) })
                $old | Select-Object -First 1000 | ForEach-Object { $report.previousLeftovers.Add($_) }
                Add-Check -Id 'upgrade-leftovers' -Title 'Nothing is left of the previous version' -Status $(if ($old.Count) { 'warning' } else { 'passed' }) -Detail $(if ($old.Count) { "$($old.Count) items came with the previous version, for example $($old[0])." } else { 'Everything the previous version added is gone.' }) -Run 'Uninstall'
            }
        }
        """;

    private const string Body = """
                if ([System.String]$upgrade.target.buildId -ne [System.String]$config.buildId)
                {
                    Add-Check -Id 'upgrade-files' -Title 'Test belongs to this build' -Status 'failed' -Detail 'The package was built again after this test was prepared. Start the upgrade test from Packwright.' -Run 'Sandbox'
                }
                else
                {
                    Invoke-UpgradeTest
                }
        """;
}
