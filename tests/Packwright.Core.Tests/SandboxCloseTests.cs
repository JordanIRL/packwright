using System.Management.Automation;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;
using Packwright.Core.Packaging;

namespace Packwright.Core.Tests;

/// <summary>A finished test closes Windows Sandbox by itself, without losing its results.</summary>
public class SandboxCloseTests
{
    /// <summary>Runs the end of a test with stand-ins, so nothing on this PC shuts down.</summary>
    private static List<string> Close(bool saved = true, bool inSandbox = true, string scenario = "Lifecycle", int promptChecks = 0)
    {
        using var ps = PowerShell.Create(InitialSessionState.CreateDefault2());
        ps.AddScript(Functions("Close-Sandbox") + "\n" + $$"""
            $ErrorActionPreference = 'Stop'
            $script:events = [System.Collections.Generic.List[System.String]]::new()
            $script:prompts = {{promptChecks}}
            $report = @{ scenario = '{{scenario}}' }
            function Test-InSandbox { ${{inSandbox}} }
            function shutdown.exe { $script:events.Add("shutdown $args") }
            function Start-Sleep { param($Seconds) $script:events.Add("wait $Seconds") }
            function Write-Host { param($Object, $ForegroundColor) $script:events.Add($Object) }
            function Get-Process { param($Name, $ErrorAction) if ($script:prompts -gt 0) { $script:prompts--; $Name } }
            if ((Get-Command shutdown.exe).CommandType -ne 'Function') { throw 'This would shut down the PC.' }
            Close-Sandbox -Saved ${{saved}}
            $script:events
            """);
        var output = ps.Invoke<string>().ToList();
        Assert.Empty(ps.Streams.Error);
        return output;
    }

    private static string Functions(params string[] names)
    {
        var ast = Parser.ParseInput(SandboxConfig.RunnerScript, out _, out var errors);
        Assert.Empty(errors);
        var found = ast.EndBlock.Statements.OfType<FunctionDefinitionAst>().Where(f => names.Contains(f.Name)).Select(f => f.Extent.Text).ToList();
        Assert.Equal(names.Length, found.Count);
        return string.Join("\n", found);
    }

    [Theory]
    [InlineData("Lifecycle")]
    [InlineData("Upgrade")]
    [InlineData("Interactive")]
    public void AFinishedTestClosesWindowsSandbox(string scenario) =>
        Assert.Equal(["Windows Sandbox closes in 10 seconds.", "wait 10", "shutdown /s /f /t 0"], Close(scenario: scenario));

    [Fact]
    public void EveryTestClosesWindowsSandboxAsItsLastStep()
    {
        foreach (var script in new[] { SandboxConfig.RunnerScript, UpgradeRunner.Script })
        {
            var statements = Parser.ParseInput(script, out _, out var errors).EndBlock.Statements;
            Assert.Empty(errors);
            Assert.Equal("Close-Sandbox -Saved $saved", statements[^1].Extent.Text);
        }
    }

    [Fact]
    public void WindowsSandboxStaysOpenWhenTheResultsCouldNotBeSaved()
    {
        var events = Close(saved: false);
        Assert.Contains("stays open", Assert.Single(events));
    }

    [Fact]
    public void RunningTheScriptOutsideWindowsSandboxNeverShutsDownThePc()
    {
        Assert.Empty(Close(inSandbox: false));
        Assert.Contains("$env:USERNAME -eq 'WDAGUtilityAccount'", Functions("Test-InSandbox"));
    }

    [Fact]
    public void TheRestartPromptIsLeftOpenUntilItIsAnswered()
    {
        Assert.Equal(["Windows Sandbox closes after you answer the restart prompt.", "wait 1", "wait 1", "Windows Sandbox closes in 10 seconds.", "wait 10", "shutdown /s /f /t 0"],
            Close(scenario: "Interactive", promptChecks: 3));

        // Nobody answers prompts in the other tests.
        Assert.DoesNotContain("wait 1", Close(promptChecks: 3));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(2, true)]
    [InlineData(99, false)]
    public void TheFinishedReportIsSavedAgainWhileSomethingIsReadingIt(int failures, bool saved)
    {
        using var temp = TestPaths.Temp();
        using var ps = PowerShell.Create(InitialSessionState.CreateDefault2());
        ps.Runspace.SessionStateProxy.SetVariable("resultsDir", temp.Path);
        ps.AddScript(Functions("Save-FinishedReport") + "\n" + $$"""
            $script:failures = {{failures}}
            $target = Join-Path -Path $resultsDir -ChildPath 'results.json'
            Set-Content -LiteralPath $target -Value '{ "finished": null }'
            function Start-Sleep { param($Seconds) }
            function Save-Report { if ($script:failures-- -le 0) { Set-Content -LiteralPath $target -Value '{ "finished": "2026-12-27T21:55:45Z" }' } }
            Save-FinishedReport
            """);
        Assert.Equal(saved, Assert.Single(ps.Invoke<bool>()));
        Assert.Empty(ps.Streams.Error);
    }
}