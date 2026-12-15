using Packwright.Core.Analysis;
using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public class InstallerDefaultsTests
{
    [Fact]
    public void UserInstallsFlagMachineWideMsiArgumentsWithoutChangingThem()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var step = Assert.Single(project.Install.Main);
        const string args = "ALLUSERS=1 FEATURE=Main";
        step.Set("AdditionalArgumentList", args);
        IEnumerable<ValidationIssue> Conflicts() => ProjectValidator.Validate(project)
            .Where(i => i.Step == step && i.Message.Contains("ALLUSERS"));

        Assert.Empty(Conflicts());
        project.Intune.InstallExperience = "user";
        project.App.RequireAdmin = false;
        Assert.Equal(IssueSeverity.Warning, Assert.Single(Conflicts()).Severity);
        Assert.Equal(args, step.Get("AdditionalArgumentList"));
        step.Set("AdditionalArgumentList", "FEATURE=Main");
        Assert.Empty(Conflicts());
    }

    private static (PackageProject Project, PackageFile Installer, SwitchCandidate Previous) NewExe()
    {
        var project = ProjectFactory.CreateEmpty();
        var analysis = new InstallerAnalysis { Kind = InstallerKind.Exe, ProductName = "Notes", ProductVersion = "1.2" };
        var previous = new SwitchCandidate { Source = SwitchSource.Common, Install = "/quiet", Uninstall = "/quiet /remove" };
        SwitchSuggestions.Add(analysis, previous, "");
        var installer = ProjectFactory.AddInstaller(project, "Notes.exe", analysis, populateMetadata: true);
        return (project, installer, previous);
    }

    private static void FindBetterSwitches(PackageFile installer) =>
        WingetCatalog.Apply(installer.Analysis!, new WingetFinding
        {
            Found = true, ExactFile = true, Silent = "/S", InstallerType = "nullsoft",
        });

    [Fact]
    public void ExeSuggestionsDoNotCreateARepairCommand()
    {
        var (project, installer, previous) = NewExe();
        FindBetterSwitches(installer);

        Assert.True(InstallerSwitches.TryAdoptSuggestion(project, installer, previous));
        Assert.Equal("/S", Assert.Single(project.Install.Main).Get("ArgumentList"));
        Assert.Empty(project.Repair.Main);
        Assert.Equal("/S", Assert.Single(project.Uninstall.Main).Get("ArgumentList"));
    }

    [Fact]
    public void EditedInstallKeepsTheWholeSetOfSwitches()
    {
        var (project, installer, previous) = NewExe();
        project.Repair.Main.Add(project.Install.Main[0].Clone());
        project.Install.Main[0].Set("ArgumentList", "/quiet /custom");
        FindBetterSwitches(installer);

        Assert.False(InstallerSwitches.TryAdoptSuggestion(project, installer, previous));
        Assert.Equal("/quiet /custom", project.Install.Main[0].Get("ArgumentList"));
        Assert.Equal(previous.Install, project.Repair.Main[0].Get("ArgumentList"));
        Assert.Equal(previous.Uninstall, project.Uninstall.Main[0].Get("ArgumentList"));
    }

    [Fact]
    public void AutomaticSuggestionsLeaveAReplacementInstallerWithTheSameFilenameAlone()
    {
        var (project, installer, previous) = NewExe();
        project.Install.Main[0].Set("FilePath", @"Other\Notes.exe");
        FindBetterSwitches(installer);

        Assert.False(InstallerSwitches.TryAdoptSuggestion(project, installer, previous));
        Assert.Equal(previous.Install, project.Install.Main[0].Get("ArgumentList"));
    }

    [Theory]
    [InlineData("/repair", "/remove")]
    [InlineData("", "")]
    public void AutomaticSuggestionsPreserveEditedRepairAndUninstall(string repair, string uninstall)
    {
        var (project, installer, previous) = NewExe();
        project.Repair.Main.Add(project.Install.Main[0].Clone());
        project.Repair.Main[0].Set("ArgumentList", repair);
        project.Uninstall.Main[0].Set("ArgumentList", uninstall);
        FindBetterSwitches(installer);

        Assert.True(InstallerSwitches.TryAdoptSuggestion(project, installer, previous));
        Assert.Equal("/S", project.Install.Main[0].Get("ArgumentList"));
        Assert.Equal(repair, project.Repair.Main[0].Get("ArgumentList"));
        Assert.Equal(uninstall, project.Uninstall.Main[0].Get("ArgumentList"));

        InstallerSwitches.SetInstallArguments(project, installer, "/silent");
        Assert.Equal(repair, project.Repair.Main[0].Get("ArgumentList"));
    }

    [Theory]
    [InlineData("Contoso", "1.2", ComparisonOperator.GreaterThanOrEqual)]
    [InlineData("", "1.0", ComparisonOperator.GreaterThanOrEqual)]
    [InlineData("", "", ComparisonOperator.GreaterThanOrEqual)]
    [InlineData("", "1.2", ComparisonOperator.Equal)]
    public void WingetKeepsEditedDetectionEvenWhenTheNameStillMatches(string publisher, string version, ComparisonOperator comparison)
    {
        var (project, installer, _) = NewExe();
        var rule = Assert.Single(project.Detection.Rules);
        rule.PublisherFilter = publisher;
        rule.MinimumVersion = version;
        rule.Operator = comparison;
        var wasDefault = DetectionSuggestions.HasDefaultRule(project);
        WingetCatalog.Apply(installer.Analysis!, new WingetFinding
        {
            Found = true, InstallerType = "msi", ProductCode = "{0F1E2D3C-4B5A-6978-8796-A5B4C3D2E1F0}",
        });

        Assert.Null(DetectionSuggestions.Improve(project, wasDefault));
        Assert.Same(rule, Assert.Single(project.Detection.Rules));
    }
}
