using System.Management.Automation;
using System.Management.Automation.Runspaces;
using Packwright.Core.Catalog;
using Packwright.Core.Editing;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

/// <summary>
/// The toolkit keeps the exit code of a process that failed for the whole deployment, whatever succeeds after it. Intune
/// then calls the install failed. A step that's allowed to fail, or that worked on another try, mustn't do that.
/// </summary>
public class ExitCodeTests
{
    private static Step Exe(string name, bool carryOn = false, int retries = 0)
    {
        var step = StepCatalog.Create("exe", new Dictionary<string, string> { ["FilePath"] = name });
        step.ContinueOnError = carryOn;
        step.RetryCount = retries;
        step.RetryDelaySeconds = 0;
        return step;
    }

    /// <summary>Runs steps against a session that behaves like the toolkit's. Every process ends with the next code.</summary>
    private static (int ExitCode, string? Error, List<string> Log) Run(IEnumerable<Step> steps, params int[] codes)
    {
        using var ps = PowerShell.Create(InitialSessionState.CreateDefault2());
        ps.Runspace.SessionStateProxy.SetVariable("codes", new Queue<int>(codes));
        ps.Runspace.SessionStateProxy.SetVariable("log", new List<string>());
        ps.AddScript("""
            Set-StrictMode -Version 1
            $ErrorActionPreference = 'Stop'
            $adtSession = [pscustomobject]@{ Code = 0; AppRebootExitCodes = 1641, 3010 }
            $adtSession | Add-Member -MemberType ScriptMethod -Name GetExitCode -Value { $this.Code }
            $adtSession | Add-Member -MemberType ScriptMethod -Name SetExitCode -Value { param([int]$Code) $this.Code = $Code }
            function Write-ADTLogEntry($Message, $Severity) { $log.Add($Message) }
            function Start-ADTProcess($FilePath) {
                $code = $codes.Dequeue()
                if ($code -eq 3010) { $adtSession.SetExitCode(3010); return }
                if ($code) { $adtSession.SetExitCode($code); throw "Execution failed with exit code [$code]." }
            }
            """ + "\n$failure = $null\ntry\n{\n" + string.Join("\n", steps.SelectMany(s => StepEmitter.Emit(s))) + """

            }
            catch { $failure = "$_" }
            $adtSession.GetExitCode()
            $failure
            """);
        var output = ps.Invoke();
        Assert.Empty(ps.Streams.Error);
        return ((int)output[0].BaseObject, output[1]?.ToString(), (List<string>)ps.Runspace.SessionStateProxy.GetVariable("log"));
    }

    [Fact]
    public void AStepThatMayFailDoesNotMakeTheWholeInstallFail()
    {
        var (code, error, log) = Run([Exe("prepare.exe", carryOn: true), Exe("setup.exe"), Exe("tidy.exe", carryOn: true)], 5, 0, 7);

        Assert.Equal((0, null), (code, error));
        Assert.Equal(2, log.Count(l => l.Contains("failed and was skipped")));
    }

    [Fact]
    public void AStepThatWorksOnAnotherTryCountsAsWorking()
    {
        Assert.Equal((0, null), Run([Exe("setup.exe", retries: 2)], 1618, 1603, 0) is var (code, error, _) ? (code, error) : default);
        Assert.Equal((0, null), Run([Exe("setup.exe", carryOn: true, retries: 1)], 1618, 1603) is var (last, skipped, _) ? (last, skipped) : default);
    }

    [Fact]
    public void AStepThatHasToWorkStillFailsWithItsOwnExitCode()
    {
        var (code, error, _) = Run([Exe("setup.exe", retries: 1), Exe("never.exe")], 1618, 1603);

        Assert.Equal(1603, code);
        Assert.Contains("[1603]", error);
    }

    [Fact]
    public void ARestartIsKeptWhenAStepFails()
    {
        Assert.Equal(3010, Run([Exe("driver.exe"), Exe("tidy.exe", carryOn: true)], 3010, 5).ExitCode);

        // Also one that the step itself asked for before it failed.
        var script = StepCatalog.Create("custom", new Dictionary<string, string> { ["Script"] = "$adtSession.SetExitCode(3010)\nthrow 'x'" });
        script.ContinueOnError = true;
        Assert.Equal((3010, null), Run([script]) is var (code, error, _) ? (code, error) : default);
        script.RetryCount = 1;
        Assert.Equal(3010, Run([script]).ExitCode);
    }

    [Theory]
    [InlineData("if (Test-Path 'C:\\x') { return }", "return skips every step after this one")]
    [InlineData("Write-ADTLogEntry -Message 'x'\nexit 5", "exit ends PowerShell on the spot")]
    [InlineData("function Get-Contoso { return 5 }\n1..3 | ForEach-Object { return $_ }\nInvoke-Command -ScriptBlock { exit 3 }\n$text = 'exit'", null)]
    public void LeavingAStepEarlyIsAWarningAsItLeavesTheWholeDeployment(string script, string? message)
    {
        var project = ProjectFactory.CreateEmpty();
        project.App.Name = "Agent";
        project.Install.Pre.Add(StepCatalog.Create("custom", new Dictionary<string, string> { ["Script"] = script }));

        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: false).Where(i => i.IsInScript).ToList();

        if (message is null)
        {
            Assert.Empty(issues);
        }
        else
        {
            var issue = Assert.Single(issues);
            Assert.Equal(IssueSeverity.Warning, issue.Severity);
            Assert.Contains(message, issue.Message);
            Assert.True(ScriptCommands.Load(null, [], null, null).IsWarning(Assert.Single(ScriptAnalyzer.AnalyzeStep(script))));
        }
    }

    [Fact]
    public void OnlyStepsThatRunSomethingKeepTheExitCode()
    {
        var folder = StepCatalog.Create("remove-folder", new Dictionary<string, string> { ["LiteralPath"] = @"C:\ProgramData\Contoso" });
        folder.ContinueOnError = true;
        Assert.DoesNotContain(StepEmitter.Emit(folder), l => l.Contains("ExitCode"));

        // A script can run anything.
        var script = StepCatalog.Create("custom", new Dictionary<string, string> { ["Script"] = "Invoke-Contoso" });
        script.ContinueOnError = true;
        Assert.Contains("    " + StepEmitter.SaveExitCode, StepEmitter.Emit(script));
        Assert.Contains("    " + StepEmitter.RestoreExitCode, StepEmitter.Emit(script));
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 3)]
    [InlineData(true, 3)]
    public void StepsThatMayFailOrAreTriedAgainImportAsTheyWere(bool carryOn, int retries)
    {
        var project = ProjectFactory.CreateEmpty();
        project.App.Name = "Agent";
        project.Install.Main.Add(Exe("setup.exe", carryOn, retries));
        var script = ScriptGenerator.Generate(project);
        Assert.Contains(StepEmitter.SaveExitCode, script);

        // Packages built before this don't have the lines yet.
        // One version put the code back without looking for a restart.
        foreach (var text in new[] { script, string.Join("\n", script.Split('\n').Where(l => !l.Contains("exitCodeBefore"))), script.Replace(StepEmitter.RestoreExitCode, "$adtSession.SetExitCode($exitCodeBefore)") })
        {
            Assert.Empty(ScriptAnalyzer.Analyze(text));
            var step = Assert.Single(ScriptImporter.ImportText(text).Project.Install.Main);
            Assert.Equal(("exe", "setup.exe", carryOn, retries), (step.Type, step.Get("FilePath"), step.ContinueOnError, step.RetryCount));
        }
    }
}
