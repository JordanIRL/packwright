using System.Management.Automation;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;
using Packwright.Core.Workflow;

namespace Packwright.Core.Tests;

/// <summary>The upgrade test in Windows Sandbox: how it's prepared, what it finds for each kind of upgrade, and where its results go.</summary>
public class UpgradeTestTests
{
    private static readonly string[] Older = ["{C70F1731-61FE-41E2-8A78-B237E4A4CD52}", "Contoso Agent 2.3.0 (x64)", "2.3.0"];
    private static readonly string[] Current = ["{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}", "Contoso Agent 2.4.1 (x64)", "2.4.1"];

    private static PackageProject Agent(OlderVersionAction older = OlderVersionAction.Installer, NewerVersionAction newer = NewerVersionAction.Installer)
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Upgrade.Older = older;
        project.Upgrade.Newer = newer;
        project.Status.LastBuildId = Guid.NewGuid();
        return project;
    }

    /// <summary>A built package's folders without its payload: what an upgrade test reads and shares.</summary>
    private static string Output(PackageProject project, bool withSandbox = true)
    {
        var output = TestPaths.NewTempDirectory();
        var package = Directory.CreateDirectory(Path.Combine(output, "Package")).FullName;
        File.WriteAllBytes(Path.Combine(package, IntuneArtifacts.SetupFile), [0x4D, 0x5A]);
        File.WriteAllText(Path.Combine(package, "Invoke-AppDeployToolkit.ps1"), ScriptGenerator.Generate(project), new UTF8Encoding(true));
        if (withSandbox)
        {
            var sandbox = Path.Combine(output, "Sandbox");
            SandboxConfig.WriteFiles(project, package, sandbox, sandbox, project.Status.LastBuildId);
        }

        return output;
    }

    private static string Previous(string version = "2.3.0", string name = "Contoso Agent", string vendor = "Contoso", bool withSandbox = true)
    {
        var project = ProjectFactory.CreateEmpty();
        project.App.Name = name;
        project.App.Vendor = vendor;
        project.App.Version = version;
        project.Status.LastBuildId = Guid.NewGuid();
        return Output(project, withSandbox);
    }

    public sealed class FakeProcess(int code)
    {
        public int ExitCode => code;

        public IntPtr Handle => 0;

        public bool WaitForExit(int milliseconds) => true;
    }

    /// <summary>
    /// Runs the upgrade test as Windows Sandbox would, with the real files Prepare writes. Only Windows itself and the
    /// packages are played: each script gets the installed entries in $device and the files in $disk, and returns an exit code.
    /// </summary>
    private static TestReport Simulate(PackageProject project, string previousOutput, string previousInstall, string upgrade, string uninstall = "$device.Clear(); $disk.Clear(); 0")
    {
        var output = Output(project);
        var sandbox = Path.Combine(output, "Sandbox");
        UpgradeTest.Prepare(project, previousOutput, Path.Combine(output, "Package"), sandbox);

        // The previous package finds whatever it added. The new one finds its own app in its version or later.
        static string Detection(string found) => $$"""
            function Test-PackwrightDetection {
                [pscustomobject]@{ detected = (@($device | Where-Object { {{found}} }).Count -gt 0); rules = @() }
            }
            """;
        File.WriteAllText(Path.Combine(sandbox, "Previous", "Test-Detection.ps1"), Detection("$true"));
        File.WriteAllText(Path.Combine(sandbox, "Test-Detection.ps1"), Detection($"$_.name -like 'Contoso Agent*' -and (ConvertTo-PackwrightVersion $_.version) -ge '{project.App.Version}.0'"));

        var ast = Parser.ParseInput(UpgradeRunner.Script, out _, out var errors);
        Assert.Empty(errors);
        var functions = string.Join("\n", ast.EndBlock.Statements.OfType<FunctionDefinitionAst>().Select(f => f.Extent.Text));
        var results = Directory.CreateDirectory(Path.Combine(sandbox, "Results", "20261225-100000-Upgrade")).FullName;

        // The runner loads each package's detection test from a file. Windows Sandbox starts it with this policy too.
        var session = InitialSessionState.CreateDefault2();
        session.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.Bypass;
        using var ps = PowerShell.Create(session);
        var state = ps.Runspace.SessionStateProxy;
        state.SetVariable("toolsDir", sandbox);
        state.SetVariable("resultsDir", results);
        state.SetVariable("pkgOld", Older);
        state.SetVariable("pkgNew", Current);
        state.SetVariable("processType", typeof(FakeProcess));
        ps.AddScript(functions + "\n" + $$"""
            $ErrorActionPreference = 'Stop'
            $config = Get-Content -LiteralPath (Join-Path $toolsDir 'test-config.json') -Raw | ConvertFrom-Json
            $upgrade = Get-Content -LiteralPath (Join-Path $toolsDir 'upgrade-config.json') -Raw | ConvertFrom-Json
            $package = 'C:\Package\Invoke-AppDeployToolkit.exe'
            $previousPackage = 'C:\PreviousPackage\Invoke-AppDeployToolkit.exe'
            $report = [ordered]@{
                buildId = $config.buildId; scenario = 'Upgrade'; appName = $config.appName; previous = $upgrade.previous; target = $upgrade.target; expected = $upgrade.expected
                started = '2026-12-25T10:00:00+00:00'; finished = $null; heartbeat = $null
                runs = [System.Collections.Generic.List[System.Object]]::new(); checks = [System.Collections.Generic.List[System.Object]]::new()
                leftovers = [System.Collections.Generic.List[System.String]]::new(); previousLeftovers = [System.Collections.Generic.List[System.String]]::new()
                apps = [System.Collections.Generic.List[System.Object]]::new(); logs = [System.Collections.Generic.List[System.String]]::new()
            }
            $script:lastSave = Get-Date
            $runStart = Get-Date
            $device = [System.Collections.Generic.List[System.Object]]::new()
            $disk = [System.Collections.Generic.List[System.String]]::new()
            function Add-Entry($Id, $Name, $Version, $Publisher = 'Contoso Ltd.') {
                $device.Add([pscustomobject]@{ key = "HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\$Id"; id = $Id; name = $Name; version = $Version; publisher = $Publisher; installLocation = ''; icon = ''; msi = $true; hidden = $false })
            }
            function Remove-Entry($Id) { $null = $device.RemoveAll([System.Predicate[System.Object]] { param($e) $e.id -eq $Id }.GetNewClosure()) }
            function Write-Host {}
            function Get-UninstallEntries { @($device) }
            function Get-AppFolders($ProductCodes) { $found = @{}; foreach ($code in $ProductCodes) { $found[$code] = @("C:\Program Files\$code") }; $found }
            function Get-Snapshot { [pscustomobject]@{ files = @($disk); registry = @(); services = @(); tasks = @() } }
            function Get-PackwrightRelatedProduct { @($device | Where-Object { $_.id -in $pkgOld[0], $pkgNew[0] } | ForEach-Object { $_.id }) }
            function Copy-PackageToSandbox([string]$Folder = 'Packwright') { if ($Folder -eq 'Previous' -and $package -ne $previousPackage) { throw 'Wrong package' }; "C:\Windows\IMECache\$Folder\Invoke-AppDeployToolkit.exe" }
            function Save-InstallerLogs {}
            function Get-ToolkitLogOffsets { @{} }
            function Test-ToolkitLog($Run) { Add-Check -Id "$Run-log" -Title 'Toolkit log' -Status $(if ($report.runs[$report.runs.Count - 1].exitCode) { 'warning' } else { 'passed' }) -Detail '' -Run $Run }
            function Start-Process($FilePath, $ArgumentList, [switch]$PassThru) {
                $code = if ($FilePath -like '*\Previous\*') { if ($ArgumentList -notlike '*Install*Silent*') { throw 'Unexpected run' }; & { {{previousInstall}} } }
                    elseif ($ArgumentList -like '*Uninstall*') { & { {{uninstall}} } }
                    else { & { {{upgrade}} } }
                [System.Activator]::CreateInstance($processType, @([int]$code))
            }
            Invoke-UpgradeTest
            $report.finished = '2026-12-25T10:05:00+00:00'
            Save-Report
            """);
        ps.Invoke();
        Assert.Empty(ps.Streams.Error);
        return TestReport.Read(Path.Combine(results, "results.json")) ?? throw new InvalidOperationException("The report can't be read.");
    }

    private const string InstallOlder = "Add-Entry @pkgOld; $disk.Add('C:\\Program Files\\Contoso Agent\\'); $disk.Add('C:\\ProgramData\\Contoso Agent 2.3\\'); 0";
    private const string ReplaceOlder = "Remove-Entry $pkgOld[0]; Add-Entry @pkgNew; 0";

    private static string Status(TestReport report, string id) => Assert.Single(report.Checks, c => c.Id == id).Status;

    private static string Detail(TestReport report, string id) => Assert.Single(report.Checks, c => c.Id == id).Detail;

    [Fact]
    public void AnErrorThatStopsATestNamesTheScriptItCameFrom()
    {
        var where = UpgradeRunner.Script.Split('\n').Single(l => l.TrimStart().StartsWith("$where = ", StringComparison.Ordinal));
        var script = Path.Combine(TestPaths.NewTempDirectory(), "Run-UpgradeTest.ps1");
        File.WriteAllText(script, $"try\n{{\n    throw 'Broken'\n}}\ncatch\n{{\n{where}\n    $where\n}}\n");

        Assert.Equal(" (Run-UpgradeTest.ps1 line 3)", PowerShellRunner.EvaluatePowerShellExpression($"& '{script}'", "Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass -Force"));
    }

    // ------------------------------------------------------------------ what the test finds

    [Fact]
    public void AnOlderVersionThatIsReplacedPasses()
    {
        var report = Simulate(Agent(OlderVersionAction.Remove), Previous(), InstallOlder, ReplaceOlder);
        Assert.True(report.Succeeded, string.Join("\n", report.Checks.Select(c => $"{c.Status} {c.Id}: {c.Detail}")));
        Assert.Equal("Upgrade", report.Expected);
        Assert.Equal(["Previous install", "Upgrade", "Uninstall"], report.Runs.Select(r => r.Run));
        foreach (var id in new[] { "previous-version", "Upgrade-exit", "Upgrade-detect", "upgrade-version", "upgrade-previous", "Uninstall-detect", "uninstall-apps", "uninstall-leftovers", "upgrade-leftovers" })
        {
            Assert.Equal("passed", Status(report, id));
        }

        Assert.Contains("2.3.0", Detail(report, "previous-version"));
        Assert.Contains("2.4.1", Detail(report, "upgrade-version"));
        Assert.Equal(["2.4.1", "2.3.0"], report.Apps.Select(a => a.Version));
        Assert.All(report.Apps, a => Assert.True(a.Removed));
    }

    [Fact]
    public void AnOlderVersionWithAnotherProductCodeThatStaysIsFound()
    {
        // The MSI has another product code and does not replace earlier releases, so Windows Installer keeps both.
        var report = Simulate(Agent(), Previous(), InstallOlder, "Add-Entry @pkgNew; 0", "Remove-Entry $pkgNew[0]; 0");
        Assert.False(report.Succeeded);
        Assert.Equal("passed", Status(report, "upgrade-version"));
        Assert.Equal("failed", Status(report, "upgrade-previous"));
        Assert.Contains("Contoso Agent 2.3.0 (x64) is still listed next to the new version", Detail(report, "upgrade-previous"));
        Assert.Contains("Uninstall older versions first", Detail(report, "upgrade-previous"));
        Assert.Contains("Contoso Agent 2.3.0 (x64)", Detail(report, "uninstall-apps"));
    }

    [Fact]
    public void WhatThePreviousVersionLeftBehindIsToldApart()
    {
        var report = Simulate(Agent(OlderVersionAction.Remove), Previous(), InstallOlder, "$disk.Add('C:\\ProgramData\\Contoso Agent 2.4\\'); " + ReplaceOlder,
            "$device.Clear(); $null = $disk.Remove('C:\\Program Files\\Contoso Agent\\'); 0");
        Assert.Equal(["C:\\ProgramData\\Contoso Agent 2.3\\"], report.PreviousLeftovers);
        Assert.Equal(2, report.Leftovers.Count);
        Assert.Equal("warning", Status(report, "upgrade-leftovers"));
        Assert.Contains("1 thing came with the previous version", Detail(report, "upgrade-leftovers"));
        Assert.Contains("Contoso Agent 2.3", Detail(report, "upgrade-leftovers"));
        Assert.Equal("warning", Status(report, "uninstall-leftovers"));
    }

    [Fact]
    public void TheSameVersionIsInstalledAgainWithoutASecondEntry()
    {
        const string same = "if ($device.Count -eq 0) { Add-Entry @pkgNew }; 0";
        var report = Simulate(Agent(OlderVersionAction.Remove), Previous("2.4.1"), same, same);
        Assert.True(report.Succeeded);
        Assert.Equal("Reinstall", report.Expected);
        Assert.Contains("didn't add a second entry", Detail(report, "upgrade-previous"));

        report = Simulate(Agent(), Previous("2.4.1"), "Add-Entry '{11111111-2222-3333-4444-555555555555}' 'Contoso Agent' '2.4.1'; 0", "Add-Entry @pkgNew; 0");
        Assert.Contains("lists it 2 times", Detail(report, "upgrade-previous"));
        Assert.False(report.Succeeded);
    }

    [Theory]
    [InlineData(NewerVersionAction.Skip, 0, "Keep", true)]
    [InlineData(NewerVersionAction.Stop, 69001, "Stop", true)]
    [InlineData(NewerVersionAction.Stop, 0, "Stop", false)]
    [InlineData(NewerVersionAction.Skip, 60001, "Keep", false)]
    public void ANewerVersionHasToStayAsTheRulesSay(NewerVersionAction action, int code, string expected, bool succeeds)
    {
        var report = Simulate(Agent(newer: action), Previous("3.0.0"), "Add-Entry '{33333333-2222-3333-4444-555555555555}' 'Contoso Agent 3.0.0 (x64)' '3.0.0'; 0", $"{code}");
        Assert.Equal(expected, report.Expected);
        Assert.Equal(succeeds, report.Succeeded);
        Assert.Equal(succeeds, report.Succeeded && report.WarningCount == 0);
        Assert.Equal("passed", Status(report, "upgrade-previous"));
        Assert.Equal("skipped", Status(report, "Uninstall-exit"));
        Assert.Equal(2, report.Runs.Count);
    }

    [Fact]
    public void ANewerVersionThatIsReplacedAnywayFails()
    {
        var report = Simulate(Agent(newer: NewerVersionAction.Skip), Previous("3.0.0"), "Add-Entry 'New' 'Contoso Agent 3.0.0' '3.0.0'; 0", "Remove-Entry 'New'; Add-Entry @pkgNew; 0");
        Assert.Equal("failed", Status(report, "upgrade-previous"));
        Assert.Contains("shows Contoso Agent 2.4.1 (x64) now", Detail(report, "upgrade-previous"));
    }

    [Fact]
    public void WithoutARuleTheTestShowsWhatTheInstallerDoesWithANewerVersion()
    {
        var report = Simulate(Agent(), Previous("3.0.0"), "Add-Entry 'New' 'Contoso Agent 3.0.0' '3.0.0'; 0", "0");
        Assert.Equal("Installer", report.Expected);
        Assert.Equal("info", Status(report, "upgrade-version"));
        Assert.Contains("still listed", Detail(report, "upgrade-previous"));
        Assert.Equal(0, report.FailedCount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Release B")]
    public void AVersionThatCannotBeComparedIsReportedWithoutAVerdict(string version)
    {
        var report = Simulate(Agent(), Previous(version), "Add-Entry 'Old' 'Contoso Agent' 'Release B'; 0", "Remove-Entry 'Old'; Add-Entry @pkgNew; 0");
        Assert.Equal("Unknown", report.Expected);
        Assert.Equal("info", Status(report, "upgrade-previous"));
        Assert.Contains("no longer listed", Detail(report, "upgrade-previous"));
        Assert.Equal("passed", Status(report, "upgrade-version"));
    }

    [Fact]
    public void APackageThatStopsForAnUnclearVersionSaysWhy()
    {
        var report = Simulate(Agent(OlderVersionAction.Remove), Previous("2.3.0"), "Add-Entry 'Old' 'Contoso Agent' 'Release B'; Add-Entry @pkgOld; 0", "69002");
        Assert.Equal("failed", Status(report, "Upgrade-exit"));
        Assert.Contains("couldn't tell an installed app apart or read its version", Detail(report, "Upgrade-exit"));
        Assert.Equal("info", Status(report, "upgrade-state"));
    }

    [Fact]
    public void AnUnrelatedAppStaysAndIsNotCountedAsALeftover()
    {
        const string notes = "Add-Entry 'Notes' 'Fabrikam Notes' '5.2.0' 'Fabrikam, Inc.'; $disk.Add('C:\\Program Files\\Fabrikam Notes\\'); 0";
        var previous = Previous("5.2.0", "Fabrikam Notes", "Fabrikam");
        var report = Simulate(Agent(OlderVersionAction.Remove), previous, notes, "Add-Entry @pkgNew; 0", "Remove-Entry $pkgNew[0]; 0");
        Assert.True(report.Succeeded, string.Join("\n", report.Checks.Select(c => $"{c.Status} {c.Id}: {c.Detail}")));
        Assert.Equal("SideBySide", report.Expected);
        Assert.Contains("Fabrikam Notes 5.2.0 is still installed", Detail(report, "upgrade-previous"));
        Assert.Empty(report.Leftovers);
        Assert.Equal("Every entry this package added is gone.", Detail(report, "uninstall-apps"));
        Assert.Equal("Contoso Agent 2.4.1 (x64)", Assert.Single(report.Apps).Name);

        // With a rule for it, the same app has to go.
        var project = Agent();
        project.Upgrade.LegacyApps.Add(new LegacyApp { Name = "Fabrikam Notes", Publisher = "Fabrikam" });
        report = Simulate(project, previous, notes, "Add-Entry @pkgNew; 0");
        Assert.Equal("RemoveLegacy", report.Expected);
        Assert.Equal("failed", Status(report, "upgrade-previous"));
        report = Simulate(project, previous, notes, "Remove-Entry 'Notes'; Add-Entry @pkgNew; 0");
        Assert.True(report.Succeeded);
    }

    [Theory]
    [InlineData("1603")]
    [InlineData("0")]
    public void AFailedBaselineStopsTheTestBeforeTheUpgrade(string code)
    {
        // Exit code 0 without the app is a failed baseline too.
        var report = Simulate(Agent(), Previous(), code, "throw 'The upgrade ran'");
        Assert.Equal("Previous install", Assert.Single(report.Runs).Run);
        Assert.Equal("failed", Status(report, "previous-version"));
        Assert.Equal("skipped", Status(report, "Upgrade-exit"));
        Assert.Equal("skipped", Status(report, "Uninstall-exit"));
        Assert.False(report.Succeeded);
    }

    [Theory]
    [InlineData("1603", "info", "Contoso Agent 2.3.0 (x64) is still installed")]
    [InlineData("Remove-Entry $pkgOld[0]; 1603", "failed", "left without the app")]
    [InlineData("Remove-Entry $pkgOld[0]; Add-Entry @pkgNew; 1603", "warning", "even though the package reported a failure")]
    public void AFailedUpgradeSaysWhatIsStillInstalled(string upgrade, string status, string detail)
    {
        var report = Simulate(Agent(OlderVersionAction.Remove), Previous(), InstallOlder, upgrade, "throw 'The uninstall ran'");
        Assert.Equal("failed", Status(report, "Upgrade-exit"));
        Assert.Equal(status, Status(report, "upgrade-state"));
        Assert.Contains(detail, Detail(report, "upgrade-state"));
        Assert.Equal("skipped", Status(report, "Uninstall-exit"));
        Assert.False(report.Succeeded);
    }

    // ------------------------------------------------------------------ preparing it

    [Fact]
    public void ThePreviousPackageIsSharedReadOnlyAndNothingOfItIsCopied()
    {
        var project = Agent();
        var output = Output(project);
        var previous = Previous();
        File.WriteAllText(Path.Combine(previous, "Package", "old-payload.msi"), "OLD PAYLOAD");
        var before = Directory.GetFiles(previous, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.GetLastWriteTimeUtc);
        var package = Path.Combine(output, "Package");
        var sandbox = Path.Combine(output, "Sandbox");
        var lifecycle = File.ReadAllText(Path.Combine(sandbox, "Test-Lifecycle.wsb"));
        var runner = File.ReadAllText(Path.Combine(sandbox, "Run-Test.ps1"));

        var launcher = UpgradeTest.Prepare(project, previous, package, sandbox);

        var folders = XDocument.Load(launcher).Descendants("MappedFolder").Select(m => (Host: (string)m.Element("HostFolder")!, Sandbox: (string)m.Element("SandboxFolder")!, ReadOnly: (string)m.Element("ReadOnly")!)).ToList();
        Assert.Equal([(package, @"C:\Package", "true"), (Path.Combine(previous, "Package"), @"C:\PreviousPackage", "true"), (sandbox, @"C:\Packwright", "false")], folders);
        Assert.Contains(@"C:\Packwright\Run-UpgradeTest.ps1", File.ReadAllText(launcher));
        Assert.Empty(Directory.GetFiles(output, "old-payload.msi", SearchOption.AllDirectories));
        Assert.Equal(before, Directory.GetFiles(previous, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.GetLastWriteTimeUtc));
        Assert.Equal(["Test-Detection.ps1", "test-config.json"], Directory.GetFiles(Path.Combine(sandbox, "Previous")).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // The other tests keep their own launchers and script.
        Assert.Equal(lifecycle, File.ReadAllText(Path.Combine(sandbox, "Test-Lifecycle.wsb")));
        Assert.Equal(runner, File.ReadAllText(Path.Combine(sandbox, "Run-Test.ps1")));
        Assert.DoesNotContain("PreviousPackage", lifecycle);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(File.ReadAllText(Path.Combine(sandbox, UpgradeTest.RunnerFileName))));
    }

    [Fact]
    public async Task TheOldPayloadStaysOutOfTheNewArchive()
    {
        var work = TestPaths.NewTempDirectory();
        var toolkit = TestPaths.CreateToolkit();
        var previous = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var first = await PackageBuilder.BuildAsync(previous, new BuildOptions { ToolkitPath = toolkit, OutputPath = Path.Combine(work, "Old") });
        var project = Agent();
        project.Status.PreviousPackage = Path.Combine(work, "Old");
        project.Upgrade.LegacyApps.Add(new LegacyApp { Name = "Fabrikam Notes", Publisher = "Fabrikam" });
        var options = new BuildOptions { ToolkitPath = toolkit, OutputPath = Path.Combine(work, "New") };
        var build = await PackageBuilder.BuildAsync(project, options);
        project.Status.LastBuildId = build.BuildId;
        UpgradeTest.Prepare(project, Path.Combine(work, "Old"), build.PackagePath, build.SandboxPath);
        build = await PackageBuilder.BuildAsync(project, options);

        var extracted = Path.Combine(work, "Extracted");
        await IntuneWinPacker.ExtractAsync(build.IntuneWinFile, extracted);
        var payload = Path.GetFileName(TestPaths.NsisExe);
        Assert.True(File.Exists(Path.Combine(first.PackagePath, "Files", payload)));
        Assert.True(File.Exists(Path.Combine(extracted, "Files", Path.GetFileName(TestPaths.Msi))));
        Assert.Empty(Directory.GetFiles(extracted, payload, SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(Path.Combine(work, "New"), payload, SearchOption.AllDirectories));
    }

    [Fact]
    public void AMissingOrUnsuitablePreviousPackageIsRefused()
    {
        var project = Agent();
        var output = Output(project);
        string Refused(string folder) => Assert.Throws<InvalidOperationException>(() => UpgradeTest.Prepare(project, folder, Path.Combine(output, "Package"), Path.Combine(output, "Sandbox"))).Message;

        Assert.Contains("isn't at", Refused(Path.Combine(output, "Gone")));
        Assert.Contains("no built package", Refused(TestPaths.NewTempDirectory()));
        Assert.Contains("the package you're testing", Refused(output));
        Assert.Contains("the package you're testing", Refused(Path.Combine(output, "Package")));

        // A folder this package copies would carry the old installer into the new archive.
        var previous = Previous();
        project.Files.Add(new PackageFile { SourcePath = Path.GetDirectoryName(previous)!, IsDirectory = true });
        Assert.Contains("would end up in the new .intunewin", Refused(previous));
        Assert.False(File.Exists(Path.Combine(output, "Sandbox", "Test-Upgrade.wsb")));
    }

    [Fact]
    public void AnEarlierNameOfTheAppIsRecognisedByItsMsiCodes()
    {
        var previous = Previous("1.9.0", "Device Client", "Northwind");
        Assert.Equal(UpgradeExpectation.SideBySide, UpgradeTest.Expect(Agent(OlderVersionAction.Remove), PreviousPackage.Read(previous)));

        // The MSI has the same upgrade code, which is what Windows Installer and the package's own rules go by.
        var files = Directory.CreateDirectory(Path.Combine(previous, "Package", "Files")).FullName;
        File.Copy(TestPaths.Msi, Path.Combine(files, "client.msi"));
        File.WriteAllText(Path.Combine(files, "broken.msi"), "not an MSI");
        var package = PreviousPackage.Read(previous);
        Assert.Equal(UpgradeExpectation.Upgrade, UpgradeTest.Expect(Agent(OlderVersionAction.Remove), package));

        // For another app's package, a rule can name the product code of that MSI.
        var other = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        Assert.Equal(UpgradeExpectation.SideBySide, UpgradeTest.Expect(other, package));
        other.Upgrade.LegacyApps.Add(new LegacyApp { ProductCode = Current[0] });
        Assert.Equal(UpgradeExpectation.RemoveLegacy, UpgradeTest.Expect(other, package));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APackageIsReadFromItsScriptWithoutRunningIt(bool withSandbox)
    {
        var output = Previous("2.3.0", "Agent's \"new\"", "Contoso", withSandbox);
        var script = Path.Combine(output, "Package", "Invoke-AppDeployToolkit.ps1");
        var marker = Path.Combine(output, "ran.txt");
        File.AppendAllText(script, $"\nSet-Content -Path '{marker}' -Value 'ran'\n");
        var package = PreviousPackage.Read(output);
        Assert.Equal(("Contoso", "Agent's \"new\"", "2.3.0"), (package.Vendor, package.Name, package.Version));
        Assert.Equal(withSandbox, package.BuildId is not null);
        Assert.Equal(package.Fingerprint, PreviousPackage.Read(Path.Combine(output, "Package")).Fingerprint);
        Assert.False(File.Exists(marker));

        var project = Agent();
        var target = Output(project);
        UpgradeTest.Prepare(project, output, Path.Combine(target, "Package"), Path.Combine(target, "Sandbox"));
        var detection = File.ReadAllText(Path.Combine(target, "Sandbox", "Previous", "Test-Detection.ps1"));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(detection));
        Assert.Equal(!withSandbox, detection.Contains("A new entry in Installed apps", StringComparison.Ordinal));

        File.WriteAllText(Path.Combine(output, "Package", "extra.txt"), "x");
        Assert.NotEqual(package.Fingerprint, PreviousPackage.Read(output).Fingerprint);
    }

    // ------------------------------------------------------------------ results

    [Fact]
    public void AReportNamesBothPackagesAndStaysApartFromTheLifecycleResults()
    {
        var project = Agent(OlderVersionAction.Remove);
        project.Status.LastBuilt = DateTimeOffset.Parse("2026-12-25T09:00:00+00:00");
        var previousOutput = Previous();
        var previous = PreviousPackage.Read(previousOutput);
        var upgrade = Simulate(project, previousOutput, InstallOlder, ReplaceOlder);
        Assert.Equal((previous.Title, "2.3.0", previous.BuildId, previous.Fingerprint, previous.Folder),
            (upgrade.Previous!.App, upgrade.Previous.Version, upgrade.Previous.BuildId, upgrade.Previous.Fingerprint, upgrade.Previous.Folder));
        Assert.Equal((project.App.NameWithVersion, project.Status.LastBuildId), (upgrade.Target!.App, upgrade.Target.BuildId));
        Assert.Equal("Contoso Agent 2.3.0 → Agent 2.4.1", upgrade.InputsText);
        Assert.Equal(TestScenario.Upgrade, upgrade.ScenarioValue);

        // It never counts as the package's own test, for detection or for the removal remediation.
        Assert.Null(TestReport.LatestForBuild([upgrade], project.Status));
        Assert.Same(upgrade, TestReport.LatestUpgradeForBuild([upgrade], project.Status));
        Assert.Null(RemovalPlan.LatestTest(Path.GetDirectoryName(Path.GetDirectoryName(upgrade.Folder)), project));
        Assert.False(TestedApp.Remember(upgrade, project));
        var lifecycle = new TestReport { Scenario = "Lifecycle", BuildId = project.Status.LastBuildId, Finished = upgrade.Finished!.Value.AddHours(-1), Checks = [new TestCheck { Id = "a", Status = "passed" }] };
        Assert.Same(lifecycle, TestReport.LatestForBuild([upgrade, lifecycle], project.Status));
        Assert.Null(TestReport.LatestUpgradeForBuild([lifecycle], project.Status));
        project.Status.LastBuildId = Guid.NewGuid();
        Assert.Null(TestReport.LatestUpgradeForBuild([upgrade], project.Status));
    }

    [Fact]
    public void AnUpgradeTestLeavesTheStageAndFingerprintAlone()
    {
        var project = Agent();
        project.Status.LastBuilt = DateTimeOffset.Now;
        project.Status.LastBuildFingerprint = ProjectFingerprint.Compute(project, "SOURCES");
        project.Status.LastUpgradeTest = new UpgradeTestSummary { BuildId = project.Status.LastBuildId, Previous = "Contoso Agent 2.3.0", Passed = 9, Finished = DateTimeOffset.Now };
        Assert.Equal(WorkflowStage.Built, PackageWorkflow.Evaluate(project, [], "SOURCES").Stage);
        var copy = ProjectSerializer.Snapshot(project);
        Assert.Equal(("Contoso Agent 2.3.0", 9), (copy.Status.LastUpgradeTest!.Previous, copy.Status.LastUpgradeTest.Passed));
    }

    [Fact]
    public void ACleanupKeepsTheNewestUpgradeTestBesideTheLifecycleOnes()
    {
        var project = Agent();
        var sandbox = TestPaths.NewTempDirectory();
        string Write(string folder, string scenario, int hour)
        {
            var path = Directory.CreateDirectory(Path.Combine(sandbox, "Results", folder)).FullName;
            File.WriteAllText(Path.Combine(path, "results.json"), JsonSerializer.Serialize(new { scenario, appName = project.App.DisplayTitle, buildId = Guid.NewGuid(), finished = $"2026-12-20T{hour:00}:00:00+00:00", checks = new[] { new { id = "a", status = "passed" } } }));
            return path;
        }

        var lifecycle = Write("1", "Lifecycle", 9);
        var oldUpgrade = Write("2", "Upgrade", 10);
        var newUpgrade = Write("3", "Upgrade", 11);
        Assert.Equal([oldUpgrade], OutputCleanup.OldResults(project, sandbox, Guid.NewGuid()));
        Assert.True(Directory.Exists(lifecycle) && Directory.Exists(newUpgrade));
    }
}
