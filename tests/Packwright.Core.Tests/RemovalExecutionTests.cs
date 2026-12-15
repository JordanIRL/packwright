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
            $bundleFile = 'Example.exe'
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
            function Test-Path($LiteralPath, $PathType) {
                if ($LiteralPath -eq $copy.Key) { return $state.Present }
                return $PathType -eq 'Leaf'
            }
            function Start-Sleep { $state.Waits++ }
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
    [InlineData(2, "True", "1")]
    [InlineData(4, "False", "0")]
    public void ABusyInstallerGetsTwoRetriesBeforeCleanupIsConsidered(int busy, string removed, string cleanups)
    {
        using var ps = Session();
        Assert.Equal([removed, "3", "2", cleanups], Run(ps, $$"""
            $state.Busy = {{busy}}
            Remove-Copy $copy
            $calls.Count
            $state.Waits
            $cleaned.Count
            """));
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
        Assert.True(RemovalPlan.For(project).Cleanup.IsEmpty);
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
}
