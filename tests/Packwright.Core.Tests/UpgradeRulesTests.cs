using System.Management.Automation;
using System.Management.Automation.Runspaces;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Models;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

/// <summary>The upgrade rules: what they match on a device, what the package then does, and the checks before a build.</summary>
public class UpgradeRulesTests
{
    private const string UpgradeCode = "{1A2B3C4D-5E6F-4A8B-9C0D-1E2F3A4B5C6D}";
    private const string OldCode = "{C70F1731-61FE-41E2-8A78-B237E4A4CD52}";

    private static PackageProject Agent(OlderVersionAction older = OlderVersionAction.Installer, NewerVersionAction newer = NewerVersionAction.Installer)
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Upgrade.Older = older;
        project.Upgrade.Newer = newer;
        return project;
    }

    private static List<ValidationIssue> Issues(PackageProject project, IssueArea area = IssueArea.Upgrade) =>
        ProjectValidator.Validate(project).Where(i => i.Area == area).ToList();

    /// <summary>An entry in Installed apps, as Get-ADTApplication returns it.</summary>
    public sealed record Installed(string DisplayName, string DisplayVersion, string? Publisher = "Contoso Ltd.", string? ProductCode = null, bool SameFamily = false,
        bool PerUser = false, bool Stuck = false, bool Complains = false, string? Key = null, bool StillDeletes = false)
    {
        public bool WindowsInstaller => ProductCode is not null;

        public string PSPath { get; } = $@"Microsoft.PowerShell.Core\Registry::{(PerUser ? "HKEY_CURRENT_USER" : "HKEY_LOCAL_MACHINE")}\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{Key ?? Guid.NewGuid().ToString()}";
    }

    /// <summary>
    /// Runs the install the package would run, against a toolkit that only knows <paramref name="installed"/>. Returns what
    /// it did in order: "uninstall X", "install" and "exit N", with the log at the end.
    /// </summary>
    private static (List<string> Did, string Log) Run(PackageProject project, params Installed[] installed)
    {
        project.Experience.InstallProgress.Enabled = false;
        var script = ScriptGenerator.Generate(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        var start = script.IndexOf("function Install-ADTDeployment", StringComparison.Ordinal);
        var install = script[start..script.IndexOf("function Uninstall-ADTDeployment", StringComparison.Ordinal)];
        using var ps = PowerShell.Create(InitialSessionState.CreateDefault2());
        ps.Runspace.SessionStateProxy.SetVariable("device", new List<Installed>(installed));
        ps.Runspace.SessionStateProxy.SetVariable("did", new List<string>());
        ps.Runspace.SessionStateProxy.SetVariable("log", new List<string>());
        ps.AddScript(UpgradeScript.Functions + "\n" + install + "\n" + """
            Set-StrictMode -Version 1
            $ErrorActionPreference = 'Stop'
            $adtSession = [pscustomobject]@{ InstallPhase = ''; DeploymentType = 'Install'; Code = 0 }
            $adtSession | Add-Member -MemberType ScriptMethod -Name GetExitCode -Value { $this.Code }
            $adtSession | Add-Member -MemberType ScriptMethod -Name SetExitCode -Value { param([int]$Code) $this.Code = $Code }
            function Write-ADTLogEntry($Message, $Severity) { $log.Add($Message) }
            function Close-ADTSession($ExitCode) { $did.Add("exit $ExitCode"); throw 'closed' }
            $script:busy = 0
            function Start-Sleep { if ($script:busy) { $script:busy--; if (!$script:busy) { $did.Add('its copy ended') } } }
            function Get-Process { if ($script:busy) { [pscustomobject]@{ Path = 'C:\Windows\TEMP\~nsu1.tmp\Un.exe' } } }
            function Test-Path($LiteralPath) { @($device | Where-Object { $_.PSPath -eq $LiteralPath }).Count -gt 0 }
            function Get-PackwrightRelatedProduct($UpgradeCode, [switch]$CurrentUser) { $device | Where-Object { $_.SameFamily } | ForEach-Object { $_.ProductCode } }
            function Get-ADTApplication($Name, $NameMatch, [guid[]]$ProductCode) {
                if ($NameMatch -and $NameMatch -ne 'Regex') { throw 'Unexpected match' }
                foreach ($app in @($device)) {
                    if ($Name -and $app.DisplayName -notmatch $Name) { continue }
                    if ($ProductCode -and (-not $app.ProductCode -or $ProductCode -notcontains [guid]$app.ProductCode)) { continue }
                    $app
                }
            }
            function Uninstall-ADTApplication {
                [CmdletBinding()] param([Parameter(ValueFromPipeline)]$InstalledApplication, $ArgumentList, $AdditionalArgumentList, [switch]$WaitForChildProcesses)
                process {
                    $did.Add(("uninstall $($InstalledApplication.DisplayName) $($InstalledApplication.DisplayVersion) $ArgumentList").Trim())
                    if ($InstalledApplication.Stuck) { throw 'The uninstaller returned 1603.' }
                    $null = $device.Remove($InstalledApplication)
                    if ($InstalledApplication.StillDeletes) { $script:busy = 3 }
                    if ($InstalledApplication.Complains) { $adtSession.SetExitCode(19); throw 'The uninstaller returned 19.' }
                }
            }
            function Start-ADTMsiProcess { $did.Add('install') }
            function Start-ADTProcess { $did.Add('install') }
            try { Install-ADTDeployment } catch { if ("$_" -ne 'closed') { throw } }
            if ($adtSession.GetExitCode()) { $did.Add("ended with $($adtSession.GetExitCode())") }
            $did
            """);
        var output = ps.Invoke<string>().ToList();
        Assert.Empty(ps.Streams.Error);
        return (output, string.Join("\n", (List<string>)ps.Runspace.SessionStateProxy.GetVariable("log")));
    }

    // ------------------------------------------------------------------ defaults

    [Fact]
    public void TheNewVersionWaitsUntilTheOldUninstallersCopyHasEnded()
    {
        var (did, _) = Run(Agent(OlderVersionAction.Remove), new Installed("Contoso Agent 2.3.0", "2.3.0", StillDeletes: true));
        Assert.Equal(["uninstall Contoso Agent 2.3.0 2.3.0", "its copy ended", "install"], did);
    }

    [Fact]
    public void TheInstallerHandlesEveryVersionUntilSomeoneChoosesARule()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        Assert.False(project.Upgrade.IsActive);
        Assert.Empty(UpgradePlan.For(project).Actions());
        Assert.Empty(Issues(project));
        var script = ScriptGenerator.Generate(project);
        Assert.DoesNotContain("Upgrade", script.Replace("-Upgrade", string.Empty), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["install"], Run(project, new Installed("Contoso Agent 2.3.0 (x64)", "2.3.0")).Did);
    }

    [Fact]
    public void RulesThatDoNothingLeaveEarlierBuildsCurrentAndActiveOnesNeedARebuild()
    {
        var project = Agent();
        var before = ProjectFingerprint.Compute(project, "SOURCES");
        project.Status.PreviousPackage = @"D:\Packages\Contoso Agent 2.3.0";
        Assert.Equal(before, ProjectFingerprint.Compute(project, "SOURCES"));
        var older = ProjectSerializer.Serialize(project);
        older = System.Text.RegularExpressions.Regex.Replace(older, "\\s*\"upgrade\": \\{[^}]*\\},", string.Empty);
        Assert.DoesNotContain("\"upgrade\"", older);
        Assert.Equal(before, ProjectFingerprint.Compute(ProjectSerializer.Deserialize(older), "SOURCES"));

        project.Upgrade.Older = OlderVersionAction.Remove;
        Assert.NotEqual(before, ProjectFingerprint.Compute(project, "SOURCES"));
    }

    [Fact]
    public void RulesSurviveSavingAndAnUpdateToTheNextInstaller()
    {
        var project = Agent(OlderVersionAction.Remove, NewerVersionAction.Skip);
        project.Upgrade.LegacyApps.Add(new LegacyApp { Name = "Fabrikam Agent", Publisher = "Fabrikam", FromVersion = "1.0", BelowVersion = "9.0", Arguments = "/S" });
        var copy = ProjectSerializer.Snapshot(project).Upgrade;
        Assert.Equal((OlderVersionAction.Remove, NewerVersionAction.Skip), (copy.Older, copy.Newer));
        var app = Assert.Single(copy.LegacyApps);
        Assert.Equal(("Fabrikam Agent", "Fabrikam", "1.0", "9.0", "/S"), (app.Name, app.Publisher, app.FromVersion, app.BelowVersion, app.Arguments));

        // The version bound follows the installer, so nobody has to change the rule for each release.
        project.Files[0].Analysis!.ProductVersion = "2.3.0";
        Assert.Equal("2.3.0", UpgradePlan.For(project).App.Below);
        var updated = InstallerUpdate.Preview(project, TestPaths.Msi, InstallerAnalyzer.Analyze(TestPaths.Msi)).Updated;
        Assert.Equal("2.4.1", UpgradePlan.For(updated).App.Below);
        Assert.Single(updated.Upgrade.LegacyApps);
    }

    // ------------------------------------------------------------------ on a device

    [Fact]
    public void AMissingAppIsInstalledAsUsual() =>
        Assert.Equal(["install"], Run(Agent(OlderVersionAction.Remove, NewerVersionAction.Stop)).Did);

    [Fact]
    public void AnOlderVersionIsRemovedBeforeTheInstall()
    {
        var (did, log) = Run(Agent(OlderVersionAction.Remove), new Installed("Contoso Agent 2.3.0 (x64)", "2.3.0", ProductCode: OldCode), new Installed("Contoso Agent 2.2.9", "v2.2.9"));
        Assert.Equal(["uninstall Contoso Agent 2.3.0 (x64) 2.3.0", "uninstall Contoso Agent 2.2.9 v2.2.9", "install"], did);
        Assert.Contains("Uninstalling [Contoso Agent 2.3.0 (x64)]", log);
    }

    [Fact]
    public void AnUninstallerThatWorksButReportsAProblemDoesNotMakeTheInstallFail()
    {
        // Chrome's ends with 19 when it worked.
        var (did, log) = Run(Agent(OlderVersionAction.Remove), new Installed("Contoso Agent 2.3.0", "2.3.0", Complains: true));
        Assert.Equal(["uninstall Contoso Agent 2.3.0 2.3.0", "install"], did);
        Assert.Contains("is gone, although its uninstaller reported a problem. The uninstaller returned 19.", log);
    }

    [Fact]
    public void AnMsiWithAnotherProductCodeAndNameIsFoundByItsUpgradeCode()
    {
        var project = Agent(OlderVersionAction.Remove);
        Assert.Equal([UpgradeCode], UpgradePlan.For(project).App.UpgradeCodes);
        Assert.Equal(["uninstall Agent Classic 1.9 1.9.0", "install"],
            Run(project, new Installed("Agent Classic 1.9", "1.9.0", Publisher: null, ProductCode: OldCode, SameFamily: true)).Did);
    }

    [Theory]
    [InlineData("2.4.1")]
    [InlineData("2.4.1.0")]
    [InlineData("v2.4.1 (x64)")]
    public void TheSameVersionIsReinstalledWithoutRemovingIt(string shown) =>
        Assert.Equal(["install"], Run(Agent(OlderVersionAction.Remove, NewerVersionAction.Stop), new Installed("Contoso Agent 2.4.1 (x64)", shown)).Did);

    [Theory]
    [InlineData(NewerVersionAction.Skip, "exit 0")]
    [InlineData(NewerVersionAction.Stop, "exit 69001")]
    [InlineData(NewerVersionAction.Installer, "install")]
    public void ANewerVersionIsLeftAloneReportedOrLeftToTheInstaller(NewerVersionAction action, string expected)
    {
        // An older copy beside the newer one stays too when the package doesn't install.
        var (did, _) = Run(Agent(OlderVersionAction.Installer, action), new Installed("Contoso Agent 2.3.0", "2.3.0"), new Installed("Contoso Agent 10.0", "10.0"));
        Assert.Equal([expected], did);
        did = Run(Agent(OlderVersionAction.Remove, action), new Installed("Contoso Agent 2.3.0", "2.3.0"), new Installed("Contoso Agent 10.0", "10.0")).Did;
        Assert.Equal(action == NewerVersionAction.Installer ? ["uninstall Contoso Agent 2.3.0 2.3.0", "install"] : [expected], did);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Release B")]
    [InlineData("99999999999.1")]
    public void AVersionThatCannotBeReadStopsThePackageBeforeAnythingChanges(string version)
    {
        var (did, log) = Run(Agent(OlderVersionAction.Remove), new Installed("Contoso Agent 2.2.0", "2.2.0"), new Installed("Contoso Agent", version));
        Assert.Equal(["exit 69002"], did);
        Assert.Contains("can't be read", log);
    }

    [Fact]
    public void AnEntryWithoutAPublisherIsAmbiguousAndStopsThePackage()
    {
        var (did, log) = Run(Agent(OlderVersionAction.Remove), new Installed("Contoso Agent 2.2.0", "2.2.0"), new Installed("Contoso Agent 2.3.0", "2.3.0", Publisher: " "));
        Assert.Equal(["exit 69002"], did);
        Assert.Contains("no publisher", log);
    }

    [Fact]
    public void AnAppThatNeverWritesAPublisherIsKnownByItsOwnKey()
    {
        var project = Agent(OlderVersionAction.Remove);
        project.Files[0].Analysis!.Entry = new DeclaredEntry { Key = "Contoso Agent", DisplayName = "Contoso Agent 2.4.1", DisplayVersion = "2.4.1" };

        Assert.Equal(["uninstall Contoso Agent 2.3.0 2.3.0", "install"], Run(project, new Installed("Contoso Agent 2.3.0", "2.3.0", Publisher: "", Key: "Contoso Agent")).Did);
        Assert.Equal(["exit 69002"], Run(project, new Installed("Contoso Agent 2.3.0", "2.3.0", Publisher: "", Key: "Another Agent")).Did);
    }

    [Fact]
    public void AVersionWithTextInFrontIsStillCompared() =>
        Assert.Equal(["uninstall Contoso Agent ad 2.3.0", "install"], Run(Agent(OlderVersionAction.Remove), new Installed("Contoso Agent", "ad 2.3.0")).Did);

    [Fact]
    public void UnrelatedAppsStay()
    {
        var (did, log) = Run(Agent(OlderVersionAction.Remove, NewerVersionAction.Stop),
            new Installed("Contoso Agent Helper", "1.0"), new Installed("Contoso Agent 1.0", "1.0", "Northwind Traders"), new Installed("Fabrikam Notes", "1.0", "Fabrikam"),
            new Installed("Contoso Agent 1.0", "1.0", PerUser: true));
        Assert.Equal(["install"], did);
        Assert.Contains("its publisher is [Northwind Traders]", log);
    }

    [Fact]
    public void AnOlderVersionThatStaysStopsTheInstall()
    {
        var (did, log) = Run(Agent(OlderVersionAction.Remove), new Installed("Contoso Agent 2.3.0", "2.3.0", Stuck: true));
        Assert.Equal(["uninstall Contoso Agent 2.3.0 2.3.0", "exit 69003"], did);
        Assert.Contains("still installed, so the new version wasn't installed. The uninstaller returned 1603.", log);
    }

    [Fact]
    public void ReplacedAppsAreRemovedWithinTheirVersionsWithTheirOwnSwitches()
    {
        var project = Agent();
        project.Upgrade.LegacyApps.Add(new LegacyApp { Name = "Fabrikam Agent", Publisher = "Fabrikam", FromVersion = "2.0", BelowVersion = "5.0", Arguments = "/VERYSILENT" });
        project.Upgrade.LegacyApps.Add(new LegacyApp { ProductCode = OldCode });
        Assert.DoesNotContain(Issues(project), i => i.Severity == IssueSeverity.Error);
        var (did, _) = Run(project,
            new Installed("Fabrikam Agent 1.9", "1.9", "Fabrikam, Inc."), new Installed("Fabrikam Agent 3.1 (x64)", "3.1", "Fabrikam, Inc."), new Installed("Fabrikam Agent 5.0", "5.0", "Fabrikam, Inc."),
            new Installed("Fabrikam Agent Viewer", "3.1", "Fabrikam, Inc."), new Installed("Old thing", "no version", null, OldCode), new Installed("Contoso Agent 2.3.0", "2.3.0"));
        Assert.Equal(["uninstall Fabrikam Agent 3.1 (x64) 3.1 /VERYSILENT", "uninstall Old thing no version", "install"], did);
    }

    [Fact]
    public void AnExeUsesTheSwitchesOfTheUninstallStepAndAnMsiCopyDoesNot()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        project.Upgrade.Older = OlderVersionAction.Remove;
        project.Uninstall.Main[0].Set("ArgumentList", "/S /KEEPDATA=1");
        var (did, _) = Run(project, new Installed("Fabrikam Notes 5.0", "5.0", "Fabrikam, Inc."), new Installed("Fabrikam Notes 4.0", "4.0", "Fabrikam, Inc.", OldCode));
        Assert.Equal(["uninstall Fabrikam Notes 5.0 5.0 /S /KEEPDATA=1", "uninstall Fabrikam Notes 4.0 4.0", "install"], did);
    }

    [Fact]
    public void AUserPackageOnlyLooksAtTheUsersOwnCopies()
    {
        var project = Agent(OlderVersionAction.Remove);
        project.Intune.InstallExperience = "user";
        Assert.Equal(["uninstall Contoso Agent 2.2.0 2.2.0", "install"],
            Run(project, new Installed("Contoso Agent 2.3.0", "2.3.0"), new Installed("Contoso Agent 2.2.0", "2.2.0", PerUser: true)).Did);
    }

    [Fact]
    public void TheCheckRunsBeforeAnyDialogAndTheRemovalAfterAppsAreClosed()
    {
        var project = Agent(OlderVersionAction.Remove, NewerVersionAction.Skip).WithProgressWindow();
        project.Experience.InstallWelcome.Mode = WelcomeMode.Always;
        project.Install.Pre.Add(StepCatalog.Create("custom", new Dictionary<string, string> { ["Script"] = "Write-ADTLogEntry 'own step'" }));
        var script = ScriptGenerator.Generate(project);
        int At(string text) => script.IndexOf(text, script.IndexOf("function Install-ADTDeployment", StringComparison.Ordinal), StringComparison.Ordinal);
        int[] order = [At("Get-PackwrightUpgradeApp -Rule"), At("Show-ADTInstallationWelcome"), At("Show-ADTInstallationProgress"), At("Remove-PackwrightUpgradeApp -Application"), At("own step"), At("Start-ADTMsiProcess")];
        Assert.DoesNotContain(-1, order.SkipLast(1));
        Assert.Equal(order.SkipLast(1).Order(), order.SkipLast(1));

        // Repair and uninstall never run the rules, so repairing the installed version still works.
        var others = script[script.IndexOf("function Uninstall-ADTDeployment", StringComparison.Ordinal)..];
        Assert.DoesNotContain("PackwrightUpgradeApp", others);
    }

    [Theory]
    [InlineData("it's `$(Remove-Item C:\\) \"quoted\"")]
    [InlineData("Fabrikam’s Agent")]
    public void TypedTextNeverBecomesACommand(string text)
    {
        var project = Agent();
        project.Upgrade.LegacyApps.Add(new LegacyApp { Name = text, Publisher = text, Arguments = text });
        var (did, _) = Run(project, new Installed(text, "1.0", text));
        Assert.Equal([$"uninstall {text} 1.0 {text}", "install"], did);
    }

    [Fact]
    public void TheToolkitHasTheParametersTheRulesUse()
    {
        var catalog = PsadtCommandCatalog.Default;
        Assert.True(catalog.Check("Get-ADTApplication", ["Name", "NameMatch"]).IsValid);
        Assert.True(catalog.Check("Get-ADTApplication", ["ProductCode"]).IsValid);
        Assert.True(catalog.Check("Uninstall-ADTApplication", ["InstalledApplication", "ArgumentList", "AdditionalArgumentList", "WaitForChildProcesses"]).IsValid);
        Assert.True(catalog.Check("Close-ADTSession", ["ExitCode"]).IsValid);
    }

    // ------------------------------------------------------------------ what people see before they build

    [Fact]
    public void ThePageShowsPublisherIdentityVersionsAndCommands()
    {
        var project = Agent(OlderVersionAction.Remove, NewerVersionAction.Stop);
        project.Upgrade.LegacyApps.Add(new LegacyApp { Name = "Fabrikam Agent", Publisher = "Fabrikam", BelowVersion = "5.0", Arguments = "/S" });
        var actions = UpgradePlan.For(project).Actions();
        Assert.Equal(["Stop when a newer Contoso Agent is installed", "Uninstall an older Contoso Agent first", "Uninstall Fabrikam Agent first"], actions.Select(a => a.Title));
        Assert.All(actions.Take(2), a =>
        {
            Assert.Equal("Contoso Ltd.", a.Publisher);
            Assert.Contains(UpgradeCode, a.Identity);
            Assert.Contains("named Contoso Agent", a.Identity);
        });
        Assert.Equal(["Newer than 2.4.1", "Older than 2.4.1", "Older than 5.0"], actions.Select(a => a.Versions));
        Assert.Contains("69001", actions[0].CommandText);
        Assert.Contains("msiexec.exe /x", actions[1].CommandText);
        Assert.Contains("its own uninstaller /S", actions[2].CommandText);
    }

    [Fact]
    public void RulesStayOutOfTheRemovalRemediation()
    {
        var project = Agent();
        var before = RemovalPlan.For(project);
        project.Upgrade.Older = OlderVersionAction.Remove;
        project.Upgrade.LegacyApps.Add(new LegacyApp { Name = "Fabrikam Agent", Publisher = "Fabrikam", ProductCode = OldCode });
        var after = RemovalPlan.For(project);
        Assert.Equal(before.Names, after.Names);
        Assert.Equal(before.ProductCodes, after.ProductCodes);
        Assert.Equal(before.UpgradeCodes, after.UpgradeCodes);
        Assert.DoesNotContain("Fabrikam", RemovalRemediation.RemediationScript(project, after));
        Assert.DoesNotContain(OldCode.Trim('{', '}'), RemovalRemediation.DetectionScript(project, after), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("", "", "", "", "", "Enter the name or the MSI product code")]
    [InlineData("Fabrikam Agent", "", "", "", "", "Enter the publisher of Fabrikam Agent")]
    [InlineData("Fabrikam*", "Fabrikam", "", "", "", "without * or ?")]
    [InlineData("Go", "Fabrikam", "", "", "", "too short")]
    [InlineData("Fabrikam Agent", "Fabrikam", "1234", "", "", "isn't a valid MSI product code")]
    [InlineData("Fabrikam Agent", "Fabrikam", "", "first", "", "'first', must look like 1.2.3")]
    [InlineData("Fabrikam Agent", "Fabrikam", "", "5.0", "2.0", "No version of Fabrikam Agent")]
    [InlineData("Contoso Agent 1.0", "Contoso", "", "", "", "is the app in this package")]
    public void ARuleThatDoesNotSayExactlyWhichAppStopsTheBuild(string name, string publisher, string code, string from, string below, string message)
    {
        var project = Agent();
        var app = new LegacyApp { Name = name, Publisher = publisher, ProductCode = code, FromVersion = from, BelowVersion = below };
        project.Upgrade.LegacyApps.Add(app);
        var issue = Assert.Single(Issues(project));
        Assert.Equal(IssueSeverity.Error, issue.Severity);
        Assert.Contains(message, issue.Message);
        Assert.Same(app, issue.Target);
    }

    [Fact]
    public void AnAppThatCannotBeIdentifiedOrComparedStopsTheBuild()
    {
        var project = ProjectFactory.CreateEmpty();
        project.App.Name = "Contoso Agent";
        project.Upgrade.Older = OlderVersionAction.Remove;
        Assert.Contains(Issues(project), i => i.Severity == IssueSeverity.Error && i.Message.Contains("Enter the publisher"));
        Assert.Contains(Issues(project), i => i.Severity == IssueSeverity.Error && i.Message.Contains("Enter the app's version"));
        project.App.Vendor = "Contoso";
        project.App.Version = "Release B";
        Assert.Contains("can't tell which version", Assert.Single(Issues(project)).Message);
        project.App.Version = "2.4.1";
        Assert.Empty(Issues(project));
    }

    [Fact]
    public void AnExeWarnsUntilATestShowsItsVersion()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        project.Upgrade.Older = OlderVersionAction.Remove;
        Assert.Contains("Run a full lifecycle test", Assert.Single(Issues(project)).Message);
        project.Files[0].Analysis!.InstalledApp = new InstalledAppRecord { DisplayName = "Fabrikam Notes", DisplayVersion = "5.2", Publisher = "Fabrikam, Inc." };
        Assert.Empty(Issues(project));
        Assert.Equal("5.2", UpgradePlan.For(project).App.Below);
    }

    [Fact]
    public void LeavingANewerVersionAloneNeedsDetectionThatFindsIt()
    {
        var project = Agent(newer: NewerVersionAction.Skip);
        Assert.Contains("MSI product code", Assert.Single(Issues(project)).Message);
        project.Detection.Rules[0] = DetectionSuggestions.Create(project, DetectionKind.UninstallEntry).Rule;
        Assert.Empty(Issues(project));
        project.Detection.Rules[0].Operator = ComparisonOperator.Equal;
        Assert.Contains("doesn't accept later versions", Assert.Single(Issues(project)).Message);
        project.Upgrade.Newer = NewerVersionAction.Stop;
        Assert.Empty(Issues(project));
    }

    [Fact]
    public void RemovingTheSameAppTwiceIsPointedOut()
    {
        var project = Agent(OlderVersionAction.Remove);
        project.Publishing.History.Add(new PublishedApp { AppId = Guid.NewGuid().ToString(), DisplayName = "Contoso Agent", Version = "2.3.0", BuildId = Guid.NewGuid(), PublishedAt = DateTimeOffset.Now });
        Assert.Empty(Issues(project));
        project.Publishing.UninstallPrevious = true;
        Assert.Contains("Intune already uninstalls Contoso Agent 2.3.0", Assert.Single(Issues(project)).Message);
        project.Publishing.SupersedePrevious = false;
        Assert.Empty(Issues(project));

        project.Install.Pre.Add(StepCatalog.Create("uninstall-app", new Dictionary<string, string> { ["Name"] = "Contoso Agent" }));
        Assert.Contains("A step before the install already uninstalls Contoso Agent", Assert.Single(Issues(project)).Message);
        project.Upgrade.Older = OlderVersionAction.Installer;
        project.Upgrade.Newer = NewerVersionAction.Stop;
        Assert.Empty(Issues(project));
    }

    [Fact]
    public void WindowsHandlesTheVersionsOfAnMsixPackage()
    {
        var project = ProjectFactory.CreateEmpty();
        ProjectFactory.AddInstaller(project, "Agent.msix", new InstallerAnalysis { Kind = InstallerKind.Msix, ProductName = "Contoso Agent", ProductVersion = "2.4.1.0", PackageIdentityName = "Contoso.Agent", PackagePublisher = "Contoso" }, true);
        project.Upgrade.Older = OlderVersionAction.Remove;
        Assert.Contains("MSIX", Assert.Single(Issues(project)).Message);
        project.Upgrade.Older = OlderVersionAction.Installer;
        project.Upgrade.LegacyApps.Add(new LegacyApp { Name = "Contoso Agent Desktop", Publisher = "Contoso" });
        Assert.Empty(Issues(project));
    }

    [Theory]
    [InlineData("/S", "/S", "uninstalling would install the app again")]
    [InlineData("", "", "without any arguments")]
    [InlineData("/S  /norestart", " /s /NORESTART", "uninstalling would install the app again")]
    [InlineData("/S", "/uninstall /S", null)]
    public void TheSameExeCommandForInstallAndUninstallIsPointedOut(string install, string uninstall, string? message)
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        project.Install.Main[0].Set("ArgumentList", install);
        project.Uninstall.Main.Clear();
        project.Uninstall.Main.Add(StepCatalog.Create("exe", new Dictionary<string, string> { ["FilePath"] = @"$($adtSession.DirFiles)\" + project.Files[0].FileName.ToUpperInvariant(), ["ArgumentList"] = uninstall }));
        var found = Issues(project, IssueArea.Uninstall).Where(i => i.Message.Contains("both run")).ToList();
        if (message is null)
        {
            Assert.Empty(found);
        }
        else
        {
            Assert.Contains(message, Assert.Single(found).Message);
            Assert.Equal(IssueSeverity.Warning, found[0].Severity);
        }
    }

    [Fact]
    public void ImportingAPackageWithRulesSaysToChooseThemAgain()
    {
        var project = Agent(OlderVersionAction.Remove, NewerVersionAction.Skip);
        var result = ScriptImporter.ImportText(ScriptGenerator.Generate(project));
        Assert.True(result.Success);
        Assert.Contains("Deployment → Upgrade", Assert.Single(result.Messages, m => m.Severity == IssueSeverity.Warning && m.Message.Contains("upgrade")).Message);
        Assert.Empty(result.Project.Install.Pre);
        Assert.Equal("msi", Assert.Single(result.Project.Install.Main).Type);
        Assert.False(result.Project.Upgrade.IsActive);
    }
}
