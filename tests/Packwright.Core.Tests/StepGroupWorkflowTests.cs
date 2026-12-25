using System.Management.Automation.Language;
using Packwright.App.ViewModels;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Library;
using Packwright.Core.Models;
using Packwright.Core.Serialization;

namespace Packwright.Core.Tests;

/// <summary>Saving steps from a phase, and adding them to other packages from Add step.</summary>
[Collection("Presentation")]
public sealed class StepGroupWorkflowTests : IDisposable
{
    private readonly AppHarness _app = new();

    private FakeDialogs Dialogs => _app.Dialogs;

    public void Dispose() => _app.Dispose();

    private static PhaseViewModel After(FlowPageViewModel flow) => flow.Phases[2];

    private async Task<FlowPageViewModel> OpenMsiAsync()
    {
        Dialogs.Answer = 1;
        await _app.CreateAsync(TestPaths.Msi);
        return _app.OpenFlow(DeploymentType.Install);
    }

    private StepGroup Save(StepGroup group)
    {
        _app.Vm.StepGroups.Library.Save(group);
        return group;
    }

    private static StepGroupRowViewModel Offer(FlowPageViewModel flow, PhaseViewModel phase, string name)
    {
        phase.AddCommand.Execute(null);
        return flow.Palette.SavedGroups.Single(g => g.Name == name);
    }

    [Fact]
    public async Task AMixedGroupCanBeAddedTwiceEditedSavedAndReopened()
    {
        var flow = await OpenMsiAsync();
        var project = _app.Vm.Session!.Project;
        foreach (var step in StepGroupTests.Mixed().Steps)
        {
            project.Install.Pre.Add(step);
        }

        flow.SyncFromModel();
        Dialogs.On<StepGroupReviewViewModel>(review =>
        {
            Assert.All(review.Steps, s => Assert.True(s.IsIncluded));
            Assert.False(review.CanConfirm);
            review.Name = "Tidy up";
            return true;
        });
        await flow.Phases[0].SaveGroupCommand.ExecuteAsync(null);
        Assert.Equal("Saved \"Tidy up\". Find it under Add step.", _app.Vm.Toast);

        // Add it twice to another package. The second copy goes after the whole first one.
        flow = await OpenMsiAsync();
        project = _app.Vm.Session!.Project;
        project.Install.Post.Add(StepGroupTests.Make("log", ("Message", "Last")));
        flow.SyncFromModel();
        flow.SelectedStep = null;
        Dialogs.On<StepGroupReviewViewModel>(review =>
        {
            Assert.Equal("Add 3 steps", review.ConfirmLabel);
            Assert.Equal(["", "Deletes files", ""], review.Steps.Select(s => s.Effect));
            Assert.Equal([false, false, true], review.Steps.Select(s => s.RunsPowerShell));
            Assert.True(review.Steps[2].IsOff);
            Assert.Contains("Retries 3 times · Carries on if it fails", review.Steps[1].Details);
            Assert.Empty(review.Steps[0].Script);
            review.Steps[0].ToggleScriptCommand.Execute(null);
            Assert.Contains("'$(throw 1);B'", review.Steps[0].Script);
            return true;
        });
        await Offer(flow, After(flow), "Tidy up").AddCommand.ExecuteAsync(null);
        Assert.Equal("Added 3 steps from \"Tidy up\".", _app.Vm.Toast);
        Assert.False(flow.Palette.IsOpen);
        Assert.Equal(["log", "set-reg", "remove-folder", "custom"], project.Install.Post.Select(s => s.Type));
        Assert.Same(project.Install.Post[3], flow.SelectedStep!.Step);
        await Offer(flow, After(flow), "Tidy up").AddCommand.ExecuteAsync(null);
        Assert.Equal(["log", "set-reg", "remove-folder", "custom", "set-reg", "remove-folder", "custom"], project.Install.Post.Select(s => s.Type));
        Assert.Equal(project.Install.Post, After(flow).Steps.Select(s => s.Step));

        // Changing one copy leaves the other, and the saved group, alone.
        project.Install.Post[1].Set("Value", "Edited");
        Assert.Equal("$(throw 1);B", project.Install.Post[4].Get("Value"));
        Assert.Equal("$(throw 1);B", _app.Vm.StepGroups.Library.List().Items.Single().Steps[0].Get("Value"));

        var path = Path.Combine(_app.Work, "Twice.pwproj");
        _app.Vm.Session.Save(path);
        var reopened = ProjectSerializer.Load(path);
        Assert.Equal(AppHarness.Comparable(project), AppHarness.Comparable(reopened));
        Assert.Equal(reopened.AllSteps().Count(), reopened.AllSteps().Select(s => s.Step.Id).Distinct().Count());
        var script = ScriptGenerator.Generate(reopened);
        Parser.ParseInput(script, out _, out var errors);
        Assert.Empty(errors);
        Assert.Contains("'$(throw 1);B'", script);
        _app.Vm.RefreshSession(force: true);
        Assert.Equal(0, _app.Vm.Session.ErrorCount);
        Assert.DoesNotContain("Tidy up", File.ReadAllText(path));
    }

    [Fact]
    public async Task StepsThatOnlySuitThisAppStartUntickedWhenSaving()
    {
        var flow = await OpenMsiAsync();
        var project = _app.Vm.Session!.Project;
        project.Install.Main.Add(StepGroupTests.Make("exe", ("FilePath", "helper.exe")));
        flow.SyncFromModel();
        Dialogs.On<StepGroupReviewViewModel>(review =>
        {
            Assert.Equal([false, true], review.Steps.Select(s => s.IsIncluded));
            Assert.Equal("Runs this package's own installer.", Assert.Single(review.Steps[0].Problems).Message);
            Assert.Equal("Other packages will need helper.exe too.", Assert.Single(review.Steps[1].Problems).Message);
            Assert.DoesNotContain(review.Steps.SelectMany(s => s.Problems), p => p.CanAddFile);
            review.Name = "Helper";
            return true;
        });
        await flow.Phases[1].SaveGroupCommand.ExecuteAsync(null);
        Assert.Equal(["exe"], _app.Vm.StepGroups.Items.Single().Steps.Select(s => s.Type));

        flow = _app.OpenFlow(DeploymentType.Uninstall);
        Dialogs.On<StepGroupReviewViewModel>(review =>
        {
            Assert.False(review.Steps[0].IsIncluded);
            Assert.Contains("product code", review.Steps[0].Problems[0].Message);
            review.Name = "Nothing";
            Assert.False(review.CanConfirm);
            Assert.Equal("Choose at least one step.", review.Notice);
            return false;
        });
        await flow.Phases[1].SaveGroupCommand.ExecuteAsync(null);
        Assert.Single(_app.Vm.StepGroups.Items);
        Assert.False(flow.Phases[0].SaveGroupCommand.CanExecute(null));
    }

    [Fact]
    public async Task CancellingOrFailingToAddAGroupChangesNothing()
    {
        Save(StepGroupTests.Mixed());
        var flow = await OpenMsiAsync();
        var project = _app.Vm.Session!.Project;
        project.Install.Post.Add(StepGroupTests.Make("log", ("Message", "Mine")));
        flow.SyncFromModel();
        var before = ProjectSerializer.Serialize(project);
        await Offer(flow, After(flow), "Tidy up").AddCommand.ExecuteAsync(null);
        Assert.Equal(1, Dialogs.Shown);
        Assert.Equal(before, ProjectSerializer.Serialize(project));
        Assert.True(flow.Palette.IsOpen);

        // A step that can't be shown stops the insertion after two steps and a file have already gone in.
        var file = new PackageFile { SourcePath = @"C:\Source\a.ini", Folder = PackageFolder.SupportFiles };
        var steps = StepGroupTests.Mixed().Steps.Take(2).Append(new Step { Type = null! }).ToList();
        Assert.ThrowsAny<Exception>(() => flow.InsertSteps(After(flow), steps, [file]));
        Assert.Equal(before, ProjectSerializer.Serialize(project));
        Assert.Equal(project.Install.Post, After(flow).Steps.Select(s => s.Step));
    }

    [Fact]
    public async Task StepsThisPackageCannotUseAreLeftOutAndSaidSo()
    {
        Save(new StepGroup
        {
            Name = "Newer",
            Steps = [new Step("teleport"), StepGroupTests.Make("add-font", ("Path", "$envTemp\\a.ttf")), StepGroupTests.Make("log", ("Message", "Kept"))],
        });
        var flow = await OpenMsiAsync();
        Dialogs.On<StepGroupReviewViewModel>(review =>
        {
            Assert.Equal([false, false, true], review.Steps.Select(s => s.IsIncluded));
            Assert.Equal([false, false, true], review.Steps.Select(s => s.CanInclude));
            Assert.Contains("2 steps can't be used", review.Notice);
            Assert.Equal("Add 1 step", review.ConfirmLabel);
            review.Steps[2].IsIncluded = false;
            Assert.False(review.CanConfirm);
            review.Steps[2].IsIncluded = true;
            return true;
        });
        await Offer(flow, After(flow), "Newer").AddCommand.ExecuteAsync(null);
        Assert.Equal(["log"], _app.Vm.Session!.Project.Install.Post.Select(s => s.Type));

        // The same group brings its font step along once the toolkit supports it.
        _app.UseToolkit("4.2.0");
        Dialogs.On<StepGroupReviewViewModel>(review => review.Steps[1].IsIncluded);
        await Offer(flow, After(flow), "Newer").AddCommand.ExecuteAsync(null);
        Assert.Equal(["log", "add-font", "log"], _app.Vm.Session.Project.Install.Post.Select(s => s.Type));
    }

    [Fact]
    public async Task MissingFilesCanBeChosenBeforeTheStepsAreAdded()
    {
        Save(new StepGroup
        {
            Name = "With files",
            Steps =
            [
                StepGroupTests.Make("copy-file", ("Path", @"$($adtSession.DirSupportFiles)\cfg\settings.ini"), ("Destination", @"$envProgramData\Contoso")),
                StepGroupTests.Make("exe", ("FilePath", "helper.exe")),
            ],
        });
        var flow = await OpenMsiAsync();
        var project = _app.Vm.Session!.Project;
        var before = ProjectSerializer.Serialize(project);
        var ini = Path.Combine(_app.Work, "settings.ini");
        var tool = Path.Combine(_app.Work, "contoso-helper.exe");
        File.WriteAllText(ini, "a=1");
        File.WriteAllText(tool, "x");

        void Want(StepGroupReviewViewModel review, int step, string path)
        {
            Dialogs.OpenPath = path;
            review.Steps[step].Problems.Single(p => p.CanAddFile).AddFileCommand.Execute(null);
        }

        // Cancelling after choosing a file still changes nothing.
        var shown = 0;
        Dialogs.On<StepGroupReviewViewModel>(review =>
        {
            if (++shown == 1)
            {
                Want(review, 0, ini);
            }

            return false;
        });
        await Offer(flow, After(flow), "With files").AddCommand.ExecuteAsync(null);
        Assert.Equal(2, shown);
        Assert.Equal(before, ProjectSerializer.Serialize(project));

        shown = 0;
        Dialogs.On<StepGroupReviewViewModel>(review =>
        {
            switch (++shown)
            {
                case 1:
                    Assert.Contains(@"cfg\settings.ini", review.Steps[0].Problems[0].Message);
                    Want(review, 0, tool);
                    return false;
                case 2:
                    // Text can't be pointed at another name, so the wrong file is refused.
                    Assert.Contains("looks for settings.ini", Dialogs.Asked[^1].Message);
                    Want(review, 0, ini);
                    return false;
                case 3:
                    Assert.False(review.Steps[0].HasProblems);
                    Want(review, 1, ini);
                    return false;
                case 4:
                    Assert.Contains("Choose a .exe", Dialogs.Asked[^1].Message);
                    Want(review, 1, tool);
                    return false;
                default:
                    Assert.All(review.Steps, s => Assert.False(s.HasProblems));
                    Assert.Contains("contoso-helper.exe", review.Steps[1].Summary);
                    return true;
            }
        });
        await Offer(flow, After(flow), "With files").AddCommand.ExecuteAsync(null);
        Assert.Equal(5, shown);
        Assert.Equal("Added 2 steps from \"With files\" and 2 files.", _app.Vm.Toast);
        Assert.Equal([(PackageFolder.SupportFiles, @"cfg\settings.ini"), (PackageFolder.Files, "contoso-helper.exe")], project.Files.Skip(1).Select(f => (f.Folder, f.RelativeTarget)));
        Assert.Equal("contoso-helper.exe", project.Install.Post[1].Get("FilePath"));
        Assert.Equal("helper.exe", _app.Vm.StepGroups.Items.Single().Steps[1].Get("FilePath"));
        _app.Vm.RefreshSession(force: true);
        Assert.DoesNotContain(_app.Vm.Session.Issues, i => i.Message.Contains("isn't in Package files"));
    }

    [Fact]
    public async Task AFileChosenForAnUntickedStepCanBeChosenAgainAndFoldersCanBeChosenToo()
    {
        var copy = StepGroupTests.Make("copy-file", ("Path", @"$($adtSession.DirSupportFiles)\settings.ini"), ("Destination", "$envTemp"));
        var fonts = StepGroupTests.Make("copy-file", ("Path", @"$($adtSession.DirSupportFiles)\Templates"), ("Destination", "$envTemp"));
        Save(new StepGroup { Name = "Shared file", Steps = [copy, copy.Clone(), fonts] });
        var first = Path.Combine(_app.Work, "a", "settings.ini");
        var second = Path.Combine(_app.Work, "b", "settings.ini");
        Directory.CreateDirectory(Path.GetDirectoryName(first)!);
        Directory.CreateDirectory(Path.GetDirectoryName(second)!);
        File.WriteAllText(first, "1");
        File.WriteAllText(second, "2");
        Dialogs.FolderPath = Directory.CreateDirectory(Path.Combine(_app.Work, "Templates")).FullName;
        var flow = await OpenMsiAsync();
        var shown = 0;
        Dialogs.On<StepGroupReviewViewModel>(review =>
        {
            void Want(int step) => review.Steps[step].Problems.Single(p => p.CanAddFile).AddFileCommand.Execute(null);

            // A name without an extension can be either, such as Templates or hosts.
            Assert.Equal([false, true], new[] { copy, fonts }.Select(s => new StepProblemView(StepGroupCheck.Files(new PackageProject(), s).Single(), _ => { }).CanAddFolder));
            switch (++shown)
            {
                case 1:
                    Dialogs.OpenPath = first;
                    Want(0);
                    return false;
                case 2:
                    Assert.False(review.Steps[0].HasProblems || review.Steps[1].HasProblems);
                    review.Steps[0].IsIncluded = false;
                    Assert.True(review.Steps[1].HasProblems);
                    Dialogs.OpenPath = second;
                    Want(1);
                    return false;
                case 3:
                    Assert.False(review.Steps[1].HasProblems);
                    Assert.Single(review.Steps[2].Problems).AddFolderCommand.Execute(null);
                    return false;
                default:
                    Assert.False(review.Steps[2].HasProblems);
                    return true;
            }
        });
        await Offer(flow, After(flow), "Shared file").AddCommand.ExecuteAsync(null);
        Assert.Equal(4, shown);
        Assert.Equal([(second, false), (Dialogs.FolderPath, true)], _app.Vm.Session!.Project.Files.Skip(1).Select(f => (f.SourcePath, f.IsDirectory)));
        Assert.Equal(2, _app.Vm.Session.Project.Install.Post.Count);
    }

    [Fact]
    public async Task MoreStepsThanAGroupCanHoldAreCountedBeforeSaving()
    {
        var flow = await OpenMsiAsync();
        for (var i = 0; i <= StepGroup.MaxSteps; i++)
        {
            _app.Vm.Session!.Project.Install.Post.Add(StepGroupTests.Make("log", ("Message", $"{i}")));
        }

        flow.SyncFromModel();
        Dialogs.On<StepGroupReviewViewModel>(review =>
        {
            review.Name = "Too many";
            Assert.False(review.CanConfirm);
            Assert.Contains("201 are ticked", review.Notice);
            review.Steps[0].IsIncluded = false;
            return review.CanConfirm;
        });
        await After(flow).SaveGroupCommand.ExecuteAsync(null);
        Assert.Equal(StepGroup.MaxSteps, _app.Vm.StepGroups.Items.Single().Steps.Count);
    }

    [Fact]
    public async Task ARemovalRemediationOnlyTakesStepsItCanUse()
    {
        Save(new StepGroup
        {
            Name = "Old agent",
            Steps = [StepGroupTests.Make("uninstall-app", ("Name", "Contoso Classic")), StepGroupTests.Make("custom", ("Script", "Get-Date")), StepGroupTests.Make("remove-leftovers", ("Folders", @"$envProgramData\Contoso"))],
        });
        await _app.Vm.NewRemediationCommand.ExecuteAsync(null);
        var flow = _app.OpenFlow(DeploymentType.Uninstall);
        Dialogs.On<StepGroupReviewViewModel>(review =>
        {
            Assert.Equal([true, false, true], review.Steps.Select(s => s.IsIncluded));
            return true;
        });
        await Offer(flow, After(flow), "Old agent").AddCommand.ExecuteAsync(null);
        Assert.Equal(["uninstall-app", "remove-leftovers"], _app.Vm.Session!.Project.Uninstall.Post.Select(s => s.Type));
    }

    [Fact]
    public async Task SavedGroupsAreFoundManagedAndSharedFromAddStep()
    {
        Save(StepGroupTests.Mixed());
        Save(new StepGroup { Name = "Firewall", Description = "For the agent", Steps = [StepGroupTests.Make("firewall-set", ("RuleName", "Contoso"), ("Program", @"C:\a.exe"))] });
        var flow = await OpenMsiAsync();
        var palette = flow.Palette;
        After(flow).AddCommand.Execute(null);
        Assert.Equal(["Firewall", "Tidy up"], palette.SavedGroups.Select(g => g.Name));
        Assert.Contains(palette.Categories, c => c.Label == "Saved groups (2)");
        palette.SearchText = "registry";
        Assert.Equal(["Tidy up"], palette.SavedGroups.Select(g => g.Name));
        Assert.NotEmpty(palette.Groups);
        palette.SearchText = string.Empty;
        palette.SelectCategoryCommand.Execute(palette.Categories.Single(c => c.Label.StartsWith("Saved", StringComparison.Ordinal)));
        Assert.Empty(palette.Groups);
        Assert.Equal(2, palette.SavedGroups.Count);
        palette.SelectCategoryCommand.Execute(palette.Categories.Single(c => c.Key == StepCategories.Registry));
        Assert.False(palette.HasSavedGroups);
        palette.SelectedCategory = string.Empty;

        Dialogs.On<DetailsDialogViewModel>(details =>
        {
            details.Name = "Agent rules";
            return true;
        });
        await palette.SavedGroups[0].RenameCommand.ExecuteAsync(null);
        await palette.SavedGroups[0].DuplicateCommand.ExecuteAsync(null);
        Assert.Equal(["Agent rules", "Agent rules copy", "Tidy up"], palette.SavedGroups.Select(g => g.Name));
        Dialogs.SavePath = Path.Combine(_app.Work, "rules.pwsteps");
        await palette.SavedGroups[1].ExportCommand.ExecuteAsync(null);
        Dialogs.Answer = 0;
        await palette.SavedGroups[1].DeleteCommand.ExecuteAsync(null);
        Assert.Equal(["Agent rules", "Tidy up"], palette.SavedGroups.Select(g => g.Name));

        // Importing shows the steps first, and a damaged file adds nothing.
        Dialogs.OpenPath = Dialogs.SavePath;
        Dialogs.On<StepGroupReviewViewModel>(review => review.Name == "Agent rules copy" && review.Steps.Single().Summary.Contains("Contoso", StringComparison.Ordinal));
        await palette.ImportGroupCommand.ExecuteAsync(null);
        Assert.Equal(3, palette.SavedGroups.Count);
        File.WriteAllText(Dialogs.SavePath, File.ReadAllText(Dialogs.SavePath).Replace("\"enabled\": true", "\"enabled\": 1", StringComparison.Ordinal));
        var before = ProjectSerializer.Serialize(_app.Vm.Session!.Project);
        await palette.ImportGroupCommand.ExecuteAsync(null);
        Assert.StartsWith("rules.pwsteps: Step 1", Dialogs.Asked[^1].Message);
        await _app.Vm.Home.OpenDroppedAsync(Dialogs.SavePath);
        Assert.StartsWith("rules.pwsteps: Step 1", Dialogs.Asked[^1].Message);
        Assert.Equal(3, _app.Vm.StepGroups.Items.Count);
        Assert.Equal(before, ProjectSerializer.Serialize(_app.Vm.Session.Project));
    }

    [Fact]
    public async Task SavingUnderAnExistingNameReplacesThatGroupAndSaysSo()
    {
        var old = Save(StepGroupTests.Mixed());
        var flow = await OpenMsiAsync();
        _app.Vm.Session!.Project.Install.Post.Add(StepGroupTests.Make("log", ("Message", "New")));
        flow.SyncFromModel();
        var confirm = false;
        Dialogs.On<StepGroupReviewViewModel>(review =>
        {
            review.Name = " tidy UP ";
            Assert.Equal("Replace group", review.ConfirmLabel);
            Assert.Contains("replaces your saved group \"Tidy up\"", review.Notice);
            return confirm;
        });
        await After(flow).SaveGroupCommand.ExecuteAsync(null);
        Assert.Equal(3, _app.Vm.StepGroups.Items.Single().Steps.Count);
        confirm = true;
        await After(flow).SaveGroupCommand.ExecuteAsync(null);
        var group = _app.Vm.StepGroups.Items.Single();
        Assert.Equal((old.Id, "tidy UP", "log"), (group.Id, group.Name, group.Steps.Single().Type));
    }

    [Fact]
    public async Task AStepThatFailsToGoInSaysSoAndAPackageOpenedMeanwhileGetsNothing()
    {
        Save(StepGroupTests.Mixed());
        var flow = await OpenMsiAsync();
        var project = _app.Vm.Session!.Project;
        var before = ProjectSerializer.Serialize(project);
        Dialogs.On<StepGroupReviewViewModel>(review =>
        {
            review.Steps[1].Step.Type = null!;
            return true;
        });
        await Offer(flow, After(flow), "Tidy up").AddCommand.ExecuteAsync(null);
        Assert.Equal("Couldn't add the steps", Dialogs.Asked[^1].Title);
        Assert.Contains("Your package hasn't changed", Dialogs.Asked[^1].Message);
        Assert.Equal(before, ProjectSerializer.Serialize(project));

        var other = ProjectFactory.CreateEmpty();
        Dialogs.On<StepGroupReviewViewModel>(_ =>
        {
            _app.Vm.OpenSession(other, null);
            return true;
        });
        await Offer(flow, After(flow), "Tidy up").AddCommand.ExecuteAsync(null);
        Assert.Equal(before, ProjectSerializer.Serialize(project));
        Assert.Empty(other.AllSteps());
    }

    [Fact]
    public async Task ClearingUpAfterThisAppStartsUntickedAndUnknownImportedStepsAreNamed()
    {
        await OpenMsiAsync();
        var project = _app.Vm.Session!.Project;
        project.Uninstall.Post.Add(StepGroupTests.Make("uninstall-app", ("Name", $"Contoso {project.App.Name}")));
        project.Uninstall.Post.Add(StepGroupTests.Make("remove-leftovers", ("Folders", @"$envProgramData\Contoso")));
        project.Uninstall.Post.Add(StepGroupTests.Make("uninstall-app", ("Name", "Fabrikam Notes")));
        var flow = _app.OpenFlow(DeploymentType.Uninstall);
        flow.SyncFromModel();
        Dialogs.On<StepGroupReviewViewModel>(review =>
        {
            Assert.Equal([false, false, true], review.Steps.Select(s => s.IsIncluded));
            Assert.Equal(["Uninstalls this app.", "Lists what this app leaves behind."], review.Steps.Take(2).Select(s => s.Problems.Single().Message));
            return false;
        });
        await After(flow).SaveGroupCommand.ExecuteAsync(null);

        var file = Path.Combine(_app.Work, "newer.pwsteps");
        File.WriteAllText(file, new StepGroupFormat().Serialize(new StepGroup { Name = "Newer", Steps = [new Step("teleport")] }));
        Dialogs.On<StepGroupReviewViewModel>(review =>
        {
            Assert.Contains("doesn't know the step \"teleport\"", review.Steps.Single().Problems.Single().Message);
            return true;
        });
        await _app.Vm.StepGroups.ImportAsync(file);
        Assert.Equal("teleport", _app.Vm.StepGroups.Items.Single().Steps.Single().Type);
    }

    [Fact]
    public async Task ProblemsFollowTheStepsThatAreTicked()
    {
        var rule = StepGroupTests.Make("firewall-set", ("RuleName", "Contoso"), ("Program", @"C:\a.exe"));
        Save(new StepGroup { Name = "Twice", Steps = [rule, rule.Clone()] });
        var flow = await OpenMsiAsync();
        Dialogs.On<StepGroupReviewViewModel>(review =>
        {
            static bool Clashes(StepGroupStepViewModel s) => s.Problems.Any(p => p.Message.Contains("step too", StringComparison.Ordinal));
            Assert.Equal([true, true], review.Steps.Select(Clashes));
            Assert.All(review.Steps, s => Assert.Contains("a name of its own in each package", s.Problems[0].Message));
            review.Steps[0].IsIncluded = false;
            Assert.Equal([false, false], review.Steps.Select(Clashes));
            return true;
        });
        await Offer(flow, After(flow), "Twice").AddCommand.ExecuteAsync(null);
        Assert.Single(_app.Vm.Session!.Project.Install.Post);
    }
}
