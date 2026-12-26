using Packwright.App.ViewModels;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

/// <summary>What a package made by an earlier release lacks, and the button that adds it.</summary>
public class EarlierProjectTests
{
    private const string Wait = "WaitUntilRemoved";

    private static List<ValidationIssue> Fixable(PackageProject project) =>
        ProjectValidator.Validate(project, checkFilesOnDisk: false).Where(i => i.Fix is not null).ToList();

    private static PackageProject Create(InstallerAnalysis analysis)
    {
        KnownInstallers.Apply(analysis);
        var project = ProjectFactory.CreateEmpty();
        ProjectFactory.AddInstaller(project, @"C:\Installers\" + analysis.FileName, analysis, populateMetadata: true);
        return project;
    }

    private static InstallerAnalysis Notes(string uninstallType = "") => new()
    {
        Kind = InstallerKind.Exe, Framework = InstallerFramework.Nsis, FileName = "notes.exe", ProductName = "Notes",
        SilentInstallArgs = "/S", SilentUninstallArgs = "/S", KnownUninstallType = uninstallType,
    };

    private static InstallerAnalysis Xampp() => new()
    {
        Kind = InstallerKind.Exe, Framework = InstallerFramework.InstallBuilder, FileName = "xampp.exe", ProductName = "XAMPP", CompanyName = "Apache Friends",
    };

    /// <summary>The project as an earlier release saved it, read again by this one.</summary>
    private static PackageProject Earlier(InstallerAnalysis analysis)
    {
        var project = Create(analysis);
        project.Install.Post.Clear();
        project.Uninstall.Pre.Clear();
        project.Uninstall.Main.Single().Values.Remove(Wait);
        project.Files[0].Analysis!.KnownApp = string.Empty;
        return ProjectSerializer.Deserialize(ProjectSerializer.Serialize(project));
    }

    [Fact]
    public void NewPackagesHaveNothingToCatchUpOn()
    {
        Assert.Empty(Fixable(Create(Notes())));
        Assert.Empty(Fixable(Create(Xampp())));
        Assert.Empty(Fixable(ProjectFactory.CreateFromInstaller(TestPaths.Msi)));
        Assert.Empty(Fixable(ProjectFactory.CreateFromInstaller(TestPaths.NsisExe)));
    }

    [Fact]
    public void AnUninstallFromAnEarlierReleaseCanBeMadeToWaitUntilTheAppIsGone()
    {
        var project = Earlier(Notes());
        var issue = Assert.Single(Fixable(project));
        Assert.Equal((IssueSeverity.Warning, IssueArea.Uninstall), (issue.Severity, issue.Area));
        Assert.Same(project.Uninstall.Main[0], issue.Step);
        Assert.Equal("Uninstall › Main: the uninstaller can end while Notes is still being removed, and Intune then still finds it. Turn on Wait until the app is gone.", issue.Message);
        Assert.DoesNotContain("$waited", ScriptGenerator.Generate(project), StringComparison.Ordinal);

        issue.Fix!.Apply(project, issue.Step);
        Assert.Contains("for ($waited = 0;", ScriptGenerator.Generate(project), StringComparison.Ordinal);
        Assert.Equal(ScriptGenerator.Generate(Create(Notes())), ScriptGenerator.Generate(project));
        Assert.Empty(Fixable(project));
    }

    [Theory]
    [InlineData("EXE", "", true)]
    [InlineData("exe", "MSI", true)]
    [InlineData("MSI", "", false)]
    [InlineData("", "", true)]
    [InlineData("All", "", true)]
    [InlineData("", "MSI", false)]
    public void OnlyUninstallersThatMayEndEarlyAreAskedToWait(string type, string installerRemovedBy, bool suggested)
    {
        var project = Earlier(Notes(installerRemovedBy));
        project.Uninstall.Main[0].Set("ApplicationType", type);
        Assert.Equal(suggested, Fixable(project).Count == 1);
    }

    [Fact]
    public void AStepThatWaitsRunsNothingOrFindsNothingIsLeftAlone()
    {
        void Leaves(Action<Step> change)
        {
            var project = Earlier(Notes());
            change(project.Uninstall.Main[0]);
            Assert.Empty(Fixable(project));
        }

        Leaves(s => s.Set("WaitForChildProcesses", "true"));
        Leaves(s => s.Enabled = false);
        Leaves(s => s.Set("Name", string.Empty));

        // An MSI package that also removes something without saying which kind it is.
        var msi = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        msi.Install.Pre.Add(StepCatalog.Create("uninstall-app", new Dictionary<string, string> { ["Name"] = "Old Agent" }));
        Assert.Empty(Fixable(msi));

        // Before an install, an old app that's still being removed can take the new one's files with it.
        msi.Install.Pre[0].Set("ApplicationType", "EXE");
        var issue = Assert.Single(Fixable(msi));
        Assert.Equal(IssueArea.Install, issue.Area);
        Assert.Contains("the next steps then start too early", issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARemediationWithoutAPackageWaitsByItself()
    {
        var project = Earlier(Notes());
        project.RemediationOnly = true;
        Assert.Empty(Fixable(project));
    }

    [Fact]
    public void AnXamppPackageFromAnEarlierReleaseGetsItsRepairOnce()
    {
        var project = Earlier(Xampp());
        project.Uninstall.Main[0].Set(Wait, "true");
        var issue = Assert.Single(Fixable(project));
        Assert.Equal((IssueArea.Install, (Step?)null), (issue.Area, issue.Step));
        Assert.StartsWith("XAMPP's installer", issue.Message, StringComparison.Ordinal);

        issue.Fix!.Apply(project, null);
        issue.Fix.Apply(project, null);
        var added = Assert.Single(project.Install.Post);
        var fresh = Create(Xampp());
        foreach (var (expected, actual) in new[] { (Assert.Single(fresh.Install.Post), added), (Assert.Single(fresh.Uninstall.Pre), Assert.Single(project.Uninstall.Pre)) })
        {
            Assert.Equal((expected.Type, expected.Get("Script"), expected.Note, expected.ContinueOnError), (actual.Type, actual.Get("Script"), actual.Note, actual.ContinueOnError));
        }

        Assert.Empty(Fixable(project));

        // A package that only repairs after its own install misses the copies that are there already.
        project.Uninstall.Pre.Clear();
        Assert.Single(Fixable(project)).Fix!.Apply(project, null);
        Assert.Equal((1, 1), (project.Install.Post.Count, project.Uninstall.Pre.Count));

        // Someone who changed it or turned it off knows about it.
        added.Set("Script", added.Get("Script").Replace("'mysql_stop.bat'", "'mysql_stop.bat', 'filezilla_stop.bat'", StringComparison.Ordinal).Replace("\n", "\r", StringComparison.Ordinal));
        added.Enabled = false;
        Assert.Empty(Fixable(project));
    }

    [Fact]
    public void EveryRepairInTheListStartsWithTheLineItsKnownBy()
    {
        Assert.All(KnownInstallers.All.Where(k => k.AfterInstall.Length > 0), k =>
        {
            Assert.StartsWith("# ", k.AfterInstall[0], StringComparison.Ordinal);
            Assert.NotEmpty(k.AfterInstallNote);
        });
    }

    [Fact]
    public async Task TheButtonMakesTheChangeInTheOpenProject()
    {
        using var app = new AppHarness();
        var project = await app.CreateAsync(TestPaths.NsisExe);
        var step = Assert.Single(project.Uninstall.Main);
        step.Set(Wait, null);
        app.Vm.RefreshSession(force: true);

        app.Vm.GoToSection("overview");
        var overview = Assert.IsType<OverviewPageViewModel>(app.Vm.CurrentPage);
        var item = Assert.Single(overview.AttentionIssues, i => i.Issue.Fix is not null);
        Assert.Equal("Turn on", item.ActionLabel);
        Assert.StartsWith("Turn on: ", item.ActionName, StringComparison.Ordinal);

        overview.GoToIssueCommand.Execute(item);
        Assert.True(step.GetBool(Wait));
        Assert.Same(overview, app.Vm.CurrentPage);
        Assert.DoesNotContain(overview.AttentionIssues, i => i.Issue.Fix is not null);
        Assert.Equal("The step now waits until the app is gone. Build and test the package again.", app.Vm.Toast);

        // Other problems still open the place where they can be fixed.
        step.Set("Name", null);
        app.Vm.RefreshSession(force: true);
        item = Assert.Single(overview.AttentionIssues, i => i.Issue.Step == step);
        Assert.Equal("Fix", item.ActionLabel);
        overview.GoToIssueCommand.Execute(item);
        Assert.IsType<DeploymentHubViewModel>(app.Vm.CurrentPage);
    }

    [Fact]
    public async Task TheStepOffersItToo_AndRemembersWhenItsTurnedOff()
    {
        using var app = new AppHarness();
        var project = await app.CreateAsync(TestPaths.NsisExe);
        project.Uninstall.Main[0].Set(Wait, null);
        app.Vm.RefreshSession(force: true);
        var flow = app.OpenFlow(DeploymentType.Uninstall);
        var row = flow.SelectedStep!;
        var field = row.Fields.Single(f => f.Definition.Name == Wait);
        Assert.Equal((true, "Turn on", false), (row.HasFix, row.FixLabel, field.IsVisible));

        flow.FixProblemCommand.Execute(null);
        Assert.Same(row, flow.SelectedStep);
        Assert.Equal((false, false, true, true), (row.HasFix, row.HasFormProblems, field.IsOn, field.IsVisible));

        field.IsOn = false;
        app.Vm.RefreshSession(force: true);
        Assert.Equal((false, false, true), (row.HasFix, field.IsOn, field.IsVisible));
        Assert.Equal("false", row.Step.Get(Wait));
        var copy = ProjectSerializer.Deserialize(ProjectSerializer.Serialize(project));
        Assert.Empty(Fixable(copy));
        Assert.DoesNotContain("$waited", ScriptGenerator.Generate(copy), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheTabsCountTheStepsAFixAddsBeforeTheyreOpened()
    {
        using var app = new AppHarness();
        var project = await app.CreateAsync(TestPaths.NsisExe);
        app.OpenFlow(DeploymentType.Install);
        var hub = Assert.IsType<DeploymentHubViewModel>(app.Vm.CurrentPage);
        Assert.Equal(("Install (1)", "Uninstall (1)"), (hub.InstallTabLabel, hub.UninstallTabLabel));
        (project.Files[0].Analysis!.ProductName, project.Files[0].Analysis!.CompanyName) = ("XAMPP", "Apache Friends");
        app.Vm.RefreshSession(force: true);

        app.Vm.GoToSection("overview");
        app.Vm.Fix(Assert.Single(app.Vm.Session!.Issues, i => i.Fix?.Label == "Add steps"));
        app.OpenFlow(DeploymentType.Install);
        Assert.Equal((1, 1), (project.Install.Post.Count, project.Uninstall.Pre.Count));
        Assert.Equal(("Install (2)", "Uninstall (2)", "Repair (0)"), (hub.InstallTabLabel, hub.UninstallTabLabel, hub.RepairTabLabel));
    }
    [Fact]
    public async Task AnUninstallStepAddedByHandWaitsFromTheStart()
    {
        using var app = new AppHarness();
        await app.CreateAsync(TestPaths.NsisExe);
        var flow = app.OpenFlow(DeploymentType.Install);
        flow.AddStep(StepCatalog.Find("uninstall-app")!, flow.Phases[0]);
        flow.SelectedStep!.Fields.Single(f => f.Definition.Name == "Name").Value = "Fabrikam Memo";
        app.Vm.RefreshSession(force: true);
        Assert.True(flow.SelectedStep.Step.GetBool(Wait));
        Assert.False(flow.SelectedStep.HasProblems);
    }

    [Fact]
    public async Task AnIssueAboutAStepThatIsGoneChangesNothing()
    {
        using var app = new AppHarness();
        var project = await app.CreateAsync(TestPaths.NsisExe);
        var step = project.Uninstall.Main[0];
        step.Set(Wait, null);
        app.Vm.RefreshSession(force: true);
        var issue = Assert.Single(app.Vm.Session!.Issues, i => i.Fix is not null);

        project.Uninstall.Main.Clear();
        app.Vm.Fix(issue);
        Assert.False(step.Has(Wait));
        Assert.DoesNotContain(app.Vm.Session.Issues, i => i.Fix is not null);
    }
}
