using System.Text.Json;
using Packwright.App.ViewModels;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;
using Packwright.Core.Workflow;

namespace Packwright.Core.Tests;

/// <summary>The Upgrade tab under Deployment, and the upgrade test on Build &amp; test, as people use them.</summary>
public class UpgradeWorkflowTests
{
    private static UpgradePageViewModel OpenUpgrade(AppHarness app)
    {
        app.Vm.GoToSection("upgrade");
        var hub = Assert.IsType<DeploymentHubViewModel>(app.Vm.CurrentPage);
        Assert.True(hub.IsUpgradeTab);
        return hub.Upgrade;
    }

    private static BuildPageViewModel OpenTest(AppHarness app)
    {
        app.Vm.GoToSection("upgrade-test");
        var build = Assert.IsType<BuildPageViewModel>(app.Vm.CurrentPage);
        Assert.True(build.IsTestTab);
        Assert.True(build.IsUpgradeScenario);
        return build;
    }

    /// <summary>The output folder of an earlier build, as far as the test page reads it.</summary>
    private static string PreviousOutput(AppHarness app, string version = "2.3.0")
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.App.Version = version;
        var output = Path.Combine(app.Work, "Agent " + version);
        var package = Directory.CreateDirectory(Path.Combine(output, "Package")).FullName;
        File.WriteAllBytes(Path.Combine(package, IntuneArtifacts.SetupFile), [0x4D, 0x5A]);
        File.WriteAllText(Path.Combine(package, "Invoke-AppDeployToolkit.ps1"), ScriptGenerator.Generate(project));
        var sandbox = Path.Combine(output, "Sandbox");
        SandboxConfig.WriteFiles(project, package, sandbox, sandbox, Guid.NewGuid());
        return output;
    }

    private static async Task<BuildPageViewModel> BuildAsync(AppHarness app)
    {
        app.Dialogs.SavePath = Path.Combine(app.Work, "Projects", "Agent.pwproj");
        app.Vm.GoToSection("build");
        var build = Assert.IsType<BuildPageViewModel>(app.Vm.CurrentPage);
        await build.BuildCommand.ExecuteAsync(null);
        Assert.Null(build.BuildError);
        Assert.True(build.IsBuiltForCurrentVersion);
        return build;
    }

    [Fact]
    public async Task ChoosingRulesChangesTheScriptAndTheRoute()
    {
        using var app = new AppHarness();
        var project = await app.CreateAsync(TestPaths.Msi);
        var page = OpenUpgrade(app);
        Assert.Equal(OlderVersionAction.Installer, page.SelectedOlder!.Value);
        Assert.Equal(NewerVersionAction.Installer, page.SelectedNewer!.Value);
        Assert.Contains("Recommended", page.SelectedOlder.Description);
        Assert.False(page.HasActions);
        Assert.False(page.HasIssues);

        page.SelectedOlder = page.OlderChoices[1];
        page.SelectedNewer = page.NewerChoices[2];
        Assert.Equal((OlderVersionAction.Remove, NewerVersionAction.Stop), (project.Upgrade.Older, project.Upgrade.Newer));
        Assert.Equal(2, page.Actions.Count);
        Assert.True(app.Vm.IsDirty);
        Assert.Contains("Remove-PackwrightUpgradeApp", ScriptGenerator.Generate(project));

        var install = app.OpenFlow(DeploymentType.Install);
        var route = install.Phases[0].ToolkitBefore;
        Assert.Equal("Check installed versions", route[0].Title);
        Assert.Contains(route, a => a.Title == "Uninstall what it replaces" && a.Detail.Contains("Contoso Agent before 2.4.1"));
        install.EditToolkitActionCommand.Execute(route[0]);
        Assert.True(Assert.IsType<DeploymentHubViewModel>(app.Vm.CurrentPage).IsUpgradeTab);
        Assert.DoesNotContain(app.OpenFlow(DeploymentType.Uninstall).Phases[0].ToolkitBefore, a => a.Upgrade);

        page = OpenUpgrade(app);
        page.SelectedOlder = page.OlderChoices[0];
        page.SelectedNewer = page.NewerChoices[0];
        Assert.False(project.Upgrade.IsActive);
        Assert.False(page.HasActions);
    }

    [Fact]
    public async Task AReplacedAppShowsItsProblemsInItsRowUntilItIsComplete()
    {
        using var app = new AppHarness();
        var project = await app.CreateAsync(TestPaths.Msi);
        var page = OpenUpgrade(app);
        page.AddLegacyAppCommand.Execute(null);
        var row = Assert.Single(page.LegacyApps);
        Assert.Contains("Enter the name", row.Problems);
        Assert.False(page.HasIssues);
        var hub = Assert.IsType<DeploymentHubViewModel>(app.Vm.CurrentPage);
        Assert.True(hub.UpgradeHasErrors);
        Assert.False(hub.InstallHasErrors);

        // The problem opens this tab from anywhere, and stops the build.
        app.Vm.GoToSection("overview");
        app.Vm.GoTo(app.Vm.Session!.Issues.First(i => i.Area == IssueArea.Upgrade));
        Assert.True(hub.IsUpgradeTab);
        Assert.Equal("upgrade", app.Vm.Session.Workflow!.Next!.Key);

        row.Name = "Fabrikam Agent";
        row.Publisher = "Fabrikam";
        row.BelowVersion = "5.0";
        app.Vm.RefreshSession();
        Assert.False(row.HasProblems);
        Assert.Equal("Remove Fabrikam Agent from the list", row.RemoveLabel);
        Assert.Equal("Older than 5.0", Assert.Single(page.Actions).Versions);
        Assert.Equal("Fabrikam Agent", Assert.Single(project.Upgrade.LegacyApps).Name);

        row.RemoveCommand.Execute(null);
        Assert.Empty(project.Upgrade.LegacyApps);
        Assert.False(page.HasLegacyApps);
        Assert.False(page.HasActions);
    }

    [Fact]
    public async Task ThePageKeepsTheThreeKindsOfUpgradeApart()
    {
        using var app = new AppHarness();
        var project = await app.CreateAsync(TestPaths.Msi);
        var page = OpenUpgrade(app);
        Assert.Contains("nothing to supersede", page.IntuneText);
        Assert.Same(app.Vm.UpdateInstallerCommand, page.UpdateInstallerCommand);

        project.Publishing.History.Add(new PublishedApp { AppId = Guid.NewGuid().ToString(), DisplayName = "Agent", Version = "2.3.0", BuildId = Guid.NewGuid(), PublishedAt = DateTimeOffset.Now });
        app.Vm.RefreshSession();
        Assert.Contains("lets the next version update Agent 2.3.0 in place", page.IntuneText);
        page.SelectedOlder = page.OlderChoices[1];
        Assert.False(page.HasIssues);

        project.Publishing.UninstallPrevious = true;
        app.Vm.RefreshSession();
        Assert.Contains("Intune uninstalls Agent 2.3.0 before", page.IntuneText);
        Assert.Contains("Intune already uninstalls Agent 2.3.0", Assert.Single(page.Issues).Message);
        page.OpenPublishCommand.Execute(null);
        var build = Assert.IsType<BuildPageViewModel>(app.Vm.CurrentPage);
        Assert.True(build.IsPublishTab);
        Assert.Contains("uninstalls Agent 2.3.0 itself", build.DuplicateRemovalText);
        build.UninstallPrevious = false;
        Assert.False(build.HasDuplicateRemoval);
    }

    [Fact]
    public async Task WindowsComparesMsixVersionsSoThePageOffersNoChoice()
    {
        using var app = new AppHarness();
        var project = await app.CreateAsync(TestPaths.Msi);
        project.Files[0].Analysis!.Kind = InstallerKind.Msix;
        app.Vm.RefreshSession(force: true);
        var page = OpenUpgrade(app);
        Assert.False(page.CanCheckVersions);
    }

    [Fact]
    public async Task AnUpgradeTestNeedsAPreviousPackageAndRemembersIt()
    {
        using var app = new AppHarness();
        var project = await app.CreateAsync(TestPaths.Msi);
        await BuildAsync(app);
        var fingerprint = project.Status.LastBuildFingerprint;
        var build = OpenTest(app);
        Assert.Equal([TestScenario.Lifecycle, TestScenario.Interactive, TestScenario.Upgrade], build.Scenarios.Select(s => s.Scenario));
        Assert.False(build.HasPrevious);
        Assert.False(build.CanRunTest);

        // A folder without a package, then the package being tested, then an earlier one.
        app.Dialogs.FolderPath = app.Work;
        await build.ChoosePreviousCommand.ExecuteAsync(null);
        Assert.Contains("no built package", build.PreviousProblem);
        app.Dialogs.FolderPath = project.Status.LastBuildOutput;
        await build.ChoosePreviousCommand.ExecuteAsync(null);
        Assert.Contains("the package you're testing", build.PreviousProblem);
        Assert.Empty(project.Status.PreviousPackage);
        app.Dialogs.FolderPath = PreviousOutput(app);
        await build.ChoosePreviousCommand.ExecuteAsync(null);
        Assert.False(build.HasPreviousProblem);
        Assert.Equal("Agent 2.3.0", build.PreviousTitle);
        Assert.Equal("The installer should replace Agent 2.3.0 with Agent 2.4.1.", build.ExpectationText);
        Assert.Equal(build.CanUseSandbox, build.CanRunTest);

        // The choice is saved with the project, and needs no rebuild.
        Assert.False(app.Vm.IsDirty);
        Assert.True(build.IsBuiltForCurrentVersion);
        Assert.Equal(fingerprint, project.Status.LastBuildFingerprint);
        Assert.Equal(Path.Combine(app.Dialogs.FolderPath, "Package"), ProjectSerializer.Load(app.Dialogs.SavePath!).Status.PreviousPackage);
        Assert.True(await build.PrepareUpgradeTestAsync(build.SandboxPath!));
        Assert.True(File.Exists(Path.Combine(build.SandboxPath!, "Test-Upgrade.wsb")));

        // A package that's gone is noticed before Windows Sandbox starts.
        Directory.Delete(app.Dialogs.FolderPath, recursive: true);
        Assert.False(await build.PrepareUpgradeTestAsync(build.SandboxPath!));
        Assert.Contains("Choose it again", build.TestResult);
        Assert.False(build.HasPrevious);
        Assert.False(build.CanRunTest);
    }

    [Theory]
    [InlineData("2.3.0", OlderVersionAction.Remove, NewerVersionAction.Installer, "should uninstall Agent 2.3.0, then install")]
    [InlineData("2.4.1", OlderVersionAction.Remove, NewerVersionAction.Installer, "simply be installed again")]
    [InlineData("3.0", OlderVersionAction.Remove, NewerVersionAction.Skip, "leave it alone and finish")]
    [InlineData("3.0", OlderVersionAction.Remove, NewerVersionAction.Stop, "stop with exit code 69001")]
    [InlineData("3.0", OlderVersionAction.Installer, NewerVersionAction.Installer, "shows what the installer does")]
    [InlineData("Release B", OlderVersionAction.Installer, NewerVersionAction.Installer, "can't be compared")]
    public void TheExpectationFollowsTheVersionsAndTheRules(string version, OlderVersionAction older, NewerVersionAction newer, string text)
    {
        using var app = new AppHarness();
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Upgrade.Older = older;
        project.Upgrade.Newer = newer;
        Assert.Contains(text, UpgradeTest.Describe(project, PreviousPackage.Read(PreviousOutput(app, version))));
    }

    [Fact]
    public async Task UpgradeResultsAreShownWithBothPackagesAndRecordedApartFromTheLifecycleTest()
    {
        using var app = new AppHarness();
        var project = await app.CreateAsync(TestPaths.Msi);
        var build = await BuildAsync(app);
        build.NoteTestStarted();
        build.OnShown();
        Assert.Contains("is starting", build.TestResult);
        var folder = Directory.CreateDirectory(Path.Combine(build.SandboxPath!, "Results", "20261225-101500-Upgrade")).FullName;
        File.WriteAllText(Path.Combine(folder, "results.json"), JsonSerializer.Serialize(new
        {
            buildId = project.Status.LastBuildId,
            scenario = "Upgrade",
            appName = project.App.DisplayTitle,
            expected = "Upgrade",
            previous = new { app = "Agent 2.3.0", version = "2.3.0", fingerprint = "ABC" },
            target = new { app = "Agent 2.4.1", version = "2.4.1", buildId = project.Status.LastBuildId },
            started = DateTimeOffset.Now.AddMinutes(-3),
            finished = DateTimeOffset.Now,
            checks = new[] { new { id = "upgrade-version", title = "New version is installed", status = "passed" }, new { id = "uninstall-leftovers", title = "Uninstall leaves nothing behind", status = "warning" } },
            leftovers = new[] { @"C:\ProgramData\Contoso Agent\" },
        }));
        app.Vm.GoToSection("overview");
        build = OpenTest(app);

        // Results are recorded once the package's own files have been looked at.
        for (var i = 0; i < 500 && project.Status.LastUpgradeTest is null; i++)
        {
            await Task.Delay(20);
        }

        Assert.Empty(build.TestResult);
        Assert.Equal("Agent 2.3.0 → Agent 2.4.1", build.SelectedReportInputs);
        Assert.StartsWith("Upgrade from a previous version:", build.SelectedReportHeadline);
        Assert.Null(project.Status.LastTest);
        Assert.Equal(("Agent 2.3.0", "ABC", "Agent 2.4.1", 1), (project.Status.LastUpgradeTest!.Previous, project.Status.LastUpgradeTest.PreviousFingerprint, project.Status.LastUpgradeTest.Target, project.Status.LastUpgradeTest.Passed));
        Assert.Equal(WorkflowStage.Built, app.Vm.Session!.Workflow!.Stage);
        Assert.False(app.Vm.IsDirty);

        // Leftovers of an upgrade can come from the old version, so nothing is added to the uninstall without asking.
        Assert.Empty(project.Uninstall.Post);
        Assert.True(build.HasLeftoverReview);
        var page = OpenUpgrade(app);
        Assert.Contains("Agent 2.3.0 → Agent 2.4.1: passed with 1 warning", page.TestText);
        Assert.Equal("Warning", page.TestTone);
        project.Upgrade.Older = OlderVersionAction.Remove;
        app.Vm.RefreshSession();
        Assert.Contains("with an earlier build", page.TestText);
    }
}
