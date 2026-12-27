using System.Text.RegularExpressions;
using Packwright.Core.Analysis;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Validation;
using Packwright.Core.Workflow;

namespace Packwright.Core.Tests;

public class SwitchDiscoveryTests
{
    [Fact]
    public void NsisInstallerExplainsHowItWasRecognised()
    {
        var analysis = InstallerAnalyzer.Analyze(TestPaths.NsisExe);

        Assert.Equal(InstallerFramework.Nsis, analysis.Framework);
        Assert.Contains(analysis.Evidence, e => e.Contains("NullsoftInst", StringComparison.Ordinal) || e.Contains("Nullsoft", StringComparison.Ordinal));
        var first = Assert.Single(analysis.SwitchCandidates);
        Assert.Equal("/S", first.Install);
        Assert.Equal(SwitchSource.Framework, first.Source);
        Assert.False(analysis.ContainsMsi);
    }

    [Fact]
    public void MsiNeedsNoSwitches()
    {
        var analysis = InstallerAnalyzer.Analyze(TestPaths.Msi);

        Assert.True(analysis.IsAlwaysSilent);
        Assert.NotEmpty(analysis.Evidence);
    }

    [Fact]
    public void KnownInstallerListLoadsAndEveryPatternCompiles()
    {
        Assert.True(KnownInstallers.All.Count >= 30);
        foreach (var entry in KnownInstallers.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.App));
            Assert.False(string.IsNullOrWhiteSpace(entry.Install), entry.App);
            Assert.True(entry.Product is not null || entry.File is not null, entry.App);
            foreach (var pattern in new[] { entry.Product, entry.File, entry.Company }.OfType<string>())
            {
                _ = new Regex(pattern);
            }
        }
    }

    [Theory]
    [InlineData("Notepad++", "", "npp.8.7.Installer.x64.exe", "Notepad++", "/S")]
    [InlineData("Google Chrome", "Google LLC", "ChromeSetup.exe", "Google Chrome", "/silent /install")]
    [InlineData("", "Microsoft Corporation", "teamsbootstrapper.exe", "Microsoft Teams", "-p")]
    [InlineData("Microsoft Visual C++ 2015-2022 Redistributable (x64) - 14.40.33810", "Microsoft Corporation", "VC_redist.x64.exe", "Microsoft Visual C++ Redistributable", "/install /quiet /norestart")]
    public void KnownAppsGetTheirOwnSwitches(string product, string company, string file, string app, string install)
    {
        var analysis = new InstallerAnalysis { ProductName = product, CompanyName = company, Manufacturer = company, FileName = file, Kind = InstallerKind.Exe, Framework = InstallerFramework.Generic, Confidence = Confidence.Low };
        analysis.SwitchCandidates.Add(new SwitchCandidate { Install = "/S", Source = SwitchSource.Common });

        KnownInstallers.Apply(analysis);

        Assert.Equal(app, analysis.KnownApp);
        Assert.Equal(install, analysis.SilentInstallArgs);
        Assert.Equal(Confidence.High, analysis.Confidence);
        Assert.Equal(SwitchSource.KnownApp, analysis.SwitchCandidates[0].Source);
    }

    [Fact]
    public void FirefoxNeedsMozillaAsTheCompany()
    {
        var analysis = new InstallerAnalysis { ProductName = "Firefox Focus Clone", CompanyName = "Someone Else", FileName = "setup.exe" };
        KnownInstallers.Apply(analysis);
        Assert.Equal(string.Empty, analysis.KnownApp);
    }

    [Fact]
    public void KnownMsiBasedAppsAreUninstalledAsMsi()
    {
        var analysis = new InstallerAnalysis { ProductName = "Adobe Acrobat Reader DC", FileName = "AcroRdrDC.exe", Kind = InstallerKind.Exe };
        KnownInstallers.Apply(analysis);
        var project = ProjectFactory.CreateEmpty();
        var file = new PackageFile { SourcePath = "AcroRdrDC.exe", Analysis = analysis };
        ProjectFactory.AddDefaultSteps(project, file, analysis);

        var uninstall = Assert.Single(project.Uninstall.Main);
        Assert.Equal("MSI", uninstall.Get("ApplicationType"));
        Assert.False(uninstall.Has("ArgumentList"));
    }
}

public class InstalledAppNamesTests
{
    [Theory]
    [InlineData("7-Zip 24.08 (x64)", "24.08", "7-Zip*")]
    [InlineData("Contoso Agent", "2.4.1", "Contoso Agent")]
    [InlineData("Notepad++ (64-bit x64)", "8.7", "Notepad++ (64-bit x64)")]
    [InlineData("Mozilla Firefox (x64 en-GB)", "133.0.3", "Mozilla Firefox (x64 en-GB)")]
    public void DetectionNamesDropTheVersion(string displayName, string version, string expected) =>
        Assert.Equal(expected, InstalledAppNames.DetectionName(displayName, version));

    [Theory]
    [InlineData("Microsoft Windows Desktop Runtime 10.0.9 (x64)", true)]
    [InlineData("Microsoft Visual C++ 2015-2022 Redistributable (x86) - 14.51.36231", true)]
    [InlineData("Microsoft Edge WebView2 Runtime", true)]
    [InlineData("Fabrikam Notes 5.2.0", false)]
    [InlineData("Microsoft Teams", false)]
    public void SharedRuntimesAreToldApartFromApps(string displayName, bool prerequisite) =>
        Assert.Equal(prerequisite, InstalledAppNames.IsPrerequisite(displayName));
}

public class PackageTestTests
{
    [Fact]
    public void SandboxTestFilesAreWrittenForEveryScenario()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.File, Path = "%ProgramFiles%\\Contoso\\Agent", Item = "agent.exe", FileType = FileDetectionType.Version, Value = "2.4.1", Check32BitOn64System = true });
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.Registry, Path = "HKEY_LOCAL_MACHINE\\SOFTWARE\\Contoso\\Agent", Item = "Version", RegistryType = RegistryDetectionType.Version, Value = "2.4" });
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.File, Path = "C:\\ProgramData\\Contoso", FileType = FileDetectionType.Size, Value = "1.5" });
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.Registry, Path = "HKLM\\SOFTWARE\\Contoso", Item = "Mode", RegistryType = RegistryDetectionType.String, Operator = ComparisonOperator.Equal, Value = "It's managed" });
        var sandbox = TestPaths.NewTempDirectory();

        SandboxConfig.WriteFiles(project, TestPaths.NewTempDirectory(), sandbox, sandbox, buildId: null);

        Assert.Equal([TestScenario.Lifecycle, TestScenario.Interactive], SandboxConfig.Scenarios);
        Assert.Equal(["Test-Interactive.wsb", "Test-Lifecycle.wsb"], Directory.GetFiles(sandbox, "*.wsb").Select(Path.GetFileName).Order());
        foreach (var scenario in SandboxConfig.Scenarios)
        {
            var wsb = File.ReadAllText(Path.Combine(sandbox, SandboxConfig.FileName(scenario)));
            Assert.Contains($"-Scenario {scenario}", wsb);
        }

        Assert.Empty(ScriptAnalyzer.SyntaxErrors(File.ReadAllText(Path.Combine(sandbox, "Run-Test.ps1"))));
        var detection = File.ReadAllText(Path.Combine(sandbox, "Test-Detection.ps1"));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(detection));
        Assert.Contains("Get-PwUninstallKey", detection);
        Assert.Contains("'It''s managed'", detection);
        Assert.Contains("\"maxRuntimeMinutes\": 60", File.ReadAllText(Path.Combine(sandbox, "test-config.json")));

        // The shared preparation: the slow check off, a test package first, the logs collected.
        Assert.True(File.Exists(Path.Combine(sandbox, SandboxPrep.ScriptFileName)));
        Assert.True(File.Exists(Path.Combine(sandbox, SandboxPrep.CheckMsiFileName)));
        Assert.Contains(SandboxPrep.CheckProductCode, File.ReadAllText(Path.Combine(sandbox, "test-config.json")));
        var runner = File.ReadAllText(Path.Combine(sandbox, "Run-Test.ps1"));
        Assert.Contains("[ValidateSet('Lifecycle', 'Interactive')]", runner);
        Assert.Contains("Initialize-Sandbox", runner);
        Assert.Contains("Test-SandboxInstall", runner);
        Assert.Contains("Save-InstallerLogs", runner);
        Assert.DoesNotContain("-Wait -PassThru", runner);
    }

    [Fact]
    public void APackageStoppedAtTheTimeLimitIsReadAsStopped()
    {
        var sandbox = TestPaths.NewTempDirectory();
        var folder = Path.Combine(sandbox, "Results", "20261213-190000-Install");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "results.json"),
            """
            { "scenario": "Install", "started": "2026-12-13T19:00:00+00:00", "finished": "2026-12-13T20:15:00+00:00",
              "sandbox": { "smartAppControl": "TurnedOff", "internet": "Reachable", "selfTest": { "outcome": "Passed", "installSeconds": 5, "uninstallSeconds": 3 } },
              "runs": [ { "run": "Install", "deploymentType": "Install", "deployMode": "Silent", "exitCode": null, "result": "timedOut", "seconds": 4500 } ],
              "checks": [
                { "id": "sandbox-check", "title": "Windows Sandbox can install apps", "status": "passed", "run": "Sandbox" },
                { "id": "Install-exit", "title": "Install finished", "status": "failed", "detail": "Still running after 75 minutes", "run": "Install" }
              ] }
            """);

        var report = TestReport.ReadAll(sandbox).Single();

        Assert.Null(report.Runs[0].ExitCode);
        Assert.Equal("1 failed, 0 warnings, 1 passed", report.Summary);
    }

    [Fact]
    public void ScriptDetectionIsTestedThroughItsScript()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var sandbox = TestPaths.NewTempDirectory();

        SandboxConfig.WriteFiles(project, TestPaths.NewTempDirectory(), sandbox, sandbox, buildId: null);

        Assert.True(File.Exists(Path.Combine(sandbox, DetectionTestGenerator.DetectionScriptFileName)));
        var detection = File.ReadAllText(Path.Combine(sandbox, "Test-Detection.ps1"));
        Assert.Contains(DetectionTestGenerator.DetectionScriptFileName, detection);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(detection));
    }

    [Fact]
    public void TestReportsAreReadNewestFirst()
    {
        var sandbox = TestPaths.NewTempDirectory();
        var older = Path.Combine(sandbox, "Results", "20261212-090000-Install");
        var newer = Path.Combine(sandbox, "Results", "20261213-090000-Lifecycle");
        Directory.CreateDirectory(older);
        Directory.CreateDirectory(newer);
        File.WriteAllText(Path.Combine(older, "results.json"), """{ "scenario": "Install", "finished": "2026-12-12T09:05:00+00:00", "checks": [ { "id": "a", "title": "A", "status": "passed" } ] }""");
        File.SetLastWriteTimeUtc(Path.Combine(older, "results.json"), DateTime.UtcNow.AddDays(-1));
        File.WriteAllText(Path.Combine(newer, "results.json"),
            """
            { "scenario": "Lifecycle", "appName": "Contoso Agent 2.4.1", "started": "2026-12-13T09:00:00+00:00", "finished": "2026-12-13T09:06:00+00:00",
              "runs": [ { "run": "Install", "deploymentType": "Install", "deployMode": "Silent", "exitCode": 0, "result": "success", "seconds": 41 } ],
              "checks": [
                { "id": "install-exit", "title": "Install finished", "status": "passed", "detail": "Exit code 0", "run": "Install" },
                { "id": "uninstall-leftovers", "title": "Uninstall leaves nothing behind", "status": "warning", "detail": "2 items remain", "run": "Uninstall" },
                { "id": "uninstall-detect", "title": "Intune no longer detects the app", "status": "failed", "detail": "Met", "run": "Uninstall" }
              ],
              "leftovers": [ "C:\\ProgramData\\Contoso" ] }
            """);

        var reports = TestReport.ReadAll(sandbox);

        Assert.Equal(2, reports.Count);
        var latest = reports[0];
        Assert.Equal(TestScenario.Lifecycle, latest.ScenarioValue);
        Assert.Equal("Full lifecycle", latest.Title);
        Assert.Equal(1, latest.FailedCount);
        Assert.Equal(1, latest.WarningCount);
        Assert.False(latest.Succeeded);
        Assert.Equal("1 failed, 1 warning, 1 passed", latest.Summary);
        Assert.True(reports[1].Succeeded);
    }

    [Fact]
    public void TheSharedPreparationParsesAndShipsARealCheckPackage()
    {
        var output = TestPaths.NewTempDirectory();
        SandboxPrep.WriteTo(output);

        var prep = File.ReadAllText(Path.Combine(output, SandboxPrep.ScriptFileName));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(prep));
        Assert.Contains("VerifiedAndReputablePolicyState", prep);
        Assert.Contains("CiTool.exe", prep);
        Assert.Contains("'voicewarmup'", prep);

        var msi = MsiReader.Open(Path.Combine(output, SandboxPrep.CheckMsiFileName));
        Assert.Equal(SandboxPrep.CheckProductCode, msi.Get("ProductCode"));
        Assert.Equal("Packwright Sandbox Check", msi.Get("ProductName"));
    }

    [Theory]
    [InlineData(2L, 4096)]
    [InlineData(12L, 6144)]
    [InlineData(64L, 8192)]
    public void SandboxMemoryIsHalfThisComputersBetweenFourAndEightGb(long gigabytes, int expected) =>
        Assert.Equal(expected, SandboxConfig.MemoryInMB(gigabytes * 1024 * 1024 * 1024));
}

public class WorkflowTests
{
    private static WorkflowState Evaluate(PackageProject project) =>
        PackageWorkflow.Evaluate(project, ProjectValidator.Validate(project, checkFilesOnDisk: true, checkGeneratedScript: false));

    [Fact]
    public void StatusDoesNotChangeTheFingerprint()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var before = ProjectFingerprint.Compute(project);

        project.Status.LastBuilt = DateTimeOffset.Now;
        project.Status.LastTest = new TestSummary { Passed = 3 };

        Assert.Equal(before, ProjectFingerprint.Compute(project));
        project.App.Version = "9.9";
        Assert.NotEqual(before, ProjectFingerprint.Compute(project));
    }

    [Fact]
    public void PackagesMoveThroughTheStages()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Toolkit.Version = "4.1.8";
        var state = Evaluate(project);
        Assert.Equal(0, state.ErrorCount);
        Assert.Equal(WorkflowStage.ReadyToBuild, state.Stage);
        Assert.Equal("build", state.Next!.Key);

        var fingerprint = ProjectFingerprint.Compute(project);
        project.Status.LastBuilt = DateTimeOffset.Now;
        project.Status.LastBuildFingerprint = fingerprint;
        state = Evaluate(project);
        Assert.Equal(WorkflowStage.Built, state.Stage);
        Assert.Equal("test", state.Next!.Key);

        project.Status.LastTest = new TestSummary { Scenario = "Lifecycle", Finished = DateTimeOffset.Now, Passed = 12, Warnings = 1, Fingerprint = fingerprint };
        state = Evaluate(project);
        Assert.Equal(WorkflowStage.Tested, state.Stage);
        Assert.DoesNotContain(state.Steps, step => step.Key == "publish");
        Assert.Null(state.Next);

        project.App.Revision = "02";
        state = Evaluate(project);
        Assert.Equal(WorkflowStage.ReadyToBuild, state.Stage);
        Assert.True(state.ChangedSinceBuild);
    }

    [Fact]
    public void MissingFileTakesPriorityOverSwitchAdviceAndKeepsTheFileTarget()
    {
        var project = ProjectFactory.CreateEmpty();
        project.App.Name = "Sample app";
        var installer = new PackageFile
        {
            SourcePath = Path.Combine(TestPaths.NewTempDirectory(), "setup.exe"),
            Analysis = new InstallerAnalysis { Kind = InstallerKind.Exe, Confidence = Confidence.Low },
        };
        project.Files.Add(installer);

        var state = Evaluate(project);

        Assert.Equal("files", state.Next!.Key);
        Assert.Same(installer, state.Next.Issue!.Target);
        Assert.Equal(GuideState.Done, state.Steps.Single(s => s.Key == "application").State);
    }

    [Theory]
    [InlineData(DeploymentType.Install, "install")]
    [InlineData(DeploymentType.Uninstall, "uninstall")]
    [InlineData(DeploymentType.Repair, "repair")]
    public void GuidePointsToTheExactStepWithAnError(DeploymentType type, string key)
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var invalid = new Step { Type = "unknown-step" };
        project.GetFlow(type).Post.Add(invalid);

        var next = Evaluate(project).Next;

        Assert.Equal(key, next!.Key);
        Assert.Same(invalid, next.Issue!.Step);
    }

    [Fact]
    public void GuideKeepsTheFailingDetectionRule()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var invalid = new DetectionRule { Kind = DetectionKind.File };
        project.Detection.Rules.Add(invalid);

        var next = Evaluate(project).Next;

        Assert.Equal("detection", next!.Key);
        Assert.Same(invalid, next.Issue!.Target);
    }

    [Fact]
    public void FailedTestsNeedAttention()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Toolkit.Version = "4.1.8";
        var fingerprint = ProjectFingerprint.Compute(project);
        project.Status.LastBuilt = DateTimeOffset.Now;
        project.Status.LastBuildFingerprint = fingerprint;
        project.Status.LastTest = new TestSummary { Finished = DateTimeOffset.Now, Passed = 5, Failed = 2, Fingerprint = fingerprint };

        var state = Evaluate(project);

        Assert.Equal(WorkflowStage.Built, state.Stage);
        Assert.Equal(GuideState.Attention, state.Steps.Single(s => s.Key == "test").State);
        Assert.Equal("test", state.Next!.Key);
    }

    [Fact]
    public void UnrecognisedInstallersAskForASwitchTest()
    {
        var project = ProjectFactory.CreateEmpty();
        project.Files.Add(new PackageFile { SourcePath = "setup.exe", Analysis = new InstallerAnalysis { Kind = InstallerKind.Exe, Framework = InstallerFramework.Generic, Confidence = Confidence.Low, SilentInstallArgs = "/S" } });

        var step = Evaluate(project).Steps.Single(s => s.Key == "installer");

        Assert.Equal(GuideState.Attention, step.State);
        Assert.Equal("Find switches", step.Action);
    }
}

public sealed class ExperiencePresetTests
{
    [Fact]
    public void NewInstallersNeverShowTheWelcomeDialogAndCloseListedAppsWithoutAsking()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var script = ScriptGenerator.Generate(project);
        Assert.DoesNotContain("Show-ADTInstallationWelcome", script);
        Assert.False(project.Toolkit.BalloonNotifications);
        Assert.False(project.Experience.RestartPrompt.Enabled);
        Assert.Equal("system", project.Intune.InstallExperience);

        project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "agent" });
        var withApps = ScriptGenerator.Generate(project);
        Assert.Contains("Show-ADTInstallationWelcome", withApps);
        Assert.Matches(@"(-Silent\b|Silent = \$true)", withApps);
        Assert.DoesNotMatch(@"(-AllowDefer|AllowDefer(CloseProcesses)? = )", withApps);
        Assert.DoesNotMatch(@"CloseProcessesCountdown", withApps);
        Assert.Empty(ScriptAnalyzer.Analyze(withApps));
        foreach (var type in Enum.GetValues<DeploymentType>())
        {
            Assert.Equal(ExperiencePresets.Default, ExperiencePresets.Match(project.Experience.GetWelcome(type)));
        }
    }

    [Fact]
    public void NewPackagesKeepTheProgressWindowOffUntilItIsTurnedOn()
    {
        foreach (var project in new[] { ProjectFactory.CreateFromInstaller(TestPaths.Msi), ProjectFactory.CreateFromInstaller(TestPaths.NsisExe), ProjectFactory.CreateForRemoval() })
        {
            Assert.All(Enum.GetValues<DeploymentType>(), type => Assert.False(project.Experience.GetProgress(type).Enabled));
            Assert.DoesNotContain("Show-ADTInstallationProgress", ScriptGenerator.Generate(project));
        }

        // Turned on, it's ready to use: out of the way, movable and with live progress.
        var shown = ProjectFactory.CreateFromInstaller(TestPaths.Msi).WithProgressWindow();
        Assert.Contains("Show-ADTInstallationProgress -StatusBarPercentage 0 -WindowLocation 'BottomRight' -AllowMove", ScriptGenerator.Generate(shown));
    }

    [Fact]
    public void ProjectsAndTemplatesSavedWithTheProgressWindowOnKeepIt()
    {
        var saved = ProjectFactory.CreateFromInstaller(TestPaths.Msi).WithProgressWindow();
        var opened = Serialization.ProjectSerializer.Deserialize(Serialization.ProjectSerializer.Serialize(saved));
        Assert.All(Enum.GetValues<DeploymentType>(), type => Assert.True(opened.Experience.GetProgress(type).Enabled));
        Assert.Equal(ScriptGenerator.Generate(saved), ScriptGenerator.Generate(opened));

        var started = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        Library.PackageTemplate.Capture(saved).ApplyTo(started, "4.1.8");
        Assert.All(Enum.GetValues<DeploymentType>(), type => Assert.True(started.Experience.GetProgress(type).Enabled));
    }

    [Fact]
    public void ExistingProjectsKeepTheirOwnDeploymentSettings()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Experience.InstallWelcome.Silent = false;
        project.Experience.InstallProgress.Enabled = true;
        project.Experience.UninstallWelcome.CloseProcessesCountdown = 60;
        project.Toolkit.BalloonNotifications = true;
        project.Detection.Rules[0].CheckProductVersion = false;
        var copy = Serialization.ProjectSerializer.Snapshot(project);
        Assert.False(copy.Experience.InstallWelcome.Silent);
        Assert.True(copy.Experience.InstallProgress.Enabled);
        Assert.False(copy.Experience.UninstallProgress.Enabled);
        Assert.Equal(60, copy.Experience.UninstallWelcome.CloseProcessesCountdown);
        Assert.True(copy.Toolkit.BalloonNotifications);
        Assert.False(copy.Detection.Rules[0].CheckProductVersion);
    }

    [Fact]
    public void NewPackagesStartWithTheDefaultPreset()
    {
        Assert.Equal(ExperiencePreset.Quiet, ExperiencePresets.Default);
        Assert.Equal(ExperiencePresets.Default, ExperiencePresets.Match(WelcomeOptions.InstallDefaults()));
        Assert.Equal(ExperiencePresets.Default, ExperiencePresets.Match(WelcomeOptions.MaintenanceDefaults()));
    }

    [Theory]
    [InlineData(ExperiencePreset.Quiet)]
    [InlineData(ExperiencePreset.AskToClose)]
    [InlineData(ExperiencePreset.AllowDefer)]
    [InlineData(ExperiencePreset.AlwaysAsk)]
    public void EachPresetIsRecognisedAfterItIsApplied(ExperiencePreset preset)
    {
        var options = WelcomeOptions.InstallDefaults();
        options.DeferDays = 5;
        ExperiencePresets.Apply(options, preset);
        Assert.Equal(preset, ExperiencePresets.Match(options));
    }

    [Fact]
    public void OwnSettingsMatchNoPreset()
    {
        var options = WelcomeOptions.InstallDefaults();
        ExperiencePresets.Apply(options, ExperiencePreset.AllowDefer);
        options.ForceCountdown = 300;
        Assert.Null(ExperiencePresets.Match(options));
    }

    [Fact]
    public void ClosingWithoutAskingIgnoresDeferralSettingsKeptForLater()
    {
        var options = WelcomeOptions.InstallDefaults();
        ExperiencePresets.Apply(options, ExperiencePreset.AllowDefer);
        options.Silent = true;
        Assert.Equal(ExperiencePreset.Quiet, ExperiencePresets.Match(options));

        var project = new PackageProject();
        project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "agent" });
        project.Experience.InstallWelcome = options;
        var names = ScriptGenerator.WelcomeParameters(project, DeploymentType.Install).Select(p => p.Name).ToList();
        Assert.Contains("Silent", names);
        Assert.DoesNotContain(names, n => n.Contains("Defer") || n.Contains("Countdown"));
    }

    [Fact]
    public void QuietPresetClosesAppsWithoutAsking()
    {
        var project = new PackageProject();
        project.App.Name = "Agent";
        project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "agent" });
        ExperiencePresets.Apply(project.Experience.InstallWelcome, ExperiencePreset.Quiet);
        var script = Packwright.Core.Generation.ScriptGenerator.Generate(project);
        Assert.Matches(@"(-Silent\b|Silent = \$true)", script);
        Assert.DoesNotMatch(@"(-AllowDefer\b|AllowDefer = )", script);
    }

    [Fact]
    public void DialogTitleUsesTheCleanAppNameAndRoundTripsThroughImport()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe).WithProgressWindow();
        project.App.Vendor = "Citrix Systems";
        project.App.Name = "Citrix Workspace";
        project.App.Version = "26.10.0";

        Assert.Equal("Citrix Workspace", project.App.DefaultInstallTitle);
        Assert.Equal("Citrix Workspace", project.App.EffectiveInstallTitle);

        var script = ScriptGenerator.Generate(project);
        Assert.Empty(ScriptAnalyzer.Analyze(script));
        Assert.Contains("InstallTitle = 'Citrix Workspace'", script);
        Assert.Contains("InstallName = ''", script);
        Assert.Contains("Show-ADTInstallationProgress -WindowLocation 'BottomRight' -AllowMove", script);

        // Re-importing a generated script keeps the default title empty so it still follows App.Name.
        var imported = Import.ScriptImporter.ImportText(script).Project;
        Assert.Equal(string.Empty, imported.App.InstallTitle);
        Assert.Equal("BottomRight", imported.Experience.InstallProgress.WindowLocation);
        Assert.True(imported.Experience.InstallProgress.AllowMove);
        Assert.False(imported.Experience.InstallProgress.NotTopMost);

        // A custom dialog title and NotTopMost survive generation and import.
        project.App.InstallTitle = "Citrix Workspace App";
        project.Experience.InstallProgress.NotTopMost = true;
        var customScript = ScriptGenerator.Generate(project);
        Assert.Empty(ScriptAnalyzer.Analyze(customScript));
        Assert.Contains("InstallTitle = 'Citrix Workspace App'", customScript);
        var customImported = Import.ScriptImporter.ImportText(customScript).Project;
        Assert.Equal("Citrix Workspace App", customImported.App.InstallTitle);
        Assert.True(customImported.Experience.InstallProgress.NotTopMost);
    }
}
