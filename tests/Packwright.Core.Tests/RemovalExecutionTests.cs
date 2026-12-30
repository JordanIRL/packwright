using System.Management.Automation;
using System.Management.Automation.Language;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using static Packwright.Core.Tests.RemovalRemediationTests;

namespace Packwright.Core.Tests;

public class RemovalExecutionTests
{
    private static PackageProject Project()
    {
        var project = new PackageProject();
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.UninstallEntry, DisplayName = "Example" });
        return project;
    }

    // Only the generated functions run, against a simulated installer and a single registration.
    private static PowerShell Session()
    {
        var project = Project();
        var ps = Shell(RemovalRemediation.RemediationScript(project, RemovalPlan.For(project)));
        Run(ps, """
            $ErrorActionPreference = 'Stop'
            $elevated = $true
            $bundleFiles = @('Example.exe')
            $copy = [pscustomobject]@{
                Key = 'Registry::Example'
                Code = '{abcdef01-2222-3333-4444-123456789abc}'
                Name = 'Example'
                Hive = $null
                QuietUninstallString = '"C:\Example\quiet.exe" /quiet'
                UninstallString = '"C:\Example\remove.exe" /uninstall'
                BundleCachePath = ''
                Rule = @{ Arguments = '/uninstall /quiet /norestart' }
            }
            $state = @{ Present = $true; Exit = 0; Waits = 0; Disappears = $true }
            $calls = [System.Collections.Generic.List[string]]::new()
            $cleaned = [System.Collections.Generic.List[string]]::new()
            function Stop-AppProcess { }
            function Test-MachineExecutable { $true }
            function Test-WindowsInstallerBusy { $false }
            function Test-Path($LiteralPath, $PathType) {
                if ($LiteralPath -eq $copy.Key) { return $state.Present }
                return $PathType -eq 'Leaf'
            }
            function Start-Sleep([int]$Seconds) { if ($Seconds -eq 10) { $state.Waits++ } }
            function Start-Uninstaller($FilePath, $Arguments) {
                $calls.Add("$FilePath|$Arguments")
                if ($calls.Count -le $state.Busy) { return 1618 }
                if ($state.Disappears) { $state.Present = $false }
                return $state.Exit
            }
            function Remove-EmptyDirectory($Path) { $cleaned.Add($Path) }
            function Remove-Leftover($Path) { $cleaned.Add($Path) }
            """);
        return ps;
    }

    [Theory]
    [InlineData("1603", true)]
    [InlineData("1460", false)]
    [InlineData("$null", false)]
    [InlineData("0", false)]
    [InlineData("3010", false)]
    public void NeitherAFailedUninstallerNorAStaleRegistrationAllowsCleanup(string result, bool disappears)
    {
        using var ps = Session();
        Assert.Equal(["False", "0"], Run(ps, $$"""
            $state.Exit = {{result}}
            $state.Disappears = [bool]::Parse('{{disappears}}')
            Remove-Copy $copy
            $cleaned.Count
            """));
    }

    [Theory]
    [InlineData(2, "True", "3", "2", "1")]
    [InlineData(9, "True", "10", "9", "1")]
    [InlineData(35, "False", "31", "30", "0")]
    public void ABusyInstallerWaitsUpToTheMsiBusyBudgetBeforeGivingUp(int busy, string removed, string expectedCalls, string expectedWaits, string cleanups)
    {
        using var ps = Session();
        Assert.Equal([removed, expectedCalls, expectedWaits, cleanups], Run(ps, $$"""
            $state.Busy = {{busy}}
            Remove-Copy $copy
            $calls.Count
            $state.Waits
            $cleaned.Count
            """));
    }

    [Fact]
    public void TestWindowsInstallerBusyDetectsActiveMsiMutexAndRemoveCopyPreWaitsBeforeRunningMsi()
    {
        var project = Project();
        var script = RemovalRemediation.RemediationScript(project, RemovalPlan.For(project));
        Assert.Contains("function Test-WindowsInstallerBusy", script, StringComparison.Ordinal);
        Assert.Contains("'Global\\_MSIExecute'", script, StringComparison.Ordinal);
        Assert.DoesNotContain("WaitOne(", script, StringComparison.Ordinal);

        // 1. Test real mutex detection via isolated Local mutex.
        var testMutexName = $"Local\\PackwrightTestBusyMsi_{Guid.NewGuid():N}";
        using (var mutexPs = Shell(script.Replace("'Global\\_MSIExecute'", $"'{testMutexName}'", StringComparison.Ordinal)))
        {
            Assert.Equal(["False"], Run(mutexPs, "Test-WindowsInstallerBusy"));
            using (new Mutex(initiallyOwned: false, name: testMutexName))
            {
                Assert.Equal(["True"], Run(mutexPs, "Test-WindowsInstallerBusy"));
            }
            Assert.Equal(["False"], Run(mutexPs, "Test-WindowsInstallerBusy"));
        }

        // 2. MSI copy pre-waits while Test-WindowsInstallerBusy is true, logs once, then runs cleanly once free.
        using var ps = Session();
        var results = Run(ps, """
            $logs = [System.Collections.Generic.List[string]]::new()
            function Write-Log([System.String]$Message) { $logs.Add($Message) }
            $copy | Add-Member -NotePropertyName Msi -NotePropertyValue $true -Force
            $script:mutexPolls = 0
            function Test-WindowsInstallerBusy {
                $script:mutexPolls++
                return $script:mutexPolls -le 4
            }
            $ok = Remove-Copy $copy
            $busyLogs = @($logs | Where-Object { $_ -like 'Windows Installer is busy.*' }).Count
            "ok:$ok|calls:$($calls.Count)|waits:$($state.Waits)|busyLogs:$busyLogs"

            # 3. Budget exhaustion logs an actionable failure reason mentioning 1618 and the wait minutes.
            $calls.Clear(); $failureReasons.Clear(); $logs.Clear()
            $state.Present = $true; $state.Waits = 0; $state.Busy = 100
            function Test-WindowsInstallerBusy { $false }
            $ok2 = Remove-Copy $copy
            "exhausted:$ok2|reason:$($failureReasons -join '; ')"
            """);

        Assert.Equal("ok:True|calls:1|waits:4|busyLogs:1", results[0]);
        Assert.StartsWith("exhausted:False|reason:", results[1]);
        Assert.Contains("1618", results[1]);
        Assert.Contains($"{RemovalRemediation.MsiBusyWaitMinutes} minutes", results[1]);
    }

    [Fact]
    public void CleanupWaitsForACopyOfTheUninstallerIncludingInnoTempChildAndLogsWaitingOnce()
    {
        using var ps = Session();
        var results = Run(ps, """
            $logs = [System.Collections.Generic.List[string]]::new()
            function Write-Log([System.String]$Message) { $logs.Add($Message) }
            $script:slept = 0
            function Start-Sleep([int]$Seconds) { if ($Seconds -eq 5) { $script:slept++ } }
            function Get-Process { if ($script:slept -lt 3) { [pscustomobject]@{ Path = 'C:\Windows\TEMP\~nsu1.tmp\Un.exe' } } }
            $ok1 = Remove-Copy $copy
            "nsis:$ok1|$($script:slept)"

            # Inno Setup spawns _iu14D2N.tmp inside is-*.tmp after the parent uninstaller exits.
            $script:slept = 0; $state.Present = $true; $state.Disappears = $true
            function Get-Process { if ($script:slept -lt 2) { [pscustomobject]@{ Path = 'C:\Windows\TEMP\is-AB12C.tmp\_iu14D2N.tmp' } } }
            $ok2 = Remove-Copy $copy
            "inno:$ok2|$($script:slept)"

            # When the Uninstall key is still present after exit 0, log a single waiting message before polling.
            $logs.Clear(); $script:slept = 0; $state.Present = $true; $state.Disappears = $false
            function Start-Sleep([int]$Seconds) {
                if ($Seconds -eq 5) {
                    $script:slept++
                    if ($script:slept -ge 2) { $state.Present = $false }
                }
            }
            function Get-Process { }
            $ok3 = Remove-Copy $copy
            $waitLogs = @($logs | Where-Object { $_ -like 'Waiting for * to finish removing...' }).Count
            "delayed:$ok3|$($script:slept)|waitLogs:$waitLogs"
            """);

        Assert.Equal(
            [
                "nsis:True|3",
                "inno:True|2",
                "delayed:True|2|waitLogs:1",
            ],
            results);
    }

    [Fact]
    public void AProfileTaskHasTimeForTheUninstallAndTheWaitAfterIt()
    {
        var project = Project();
        var script = RemovalRemediation.RemediationScript(project, RemovalPlan.For(project));
        Assert.Contains("(($uninstallMinutes + $removalWaitMinutes + $msiBusyWaitMinutes) * $copiesForBudget) + 3", script);
        Assert.Contains($"$removalWaitMinutes = {RemovalRemediation.RemovalWaitMinutes}", script);
        Assert.Contains($"$msiBusyWaitMinutes = {RemovalRemediation.MsiBusyWaitMinutes}", script);
    }

    [Fact]
    public void AnUnsafeQuietPathFallsBackToTheProtectedRegisteredCommand()
    {
        using var ps = Session();
        Assert.Equal(["True", @"C:\Example\remove.exe|/uninstall /quiet /norestart"], Run(ps, """
            function Test-MachineExecutable($File) { $File -eq 'C:\Example\remove.exe' }
            Remove-Copy $copy
            $calls
            """));
    }

    [Fact]
    public void MissingCommandsFallBackToTheInstalledBundlesOwnCache()
    {
        using var ps = Session();
        Assert.Equal(["True", "1", "True", "True"], Run(ps, """
            $copy.QuietUninstallString = '"C:\Example\missing.exe"'
            $copy.UninstallString = ''
            function Test-Path($LiteralPath, $PathType) {
                if ($LiteralPath -eq $copy.Key) { return $state.Present }
                return $LiteralPath.EndsWith("\Package Cache\$($copy.Code)\Example.exe")
            }
            Remove-Copy $copy
            $calls.Count
            $calls[0].EndsWith("\Package Cache\$($copy.Code)\Example.exe|/uninstall /quiet /norestart")
            $cleaned[0].EndsWith("\Package Cache\$($copy.Code)")
            """));
    }

    [Fact]
    public void CleanupRulesCannotEraseInstalledAppsRegistrations()
    {
        var project = Project();
        project.Uninstall.Post.Add(new Step("remove-leftovers", new Dictionary<string, string>
        {
            ["RegistryKeys"] = @"HKLM\Software\Microsoft\Windows\CurrentVersion\Uninstall\Example",
            ["UserKeys"] = @"HKCU\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Example",
            ["EmptyKeys"] = @"HKLM\Software\Microsoft\Windows\CurrentVersion\Uninstall",
        }));
        var cleanup = RemovalPlan.For(project).Cleanup;
        Assert.Empty(cleanup.RegistryKeys.Concat(cleanup.UserKeys).Concat(cleanup.EmptyKeys).Concat(cleanup.EmptyUserKeys));
    }

    [Fact]
    public void ProfileFailureLeavesTheRegistrationAndFolderForRetry()
    {
        using var ps = Session();
        Assert.Equal(["False", "True", "0"], Run(ps, """
            $copy.Hive = $hive
            $copy.QuietUninstallString = ''
            $copy.UninstallString = '%LOCALAPPDATA%\Example\remove.exe'
            $ProfileOwner = $hive.Sid
            $elevated = $false
            $state.Exit = 1603
            $state.Disappears = $false
            Remove-Copy $copy
            $state.Present
            $cleaned.Count
            """));
    }

    [Fact]
    public void OnlyTheLimitedProfileOwnerCanStartAUserUninstaller()
    {
        using var ps = Session();
        Assert.Equal(["Blocked", "Blocked", "Blocked", "0", "True", "1", "0"], Run(ps, """
            $copy.Hive = $hive
            try { Remove-Copy $copy } catch { 'Blocked' }
            $ProfileOwner = $hive.Sid
            try { Invoke-Uninstall $copy } catch { 'Blocked' }
            $elevated = $false
            $ProfileOwner = 'someone-else'
            try { Invoke-Uninstall $copy } catch { 'Blocked' }
            $calls.Count
            $ProfileOwner = $hive.Sid
            Remove-Copy $copy
            $calls.Count
            $cleaned.Count
            """));
    }

    [Theory]
    [InlineData(false, "2")]
    [InlineData(true, "1")]
    public void AnUnreadableBranchCannotGiveACleanResultOrBlockOtherMatches(bool found, string expected)
    {
        var project = Project();
        var script = RemovalRemediation.DetectionScript(project, RemovalPlan.For(project));
        using var ps = Shell(script);
        var ast = Parser.ParseInput(script, out _, out _);
        var start = ast.EndBlock.Statements.Single(s => s is AssignmentStatementAst { Left.Extent.Text: "$hives" });
        var detection = script[start.Extent.StartOffset..].Replace("exit ", "return ", StringComparison.Ordinal);
        ps.Runspace.SessionStateProxy.SetVariable("match", found
            ? new FakeKey("Machine", "Example", new() { ["DisplayName"] = "Example" })
            : null);
        var output = Run(ps, $$"""
            $ErrorActionPreference = 'Stop'
            function Write-Output($Message) { $Message }
            function Get-UserHive { }
            function Dismount-UserHive { }
            function Get-ChildItem($LiteralPath) {
                if ($LiteralPath -match 'WOW6432Node') { throw 'Access denied' }
                if ($match) { $match }
            }
            {{detection}}
            """);
        Assert.Equal(expected, output.Last());
        Assert.Contains(found ? "Some locations" : "Incomplete scan", output.First());
    }

    [Fact]
    public void TestMachineExecutableRejectsGenericWriteGenericAllNullDaclAndValidatesCisOwners()
    {
        var project = Project();
        using var ps = Shell(RemovalRemediation.RemediationScript(project, RemovalPlan.For(project)));

        var results = Run(ps, """
            $ErrorActionPreference = 'Stop'
            Microsoft.PowerShell.Management\Remove-Item Function:\Join-Path, Function:\Get-Item, Function:\Remove-Item -ErrorAction SilentlyContinue
            $tempDir = Join-Path ([IO.Path]::GetTempPath()) ('pw_acl_' + [guid]::NewGuid().ToString('N'))
            $null = New-Item -ItemType Directory -Path $tempDir
            try
            {
                $exe = Join-Path $tempDir 'uninst.exe'
                [IO.File]::WriteAllText($exe, 'MZ')

                function New-TestAcl([string]$OwnerSid, [string]$Sddl) {
                    $ds = [System.Security.AccessControl.DirectorySecurity]::new()
                    if ($Sddl) { $ds.SetSecurityDescriptorSddlForm("O:${OwnerSid}${Sddl}") }
                    else { $ds.SetOwner([System.Security.Principal.SecurityIdentifier]::new($OwnerSid)) }
                    return $ds
                }

                $script:mode = 'clean'
                function Get-Acl([string]$LiteralPath, $ErrorAction) {
                    if ($script:mode -eq 'ga') { return New-TestAcl 'SY' 'D:P(A;;GA;;;BU)(A;;FA;;;SY)' }
                    if ($script:mode -eq 'gw') { return New-TestAcl 'SY' 'D:P(A;;GW;;;AU)(A;;FA;;;SY)' }
                    if ($script:mode -eq 'empty') { return New-TestAcl 'SY' 'D:P' }
                    # What Windows gives the root of a drive it formats, and the same plus the right to delete what's inside.
                    if ($script:mode -eq 'root' -and $LiteralPath -match '^.:\\$') { return New-TestAcl 'SY' 'D:(A;OICIIO;SDGXGWGR;;;AU)(A;;0x1301bf;;;AU)(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x1200a9;;;BU)' }
                    if ($script:mode -eq 'rootDelete' -and $LiteralPath -match '^.:\\$') { return New-TestAcl 'SY' 'D:(A;;0x1301ff;;;AU)(A;;FA;;;SY)' }
                    if ($script:mode -eq 'folder' -and $LiteralPath -match '^.:\\[^\\]+$') { return New-TestAcl 'SY' 'D:(A;;0x1301bf;;;AU)(A;;FA;;;SY)' }
                    if ($script:mode -eq 'cis') { return New-TestAcl 'S-1-5-21-100-200-300-1001' 'D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FRFX;;;BU)' }
                    return New-TestAcl 'SY' 'D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FRFX;;;BU)'
                }
                $script:sigValid = $false
                function Get-AuthenticodeSignature([string]$LiteralPath, $ErrorAction) {
                    $signer = [pscustomobject]@{ Name = 'Contoso Ltd.' }
                    $signer.PSObject.Methods.Add([System.Management.Automation.PSScriptMethod]::new('GetNameInfo', { $this.Name }))
                    [pscustomobject]@{ Status = $(if ($script:sigValid) { 'Valid' } else { 'NotSigned' }); SignerCertificate = $signer }
                }

                $rule = @{ Publisher = '^\s*Contoso' }

                $script:mode = 'clean'
                "clean:$(Test-MachineExecutable $exe $rule)"

                $script:mode = 'ga'
                "ga:$(Test-MachineExecutable $exe $rule)"

                $script:mode = 'gw'
                "gw:$(Test-MachineExecutable $exe $rule)"

                $script:mode = 'empty'
                "empty:$(Test-MachineExecutable $exe $rule)"

                $script:mode = 'cis'; $script:sigValid = $false
                "cisUnsigned:$(Test-MachineExecutable $exe $rule)"

                $script:mode = 'cis'; $script:sigValid = $true
                "cisSigned:$(Test-MachineExecutable $exe $rule)"

                "cisNoRule:$(Test-MachineExecutable $exe $null)"

                foreach ($script:mode in 'root', 'rootDelete', 'folder') { "${script:mode}:$(Test-MachineExecutable $exe $rule)" }

                # Users may add folders to a drive's root, on C: too, so a folder that a user owns there may be their own.
                $user = 'S-1-5-21-100-200-300-1001'; $locked = 'D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FRFX;;;BU)'
                $dataRoot = 'D:(A;OICIIO;SDGXGWGR;;;AU)(A;;0x1301bf;;;AU)(A;;FA;;;SY)(A;;FA;;;BA)(A;;0x1200a9;;;BU)'
                $systemRoot = 'D:PAI(A;;LC;;;AU)(A;OICIIO;SDGXGWGR;;;AU)(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)'
                function Get-Acl([string]$LiteralPath, $ErrorAction) {
                    if ($LiteralPath -match '^.:\\$') { return New-TestAcl 'SY' $script:rootAcl }
                    if ($LiteralPath -match '^.:\\[^\\]+$') { return New-TestAcl $script:topOwner $locked }
                    return New-TestAcl $script:owner $locked
                }
                foreach ($script:rootAcl in $dataRoot, $systemRoot) {
                    foreach ($script:topOwner in 'SY', $user) { $script:owner = $user; "$($script:topOwner -eq 'SY'):$(Test-MachineExecutable $exe $rule)" }
                }

                # A file in the root itself can be replaced there.
                function Get-Acl([string]$LiteralPath, $ErrorAction) { New-TestAcl 'SY' $dataRoot }
                $script:mode = 'root'
                $inRoot = [IO.Path]::GetPathRoot($tempDir) + 'uninst.exe'
                function Get-Item([string]$LiteralPath, [switch]$Force, $ErrorAction) { [IO.FileInfo]::new($inRoot) | Add-Member -MemberType NoteProperty -Name Attributes -Value ([IO.FileAttributes]::Normal) -Force -PassThru }
                "inRoot:$(Test-MachineExecutable $inRoot $rule)"
            }
            finally
            {
                if (Test-Path -LiteralPath $tempDir) { Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue }
            }
            """);

        Assert.Equal(
            [
                "clean:True",
                "ga:False",
                "gw:False",
                "empty:False",
                "cisUnsigned:False",
                "cisSigned:True",
                "cisNoRule:False",
                "root:True",
                "rootDelete:False",
                "folder:False",
                "True:True",
                "False:False",
                "True:True",
                "False:False",
                "inRoot:False",
            ],
            results);
    }

    [Fact]
    public void InvokeUninstallPreservesContextFlagsStripsAllUsersInUserScopeAndSkipsInteractiveFallback()
    {
        using var ps = Session();
        var results = Run(ps, """
            $calls.Clear()
            $failureReasons.Clear()

            # 1. Electron-builder NSIS per-user keeps /currentuser and strips /allusers in LUA user context.
            $ProfileOwner = $hive.Sid
            $elevated = $false
            $userNsis = [pscustomobject]@{
                Key = 'Registry::UserNsis'; Code = 'NordPass'; Name = 'NordPass'; Version = '7.13'; Msi = $false; Hive = $hive
                QuietUninstallString = ''; UninstallString = '"%LOCALAPPDATA%\Programs\NordPass\Uninstall NordPass.exe" /currentuser'
                BundleCachePath = ''; Rule = @{ Type = 'EXE'; Arguments = '/S /allusers'; AdditionalArguments = '' }
            }
            $null = Invoke-Uninstall $userNsis

            # 2. Citrix preserves /cleanup and merges /silent without duplicating /uninstall.
            $ProfileOwner = $null
            $elevated = $true
            $citrix = [pscustomobject]@{
                Key = 'Registry::Citrix'; Code = 'Citrix'; Name = 'Citrix Workspace'; Version = '26.10'; Msi = $false; Hive = $null
                QuietUninstallString = ''; UninstallString = '"C:\ProgramData\Citrix\TrolleyExpress.exe" /uninstall /cleanup'
                BundleCachePath = ''; Rule = @{ Type = 'EXE'; Arguments = '/silent /uninstall'; AdditionalArguments = '' }
            }
            $null = Invoke-Uninstall $citrix

            # 3. Squirrel preserves --uninstall and merges -s.
            $squirrel = [pscustomobject]@{
                Key = 'Registry::Squirrel'; Code = 'Slack'; Name = 'Slack'; Version = '4.0'; Msi = $false; Hive = $null
                QuietUninstallString = ''; UninstallString = '"C:\Program Files\Slack\Update.exe" --uninstall'
                BundleCachePath = ''; Rule = @{ Type = 'EXE'; Arguments = '-s'; AdditionalArguments = '' }
            }
            $null = Invoke-Uninstall $squirrel

            # 4. Interactive UninstallString with null Rule.Arguments is skipped rather than hanging 15 minutes.
            $interactive = [pscustomobject]@{
                Key = 'Registry::Interactive'; Code = 'GuiApp'; Name = 'GuiApp'; Version = '1.0'; Msi = $false; Hive = $null
                QuietUninstallString = ''; UninstallString = '"C:\Example\uninst.exe"'
                BundleCachePath = ''; Rule = @{ Type = 'EXE'; Arguments = $null; AdditionalArguments = '' }
            }
            $interExit = Invoke-Uninstall $interactive

            # 5. EXE AdditionalArguments do not leak onto msiexec, while MSI AdditionalArguments are passed.
            $msiWithExeRule = [pscustomobject]@{
                Key = 'Registry::MsiExeRule'; Code = '{11111111-2222-3333-4444-555555555555}'; Name = 'Msi1'; Version = '1.0'; Msi = $true; Hive = $null
                QuietUninstallString = ''; UninstallString = ''; BundleCachePath = ''
                Rule = @{ Type = 'EXE'; Arguments = '/S'; AdditionalArguments = '--exe-only' }
            }
            $null = Invoke-Uninstall $msiWithExeRule

            $msiWithMsiRule = [pscustomobject]@{
                Key = 'Registry::MsiRule'; Code = '{22222222-2222-3333-4444-555555555555}'; Name = 'Msi2'; Version = '1.0'; Msi = $true; Hive = $null
                QuietUninstallString = ''; UninstallString = ''; BundleCachePath = ''
                Rule = @{ Type = 'MSI'; Arguments = $null; AdditionalArguments = 'CLEAN=1' }
            }
            $null = Invoke-Uninstall $msiWithMsiRule

            $calls
            "interactiveNull:$($null -eq $interExit)"
            "reasonCount:$($failureReasons.Count)"
            """);

        Assert.Equal(@"C:\Users\avery\AppData\Local\Programs\NordPass\Uninstall NordPass.exe|/currentuser /S", results[0]);
        Assert.Equal(@"C:\ProgramData\Citrix\TrolleyExpress.exe|/uninstall /cleanup /silent", results[1]);
        Assert.Equal(@"C:\Program Files\Slack\Update.exe|--uninstall -s", results[2]);
        Assert.EndsWith(@"\msiexec.exe|/x {11111111-2222-3333-4444-555555555555} /qn /norestart REBOOT=ReallySuppress", results[3]);
        Assert.EndsWith(@"\msiexec.exe|/x {22222222-2222-3333-4444-555555555555} /qn /norestart REBOOT=ReallySuppress CLEAN=1", results[4]);
        Assert.Equal("interactiveNull:True", results[5]);
        Assert.Equal("reasonCount:1", results[6]);
    }

    [Fact]
    public void MergeAndInvokeUninstallHandleLogiOptionsSumatraAnyDeskReplaceGuardAndBurnNoRestart()
    {
        using var ps = Session();
        var results = Run(ps, """
            # 1. Merge-UninstallArguments preserves --full, --shadow, --shadowed, -uninstall, avoids duplicates and conflicting verbs.
            "logiQuiet:$((Merge-UninstallArguments '--uninstall --full --shadow' '--quiet').Merged)"
            "logiFull:$((Merge-UninstallArguments '--uninstall --full --shadow' '--uninstall --full --shadow --quiet').Merged)"
            "logiCase:$((Merge-UninstallArguments '--UNINSTALL --Full --Shadowed' '--uninstall --full --shadowed --quiet').Merged)"
            "sumatra:$((Merge-UninstallArguments '-uninstall' '-silent').Merged)"
            "anydesk:$((Merge-UninstallArguments '--uninstall' '--silent --remove').Merged)"
            "anydeskCtx:$((Merge-UninstallArguments '/currentuser --uninstall' '--silent --remove').Merged)"

            # 2. Invoke-Uninstall must NOT fall back to Mode='Replace' when UninstallString has an uninstall verb and Rule.Arguments does not.
            $calls.Clear()
            $state.Exit = 15
            $state.Disappears = $false
            $logiWrongRule = [pscustomobject]@{
                Key = 'Registry::Logi'; Code = 'Logi'; Name = 'Logi Options+'; Version = '3.10'; Msi = $false; Hive = $null
                QuietUninstallString = ''
                UninstallString = '"C:\Program Files\LogiOptionsPlus\logioptionsplus_updater.exe" --uninstall --full --shadow'
                BundleCachePath = ''; Rule = @{ Type = 'EXE'; Arguments = '/S'; AdditionalArguments = '' }
            }
            $logiExit = Invoke-Uninstall $logiWrongRule
            "logiCalls:$($calls.Count)|$($calls[0])|exit:$logiExit"

            $calls.Clear()
            $sumatraFail = [pscustomobject]@{
                Key = 'Registry::Sumatra'; Code = 'SumatraPDF'; Name = 'SumatraPDF'; Version = '3.6'; Msi = $false; Hive = $null
                QuietUninstallString = ''
                UninstallString = '"C:\Program Files\SumatraPDF\SumatraPDF.exe" -uninstall'
                BundleCachePath = ''; Rule = @{ Type = 'EXE'; Arguments = '-silent'; AdditionalArguments = '' }
            }
            $null = Invoke-Uninstall $sumatraFail
            "sumatraCalls:$($calls.Count)|$($calls[0])"

            # 3. WiX Burn QuietUninstallString appends /norestart when missing, and avoids duplicates or overriding /noreboot / /promptrestart / REBOOT=.
            $state.Exit = 0
            $state.Disappears = $true
            $calls.Clear()
            $burn1 = [pscustomobject]@{
                Key = 'Registry::Burn1'; Code = 'Burn1'; Name = 'GSA'; Version = '2.35'; Msi = $false; Hive = $null
                QuietUninstallString = '"C:\ProgramData\Package Cache\{11111111-2222-3333-4444-555555555555}\GlobalSecureAccessInstaller.exe" /uninstall /quiet'
                UninstallString = ''; BundleCachePath = ''; Rule = @{ Type = 'EXE'; Arguments = $null; AdditionalArguments = '' }
            }
            $null = Invoke-Uninstall $burn1
            "burn1:$($calls[0])"

            $calls.Clear()
            $burn2 = [pscustomobject]@{
                Key = 'Registry::Burn2'; Code = 'Burn2'; Name = 'Jabra'; Version = '6.0'; Msi = $false; Hive = $null
                QuietUninstallString = '"C:\ProgramData\Package Cache\{22222222-2222-3333-4444-555555555555}\JabraDirectSetup.exe" /uninstall /q'
                UninstallString = ''; BundleCachePath = ''; Rule = @{ Type = 'EXE'; Arguments = $null; AdditionalArguments = '' }
            }
            $null = Invoke-Uninstall $burn2
            "burn2:$($calls[0])"

            $calls.Clear()
            $burnAlready = [pscustomobject]@{
                Key = 'Registry::Burn3'; Code = 'Burn3'; Name = 'Already'; Version = '1.0'; Msi = $false; Hive = $null
                QuietUninstallString = '"C:\ProgramData\Package Cache\{33333333-2222-3333-4444-555555555555}\setup.exe" /uninstall /quiet /norestart'
                UninstallString = ''; BundleCachePath = ''; Rule = @{ Type = 'EXE'; Arguments = '/uninstall /quiet /norestart'; AdditionalArguments = '' }
            }
            $null = Invoke-Uninstall $burnAlready
            "burnAlready:$($calls[0])"

            $calls.Clear()
            $burnPrompt = [pscustomobject]@{
                Key = 'Registry::Burn4'; Code = 'Burn4'; Name = 'Prompt'; Version = '1.0'; Msi = $false; Hive = $null
                QuietUninstallString = '"C:\ProgramData\Package Cache\{44444444-2222-3333-4444-555555555555}\setup.exe" /uninstall /quiet /promptrestart'
                UninstallString = ''; BundleCachePath = ''; Rule = @{ Type = 'EXE'; Arguments = '/uninstall /quiet /norestart'; AdditionalArguments = '' }
            }
            $null = Invoke-Uninstall $burnPrompt
            "burnPrompt:$($calls[0])"

            $calls.Clear()
            $ruleNoRestart = [pscustomobject]@{
                Key = 'Registry::Inno'; Code = 'Inno'; Name = 'InnoApp'; Version = '1.0'; Msi = $false; Hive = $null
                QuietUninstallString = '"C:\Program Files\InnoApp\unins000.exe" /SILENT'
                UninstallString = ''; BundleCachePath = ''; Rule = @{ Type = 'EXE'; Arguments = '/VERYSILENT /NORESTART'; AdditionalArguments = '' }
            }
            $null = Invoke-Uninstall $ruleNoRestart
            "ruleNoRestart:$($calls[0])"
            """);

        Assert.Equal(
            [
                "logiQuiet:--uninstall --full --shadow --quiet",
                "logiFull:--uninstall --full --shadow --quiet",
                "logiCase:--UNINSTALL --Full --Shadowed --quiet",
                "sumatra:-uninstall -silent",
                "anydesk:--silent --remove",
                "anydeskCtx:/currentuser --silent --remove",
                @"logiCalls:1|C:\Program Files\LogiOptionsPlus\logioptionsplus_updater.exe|--uninstall --full --shadow /S|exit:15",
                @"sumatraCalls:1|C:\Program Files\SumatraPDF\SumatraPDF.exe|-uninstall -silent",
                @"burn1:C:\ProgramData\Package Cache\{11111111-2222-3333-4444-555555555555}\GlobalSecureAccessInstaller.exe|/uninstall /quiet /norestart",
                @"burn2:C:\ProgramData\Package Cache\{22222222-2222-3333-4444-555555555555}\JabraDirectSetup.exe|/uninstall /q /norestart",
                @"burnAlready:C:\ProgramData\Package Cache\{33333333-2222-3333-4444-555555555555}\setup.exe|/uninstall /quiet /norestart",
                @"burnPrompt:C:\ProgramData\Package Cache\{44444444-2222-3333-4444-555555555555}\setup.exe|/uninstall /quiet /promptrestart",
                @"ruleNoRestart:C:\Program Files\InnoApp\unins000.exe|/SILENT /norestart",
            ],
            results);
    }

    [Fact]
    public void SplitCommandAndExpandCopyPathHandleMachineVarsLiteralPercentAndGluedSwitches()
    {
        var project = Project();
        using var ps = Shell(RemovalRemediation.RemediationScript(project, RemovalPlan.For(project)));

        var results = Run(ps, """
            $s1 = Split-Command 'C:\Program Files\App\uninst.exe/S'
            "$($s1.FilePath)|$($s1.Arguments)"

            $s2 = Split-Command 'C:\Program Files\My.exe App\uninst.exe /S'
            "$($s2.FilePath)|$($s2.Arguments)"

            $s3 = Split-Command 'C:\Windows\System32\rundll32.exe C:\Program Files\App\helper.exe,Entry'
            "$($s3.FilePath)|$($s3.Arguments)"

            $e1 = Expand-CopyPath -Path '%ProgramFiles%\Vendor\uninst.exe' -Hive $hive
            "pf:$($e1.EndsWith('\Vendor\uninst.exe') -and $e1 -notmatch '%')"

            $e2 = Expand-CopyPath -Path '%LOCALAPPDATA%\My%20App\uninst.exe' -Hive $hive
            "pct:$e2"

            $e3 = Expand-CopyPath -Path '%TEMP%\App\uninst.exe' -Hive $hive
            "tempNull:$($null -eq $e3)"
            """);

        Assert.Equal(
            [
                @"C:\Program Files\App\uninst.exe|/S",
                @"C:\Program Files\My.exe App\uninst.exe|/S",
                @"C:\Windows\System32\rundll32.exe|C:\Program Files\App\helper.exe,Entry",
                "pf:True",
                @"pct:C:\Users\avery\AppData\Local\My%20App\uninst.exe",
                "tempNull:True",
            ],
            results);
    }

    [Fact]
    public void StartUninstallerMapsBurnHresultsAndUsesCreateProcess()
    {
        var project = Project();
        var script = RemovalRemediation.RemediationScript(project, RemovalPlan.For(project));
        Assert.Contains("$psi.UseShellExecute = $false", script);
        Assert.Contains("$psi.CreateNoWindow = $true", script);
        Assert.Contains("taskkill.exe", script);

        using var ps = Shell(script);
        var results = Run(ps, """
            $busy = Start-Uninstaller -FilePath "$env:WINDIR\System32\cmd.exe" -Arguments '/c exit -2147023278'
            $reboot = Start-Uninstaller -FilePath "$env:WINDIR\System32\cmd.exe" -Arguments '/c exit -2147021886'
            $ok = Start-Uninstaller -FilePath "$env:WINDIR\System32\cmd.exe" -Arguments '/c exit 0'
            "$busy|$reboot|$ok"
            """);

        Assert.Equal(["1618|3010|0"], results);
    }

    [Fact]
    public void CleanupHelpersProtectNestedJunctionsDeleteReadOnlyEmptyDirsAndHandleBracketedRunValues()
    {
        var project = Project();
        using var ps = Shell(RemovalRemediation.RemediationScript(project, RemovalPlan.For(project)));

        var results = Run(ps, """
            $ErrorActionPreference = 'Stop'
            # Restore real filesystem cmdlets mocked by Shell() for real filesystem verification.
            Microsoft.PowerShell.Management\Remove-Item Function:\Join-Path, Function:\Get-ChildItem, Function:\Get-Item, Function:\Split-Path, Function:\Remove-Item -ErrorAction SilentlyContinue

            $tmp = Join-Path ([IO.Path]::GetTempPath()) ('pw_clean_' + [guid]::NewGuid().ToString('N'))
            $null = New-Item -ItemType Directory -Path $tmp
            $runValueName = 'PackwrightTestApp[1]_' + [guid]::NewGuid().ToString('N').Substring(0, 8)
            try
            {
                # 1. Nested junction target must remain untouched when Remove-Leftover deletes parent folder.
                $victimDir = Join-Path $tmp 'victim'
                $null = New-Item -ItemType Directory -Path $victimDir
                $victimFile = Join-Path $victimDir 'keep.txt'
                [IO.File]::WriteAllText($victimFile, 'keep')

                $appDir = Join-Path $tmp 'app'
                $subDir = Join-Path $appDir 'sub'
                $null = New-Item -ItemType Directory -Path $subDir
                $junc = Join-Path $subDir 'link'
                $null = & "$env:WINDIR\System32\cmd.exe" /c "mklink /J `"$junc`" `"$victimDir`"" 2>&1

                Remove-Leftover -Path $appDir
                "appGone:$(!(Test-Path -LiteralPath $appDir))"
                "victimKept:$(Test-Path -LiteralPath $victimFile)"

                # 2. ReadOnly empty directory is deleted cleanly.
                $roDir = Join-Path $tmp 'ro_empty'
                $null = New-Item -ItemType Directory -Path $roDir
                [IO.File]::SetAttributes($roDir, [IO.FileAttributes]::ReadOnly)
                Remove-EmptyDirectory -Path $roDir
                "roGone:$(!(Test-Path -LiteralPath $roDir))"

                # 3. Bracketed HKCU\Run value with %LOCALAPPDATA% is removed cleanly.
                $runKey = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Software\Microsoft\Windows\CurrentVersion\Run')
                $userHive = [pscustomobject]@{ Sid = 'S-1-5-21-1-2-3-1000'; Root = 'Registry::HKEY_CURRENT_USER'; ProfilePath = $env:USERPROFILE; Loaded = $false }
                $targetFolder = Join-Path $env:USERPROFILE 'AppData\Local\PackwrightTestApp'
                try
                {
                    $runKey.SetValue($runValueName, '"%LOCALAPPDATA%\PackwrightTestApp\app.exe" --tray', [Microsoft.Win32.RegistryValueKind]::String)
                }
                finally { $runKey.Close() }

                Remove-StartupEntry -Hive $userHive -Folder $targetFolder
                $checkKey = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Run', $false)
                try { $stillThere = $null -ne $checkKey.GetValue($runValueName) }
                finally { $checkKey.Close() }
                "runRemoved:$(!$stillThere)"

                # 4. Shared system/vendor roots are rejected by Test-MachineFolder and Test-UserFolder.
                "commonFiles:$(Test-MachineFolder (Join-Path $env:ProgramFiles 'Common Files'))"
                "progDataMs:$(Test-MachineFolder (Join-Path $env:ProgramData 'Microsoft'))"
                "pkgCacheRoot:$(Test-MachineFolder (Join-Path $env:ProgramData 'Package Cache'))"
                "winApps:$(Test-MachineFolder (Join-Path $env:ProgramFiles 'WindowsApps\SomeApp'))"
                "userWinApps:$(Test-UserFolder 'C:\Users\avery\AppData\Local\Microsoft\WindowsApps' 'C:\Users\avery')"
                "cleanupErrs:$($cleanupProblems.Count)"
            }
            finally
            {
                try
                {
                    $rk = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Run', $true)
                    if ($rk) { $rk.DeleteValue($runValueName, $false); $rk.Close() }
                }
                catch { }
                if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
            }
            """);

        Assert.Equal(
            [
                "appGone:True",
                "victimKept:True",
                "roGone:True",
                "runRemoved:True",
                "commonFiles:False",
                "progDataMs:False",
                "pkgCacheRoot:False",
                "winApps:False",
                "userWinApps:False",
                "cleanupErrs:0",
            ],
            results);
    }

    [Fact]
    public void DetectScriptOmitsDeadProfileCodeSupportsMsixAndEnforcesScriptLimits()
    {
        Assert.Equal(204_800, RemovalRemediation.MaxScriptBytes);
        Assert.Equal(174_080, RemovalRemediation.WarnScriptBytes);

        var project = Project();
        var plan = RemovalPlan.For(project);
        var detect = RemovalRemediation.DetectionScript(project, plan);
        Assert.DoesNotContain("$ProfileOwner", detect);
        Assert.DoesNotContain("$CleanupOnly", detect);
        Assert.Matches(@"-File \$PSCommandPath\r?\n", detect);
        Assert.Contains("function Get-InstalledMsix", detect);

        // Verify multiline literals never emit raw line breaks.
        var multiline = RemovalRemediation.Lit("Line 1\nLine 2");
        Assert.DoesNotContain('\n', multiline);
        Assert.DoesNotContain('\r', multiline);

        // Verify Get-InstalledMsix detects both Appx and Provisioned packages.
        using var ps = Shell(detect);
        var found = Run(ps, """
            $msixPackages = @('Contoso.SampleApp')
            $scope = 'All'
            function Get-AppxPackage([switch]$AllUsers, $ErrorAction) {
                [pscustomobject]@{ Name = 'Contoso.SampleApp'; PackageFamilyName = 'Contoso.SampleApp_abc'; Version = '1.2.3.0'; PackageFullName = 'Contoso.SampleApp_1.2.3.0_x64__abc'; PackageUserInformation = @([pscustomobject]@{ InstallState = 'Installed'; UserSecurityId = [pscustomobject]@{ Sid = 'S-1-5-21-1-2-3-1001' } }) }
            }
            function Get-AppxProvisionedPackage([switch]$Online, $ErrorAction) {
                [pscustomobject]@{ DisplayName = 'Contoso.SampleApp'; PackageName = 'Contoso.SampleApp_1.2.3.0_neutral__abc'; Version = '1.2.3.0' }
            }
            Get-InstalledMsix | ForEach-Object { "$($_.Kind)|$($_.Name)|$($_.Version)" }
            """);

        Assert.Equal(
            [
                "Provisioned|Contoso.SampleApp|1.2.3.0",
                "Appx|Contoso.SampleApp|1.2.3.0",
            ],
            found);
    }

    [Fact]
    public void PreamblesRelaunchNonDesktopAndWow64Into64BitWindowsPowerShell()
    {
        var project = Project();
        var plan = RemovalPlan.For(project);
        var detect = RemovalRemediation.DetectionScript(project, plan);
        var remediate = RemovalRemediation.RemediationScript(project, plan);

        foreach (var script in new[] { detect, remediate })
        {
            Assert.Contains("$PSCommandPath -and", script, StringComparison.Ordinal);
            Assert.Contains("$PSVersionTable.PSEdition -ne 'Desktop'", script, StringComparison.Ordinal);
            Assert.Contains(@"SysNative\WindowsPowerShell\v1.0\powershell.exe", script, StringComparison.Ordinal);
            Assert.Contains(@"System32\WindowsPowerShell\v1.0\powershell.exe", script, StringComparison.Ordinal);
            Assert.Empty(Packwright.Core.Validation.ScriptAnalyzer.SyntaxErrors(script));
            Assert.All(script, c => Assert.True(c < 128));
            var bytes = System.Text.Encoding.UTF8.GetBytes(script);
            Assert.True(bytes.Length < RemovalRemediation.WarnScriptBytes, $"Script {bytes.Length} B exceeds warn threshold {RemovalRemediation.WarnScriptBytes} B.");
            Assert.True(bytes.Length <= RemovalRemediation.MaxScriptBytes, $"Script {bytes.Length} B exceeds max threshold {RemovalRemediation.MaxScriptBytes} B.");
        }
    }

    [Fact]
    public void MsixDetectionAndRemovalHandleOrderingEmptyPuiFailClosedUserScopeFamilyMatchProcessStopAndCleanMachine()
    {
        var project = ProjectFactory.CreateForRemoval();
        project.App.Name = "Teams";
        project.Uninstall.Main.Add(Catalog.StepCatalog.Create("msix-remove", new Dictionary<string, string>
        {
            ["PackageName"] = "MSTeams_8wekyb3d8bbwe",
        }));
        var plan = RemovalPlan.For(project);
        var script = RemovalRemediation.RemediationScript(project, plan);
        var tryBody = Parser.ParseInput(script, out _, out _).EndBlock.Statements.OfType<TryStatementAst>().Single().Extent.Text;

        using var ps = Shell(script);
        var results = Run(ps, """
            $winApps = Join-Path $env:ProgramFiles 'WindowsApps'
            $teamsDir = Join-Path $winApps 'MSTeams_26334.1708.5530.6563_x64__8wekyb3d8bbwe'

            # 1. Test-MsixInstallLocation accepts specific WindowsApps subfolders and rejects roots/special dirs.
            "locValid:$(Test-MsixInstallLocation $teamsDir)"
            "locRoot:$(Test-MsixInstallLocation $winApps)"
            "locDeleted:$(Test-MsixInstallLocation (Join-Path $winApps 'Deleted'))"
            "locOther:$(Test-MsixInstallLocation (Join-Path $env:ProgramFiles 'Common Files'))"
            "locTraversal:$(Test-MsixInstallLocation (Join-Path $winApps '..\Common Files'))"

            # 2. Get-InstalledMsix: Provisioned before Appx, family-name pattern match, Staged kept, pending removal skipped, InstallLocation populated.
            $msixPackages = @('MSTeams_8wekyb3d8bbwe')
            $scope = 'All'
            $scanProblems.Clear()
            function Get-AppxProvisionedPackage([switch]$Online, $ErrorAction) {
                [pscustomobject]@{ DisplayName = 'MSTeams'; PackageName = 'MSTeams_26334.1708.5530.6563_x64__8wekyb3d8bbwe'; Version = '26334.1708.5530.6563' }
            }
            function Get-AppxPackage([switch]$AllUsers, $ErrorAction) {
                @(
                    [pscustomobject]@{ Name = 'MSTeams'; PackageFamilyName = 'MSTeams_8wekyb3d8bbwe'; Version = '26334.1708.5530.6563'; PackageFullName = 'MSTeams_26334.1708.5530.6563_x64__8wekyb3d8bbwe'; InstallLocation = $teamsDir; PackageUserInformation = @([pscustomobject]@{ InstallState = 'Staged'; UserSecurityId = [pscustomobject]@{ Sid = 'S-1-5-18' } }) },
                    [pscustomobject]@{ Name = 'MSTeams'; PackageFamilyName = 'MSTeams_8wekyb3d8bbwe'; Version = '25000.0.0.0'; PackageFullName = 'MSTeams_25000.0.0.0_x64__8wekyb3d8bbwe'; InstallLocation = $teamsDir; PackageUserInformation = @([pscustomobject]@{ InstallState = 'Installed (pending removal)'; UserSecurityId = [pscustomobject]@{ Sid = 'S-1-5-21-1-2-3-1001' } }) }
                )
            }
            $allItems = @(Get-InstalledMsix)
            "allOrder:$(($allItems | ForEach-Object { "$($_.Kind)|$($_.PackageFullName)|$($_.InstallLocation -eq $teamsDir)" }) -join ';')"

            # 3. User scope fails closed when Get-AppxProvisionedPackage throws (never touches provisioned Appx).
            $scope = 'User'
            $scanProblems.Clear()
            $script:appxCalled = $false
            function Get-AppxProvisionedPackage([switch]$Online, $ErrorAction) { throw 'DISM failed' }
            function Get-AppxPackage([switch]$AllUsers, $ErrorAction) {
                $script:appxCalled = $true
                [pscustomobject]@{ Name = 'MSTeams'; PackageFamilyName = 'MSTeams_8wekyb3d8bbwe'; Version = '26334.1708.5530.6563'; PackageFullName = 'MSTeams_26334.1708.5530.6563_x64__8wekyb3d8bbwe'; InstallLocation = $teamsDir; PackageUserInformation = @([pscustomobject]@{ InstallState = 'Installed'; UserSecurityId = [pscustomobject]@{ Sid = 'S-1-5-21-1-2-3-1001' } }) }
            }
            $userFailClosed = @(Get-InstalledMsix)
            "userFailClosed:count=$($userFailClosed.Count)|appxCalled=$($script:appxCalled)|problems=$($scanProblems.Count)"

            # 4. Remove-InstalledMsix passes -AllUsers to Remove-AppxProvisionedPackage when supported, and tolerates Appx already removed by deprovisioning.
            $script:provAllUsers = $false
            function Remove-AppxProvisionedPackage([switch]$Online, [string]$PackageName, [switch]$AllUsers, $ErrorAction) {
                $script:provAllUsers = [bool]$AllUsers
            }
            function Remove-AppxPackage([string]$Package, [switch]$AllUsers, [string]$User, $ErrorAction) {
                throw 'Package was already removed'
            }
            function Get-AppxPackage([switch]$AllUsers, $ErrorAction) { @() }
            $provOk = Remove-InstalledMsix -Package $allItems[0]
            $appxAlreadyGoneOk = Remove-InstalledMsix -Package $allItems[1]
            "removeOk:prov=$provOk|allUsers=$($script:provAllUsers)|appxGone=$appxAlreadyGoneOk"

            # 5. If Remove-AppxPackage throws while package is STILL actively staged/installed (no UserSids fallback), it must fail.
            function Get-AppxPackage([switch]$AllUsers, $ErrorAction) {
                [pscustomobject]@{ PackageFullName = 'MSTeams_26334.1708.5530.6563_x64__8wekyb3d8bbwe'; PackageUserInformation = @([pscustomobject]@{ InstallState = 'Staged'; UserSecurityId = [pscustomobject]@{ Sid = 'S-1-5-18' } }) }
            }
            $stillThereFail = Remove-InstalledMsix -Package $allItems[1]
            "stillThereFail:$stillThereFail"
            """);

        Assert.Equal(
            [
                "locValid:True",
                "locRoot:False",
                "locDeleted:False",
                "locOther:False",
                "locTraversal:False",
                "allOrder:Provisioned|MSTeams_26334.1708.5530.6563_x64__8wekyb3d8bbwe|False;Appx|MSTeams_26334.1708.5530.6563_x64__8wekyb3d8bbwe|True",
                "userFailClosed:count=0|appxCalled=False|problems=1",
                "removeOk:prov=True|allUsers=True|appxGone=True",
                "stillThereFail:False",
            ],
            results);

        // 6. Verify end-to-end remediation try-block logs MSIX count, stops InstallLocation processes, removes Provisioned before Appx, and checks MSIX in $cleanMachine.
        using var ps2 = Shell(script);
        var flowResults = Run(ps2, $$"""
            $winApps = Join-Path $env:ProgramFiles 'WindowsApps'
            $teamsDir = Join-Path $winApps 'MSTeams_26334.1708.5530.6563_x64__8wekyb3d8bbwe'
            $hives = @()
            $removed = $failed = $machineRemoved = $machineFailed = 0
            $remaining = @()
            $ProfileOwner = $null; $CleanupOnly = $false; $elevated = $true
            $logs = [System.Collections.Generic.List[string]]::new()
            $stoppedFolders = [System.Collections.Generic.List[string]]::new()
            $removeOrder = [System.Collections.Generic.List[string]]::new()
            $script:msixRemaining = $true
            $script:machineCleaned = $false
            function Write-Log([System.String]$Message) { $logs.Add($Message) }
            function Get-InstalledCopy($Hives) { @() }
            function Dismount-UserHive($Hives) { }
            function Stop-AppProcess([string]$Within, [string]$Folder) { $stoppedFolders.Add([string]$Folder) }
            function Remove-MachineLeftover { $script:machineCleaned = $true }
            function Remove-EmptyLeftover { }
            function Get-InstalledMsix {
                if (!$script:msixRemaining) { return @() }
                @(
                    [pscustomobject]@{ Name = 'MSTeams'; Version = '26334.1708.5530.6563'; PackageFullName = 'MSTeams_26334.1708.5530.6563_x64__8wekyb3d8bbwe'; Kind = 'Provisioned'; Scope = 'Machine'; UserSid = $null },
                    [pscustomobject]@{ Name = 'MSTeams'; Version = '26334.1708.5530.6563'; PackageFullName = 'MSTeams_26334.1708.5530.6563_x64__8wekyb3d8bbwe'; InstallLocation = $teamsDir; Kind = 'Appx'; Scope = 'AllUsers'; UserSid = $null; UserSids = @() }
                )
            }
            function Remove-InstalledMsix($Package) {
                $removeOrder.Add($Package.Kind)
                if ($Package.Kind -eq 'Appx') { $script:msixRemaining = $false }
                return $true
            }
            {{tryBody}}
            $msixLog = ($logs | Where-Object { $_ -like 'Found * MSIX package(s)*' }) -join '|'
            "msixLog:$msixLog"
            "stopped:$($stoppedFolders -join '|')"
            "order:$($removeOrder -join '>')"
            "cleanMachine:$($script:machineCleaned)|remaining:$($remaining.Count)"

            # Also verify $cleanMachine stays false when a non-User MSIX entry still remains after removal.
            $script:msixRemaining = $true
            $script:machineCleaned = $false
            $removed = $failed = $machineRemoved = $machineFailed = 0
            $remaining = @()
            function Remove-InstalledMsix($Package) { return $true }
            {{tryBody}}
            "stillRemainingCleanMachine:$($script:machineCleaned)|remaining:$($remaining.Count)"
            """);

        Assert.Equal(
            [
                "msixLog:Found 2 MSIX package(s) of Teams.",
                @"stopped:|" + Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps", "MSTeams_26334.1708.5530.6563_x64__8wekyb3d8bbwe"),
                "order:Provisioned>Appx",
                "cleanMachine:True|remaining:0",
                "stillRemainingCleanMachine:False|remaining:2",
            ],
            flowResults);
    }

    /// <summary>Only System may start the task, so the check for that, the task service and the folder for the script are played here.</summary>
    [Fact]
    public void ACopyInTheProfileOfSomeoneWhoIsSignedOutWaitsForThem()
    {
        var project = Project();
        var script = RemovalRemediation.RemediationScript(project, RemovalPlan.For(project));
        var run = Parser.ParseInput(script, out _, out _).FindAll(a => a is FunctionDefinitionAst { Name: "Invoke-ProfileRemoval" }, true).Single().Extent.Text;
        using var folder = TestPaths.Temp();
        File.WriteAllText(Path.Combine(folder, "self.ps1"), "# the script");
        run = run.Replace("![System.Security.Principal.WindowsIdentity]::GetCurrent().IsSystem", "$false", StringComparison.Ordinal)
            .Replace("([Environment]::GetFolderPath('ProgramFiles'))", $"'{folder}'", StringComparison.Ordinal)
            .Replace("$PSCommandPath", $"'{Path.Combine(folder, "self.ps1")}'", StringComparison.Ordinal);
        using var ps = Shell(script);

        var output = Run(ps, run + "\n" + """
            Microsoft.PowerShell.Management\Remove-Item Function:\Join-Path -ErrorAction SilentlyContinue
            $sid = 'S-1-5-21-1-2-3-1001'; $staging = 'STAGING'
            function Clear-StaleProfileRunnerStage { }
            function Set-Acl { }
            function Test-Path($LiteralPath) { $LiteralPath -eq "Registry::HKEY_USERS\$sid" -and $signedIn }
            function New-Object([string]$ComObject) {
                $definition = [pscustomobject]@{ Principal = [pscustomobject]@{ UserId = ''; RunLevel = 1; LogonType = 0 }; Settings = [pscustomobject]@{ DisallowStartIfOnBatteries = $true; StopIfGoingOnBatteries = $true; ExecutionTimeLimit = '' }; Actions = [pscustomobject]@{} }
                $definition.Actions | Add-Member ScriptMethod Create { [pscustomobject]@{ Path = ''; Arguments = '' } }
                $root = [pscustomobject]@{}
                $root | Add-Member ScriptMethod RegisterTaskDefinition { param($name, $definition, $flags, $user, $password, $logon)
                    $script:registered.Add("$user logon=$logon level=$($definition.Principal.RunLevel) folder=$([IO.Directory]::Exists("$staging\$name"))"); $script:name = $name
                    if ($outcome -eq 'denied') { throw [System.UnauthorizedAccessException]::new('Access is denied.') }
                    $task = [pscustomobject]@{ LastRunTime = [datetime]'2026-01-01'; LastTaskResult = 0; State = 3 }
                    $task | Add-Member ScriptMethod Run { if ($outcome -eq 'no session') { throw [System.Runtime.InteropServices.COMException]::new('The user is not logged on.', [int]0x80041320) }; $this.LastRunTime = [datetime]'2026-01-02'; $this.LastTaskResult = $outcome } -PassThru }
                $root | Add-Member ScriptMethod DeleteTask { param($name) if ($name -eq $script:name) { $script:deleted++ } }
                $service = [pscustomobject]@{}
                $service | Add-Member ScriptMethod Connect { }
                $service | Add-Member ScriptMethod GetFolder { $root }.GetNewClosure()
                $service | Add-Member ScriptMethod NewTask { $definition }.GetNewClosure()
                $service
            }
            foreach ($case in @(($false, 0), ($true, 'no session'), ($true, -2147216608), ($true, 0), ($true, 5), ($true, 'denied'))) {
                $signedIn, $outcome = $case
                $script:registered = [System.Collections.Generic.List[string]]::new(); $script:deleted = 0; $failureReasons.Clear()
                $ok = Invoke-ProfileRemoval -Hive ([pscustomobject]@{ Sid = $sid })
                "signed in=$signedIn outcome=$outcome -> $ok; tasks: $($registered -join ','); deleted: $deleted; $($failureReasons -join ' | ')"
            }
            $signedIn = $false; $failureReasons.Clear()
            "leftovers only -> $(Invoke-ProfileRemoval -Hive ([pscustomobject]@{ Sid = $sid }) -CleanupOnly); $($failureReasons -join ' | ')"
            """.Replace("STAGING", folder, StringComparison.Ordinal));

        const string waiting = "Waiting for user S-1-5-21-1-2-3-1001 to sign in. The next run while they're signed in removes their copy.";
        const string task = "S-1-5-21-1-2-3-1001 logon=3 level=0 folder=True";
        Assert.Equal(
            [
                $"signed in=False outcome=0 -> False; tasks: ; deleted: 0; {waiting}",
                $"signed in=True outcome=no session -> False; tasks: {task}; deleted: 1; {waiting}",
                $"signed in=True outcome=-2147216608 -> False; tasks: {task}; deleted: 1; {waiting}",
                $"signed in=True outcome=0 -> True; tasks: {task}; deleted: 1; ",
                $"signed in=True outcome=5 -> False; tasks: {task}; deleted: 1; Profile task for S-1-5-21-1-2-3-1001 exited with code 5.",
                $"signed in=True outcome=denied -> False; tasks: {task}; deleted: 0; Could not run profile removal for S-1-5-21-1-2-3-1001: Exception calling \"RegisterTaskDefinition\" with \"7\" argument(s): \"Access is denied.\"",
                "leftovers only -> False; User S-1-5-21-1-2-3-1001 isn't signed in, so what the app left in their profile stays.",
            ],
            output);
        Assert.Equal(["self.ps1"], Directory.GetFileSystemEntries(folder).Select(Path.GetFileName));
    }

    [Fact]
    public void ProfileRunnerIntuneSyncAndLogRotationUseHardenedBehaviour()
    {
        var project = Project();
        project.Intune.RestartIntuneAfterRemoval = true;
        var plan = RemovalPlan.For(project);
        var script = RemovalRemediation.RemediationScript(project, plan);

        // Profile runner hardening.
        Assert.DoesNotContain("-ExecutionPolicy RemoteSigned", script);
        Assert.Contains("-ExecutionPolicy Bypass -File", script);
        Assert.Contains("0x80041320L", script);
        Assert.Contains("0x41325", script);
        Assert.Contains("function Clear-StaleProfileRunnerStage", script);

        // Intune sync hardening: no all-app fallback wipe, shared ImeSync.json coordination, FileShare.Delete.
        Assert.Contains("ImeSync.json", script);
        Assert.Contains("FileShare]::Delete", script);
        Assert.Contains("leaving other Win32 app schedules untouched", script);
        Assert.DoesNotContain("preserving failed app backoff", script);

        // Verify Write-Log rotates at 1 MB and Get-RemediationReportWaitReason without PolicyId respects delay window.
        var writeLogDef = Parser.ParseInput(script, out _, out _)
            .FindAll(a => a is FunctionDefinitionAst { Name: "Write-Log" }, true)
            .Cast<FunctionDefinitionAst>()
            .Single()
            .Extent.Text;
        using var ps = Shell(script);
        var results = Run(ps, $$"""
            Microsoft.PowerShell.Management\Remove-Item Function:\Join-Path, Function:\Split-Path, Function:\Remove-Item -ErrorAction SilentlyContinue
            {{writeLogDef}}
            $tmp = Join-Path ([IO.Path]::GetTempPath()) ('pw_log_' + [guid]::NewGuid().ToString('N'))
            $null = New-Item -ItemType Directory -Path $tmp
            try
            {
                # 1. Log rotation at 1 MB.
                $logFile = Join-Path $tmp 'test.log'
                [IO.File]::WriteAllBytes($logFile, (New-Object byte[] 1048576))
                Write-Log 'after rotation'
                $backup = Join-Path $tmp 'test.lo_'
                "rotated:$(([IO.File]::Exists($backup)) -and ([IO.FileInfo]::new($logFile).Length -lt 1024))"

                # 2. Without PolicyId, another policy finishing 5s into a 120s delay must NOT cut short the wait.
                $healthLog = Join-Path $tmp 'HealthScripts.log'
                $nowLocal = Get-Date
                $t1 = $nowLocal.AddSeconds(-30)
                $t2 = $nowLocal.AddSeconds(-25)
                $lines = @(
                    ('<![LOG[Policy Result workload is delayed for 120 secs]LOG]!><time="{0:HH:mm:ss}.0000000" date="{1}-{2}-{3}" component="HealthScripts">' -f $t1, $t1.Month, $t1.Day, $t1.Year),
                    ('<![LOG[[HS] Runner--- policy poller stopped.]LOG]!><time="{0:HH:mm:ss}.0000000" date="{1}-{2}-{3}" component="HealthScripts">' -f $t2, $t2.Month, $t2.Day, $t2.Year)
                )
                [IO.File]::WriteAllLines($healthLog, $lines)
                $reason = Get-RemediationReportWaitReason -PolicyId '' -SinceUtc $nowLocal.AddSeconds(-40).ToUniversalTime() -MinFallbackSeconds 210 -SettleSeconds 0 -HealthLogPath $healthLog
                "stillWaiting:$($reason -like '*delayed 120s*')"
            }
            finally
            {
                if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue }
            }
            """);

        Assert.Equal(["rotated:True", "stillWaiting:True"], results);
    }
}
