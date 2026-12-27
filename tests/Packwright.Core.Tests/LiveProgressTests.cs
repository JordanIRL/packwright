using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Packwright.App.ViewModels;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public class LiveProgressTests
{
    [Fact]
    public void MsiPackagesUseLiveWindowsInstallerPercentageAndRoundTripCleanly()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Jordan", "Contoso IT").WithProgressWindow();

        Assert.All(Enum.GetValues<DeploymentType>(), type => Assert.True(project.Experience.GetProgress(type).LiveProgress));
        var plan = LiveProgress.PlanFor(project, DeploymentType.Install);
        Assert.True(plan.UsesPercentage);
        Assert.False(plan.UsesProcessTimer);
        Assert.False(plan.UsesStepPercentages);

        var script = ScriptGenerator.Generate(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        Assert.Empty(ScriptAnalyzer.Analyze(script));
        Assert.Contains("-StatusBarPercentage 0", script);
        Assert.Contains("Invoke-PackwrightMsi", script);
        Assert.Contains("Start-ADTMsiProcess", script);
        Assert.DoesNotContain("function Invoke-PackwrightProcess", script);
        Assert.DoesNotContain("function Update-PackwrightProgress", script);

        var imported = ScriptImporter.ImportText(script);
        Assert.DoesNotContain(imported.Messages, i => i.Severity == IssueSeverity.Warning);
        Assert.All(Enum.GetValues<DeploymentType>(), type => Assert.True(imported.Project.Experience.GetProgress(type).LiveProgress));
        Assert.Equal("msi", Assert.Single(imported.Project.Install.Main).Type);
        Assert.Equal("msi", Assert.Single(imported.Project.Uninstall.Main).Type);
        Assert.Equal("msi", Assert.Single(imported.Project.Repair.Main).Type);
        Assert.Equal(script, ScriptGenerator.Generate(imported.Project));
    }

    [Fact]
    public void ExePackagesUseLiveElapsedTimeWithoutFakePercentagesAndRoundTripCleanly()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe, "Jordan", "Contoso IT").WithProgressWindow();

        var plan = LiveProgress.PlanFor(project, DeploymentType.Install);
        Assert.False(plan.UsesPercentage);
        Assert.True(plan.UsesProcessTimer);
        Assert.False(plan.UsesStages);

        var script = ScriptGenerator.Generate(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        Assert.Empty(ScriptAnalyzer.Analyze(script));
        Assert.Contains("Invoke-PackwrightProcess", script);
        Assert.Contains("Start-ADTProcess", script);
        Assert.DoesNotContain("StatusBarPercentage", script);
        Assert.DoesNotContain("function Invoke-PackwrightMsi", script);

        var imported = ScriptImporter.ImportText(script);
        Assert.DoesNotContain(imported.Messages, i => i.Severity == IssueSeverity.Warning);
        Assert.True(imported.Project.Experience.InstallProgress.LiveProgress);
        var exeStep = Assert.Single(imported.Project.Install.Main);
        Assert.Equal("exe", exeStep.Type);
        Assert.Equal("/S", exeStep.Get("ArgumentList"));
        Assert.Equal(script, ScriptGenerator.Generate(imported.Project));
    }

    [Fact]
    public void MultiPhaseExePackagesEmitStageUpdatesAndRoundTripCleanly()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe).WithProgressWindow();
        project.Install.Pre.Add(StepCatalog.Create("log", new Dictionary<string, string> { ["Message"] = "Preparing" }));
        project.Install.Post.Add(StepCatalog.Create("set-reg", new Dictionary<string, string>
        {
            ["LiteralPath"] = @"HKLM\SOFTWARE\Fabrikam\Notes",
            ["Name"] = "Configured",
            ["Value"] = "1",
            ["Type"] = "DWord",
        }));

        var plan = LiveProgress.PlanFor(project, DeploymentType.Install);
        Assert.True(plan.UsesStages);
        Assert.True(plan.UsesProcessTimer);

        var script = ScriptGenerator.Generate(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        Assert.Empty(ScriptAnalyzer.Analyze(script));
        Assert.Contains("Update-PackwrightProgress -StatusMessage 'Preparing…'", script);
        Assert.Contains("Update-PackwrightProgress -StatusMessage 'Installing…'", script);
        Assert.Contains("Update-PackwrightProgress -StatusMessage 'Finishing up…'", script);

        var imported = ScriptImporter.ImportText(script);
        Assert.DoesNotContain(imported.Messages, i => i.Severity == IssueSeverity.Warning);
        Assert.Single(imported.Project.Install.Pre);
        Assert.Single(imported.Project.Install.Main);
        Assert.Single(imported.Project.Install.Post);
        Assert.Equal(script, ScriptGenerator.Generate(imported.Project));
    }

    [Fact]
    public void TurningLiveProgressOffEmitsPlainToolkitCallsWithNoProgressHelpers()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi).WithProgressWindow();
        foreach (var type in Enum.GetValues<DeploymentType>())
        {
            project.Experience.GetProgress(type).LiveProgress = false;
        }

        var script = ScriptGenerator.Generate(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        Assert.Empty(ScriptAnalyzer.Analyze(script));
        Assert.DoesNotContain("Invoke-PackwrightMsi", script);
        Assert.DoesNotContain("Invoke-PackwrightProcess", script);
        Assert.DoesNotContain("Update-PackwrightProgress", script);
        Assert.DoesNotContain("StatusBarPercentage", script);
        Assert.Contains("Start-ADTMsiProcess", script);
    }

    [Fact]
    public void ContinueOnErrorPassesThrowOnFailureAndRoundTrips()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe).WithProgressWindow();
        project.Install.Main[0].ContinueOnError = true;

        var script = ScriptGenerator.Generate(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        Assert.Contains("-ThrowOnFailure", script);

        var imported = ScriptImporter.ImportText(script);
        Assert.True(Assert.Single(imported.Project.Install.Main).ContinueOnError);
        Assert.Equal(script, ScriptGenerator.Generate(imported.Project));
    }

    [Fact]
    public void MultiStepMsiPackagesAllocateWeightedPercentagesAcrossPhasesAndRoundTrip()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi).WithProgressWindow();
        project.Install.Pre.Add(StepCatalog.Create("log", new Dictionary<string, string> { ["Message"] = "Before MSI" }));
        project.Install.Post.Add(StepCatalog.Create("log", new Dictionary<string, string> { ["Message"] = "After MSI" }));
        project.Detection.Rules.Clear();
        project.Detection.Rules.Add(new DetectionRule
        {
            Kind = DetectionKind.Registry,
            Path = @"HKLM\Software\Contoso\Agent",
            Item = "InstalledVersion",
            RegistryType = RegistryDetectionType.Version,
            Operator = ComparisonOperator.GreaterThanOrEqual,
            Value = "2.4.1",
            RegistryMarkerId = Guid.NewGuid(),
        });

        var plan = LiveProgress.PlanFor(project, DeploymentType.Install);
        Assert.True(plan.UsesPercentage);
        Assert.True(plan.UsesStepPercentages);
        var msiRange = plan.StepRanges[project.Install.Main[0]];
        Assert.True(msiRange.Start > 0 && msiRange.Start < 20);
        Assert.True(msiRange.End > 75 && msiRange.End < 100);
        Assert.NotNull(plan.PostMarkerStart);

        var script = ScriptGenerator.Generate(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        Assert.Empty(ScriptAnalyzer.Analyze(script));
        Assert.Contains($"-ProgressStart {msiRange.Start}", script);
        Assert.Contains($"-ProgressEnd {msiRange.End}", script);
        Assert.Contains("Update-PackwrightProgress -Percent 100", script);

        var imported = ScriptImporter.ImportText(script);
        Assert.DoesNotContain(imported.Messages, i => i.Severity == IssueSeverity.Warning);
        Assert.Single(imported.Project.Install.Pre);
        Assert.Single(imported.Project.Install.Main);
        Assert.Equal(2, imported.Project.Install.Post.Count);
        Assert.DoesNotContain(imported.Project.Install.Post, s => s.Get("Script").Contains("Update-PackwrightProgress", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PreviewShowsIndeterminateElapsedTimeForExePackages()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe).WithProgressWindow();
        var preview = new WelcomePreviewViewModel();
        preview.Update(project, DeploymentType.Install);

        Assert.True(preview.ShowProgress);
        Assert.True(preview.ProgressIsIndeterminate);
        Assert.Equal("Installing…", preview.ProgressMessage);
        Assert.Equal("Elapsed time: 0:25", preview.ProgressDetail);

        project.Experience.InstallProgress.StatusMessageDetail = "Don't turn off your PC";
        preview.Update(project, DeploymentType.Install);
        Assert.Equal("Don't turn off your PC · 0:25", preview.ProgressDetail);
    }

    [Fact]
    public async Task GeneratedMsiAndProcessProgressHelpersWorkInWindowsPowerShell()
    {
        var helpers = string.Join("\r\n\r\n",
            LiveProgress.ProgressBaseFunction,
            LiveProgress.FormatMessageFunction,
            LiveProgress.UpdateProgressFunction,
            LiveProgress.CompleteExitCodeFunction,
            LiveProgress.InvokeMsiFunction,
            LiveProgress.InvokeProcessFunction);

        var harness = $$"""
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 1
            [Console]::OutputEncoding = [System.Text.Encoding]::UTF8

            {{helpers}}

            $script:progressCalls = New-Object 'System.Collections.Generic.List[hashtable]'
            $script:fallbackMsiCalls = New-Object 'System.Collections.Generic.List[hashtable]'
            $script:fallbackProcessCalls = New-Object 'System.Collections.Generic.List[hashtable]'
            $script:logEntries = New-Object 'System.Collections.Generic.List[string]'
            $script:closedCode = $null
            $script:sessionExitCode = $null
            $script:silent = $false
            $script:suppressReboot = $false
            $script:installedApps = @()
            $script:mutexAvailable = $true
            $script:nextProcessExit = 0
            $script:nextProcessStdOut = @()
            $script:nextProcessStdErr = @()
            $script:processDelayMs = 0

            $adtSession = New-Object PSObject -Property @{
                DeploymentType = 'Install'
                InstallName = 'Contoso_Agent_2.4.1'
                DirFiles = $PSScriptRoot
                LogPath = $PSScriptRoot
                RequireAdmin = $true
                AppSuccessExitCodes = @(0)
                AppRebootExitCodes = @(1641, 3010)
            }
            $adtSession | Add-Member -MemberType ScriptProperty -Name SuppressRebootPassThru -Value { $script:suppressReboot }
            $adtSession | Add-Member -MemberType ScriptMethod -Name IsSilent -Value { return $script:silent }
            $adtSession | Add-Member -MemberType ScriptMethod -Name SetExitCode -Value { param([int]$code) $script:sessionExitCode = $code }

            function Get-ADTConfig { return @{ MSI = @{ InstallParams = 'REBOOT=ReallySuppress /QN'; UninstallParams = 'REBOOT=ReallySuppress /QN'; MutexWaitTime = 10; LogPath = ''; LogPathNoAdminRights = '' } } }
            function Get-ADTStringTable { return @{ ProgressPrompt = @{ Message = @{ Install = 'Installing…'; Uninstall = 'Uninstalling…'; Repair = 'Repairing…' }; MessageDetail = @{ Install = 'This window closes automatically when finished.' } } } }
            function Write-ADTLogEntry { param([string[]]$Message, [int]$Severity = 1) foreach ($m in $Message) { $script:logEntries.Add($m) } }
            function Show-ADTInstallationProgress { param([string]$StatusMessage = '', [string]$StatusMessageDetail = '', [Nullable[double]]$StatusBarPercentage = $null) $script:progressCalls.Add(@{ Message = $StatusMessage; Detail = $StatusMessageDetail; Percent = $StatusBarPercentage }) }
            function Close-ADTSession { param([Nullable[int]]$ExitCode = $null) $script:closedCode = $ExitCode }
            function Remove-ADTInvalidFileNameChars { param([string]$Name) return $Name }
            function Test-ADTMutexAvailability { param([string]$MutexName, [TimeSpan]$MutexWaitTime) return $script:mutexAvailable }
            function Get-ADTMsiExitCodeMessage { param([uint32]$MsiExitCode) return "Code $MsiExitCode" }
            function Get-ADTMsiTableProperty { param([string]$LiteralPath, [string[]]$TransformPath, [string]$Table) return @{ ProductCode = '{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}' } }
            # The installed MSI is hidden from Installed apps, so it's only found with -Force.
            function Get-ADTApplication { param([Guid[]]$ProductCode, [switch]$IncludeUpdatesAndHotfixes, [switch]$Force) if ($Force) { return $script:installedApps } }
            function Start-ADTMsiProcess { param([string]$Action, [string]$FilePath, [string]$ProductCode, [string[]]$ArgumentList, [string[]]$AdditionalArgumentList, [string[]]$Transforms, [switch]$SkipMSIAlreadyInstalledCheck) $script:fallbackMsiCalls.Add(@{} + $PSBoundParameters) }
            function Start-ADTProcess
            {
                param([string]$FilePath, [string[]]$ArgumentList, [switch]$NoWait, [switch]$PassThru, [Nullable[TimeSpan]]$Timeout, [int[]]$SuccessExitCodes, [int[]]$RebootExitCodes, [string[]]$IgnoreExitCodes)
                if (-not $NoWait)
                {
                    $script:fallbackProcessCalls.Add(@{} + $PSBoundParameters)
                    return
                }
                $delay = $script:processDelayMs
                $code = $script:nextProcessExit
                $tcs = New-Object 'System.Threading.Tasks.TaskCompletionSource[object]'
                $res = [PSCustomObject]@{ ExitCode = $code; StdOut = $script:nextProcessStdOut; StdErr = $script:nextProcessStdErr }
                if ($delay -le 0)
                {
                    $tcs.SetResult($res)
                }
                else
                {
                    $timer = New-Object System.Timers.Timer($delay)
                    $timer.AutoReset = $false
                    $null = Register-ObjectEvent -InputObject $timer -EventName Elapsed -MessageData @{ Tcs = $tcs; Res = $res; Timer = $timer } -Action {
                        $Event.MessageData.Tcs.TrySetResult($Event.MessageData.Res)
                        $Event.MessageData.Timer.Dispose()
                    }
                    $timer.Start()
                }
                return [PSCustomObject]@{ Task = $tcs.Task }
            }

            # 1. Verify C# 5 PackwrightMsiRunner compiles and parses real Windows Installer messages.
            $dummyMsi = Join-Path -Path $PSScriptRoot -ChildPath 'dummy.msi'
            Set-Content -LiteralPath $dummyMsi -Value 'placeholder'
            $script:installedApps = @([PSCustomObject]@{ DisplayName = 'Already Installed' })
            Invoke-PackwrightMsi -Action 'Install' -FilePath 'dummy.msi' -ProgressStart 10 -ProgressEnd 90
            $alreadyInstalledPct = $script:progressCalls[$script:progressCalls.Count - 1].Percent

            # Trigger Add-Type compilation by calling with a missing product code uninstall fallback, then compile directly via Uninstall skip check?
            # Actually run a silent fallback and an unsupported-switch fallback first.
            $script:silent = $true
            Invoke-PackwrightMsi -Action 'Install' -FilePath 'dummy.msi' -AdditionalArgumentList 'ALLUSERS=1' -ProgressStart 0 -ProgressEnd 100
            $silentMsiCount = $script:fallbackMsiCalls.Count
            $silentHasProgressKey = $script:fallbackMsiCalls[0].ContainsKey('ProgressStart')

            $script:silent = $false
            $script:installedApps = @()
            Invoke-PackwrightMsi -Action 'Install' -FilePath 'dummy.msi' -ArgumentList '/a'
            $unsupportedSwitchCount = $script:fallbackMsiCalls.Count

            # Repair skips cleanly when the product is not installed, matching Start-ADTMsiProcess.
            $script:progressCalls.Clear()
            $script:installedApps = @()
            Invoke-PackwrightMsi -Action 'Repair' -FilePath 'dummy.msi' -ProgressStart 15 -ProgressEnd 85
            $repairNotInstalledSkippedPct = if ($script:progressCalls.Count -gt 0) { $script:progressCalls[$script:progressCalls.Count - 1].Percent } else { -1 }

            # Compile PackwrightMsiRunner by extracting its Add-Type block from Invoke-PackwrightMsi.
            $fnText = (Get-Command Invoke-PackwrightMsi).Definition
            $startTag = "@'" + "`r`n"
            if ($fnText.IndexOf($startTag) -lt 0) { $startTag = "@'" + "`n" }
            $csStart = $fnText.IndexOf($startTag) + $startTag.Length
            $csEnd = $fnText.IndexOf("'@", $csStart)
            $csSource = $fnText.Substring($csStart, $csEnd - $csStart)
            Add-Type -Language CSharp -TypeDefinition $csSource

            # Uninstall honours -SkipMSIAlreadyInstalledCheck: skips without it, reaches mutex check with it.
            $script:mutexAvailable = $false
            $beforeUninstallGuard = $script:fallbackMsiCalls.Count
            Invoke-PackwrightMsi -Action 'Uninstall' -FilePath 'dummy.msi' -ProgressStart 0 -ProgressEnd 100
            $uninstallWithoutSkipStayedOut = $script:fallbackMsiCalls.Count -eq $beforeUninstallGuard
            Invoke-PackwrightMsi -Action 'Uninstall' -FilePath 'dummy.msi' -SkipMSIAlreadyInstalledCheck
            $uninstallSkipCheckBypassedGuard = $uninstallWithoutSkipStayedOut -and ($script:fallbackMsiCalls.Count -gt $beforeUninstallGuard)
            $script:mutexAvailable = $true

            $runner = New-Object PackwrightMsiRunner
            $runner.ProcessMessage([uint32]0x08000000, 'Action 21:55:12: CostFinalize. Computing space requirements')
            $act1 = $runner.ActionText
            $runner.ProcessMessage([uint32]0x0A000000, '1: 0 2: 100 3: 0 4: 0')
            $runner.ProcessMessage([uint32]0x0A000000, '1: 2 2: 100 3: 0 4: 0')
            $pctAfterCost = $runner.Percent
            $runner.ProcessMessage([uint32]0x0A000000, '1: 0 2: 1000 3: 0 4: 1')
            $runner.ProcessMessage([uint32]0x08000000, 'Action 21:55:14: InstallFiles. Copying new files')
            $act2 = $runner.ActionText
            $runner.ProcessMessage([uint32]0x0A000000, '1: 1 2: 250 3: 1 4: 0')
            $runner.ProcessMessage([uint32]0x09000000, 'File: agent.exe')
            $runner.ProcessMessage([uint32]0x09000000, 'File: agent.dll')
            $pctMidExec = $runner.Percent
            $runner.ProcessMessage([uint32]0x0A000000, '1: 2 2: 500 3: 0 4: 0')
            $pctEndExec = $runner.Percent
            $runner.ProcessMessage([uint32]0x0A000000, '1: 0 2: 100 3: 0 4: 1')
            $runner.ProcessMessage([uint32]0x0A000000, '1: 2 2: 100 3: 0 4: 0')
            $pctCleanup = $runner.Percent
            $colonAction = [PackwrightMsiRunner]::ParseActionStart('Action 14:22:10: Rollback. Rolling back action: Copying new files')

            # 2. Verify Invoke-PackwrightProcess live 5-second elapsed time update, reboot pass-through, ignore and ThrowOnFailure.
            $script:progressCalls.Clear()
            $script:processDelayMs = 5700
            $script:nextProcessExit = 3010
            Invoke-PackwrightProcess -FilePath 'setup.exe' -ArgumentList '/S'
            $exeElapsedDetail = if ($script:progressCalls.Count -gt 0) { $script:progressCalls[0].Detail } else { '' }
            $exeElapsedPercent = if ($script:progressCalls.Count -gt 0) { $script:progressCalls[0].Percent } else { -1 }
            $rebootRecorded = $script:sessionExitCode

            $script:processDelayMs = 0
            $script:nextProcessExit = 0
            $script:nextProcessStdOut = @('Installer stdout line')
            $script:nextProcessStdErr = @('Installer stderr line')
            $script:logEntries.Clear()
            Invoke-PackwrightProcess -FilePath 'setup.exe'
            $loggedStdOut = ($script:logEntries -join "`n") -like '*Installer stdout line*'
            $loggedStdErr = ($script:logEntries -join "`n") -like '*Installer stderr line*'
            $script:nextProcessStdOut = @()
            $script:nextProcessStdErr = @()

            $script:progressCalls.Clear()
            $script:processDelayMs = 5700
            $script:nextProcessExit = 0
            Invoke-PackwrightProcess -FilePath 'setup.exe' -ProgressPercent 91 -ProgressMessage 'Installing…'
            $exePercentMessage = if ($script:progressCalls.Count -gt 0) { $script:progressCalls[0].Message } else { '' }
            $exePercentBar = if ($script:progressCalls.Count -gt 0) { $script:progressCalls[0].Percent } else { -1 }

            $script:processDelayMs = 0
            $script:nextProcessExit = 1603
            $threwMessage = ''
            try { Invoke-PackwrightProcess -FilePath 'setup.exe' -ThrowOnFailure } catch { $threwMessage = $_.Exception.Message }

            $script:closedCode = $null
            Invoke-PackwrightProcess -FilePath 'setup.exe'
            $failedClosedCode = $script:closedCode

            $script:closedCode = $null
            Invoke-PackwrightProcess -FilePath 'setup.exe' -IgnoreExitCodes @('1603')
            $ignoredClosedCode = $script:closedCode

            $fmtEllipsis = Format-PackwrightProgressMessage -Message 'Installing…' -Percent 42
            $fmtPlain = Format-PackwrightProgressMessage -Message 'Installing Contoso' -Percent 42

            @{
                alreadyInstalledPct = $alreadyInstalledPct
                silentMsiCount = $silentMsiCount
                silentHasProgressKey = $silentHasProgressKey
                unsupportedSwitchCount = $unsupportedSwitchCount
                repairNotInstalledSkippedPct = $repairNotInstalledSkippedPct
                uninstallSkipCheckBypassedGuard = $uninstallSkipCheckBypassedGuard
                act1 = $act1
                act2 = $act2
                colonAction = $colonAction
                pctAfterCost = $pctAfterCost
                pctMidExec = $pctMidExec
                pctEndExec = $pctEndExec
                pctCleanup = $pctCleanup
                exeElapsedDetail = $exeElapsedDetail
                exeElapsedPercent = $exeElapsedPercent
                exePercentMessage = $exePercentMessage
                exePercentBar = $exePercentBar
                loggedStdOut = $loggedStdOut
                loggedStdErr = $loggedStdErr
                rebootRecorded = $rebootRecorded
                threwMessage = $threwMessage
                failedClosedCode = $failedClosedCode
                ignoredClosedCode = $ignoredClosedCode
                fmtEllipsis = $fmtEllipsis
                fmtPlain = $fmtPlain
            } | ConvertTo-Json -Compress
            """;

        using var folder = TestPaths.Temp();
        var file = Path.Combine(folder, "LiveProgressCheck.ps1");
        File.WriteAllText(file, harness, new UTF8Encoding(true));

        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            ArgumentList = { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", file },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(start)!;
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            Assert.Fail("Windows PowerShell test timed out after 90 seconds.");
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        Assert.True(process.ExitCode == 0, $"PowerShell exited with {process.ExitCode}: {stderr}\n{stdout}");

        using var doc = JsonDocument.Parse(stdout.Trim());
        var root = doc.RootElement;
        Assert.Equal(90, root.GetProperty("alreadyInstalledPct").GetInt32());
        Assert.Equal(1, root.GetProperty("silentMsiCount").GetInt32());
        Assert.False(root.GetProperty("silentHasProgressKey").GetBoolean());
        Assert.Equal(2, root.GetProperty("unsupportedSwitchCount").GetInt32());
        Assert.Equal(85, root.GetProperty("repairNotInstalledSkippedPct").GetInt32());
        Assert.True(root.GetProperty("uninstallSkipCheckBypassedGuard").GetBoolean());
        Assert.Equal("Computing space requirements", root.GetProperty("act1").GetString());
        Assert.Equal("Copying new files", root.GetProperty("act2").GetString());
        Assert.Equal("Rolling back action: Copying new files", root.GetProperty("colonAction").GetString());
        Assert.Equal(15, root.GetProperty("pctAfterCost").GetInt32());
        Assert.Equal(55, root.GetProperty("pctMidExec").GetInt32());
        Assert.Equal(95, root.GetProperty("pctEndExec").GetInt32());
        Assert.Equal(99, root.GetProperty("pctCleanup").GetInt32());
        Assert.Matches(@"^Elapsed time: 0:0[5-9]$", root.GetProperty("exeElapsedDetail").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("exeElapsedPercent").ValueKind);
        Assert.Equal("Installing… 91%", root.GetProperty("exePercentMessage").GetString());
        Assert.Equal(91, root.GetProperty("exePercentBar").GetInt32());
        Assert.True(root.GetProperty("loggedStdOut").GetBoolean());
        Assert.True(root.GetProperty("loggedStdErr").GetBoolean());
        Assert.Equal(3010, root.GetProperty("rebootRecorded").GetInt32());
        Assert.Contains("1603", root.GetProperty("threwMessage").GetString());
        Assert.Equal(1603, root.GetProperty("failedClosedCode").GetInt32());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("ignoredClosedCode").ValueKind);
        Assert.Equal("Installing… 42%", root.GetProperty("fmtEllipsis").GetString());
        Assert.Equal("Installing Contoso (42%)", root.GetProperty("fmtPlain").GetString());
    }

    [Fact]
    public void MixedMsiAndExeAndMultiPhaseExePreservePercentagesAndStageMessages()
    {
        var mixed = ProjectFactory.CreateFromInstaller(TestPaths.Msi).WithProgressWindow();
        var postExe = StepCatalog.Create("exe", new Dictionary<string, string> { ["FilePath"] = "post.exe", ["ArgumentList"] = "/S" });
        mixed.Install.Post.Add(postExe);

        var mixedPlan = LiveProgress.PlanFor(mixed, DeploymentType.Install);
        Assert.True(mixedPlan.UsesPercentage);
        Assert.True(mixedPlan.UsesProcessTimer);
        Assert.True(mixedPlan.UsesStepPercentages);
        var expectedStart = mixedPlan.StepRanges[postExe].Start;

        var mixedScript = ScriptGenerator.Generate(mixed);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(mixedScript));
        Assert.Empty(ScriptAnalyzer.Analyze(mixedScript));
        Assert.Contains($"-ProgressPercent {expectedStart}", mixedScript);

        var mixedImported = ScriptImporter.ImportText(mixedScript);
        Assert.DoesNotContain(mixedImported.Messages, i => i.Severity == IssueSeverity.Warning);
        Assert.Equal(mixedScript, ScriptGenerator.Generate(mixedImported.Project));

        var staged = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe).WithProgressWindow();
        staged.Install.Pre.Add(StepCatalog.Create("exe", new Dictionary<string, string> { ["FilePath"] = "prep.exe", ["ArgumentList"] = "/S" }));
        staged.Install.Post.Add(StepCatalog.Create("exe", new Dictionary<string, string> { ["FilePath"] = "finish.exe", ["ArgumentList"] = "/S" }));

        var stagedScript = ScriptGenerator.Generate(staged);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(stagedScript));
        Assert.Empty(ScriptAnalyzer.Analyze(stagedScript));
        Assert.Contains("-ProgressMessage 'Preparing…'", stagedScript);
        Assert.Contains("-ProgressMessage 'Finishing up…'", stagedScript);

        var stagedImported = ScriptImporter.ImportText(stagedScript);
        Assert.DoesNotContain(stagedImported.Messages, i => i.Severity == IssueSeverity.Warning);
        Assert.Equal(stagedScript, ScriptGenerator.Generate(stagedImported.Project));
    }
}
