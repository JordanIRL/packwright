using System.Management.Automation;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;
using System.Text.Json;
using Packwright.Core.Models;
using Packwright.Core.Packaging;

namespace Packwright.Core.Tests;

public class CitrixLifecycleTests
{
    private static PackageProject Workspace()
    {
        var project = ProjectFactory.CreateEmpty();
        ProjectFactory.AddInstaller(project, "Workspace.exe", new InstallerAnalysis
        {
            Kind = InstallerKind.Exe, Framework = InstallerFramework.CitrixSetup,
            ProductName = "Citrix Workspace", SilentInstallArgs = "/silent",
        }, populateMetadata: true);
        return project;
    }

    [Fact]
    public void OnlyTheOldDuplicateCitrixRepairIsSkipped()
    {
        var project = Workspace();
        bool Flag(string name) => JsonSerializer.Deserialize<JsonElement>(SandboxConfig.TestConfigJson(project)).GetProperty(name).GetBoolean();
        Assert.False(Flag("hasRepair"));
        Assert.False(Flag("duplicateRepair"));
        var repair = project.Install.Main[0].Clone();
        project.Repair.Main.Add(repair);
        Assert.True(Flag("citrixWorkspace"));
        Assert.True(Flag("duplicateRepair"));
        Assert.False(Flag("hasRepair"));
        Assert.Same(repair, Assert.Single(project.Repair.Main));

        repair.Set("ArgumentList", "/repair");
        Assert.True(Flag("hasRepair"));
        repair.Set("ArgumentList", "/silent");
        project.Repair.Post.Add(new Step("script"));
        Assert.True(Flag("hasRepair"));
        project.Repair.Post.Clear();
        project.Install.Main[0].Set("FilePath", "Other.exe");
        Assert.False(Flag("citrixWorkspace"));
        Assert.True(Flag("hasRepair"));
        Assert.True(JsonSerializer.Deserialize<JsonElement>(SandboxConfig.TestConfigJson(
            ProjectFactory.CreateFromInstaller(TestPaths.Msi))).GetProperty("hasRepair").GetBoolean());
    }

    public sealed class FakeProcess(int code)
    {
        public int ExitCode => code;
        public bool WaitForExit(int milliseconds) => true;
    }

    [Theory]
    [InlineData("Reinstall", 40032, true, true, true)]
    [InlineData("Reinstall", 40032, true, false, false)]
    [InlineData("Reinstall", 40032, true, null, false)]
    [InlineData("Reinstall", 40032, false, true, false)]
    [InlineData("Reinstall", 40034, true, true, false)]
    [InlineData("Install", 40032, true, true, false)]
    [InlineData("Repair", 40032, true, true, false)]
    [InlineData("Uninstall", 40032, true, false, false)]
    [InlineData("Reinstall", 40032, true, true, false, true)]
    [InlineData("Reinstall", 0, false, true, true)]
    public void AlreadyCurrentRequiresADetectedWorkspaceReinstall(string run, int code, bool workspace, bool? detected, bool passed, bool explicitFailure = false)
    {
        var project = Workspace();
        if (!workspace)
        {
            project.Files[0].Analysis!.Framework = InstallerFramework.Nsis;
        }

        if (explicitFailure)
        {
            project.Intune.ReturnCodes.Add(new ReturnCodeEntry { Code = code, Type = "failed" });
        }

        var config = JsonSerializer.Deserialize<JsonElement>(SandboxConfig.TestConfigJson(project));
        using var ps = PowerShell.Create(InitialSessionState.CreateDefault2());
        var ast = Parser.ParseInput(SandboxConfig.RunnerScript, out _, out var errors);
        Assert.Empty(errors);
        var functions = ast.EndBlock.Statements.OfType<FunctionDefinitionAst>().Select(f => f.Extent.Text);
        ps.Runspace.SessionStateProxy.SetVariable("fakeProcess", new FakeProcess(code));
        ps.Runspace.SessionStateProxy.SetVariable("detected", detected);
        ps.Runspace.SessionStateProxy.SetVariable("codes", project.Intune.ReturnCodes);
        ps.AddScript(string.Join("\n", functions) + "\n" + $$"""
            $ErrorActionPreference = 'Stop'
            $config = @{ citrixWorkspace = ${{config.GetProperty("citrixWorkspace").GetBoolean()}}; returnCodes = $codes; maxRuntimeMinutes = 60 }
            $report = @{ runs = [System.Collections.ArrayList]::new(); checks = [System.Collections.ArrayList]::new() }
            function Start-Process { $fakeProcess }
            function Get-Date { [datetime]::Now }
            function Write-Host {}
            function Save-Report {}
            function Update-Heartbeat {}
            function Save-InstallerLogs {}
            function Test-ToolkitLog {}
            $script:calls = 0
            function Test-PackwrightDetection {
                $script:calls++
                if ($null -eq $detected) { throw 'Detection failed' }
                [pscustomobject]@{ detected = $detected; rules = @() }
            }
            $null = Invoke-Deployment -DeploymentType '{{(run == "Reinstall" ? "Install" : run)}}' -DeployMode Silent -Run '{{run}}'
            $report.runs[0].result
            $report.runs[0].exitCode
            $report.checks[0].status
            $report.checks[0].detail
            $report.checks[-1].status
            $script:calls
            """);
        var output = ps.Invoke<string>();
        Assert.Empty(ps.Streams.Error);
        Assert.Equal(passed ? "success" : "failed", output[0]);
        Assert.Equal(code.ToString(), output[1]);
        Assert.Equal(passed ? "passed" : "failed", output[2]);
        Assert.Equal(passed && code == 40032, output[3].Contains("already up to date"));
        Assert.Equal((detected == true) == (run != "Uninstall") ? "passed" : "failed", output[4]);
        Assert.Equal("1", output[5]);
    }
}
