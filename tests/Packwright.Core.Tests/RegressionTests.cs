using System.Management.Automation.Language;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;
using Packwright.Core.Workflow;

namespace Packwright.Core.Tests;

/// <summary>Checks for bugs found in the December 2026 bug hunt, so they stay fixed.</summary>
public class RegressionTests
{
    [Fact]
    public void EveryWelcomeDialogChoiceMakesAValidToolkitCall()
    {
        var failures = new List<string>();
        for (var mask = 0; mask < 1 << 16; mask++)
        {
            bool B(int i) => (mask & (1 << i)) != 0;
            var project = new PackageProject();
            if (B(0))
            {
                project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "winword" });
            }

            var o = project.Experience.InstallWelcome;
            o.Mode = WelcomeMode.Always;
            o.Silent = B(1);
            o.AllowDefer = B(2);
            o.AllowDeferOnlyWhenAppsOpen = B(3);
            o.DeferTimes = B(4) ? 3 : null;
            o.DeferDeadline = B(4) ? new DateTime(2027, 1, 31) : null;
            o.DeferRunIntervalMinutes = B(5) ? 5 : null;
            o.DeferDays = B(5) ? 2 : null;
            o.ForceCountdown = B(6) ? 60 : null;
            o.CloseProcessesCountdown = B(7) ? 60 : null;
            o.ForceCloseProcessesCountdown = B(8) ? 60 : null;
            o.PromptToSave = B(9);
            o.HideCloseButton = B(10);
            o.PersistPrompt = B(11);
            o.BlockExecution = B(12);
            o.CheckDiskSpace = B(13);
            o.RequiredDiskSpaceMB = B(14) ? 100 : null;
            o.MinimizeWindows = B(15);

            var names = ScriptGenerator.WelcomeParameters(project, DeploymentType.Install).Select(p => p.Name).ToList();
            var check = PsadtCommandCatalog.Default.Check("Show-ADTInstallationWelcome", names);
            if (!check.IsValid && failures.Count < 10)
            {
                failures.Add($"{string.Join(", ", names)}: {check.Message}");
            }
        }

        Assert.Empty(failures);
    }

    [Fact]
    public void WelcomeDialogHasOneCountdown()
    {
        var project = new PackageProject();
        project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "winword" });
        var o = project.Experience.InstallWelcome;
        o.Silent = false;
        o.AllowDefer = true;
        o.ForceCountdown = 600;
        o.CloseProcessesCountdown = 300;

        var names = ScriptGenerator.WelcomeParameters(project, DeploymentType.Install).Select(p => p.Name).ToList();

        Assert.Contains("CloseProcessesCountdown", names);
        Assert.DoesNotContain("ForceCountdown", names);
    }

    [Fact]
    public void DeferralSettingsNeedTheDeferButton()
    {
        var project = new PackageProject();
        var o = project.Experience.InstallWelcome;
        o.Silent = false;
        o.AllowDefer = false;
        o.AllowDeferOnlyWhenAppsOpen = true;
        o.DeferTimes = 3;

        var names = ScriptGenerator.WelcomeParameters(project, DeploymentType.Install).Select(p => p.Name).ToList();

        Assert.DoesNotContain("DeferTimes", names);
        Assert.DoesNotContain("AllowDeferCloseProcesses", names);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void RestartPromptAlwaysMakesValidToolkitCalls(bool noCountdown, bool silentRestart, bool silentCountdown)
    {
        foreach (var countdown in new int?[] { null, 600 })
        {
            var r = new RestartPromptOptions
            {
                Enabled = true,
                NoCountdown = noCountdown,
                CountdownSeconds = countdown,
                CountdownNoHideSeconds = countdown is null ? null : 60,
                SilentRestart = silentRestart,
                SilentCountdownSeconds = silentCountdown ? 30 : null,
            };

            var script = string.Join("\n", ScriptGenerator.RestartPromptLines(r, "4.1.8"));

            Assert.Empty(ScriptAnalyzer.Analyze(script));
            if (silentRestart && (noCountdown || countdown is not null))
            {
                Assert.Contains("$adtSession.IsSilent()", script);
            }
        }
    }

    [Fact]
    public void MessagesKeepDollarSignsAndBackticks()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Experience.CompletionPrompt.Enabled = true;
        project.Experience.CompletionPrompt.Message = "The upgrade costs $5 per seat.\nType `help` for \"more\".";

        var script = ScriptGenerator.Generate(project);

        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        Assert.Equal("The upgrade costs $5 per seat.\nType `help` for \"more\".", MessageArgument(script, "Show-ADTInstallationPrompt"));
    }

    [Fact]
    public void MessagesWithVariablesStillExpandThem()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Experience.CompletionPrompt.Enabled = true;
        project.Experience.CompletionPrompt.Message = "Done, $($adtSession.AppName) is ready.\nSign in to start.";

        var script = ScriptGenerator.Generate(project);
        var argument = FindMessageArgument(script, "Show-ADTInstallationPrompt");

        var expandable = Assert.IsType<ExpandableStringExpressionAst>(argument);
        Assert.NotEmpty(expandable.NestedExpressions);
    }

    [Fact]
    public void ProjectNotesStayOutOfTheScript()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Notes = "Ask the licensing team before renewing ZX81.";

        var script = ScriptGenerator.Generate(project);

        Assert.DoesNotContain("ZX81", script);
    }

    [Fact]
    public void SkippedStepLabelsKeepQuotesAndBackticks()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var step = StepCatalog.Create("log", new Dictionary<string, string> { ["Message"] = "Don't `stop` on “errors”, $5" });
        step.ContinueOnError = true;
        project.Install.Post.Add(step);

        var script = ScriptGenerator.Generate(project);

        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        Assert.Empty(ScriptAnalyzer.Analyze(script));
    }

    [Fact]
    public void WelcomeCustomMessageIsALiteralInStringsFile()
    {
        var ux = new UserExperience { WelcomeCustomMessage = "Save your work.\nIt costs $(nothing) to `wait`." };
        var original = File.ReadAllText(Path.Combine(TestPaths.ToolkitTemplate, "Strings", "strings.psd1"));

        var patched = Psd1Patcher.Apply(original, Psd1Patcher.StringsPatches(ux), out var notFound);

        Assert.Empty(notFound);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(patched));
        var message = Psd1Reader.GetString(Psd1Reader.Read(patched), "CloseAppsPrompt.CustomMessage");
        Assert.Equal("Save your work.\nIt costs $(nothing) to `wait`.", message?.Replace("\r\n", "\n"));
    }

    [Fact]
    public void SaveAsToAnotherFolderKeepsFiles()
    {
        var first = TestPaths.NewTempDirectory();
        var installer = Path.Combine(first, "Files", "ContosoAgent-2.4.1-x64.msi");
        Directory.CreateDirectory(Path.GetDirectoryName(installer)!);
        File.Copy(TestPaths.Msi, installer);
        var project = ProjectFactory.CreateFromInstaller(installer);
        ProjectSerializer.Save(project, Path.Combine(first, "Contoso Agent.pwproj"));
        Assert.False(Path.IsPathRooted(project.Files[0].SourcePath));

        var second = Path.Combine(TestPaths.NewTempDirectory(), "Copies", "Contoso");
        ProjectSerializer.Save(project, Path.Combine(second, "Contoso Agent.pwproj"));

        Assert.Equal(Path.GetFullPath(installer), project.ResolvePath(project.Files[0].SourcePath));
        var loaded = ProjectSerializer.Load(Path.Combine(second, "Contoso Agent.pwproj"));
        Assert.True(File.Exists(loaded.ResolvePath(loaded.Files[0].SourcePath)));
    }

    [Theory]
    [InlineData(RegistryDetectionType.String, ComparisonOperator.GreaterThanOrEqual, "1.0", "equals")]
    [InlineData(RegistryDetectionType.String, ComparisonOperator.Equal, "", "value to compare")]
    [InlineData(RegistryDetectionType.Integer, ComparisonOperator.Equal, "one", "whole number")]
    [InlineData(RegistryDetectionType.Version, ComparisonOperator.GreaterThanOrEqual, "2.x", "look like 1.2.3")]
    public void RegistryRulesIntuneRejectsAreFlagged(RegistryDetectionType type, ComparisonOperator op, string value, string expected)
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Detection.Rules.Clear();
        project.Detection.Rules.Add(new DetectionRule
        {
            Kind = DetectionKind.Registry,
            Path = "HKLM:\\SOFTWARE\\Contoso\\Agent",
            Item = "Version",
            RegistryType = type,
            Operator = op,
            Value = value,
        });

        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: false);

        Assert.Contains(issues, i => i.Severity == IssueSeverity.Error && i.Area == IssueArea.Detection && i.Message.Contains(expected));
    }

    [Theory]
    [InlineData(FileDetectionType.Size, "1.5")]
    [InlineData(FileDetectionType.DateModified, "next tuesday")]
    public void FileRulesIntuneRejectsAreFlagged(FileDetectionType type, string value)
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Detection.Rules.Clear();
        project.Detection.Rules.Add(new DetectionRule
        {
            Kind = DetectionKind.File,
            Path = "%ProgramFiles%\\Contoso Agent",
            Item = "agent.exe",
            FileType = type,
            Operator = ComparisonOperator.GreaterThanOrEqual,
            Value = value,
        });

        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: false);

        Assert.Contains(issues, i => i.Severity == IssueSeverity.Error && i.Area == IssueArea.Detection);
    }

    [Fact]
    public void RegistryStringRulesFallBackToEquals()
    {
        var rule = new DetectionRule { Kind = DetectionKind.Registry, Operator = ComparisonOperator.GreaterThanOrEqual };
        rule.RegistryType = RegistryDetectionType.String;

        DetectionRules.FitOperator(rule);

        Assert.Equal(ComparisonOperator.Equal, rule.Operator);
    }

    [Fact]
    public void ChangedStandardReturnCodesPassButReturnCodeZeroMustStayASuccess()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Intune.ReturnCodes.First(c => c.Code == 3010).Type = "success";
        Assert.DoesNotContain(ProjectValidator.Validate(project, checkFilesOnDisk: false), i => i.Area == IssueArea.Intune && i.Message.Contains("Return code"));

        project.Intune.ReturnCodes.First(c => c.Code == 0).Type = "failed";

        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: false);
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Warning && i.Message.StartsWith("Return code 0 isn't listed as success", StringComparison.Ordinal));
    }

    [Fact]
    public void DetectionTestFindsKeysWrittenTheShortWay()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Detection.Rules.Clear();
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.Msi, ProductCode = "6f1d2b3a-4c5d-4e6f-8a9b-0c1d2e3f4a5b" });
        project.Detection.Rules.Add(new DetectionRule
        {
            Kind = DetectionKind.Registry,
            Path = "HKLM:\\SOFTWARE\\Contoso\\Agent",
            Item = "Version",
            RegistryType = RegistryDetectionType.Version,
            Operator = ComparisonOperator.GreaterThanOrEqual,
            Value = "2.4",
        });
        project.Detection.Rules.Add(new DetectionRule
        {
            Kind = DetectionKind.File,
            Path = "%ProgramFiles%\\Contoso Agent",
            Item = "agent.exe",
            FileType = FileDetectionType.Version,
            Operator = ComparisonOperator.GreaterThanOrEqual,
            Value = "2.4.1",
        });

        var script = DetectionTestGenerator.Script(project);

        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        Assert.Contains("$code = '{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}'", script);
        Assert.Contains("Get-PwRegistryKey -Path 'HKEY_LOCAL_MACHINE\\SOFTWARE\\Contoso\\Agent'", script);
        Assert.Contains("FileMajorPart", script);
        Assert.Contains("couldn't be checked", script);
    }

    [Fact]
    public void DetectionTestSurvivesScriptErrorsInWindowsPowerShell()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        Assert.Contains(project.Detection.Rules, r => r.IsScriptBased);

        var script = DetectionTestGenerator.Script(project);

        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        var call = script.IndexOf("RedirectStandardError = $true", StringComparison.Ordinal);
        var guard = script.IndexOf("$ErrorActionPreference = 'Continue'", StringComparison.Ordinal);
        Assert.True(guard >= 0 && guard < call);
        Assert.Contains("Intune treats stderr output as not detected", script);
    }

    [Fact]
    public void SandboxTestAlwaysFinishesItsReport()
    {
        var runner = SandboxConfig.RunnerScript;

        Assert.Empty(ScriptAnalyzer.SyntaxErrors(runner));
        Assert.Contains("heartbeat", runner);
        Assert.Contains("'test-error'", runner);
        Assert.Contains("Get-Service -ErrorAction SilentlyContinue", runner);
        Assert.DoesNotContain("WaitForExit($limitMinutes * 60000)", runner);

        // The report is marked finished after the catch, outside the try block.
        var ast = Parser.ParseInput(runner, out _, out _);
        var guarded = ast.FindAll(a => a is TryStatementAst, false).Cast<TryStatementAst>()
            .Single(t => t.Body.Extent.Text.Contains("Invoke-Deployment -DeploymentType 'Install'", StringComparison.Ordinal));
        Assert.True(runner.IndexOf("$report.finished = ", StringComparison.Ordinal) > guarded.Extent.EndOffset);
    }

    [Fact]
    public void UnfinishedTestsThatStopSavingCountAsStopped()
    {
        var now = DateTime.UtcNow;
        var report = new TestReport { WrittenUtc = now.AddMinutes(-20) };
        Assert.True(report.StoppedEarlyAt(now));

        report.Heartbeat = new DateTimeOffset(now.AddMinutes(-1));
        Assert.False(report.StoppedEarlyAt(now));

        report.Heartbeat = null;
        report.Finished = DateTimeOffset.UtcNow;
        Assert.False(report.StoppedEarlyAt(now));
    }

    [Fact]
    public void ReportsRememberWhenTheyWereWritten()
    {
        var folder = TestPaths.NewTempDirectory();
        var file = Path.Combine(folder, "results.json");
        File.WriteAllText(file, """{ "scenario": "Install", "heartbeat": "2026-12-13T10:00:00+00:00", "checks": [] }""");

        var report = TestReport.Read(file);

        Assert.NotNull(report);
        Assert.NotEqual(default, report!.WrittenUtc);
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero), report.Heartbeat);
    }

    [Fact]
    public void SavingOrReadingTheInstallerAgainKeepsTheBuildCurrent()
    {
        var folder = TestPaths.NewTempDirectory();
        var installer = Path.Combine(folder, "ContosoAgent-2.4.1-x64.msi");
        File.Copy(TestPaths.Msi, installer);
        var project = ProjectFactory.CreateFromInstaller(installer);
        project.Toolkit.Version = "4.1.8";
        var fingerprint = ProjectFingerprint.Compute(project);
        project.Status.LastBuilt = DateTimeOffset.Now;
        project.Status.LastBuildFingerprint = fingerprint;

        ProjectSerializer.Save(project, Path.Combine(folder, "Contoso Agent.pwproj"));
        project.Files[0].Analysis!.Manufacturer = "Contoso Ltd (read again)";

        Assert.Equal(fingerprint, ProjectFingerprint.Compute(project));
        Assert.Equal(WorkflowStage.Built, Evaluate(project).Stage);
    }

    [Fact]
    public void PackagesBuiltWithTheOldFingerprintStillCountAsBuilt()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Toolkit.Version = "4.1.8";
        var legacy = ProjectFingerprint.ComputeLegacy(project);
        project.Status.LastBuilt = DateTimeOffset.Now;
        project.Status.LastBuildFingerprint = legacy;
        project.Status.LastTest = new TestSummary { Scenario = "Lifecycle", Finished = DateTimeOffset.Now, Passed = 10, Fingerprint = legacy };

        Assert.Equal(WorkflowStage.Tested, Evaluate(project).Stage);

        project.App.Version = "9.9";
        Assert.Equal(WorkflowStage.ReadyToBuild, Evaluate(project).Stage);
    }

    private static WorkflowState Evaluate(PackageProject project) =>
        PackageWorkflow.Evaluate(project, ProjectValidator.Validate(project, checkFilesOnDisk: true, checkGeneratedScript: false));

    private static ExpressionAst? FindMessageArgument(string script, string command)
    {
        var ast = Parser.ParseInput(script, out _, out _);
        var call = ast.FindAll(a => a is CommandAst c && string.Equals(c.GetCommandName(), command, StringComparison.OrdinalIgnoreCase), true)
            .Cast<CommandAst>()
            .First();
        var elements = call.CommandElements;
        for (var i = 0; i < elements.Count - 1; i++)
        {
            if (elements[i] is CommandParameterAst { ParameterName: "Message" })
            {
                return elements[i + 1] as ExpressionAst;
            }
        }

        return null;
    }

    private static string? MessageArgument(string script, string command) => FindMessageArgument(script, command) switch
    {
        StringConstantExpressionAst s => s.Value,
        ExpandableStringExpressionAst { NestedExpressions.Count: 0 } x => x.Value,
        _ => null,
    };
}
