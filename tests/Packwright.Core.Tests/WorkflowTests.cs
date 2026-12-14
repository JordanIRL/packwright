using System.Text.Json;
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

public class SwitchProbeTests
{
    private const string SampleReport =
        """
        {
          "installer": "FabrikamNotes-5.2.0-setup.exe",
          "started": "2026-12-13T10:00:00+00:00",
          "attempts": [
            { "label": "Common", "install": "/silent", "uninstall": "/silent", "outcome": "WaitingForInput", "exitCode": null, "seconds": 48, "window": "Fabrikam Notes Setup", "screenshot": "attempt-1.png", "newApps": [], "uninstallOutcome": "NotTried" },
            { "label": "NSIS", "install": "/S", "uninstall": "/S", "outcome": "Installed", "exitCode": 0, "seconds": 12, "window": "", "screenshot": "",
              "newApps": [ { "key": "HKEY_LOCAL_MACHINE\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\FabrikamNotes", "displayName": "Fabrikam Notes 5.2.0", "displayVersion": "5.2.0", "publisher": "Fabrikam", "uninstallString": "\"C:\\Program Files\\Fabrikam Notes\\uninstall.exe\"", "quietUninstallString": "", "installLocation": "C:\\Program Files\\Fabrikam Notes", "windowsInstaller": false, "productCode": "" } ],
              "uninstallCommand": "\"C:\\Program Files\\Fabrikam Notes\\uninstall.exe\" /S", "uninstallOutcome": "Removed", "uninstallExitCode": 0 }
          ]
        }
        """;

    [Fact]
    public void FinderFilesAreWrittenAndTheScriptParses()
    {
        var output = TestPaths.NewTempDirectory();
        var analysis = InstallerAnalyzer.Analyze(TestPaths.NsisExe);

        var wsb = SwitchProbe.Write(TestPaths.NsisExe, analysis.SwitchCandidates, output, "Fabrikam Notes");

        Assert.True(File.Exists(wsb));
        Assert.True(File.Exists(Path.Combine(output, "candidates.json")));
        Assert.Contains("/S", File.ReadAllText(Path.Combine(output, "candidates.json")));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(File.ReadAllText(Path.Combine(output, "Find-Switches.ps1"))));
        Assert.Contains("C:\\Installer", File.ReadAllText(wsb));
        Assert.Contains("<MemoryInMB>", File.ReadAllText(wsb));

        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(output, "candidates.json")));
        Assert.Equal(3600, config.RootElement.GetProperty("timeoutSeconds").GetInt32());
        Assert.Equal(300, config.RootElement.GetProperty("quietSeconds").GetInt32());
        Assert.Equal(SwitchProbe.PrerequisitePattern, config.RootElement.GetProperty("prerequisitePattern").GetString());
        var check = config.RootElement.GetProperty("sandboxCheck");
        Assert.Equal(SandboxPrep.CheckMsiFileName, check.GetProperty("msi").GetString());
        Assert.Equal(SandboxPrep.CheckProductCode, check.GetProperty("productCode").GetString());
    }

    [Fact]
    public void TheSandboxIsPreparedCheckedAndItsLogsCollected()
    {
        var output = TestPaths.NewTempDirectory();
        SwitchProbe.Write(TestPaths.NsisExe, InstallerAnalyzer.Analyze(TestPaths.NsisExe).SwitchCandidates, output, "Fabrikam Notes");

        var prep = File.ReadAllText(Path.Combine(output, SandboxPrep.ScriptFileName));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(prep));
        Assert.Contains("VerifiedAndReputablePolicyState", prep);
        Assert.Contains("CiTool.exe", prep);
        Assert.Contains("'voicewarmup'", prep);

        var finder = File.ReadAllText(Path.Combine(output, "Find-Switches.ps1"));
        Assert.Contains(SandboxPrep.ScriptFileName, finder);
        Assert.Contains("Initialize-Sandbox", finder);
        Assert.Contains("Test-SandboxInstall", finder);
        Assert.Contains("Save-InstallerLogs", finder);

        // Windows Installer merely being in the middle of an install isn't progress: a stalled package holds it too.
        Assert.DoesNotContain("$busyWith.Add('Windows Installer')", finder);

        // Stopping a process that already ended must not end the run: Windows PowerShell turns taskkill's
        // complaint into an error that stops the script, which left an installed app never uninstalled.
        Assert.DoesNotContain("2>&1", finder);
        Assert.Contains("if (-not (Get-Process -Id $id -ErrorAction SilentlyContinue)) { continue }", finder);
        Assert.Contains("The switch check stopped on an error while trying", finder);

        // Once the installer has ended, the app it started doesn't keep the attempt going, and nor does Task Manager.
        Assert.Contains("$settled = ($now - $lastInstalling).TotalSeconds -ge 20 -and (Test-Goal -Goal $Goal -Keys $Keys)", finder);
        Assert.Contains("'Taskmgr.exe'", finder);

        var msi = MsiReader.Open(Path.Combine(output, SandboxPrep.CheckMsiFileName));
        Assert.Equal(SandboxPrep.CheckProductCode, msi.Get("ProductCode"));
        Assert.Equal("Packwright Sandbox Check", msi.Get("ProductName"));
    }

    [Fact]
    public void AStuckRunShowsWhatWasRunningAndHowTheSandboxDid()
    {
        var output = TestPaths.NewTempDirectory();
        var folder = Path.Combine(output, "Results", "20261213-181342");
        Directory.CreateDirectory(Path.Combine(folder, "Logs"));
        File.WriteAllText(Path.Combine(folder, "switches.json"),
            """
            {
              "installer": "CitrixWorkspaceApp.exe",
              "started": "2026-12-13T18:13:42+00:00",
              "finished": false,
              "sandbox": { "windows": "24H2, build 26100.4652", "user": "WDAGUtilityAccount", "isSandbox": true, "isAdmin": true, "smartAppControl": "TurnedOff",
                           "msiLogging": true, "internet": "NotReachable: The remote name could not be resolved", "webView2": "",
                           "selfTest": { "outcome": "Passed", "installSeconds": 6.2, "uninstallSeconds": 3.9, "exitCode": 0, "detail": "" } },
              "current": { "label": "Your switches", "install": "/silent /noreboot", "phase": "Installing", "seconds": 1000, "busy": false, "busyWith": "",
                           "quietSeconds": 420, "windowsInstaller": true,
                           "running": [ { "name": "windowsdesktop-runtime-10.0.9-win-x64.exe", "commandLine": "\"C:\\Users\\WDAGUtilityAccount\\AppData\\Local\\Temp\\dotnet.exe\" /install /quiet /norestart", "quietSeconds": 420 } ],
                           "lastLog": { "file": "MSI4a1b2.LOG", "line": "MSI (s) (A4:2C) [18:20:11:250]: SOFTWARE RESTRICTION POLICY: Verifying package", "at": "2026-12-13T18:20:11+00:00" } },
              "attempts": [
                { "label": "Common", "install": "/S", "outcome": "Stalled", "exitCode": null, "seconds": 600, "stuckOn": "vc_redist.x64.exe \"C:\\Temp\\vc_redist.x64.exe\" /install /quiet", "lastLog": { "file": "dd_vcredist_amd64.log", "line": "Applying execute package" }, "newApps": [] }
              ]
            }
            """);

        var report = SwitchProbe.ReadLatest(output)!;

        Assert.Equal("Installing for 17 min. Nothing has happened for 7 min.", report.Current!.Text);
        Assert.Equal("Running now: windowsdesktop-runtime-10.0.9-win-x64.exe /install /quiet /norestart, which has done nothing for 7 min", report.Current.RunningText);
        Assert.Equal("MSI4a1b2.LOG", report.Current.LastLog!.File);
        Assert.True(report.Current.WindowsInstaller);

        var sandbox = report.Sandbox!;
        Assert.True(sandbox.SelfTest!.Works);
        Assert.Equal("A test package installed in 6 s and was removed in 4 s.", sandbox.SelfTest.Text);
        Assert.False(sandbox.InternetReachable);
        Assert.Contains(sandbox.Warnings, w => w.Contains("internet", StringComparison.Ordinal));

        var attempt = report.Attempts[0];
        Assert.Equal("vc_redist.x64.exe", attempt.StuckOnName);
        Assert.Equal("Stopped after 10 min: vc_redist.x64.exe did nothing for several minutes", attempt.OutcomeText);
        Assert.Equal("Applying execute package", attempt.LastLog!.Line);
    }

    [Theory]
    [InlineData("Missing", true)]
    [InlineData("Failed", false)]
    [InlineData("TimedOut", false)]
    public void ASandboxThatCannotInstallIsToldApart(string outcome, bool missing)
    {
        var test = new SandboxSelfTest { Outcome = outcome, InstallSeconds = 600, ExitCode = 1603 };

        Assert.False(test.Works);
        Assert.Equal(missing, test.Text.Length == 0);
    }

    [Theory]
    [InlineData("msiexec.exe /i \"C:\\Temp\\a b.msi\" /qn", "msiexec.exe", "/i \"C:\\Temp\\a b.msi\" /qn")]
    [InlineData("\"C:\\Program Files\\Setup\\setup.exe\" /quiet", "C:\\Program Files\\Setup\\setup.exe", "/quiet")]
    [InlineData("C:\\Windows\\system32\\msiexec.exe /V", "C:\\Windows\\system32\\msiexec.exe", "/V")]
    public void CommandLinesAreSplitIntoProgramAndArguments(string line, string program, string arguments)
    {
        Assert.Equal(program, SwitchProbe.ProgramName(line));
        Assert.Equal(arguments, SwitchProbe.Arguments(line));
    }

    [Fact]
    public void ARunInProgressShowsWhatItIsDoing()
    {
        var output = TestPaths.NewTempDirectory();
        var folder = Path.Combine(output, "Results", "20261213-131718");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "switches.json"),
            """
            {
              "installer": "CitrixWorkspaceFullInstaller_x64.exe",
              "started": "2026-12-13T13:17:18+00:00",
              "finished": false,
              "stopReason": "",
              "current": { "label": "Citrix Workspace", "install": "/silent", "phase": "Installing", "seconds": 372, "busy": true, "busyWith": "Windows Installer, TrolleyExpress.exe" },
              "attempts": []
            }
            """);

        var report = SwitchProbe.ReadLatest(output)!;

        Assert.False(report.Finished);
        Assert.Equal("/silent", report.Current!.Install);
        Assert.Equal("Installing for 6 min. Still busy: Windows Installer, TrolleyExpress.exe.", report.Current.Text);

        SwitchProbe.RequestSkip(output);
        Assert.True(File.Exists(Path.Combine(output, SwitchProbe.SkipFileName)));
    }

    [Fact]
    public void AnInstallerInAPersonalFolderIsCopiedSoTheSandboxSeesOnlyIt()
    {
        var output = TestPaths.NewTempDirectory();
        var own = TestPaths.NewTempDirectory();
        var installer = Path.Combine(own, "setup.exe");
        File.WriteAllText(installer, "x");
        Assert.Equal(Path.GetFullPath(own), SwitchProbe.InstallerFolder(installer, output));

        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        Directory.CreateDirectory(downloads);
        var personal = Path.Combine(downloads, $"packwright-test-{Guid.NewGuid():N}.exe");
        File.WriteAllText(personal, "installer");
        try
        {
            var folder = SwitchProbe.InstallerFolder(personal, output);
            Assert.Equal(Path.Combine(output, "Installer"), folder);
            Assert.Equal("installer", File.ReadAllText(Path.Combine(folder, Path.GetFileName(personal))));
            Assert.Single(Directory.GetFiles(folder));
        }
        finally
        {
            File.Delete(personal);
        }
    }

    [Fact]
    public void PrerequisitesAreNotTakenForTheAppAndCrashesAreNamed()
    {
        var attempt = new SwitchAttempt
        {
            Install = "/quiet /norestart",
            Outcome = "Failed",
            ExitCode = -532462766,
            Seconds = 203,
            NewApps =
            [
                new InstalledAppEntry { Key = "a", DisplayName = "Microsoft Windows Desktop Runtime 10.0.9 (x64)", DisplayVersion = "10.0.9.50000" },
                new InstalledAppEntry { Key = "b", DisplayName = "Microsoft Visual C++ 2015-2022 Redistributable (x86) - 14.51.36231", DisplayVersion = "14.51.36231.0" },
            ],
        };

        Assert.True(attempt.Crashed);
        Assert.Equal("The installer crashed after 3 min (exit code 0xE0434352, a .NET error)", attempt.OutcomeText);
        Assert.Empty(attempt.Apps);
        Assert.Equal(2, attempt.Prerequisites.Count());
        Assert.Null(SwitchProbe.MainEntry(attempt, "Citrix Workspace"));
    }

    [Fact]
    public void BundleEntriesAreUninstalledAsExeNotMsi()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var attempt = new SwitchAttempt
        {
            Install = "/silent",
            Outcome = "Installed",
            UninstallOutcome = "Removed",
            UninstallCommand = "\"C:\\ProgramData\\Package Cache\\{0B1257AA-9D34-46E7-B27B-07DF8CD5B92C}\\setup.exe\" /uninstall /quiet",
            NewApps =
            [
                new InstalledAppEntry
                {
                    Key = "HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\{0B1257AA-9D34-46E7-B27B-07DF8CD5B92C}",
                    DisplayName = "Fabrikam Notes",
                    DisplayVersion = "5.2.0",
                    ProductCode = "{0B1257AA-9D34-46E7-B27B-07DF8CD5B92C}",
                    WindowsInstaller = false,
                },
            ],
        };

        SwitchProbe.Apply(project, project.Files[0], attempt);

        var uninstall = project.Uninstall.Main.Single(s => s.Type == "uninstall-app");
        Assert.Equal("EXE", uninstall.Get("ApplicationType"));
        Assert.Equal("/uninstall /quiet", uninstall.Get("ArgumentList"));
        Assert.DoesNotContain(project.Detection.Rules, r => r.Kind == DetectionKind.Msi);
    }

    [Theory]
    [InlineData(0, "0")]
    [InlineData(1618, "1618, another installation was in progress")]
    [InlineData(-1073741819, "0xC0000005, an access violation")]
    [InlineData(-2147024894, "0x80070002")]
    public void ExitCodesAreExplained(int code, string expected) => Assert.Equal(expected, SwitchProbe.ExitCodeText(code));

    [Theory]
    [InlineData(2L, 4096)]
    [InlineData(12L, 6144)]
    [InlineData(64L, 8192)]
    public void SandboxMemoryIsHalfThisComputersBetweenFourAndEightGb(long gigabytes, int expected) =>
        Assert.Equal(expected, SandboxConfig.MemoryInMB(gigabytes * 1024 * 1024 * 1024));

    [Fact]
    public void ReportIsReadAndTheBestAttemptIsApplied()
    {
        var output = TestPaths.NewTempDirectory();
        var folder = Path.Combine(output, "Results", "20261213-100000");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "switches.json"), SampleReport);

        var report = SwitchProbe.ReadLatest(output);

        Assert.NotNull(report);
        Assert.Equal(2, report!.Attempts.Count);
        Assert.Contains("Fabrikam Notes Setup", report.Attempts[0].OutcomeText);
        var best = Assert.IsType<SwitchAttempt>(report.Best);
        Assert.Equal("/S", best.Install);

        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        project.Install.Main[0].Set("ArgumentList", "/guess");
        SwitchProbe.Apply(project, project.Files[0], best);

        Assert.Equal("/S", project.Install.Main[0].Get("ArgumentList"));
        var uninstall = project.Uninstall.Main.Single(s => s.Type == "uninstall-app");
        Assert.Equal("Fabrikam Notes", uninstall.Get("Name"));
        Assert.Equal("EXE", uninstall.Get("ApplicationType"));
        Assert.Equal("/S", uninstall.Get("ArgumentList"));
        var rule = project.Detection.Rules.Single(r => r.Kind == DetectionKind.UninstallEntry);
        Assert.Equal("Fabrikam Notes*", rule.DisplayName);
        Assert.Equal("5.2.0", rule.MinimumVersion);
        Assert.Equal(SwitchSource.Tested, project.Files[0].Analysis!.SwitchCandidates[0].Source);
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\App\\unins000.exe\" /SILENT", "C:\\Program Files\\App\\unins000.exe", "/SILENT")]
    [InlineData("C:\\Program Files\\App\\uninstall.exe /S", "C:\\Program Files\\App\\uninstall.exe", "/S")]
    [InlineData("MsiExec.exe /X{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}", "MsiExec.exe", "/X{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}")]
    public void UninstallCommandsAreSplit(string command, string file, string args)
    {
        var (f, a) = SwitchProbe.SplitCommand(command);
        Assert.Equal(file, f);
        Assert.Equal(args, a);
    }

    [Theory]
    [InlineData("7-Zip 24.08 (x64)", "24.08", "7-Zip*")]
    [InlineData("Contoso Agent", "2.4.1", "Contoso Agent")]
    [InlineData("Notepad++ (64-bit x64)", "8.7", "Notepad++ (64-bit x64)")]
    [InlineData("Mozilla Firefox (x64 en-GB)", "133.0.3", "Mozilla Firefox (x64 en-GB)")]
    public void DetectionNamesDropTheVersion(string displayName, string version, string expected) =>
        Assert.Equal(expected, SwitchProbe.DetectionName(new InstalledAppEntry { DisplayName = displayName, DisplayVersion = version }));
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

        SandboxConfig.Write(project, TestPaths.NewTempDirectory(), sandbox);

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

        // The same preparation as the switch finder: the slow check off, a test package first, the logs collected.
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
    public void RebuildRetiresOnlyUnchangedSandboxLaunchers()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var package = TestPaths.NewTempDirectory();
        var sandbox = TestPaths.NewTempDirectory();
        var old = Path.Combine(sandbox, "Test-Install.wsb");
        var custom = Path.Combine(sandbox, "Test-InstallUninstall.wsb");
        var config = SandboxConfig.Wsb(package, sandbox, TestScenario.Lifecycle);
        File.WriteAllText(old, config.Replace("-Scenario Lifecycle", "-Scenario Install"));
        File.WriteAllText(custom, "<Configuration />");

        SandboxConfig.Write(project, package, sandbox);

        Assert.False(File.Exists(old));
        Assert.Equal("<Configuration />", File.ReadAllText(custom));
        Assert.True(File.Exists(Path.Combine(sandbox, "Test-Lifecycle.wsb")));
        Assert.True(File.Exists(Path.Combine(sandbox, "Test-Interactive.wsb")));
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
        Assert.True(report.Sandbox!.SelfTest!.Works);
        Assert.Equal("1 failed, 0 warnings, 1 passed", report.Summary);
    }

    [Fact]
    public void ScriptDetectionIsTestedThroughItsScript()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var sandbox = TestPaths.NewTempDirectory();

        SandboxConfig.Write(project, TestPaths.NewTempDirectory(), sandbox);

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
    public void NewPackagesShowProgressForAllOperations()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        Assert.All(Enum.GetValues<DeploymentType>(), type => Assert.True(project.Experience.GetProgress(type).Enabled));
        Assert.Contains("Show-ADTInstallationProgress", ScriptGenerator.Generate(project));
    }

    [Fact]
    public void ExistingProjectsKeepTheirOwnDeploymentSettings()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Experience.InstallWelcome.Silent = false;
        project.Experience.InstallProgress.Enabled = false;
        project.Experience.UninstallWelcome.CloseProcessesCountdown = 60;
        project.Toolkit.BalloonNotifications = true;
        project.Detection.Rules[0].CheckProductVersion = false;
        var copy = Serialization.ProjectSerializer.Snapshot(project);
        Assert.False(copy.Experience.InstallWelcome.Silent);
        Assert.False(copy.Experience.InstallProgress.Enabled);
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
}
