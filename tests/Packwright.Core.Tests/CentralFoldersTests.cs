using Packwright.App.Services;
using Packwright.App.ViewModels;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;

namespace Packwright.Core.Tests;

[Collection("Presentation")]
public sealed class CentralFoldersTests
{
    [Fact]
    public async Task SavingAndBuildingWithCentralFoldersSkipsSavePopups()
    {
        using var app = new AppHarness();
        var projects = Path.Combine(app.Work, "CentralProjects");
        var outputs = Path.Combine(app.Work, "CentralOutputs");
        app.Vm.SettingsPage.ProjectsFolder = projects;
        app.Vm.SettingsPage.OutputsFolder = outputs;

        var project = await app.CreateAsync(TestPaths.Msi);
        var stem = MainWindowViewModel.SuggestedProjectStem(project);
        var expectedProject = Path.Combine(projects, stem + ProjectSerializer.Extension);
        var expectedOutput = Path.Combine(outputs, stem);

        app.Vm.GoToSection("build");
        var build = Assert.IsType<BuildPageViewModel>(app.Vm.CurrentPage);
        Assert.Equal(expectedOutput, build.OutputPath);
        Assert.Equal(expectedOutput, build.OutputDisplay);

        await build.BuildCommand.ExecuteAsync(null);

        Assert.Equal(0, app.Dialogs.SaveCalls);
        Assert.Equal(0, app.Dialogs.FolderCalls);
        Assert.Empty(app.Dialogs.Asked);
        Assert.Null(build.BuildError);
        Assert.Equal(expectedProject, app.Vm.Session!.FilePath);
        Assert.True(File.Exists(expectedProject));
        Assert.Equal(expectedOutput, build.OutputPath);
        Assert.True(Directory.Exists(Path.Combine(expectedOutput, "Intune")));
        Assert.True(Directory.Exists(Path.Combine(expectedOutput, "Package")));
        Assert.Contains(expectedProject, app.Settings.RecentProjects, StringComparer.OrdinalIgnoreCase);

        // Editing and rebuilding updates the same project file and output folder without asking.
        project.App.Description = "Updated";
        app.Vm.RefreshSession(force: true);
        await build.BuildCommand.ExecuteAsync(null);
        Assert.Equal(0, app.Dialogs.SaveCalls);
        Assert.Empty(app.Dialogs.Asked);
        Assert.Equal(expectedProject, app.Vm.Session.FilePath);
        Assert.Equal(expectedOutput, build.OutputPath);
    }

    [Fact]
    public async Task SavingANewProjectWithTheSameNameAvoidsOverwritingEarlierProjectsOrOutputs()
    {
        using var app = new AppHarness();
        var projects = Path.Combine(app.Work, "CentralProjects");
        var outputs = Path.Combine(app.Work, "CentralOutputs");
        app.Vm.SettingsPage.ProjectsFolder = projects;
        app.Vm.SettingsPage.OutputsFolder = outputs;

        var first = await app.CreateAsync(TestPaths.Msi);
        var stem = MainWindowViewModel.SuggestedProjectStem(first);
        app.Vm.GoToSection("build");
        await Assert.IsType<BuildPageViewModel>(app.Vm.CurrentPage).BuildCommand.ExecuteAsync(null);

        var firstProject = Path.Combine(projects, stem + ProjectSerializer.Extension);
        var firstOutput = Path.Combine(outputs, stem);
        Assert.True(File.Exists(firstProject));
        Assert.True(Directory.Exists(Path.Combine(firstOutput, "Intune")));

        // A second brand-new project with the same name gets "(2)" for both its project file and output folder.
        await app.CreateAsync(TestPaths.Msi);
        app.Vm.GoToSection("build");
        var secondBuild = Assert.IsType<BuildPageViewModel>(app.Vm.CurrentPage);
        var secondProject = Path.Combine(projects, $"{stem} (2){ProjectSerializer.Extension}");
        var secondOutput = Path.Combine(outputs, $"{stem} (2)");
        Assert.Equal(secondOutput, secondBuild.OutputPath);

        await secondBuild.BuildCommand.ExecuteAsync(null);
        Assert.Equal(0, app.Dialogs.SaveCalls);
        Assert.Empty(app.Dialogs.Asked);
        Assert.Equal(secondProject, app.Vm.Session!.FilePath);
        Assert.Equal(secondOutput, secondBuild.OutputPath);
        Assert.True(File.Exists(firstProject));
        Assert.True(File.Exists(secondProject));

        // Even if the first .pwproj was deleted while its build output remains, a new project skips that occupied output.
        File.Delete(firstProject);
        await app.CreateAsync(TestPaths.Msi);
        app.Vm.GoToSection("build");
        var thirdBuild = Assert.IsType<BuildPageViewModel>(app.Vm.CurrentPage);
        var thirdOutput = Path.Combine(outputs, $"{stem} (3)");
        Assert.Equal(thirdOutput, thirdBuild.OutputPath);

        await thirdBuild.BuildCommand.ExecuteAsync(null);
        Assert.Equal(0, app.Dialogs.SaveCalls);
        Assert.Empty(app.Dialogs.Asked);
        Assert.Equal(Path.Combine(projects, $"{stem} (3){ProjectSerializer.Extension}"), app.Vm.Session!.FilePath);
        Assert.Equal(thirdOutput, thirdBuild.OutputPath);
    }

    [Fact]
    public async Task ProjectsFolderWithoutOutputsFolderKeepsBuildsBesideTheProject()
    {
        using var app = new AppHarness();
        var projects = Path.Combine(app.Work, "CentralProjects");
        app.Vm.SettingsPage.ProjectsFolder = projects;

        var project = await app.CreateAsync(TestPaths.Msi);
        var stem = MainWindowViewModel.SuggestedProjectStem(project);
        var expectedOutput = Path.Combine(projects, "Output", stem);

        app.Vm.GoToSection("build");
        var build = Assert.IsType<BuildPageViewModel>(app.Vm.CurrentPage);
        Assert.Equal(expectedOutput, build.OutputPath);

        await build.BuildCommand.ExecuteAsync(null);
        Assert.Equal(0, app.Dialogs.SaveCalls);
        Assert.Equal(Path.Combine(projects, stem + ProjectSerializer.Extension), app.Vm.Session!.FilePath);
        Assert.Equal(Path.Combine("Output", stem), project.Intune.OutputFolder);
        Assert.Equal(expectedOutput, build.OutputPath);
    }

    [Fact]
    public async Task SaveAsStillOpensTheSaveDialogAndUpdatesDefaultCentralOutput()
    {
        using var app = new AppHarness();
        var projects = Path.Combine(app.Work, "CentralProjects");
        var outputs = Path.Combine(app.Work, "CentralOutputs");
        app.Vm.SettingsPage.ProjectsFolder = projects;
        app.Vm.SettingsPage.OutputsFolder = outputs;

        await app.CreateAsync(TestPaths.Msi);
        Assert.True(await app.Vm.SaveAsync());
        Assert.Equal(0, app.Dialogs.SaveCalls);

        // Save As asks where to save and gives the copy its own folder under OutputsFolder.
        var copyPath = Path.Combine(projects, "Agent v2.pwproj");
        app.Dialogs.SavePath = copyPath;
        Assert.True(await app.Vm.SaveAsAsync());
        Assert.Equal(1, app.Dialogs.SaveCalls);
        Assert.Equal(copyPath, app.Vm.Session!.FilePath);
        Assert.Equal(Path.Combine(outputs, "Agent v2"), app.Vm.Session.Project.Intune.OutputFolder);

        // A custom output folder picked via Change is preserved on Save As.
        var customOutput = Path.Combine(app.Work, "CustomOutput");
        app.Vm.GoToSection("build");
        var build = Assert.IsType<BuildPageViewModel>(app.Vm.CurrentPage);
        app.Dialogs.FolderPath = customOutput;
        await build.ChooseOutputFolderCommand.ExecuteAsync(null);
        Assert.Equal(customOutput, build.OutputPath);

        var secondCopy = Path.Combine(projects, "Agent v3.pwproj");
        app.Dialogs.SavePath = secondCopy;
        Assert.True(await app.Vm.SaveAsAsync());
        Assert.Equal(2, app.Dialogs.SaveCalls);
        Assert.Equal(customOutput, build.OutputPath);
    }

    [Fact]
    public async Task ExistingSavedProjectKeepsItsOutputFolderAfterCentralOutputsFolderIsSet()
    {
        using var app = new AppHarness();
        var legacyDir = Path.Combine(app.Work, "Legacy");
        var legacyProject = Path.Combine(legacyDir, "Agent.pwproj");
        var legacyOutput = Path.Combine(legacyDir, "Output", "Agent");

        await app.CreateAsync(TestPaths.Msi);
        app.Dialogs.SavePath = legacyProject;
        Assert.True(await app.Vm.SaveAsync());
        Assert.Equal(1, app.Dialogs.SaveCalls);

        // Setting a central OutputsFolder later does not move existing saved projects.
        app.Vm.SettingsPage.OutputsFolder = Path.Combine(app.Work, "CentralOutputs");
        await app.Vm.OpenProjectAsync(legacyProject);
        app.Vm.GoToSection("build");
        var build = Assert.IsType<BuildPageViewModel>(app.Vm.CurrentPage);
        Assert.Equal(legacyOutput, build.OutputPath);

        await build.BuildCommand.ExecuteAsync(null);
        Assert.Equal(legacyOutput, build.OutputPath);
        Assert.True(Directory.Exists(Path.Combine(legacyOutput, "Intune")));
    }

    [Fact]
    public async Task ExportingRemediationUsesRemediationsFolderWithoutAFolderPickerAndUpdatesItsRecord()
    {
        const string manualScriptId = "7d3b1e52-4c8f-4a1f-8b62-3e8a0c9f5d21";
        using var app = new AppHarness();
        var remediations = Path.Combine(app.Work, "Remediations");
        app.Vm.SettingsPage.RemediationsFolder = remediations;

        await app.Vm.CreateRemediationFromInstallerAsync(TestPaths.Msi);
        var page = Assert.IsType<IntunePageViewModel>(app.Vm.CurrentPage);
        Assert.True(page.UsesRemediationsFolder);
        Assert.Equal("Export scripts", page.ExportButtonLabel);
        Assert.Equal("Export scripts", app.Vm.PrimaryCtaLabel);

        await page.ExportRemediationCommand.ExecuteAsync(null);

        var expectedFolder = RemediationLibrary.FolderFor(remediations, RemovalPlan.For(page.Project));
        Assert.Equal(0, app.Dialogs.FolderCalls);
        Assert.Empty(app.Dialogs.Asked);
        Assert.Equal(string.Empty, page.ExportError);
        Assert.Equal(expectedFolder, page.ExportedRemediationPath);
        Assert.True(File.Exists(Path.Combine(expectedFolder, RemovalRemediation.DetectionFile)));
        Assert.True(File.Exists(Path.Combine(expectedFolder, RemediationLibrary.RecordFile)));
        Assert.Equal("Export scripts again", page.ExportButtonLabel);

        // The Remediations page lists the exported remediation immediately.
        app.Vm.GoToSection("remediations");
        var entry = Assert.Single(app.Vm.RemediationsPage.Entries);
        Assert.Equal(expectedFolder, entry.Folder);

        // A manual Publish-Result.json in the Remediations folder is captured before re-exporting replaces the scripts.
        File.WriteAllText(Path.Combine(expectedFolder, IntunePublisher.ResultName),
            PresentationUiImprovementTests.RemediationResultJson(manualScriptId, false));
        app.Vm.ReturnToProject();
        await page.ExportRemediationCommand.ExecuteAsync(null);
        Assert.Equal(0, app.Dialogs.FolderCalls);
        Assert.Equal(manualScriptId, Assert.Single(page.Project.Publishing.Remediations).ScriptId);
        Assert.Equal(manualScriptId, Assert.Single(RemediationLibrary.ReadRecord(expectedFolder).Published).ScriptId);
        Assert.Null(IntunePublisher.ReadManualResult(expectedFolder));

        // "Export to another folder…" still asks for a folder and exports there too.
        var customFolder = Path.Combine(app.Work, "CustomRemediationExport");
        app.Dialogs.FolderPath = customFolder;
        await page.ExportRemediationToFolderCommand.ExecuteAsync(null);
        Assert.Equal(1, app.Dialogs.FolderCalls);
        Assert.Equal(customFolder, page.ExportedRemediationPath);
        Assert.True(File.Exists(Path.Combine(customFolder, RemovalRemediation.DetectionFile)));

        // Clearing RemediationsFolder restores the folder picker and ellipsis label.
        app.Vm.SettingsPage.RemediationsFolder = string.Empty;
        Assert.False(page.UsesRemediationsFolder);
        Assert.Equal("Export scripts again…", page.ExportButtonLabel);
        var secondCustom = Path.Combine(app.Work, "SecondCustomExport");
        app.Dialogs.FolderPath = secondCustom;
        await page.ExportRemediationCommand.ExecuteAsync(null);
        Assert.Equal(2, app.Dialogs.FolderCalls);
        Assert.Equal(secondCustom, page.ExportedRemediationPath);
    }

    [Fact]
    public async Task SettingsFolderCommandsPersistAndRejectRelativeCentralPathsCleanly()
    {
        using var app = new AppHarness();
        var settings = app.Vm.SettingsPage;
        Assert.False(settings.HasProjectsFolder);
        Assert.False(settings.HasOutputsFolder);

        var pickedProjects = Path.Combine(app.Work, "PickedProjects");
        var pickedOutputs = Path.Combine(app.Work, "PickedOutputs");
        app.Dialogs.FolderPath = pickedProjects;
        await settings.BrowseProjectsFolderCommand.ExecuteAsync(null);
        app.Dialogs.FolderPath = pickedOutputs;
        await settings.BrowseOutputsFolderCommand.ExecuteAsync(null);

        Assert.True(settings.HasProjectsFolder);
        Assert.True(settings.HasOutputsFolder);
        Assert.Equal(pickedProjects, AppSettings.Load(app.Work).ProjectsRoot);
        Assert.Equal(pickedOutputs, AppSettings.Load(app.Work).OutputsRoot);

        // Changing central folders updates an open unsaved package's planned output live.
        await app.CreateAsync(TestPaths.Msi);
        app.Vm.GoToSection("build");
        var build = Assert.IsType<BuildPageViewModel>(app.Vm.CurrentPage);
        var updatedOutputs = Path.Combine(app.Work, "OtherOutputs");
        settings.OutputsFolder = updatedOutputs;
        Assert.StartsWith(updatedOutputs, build.OutputPath!, StringComparison.OrdinalIgnoreCase);

        // Relative paths fail gracefully instead of saving into the current working directory.
        settings.ProjectsFolder = "RelativeProjects";
        Assert.False(await app.Vm.SaveAsync());
        Assert.Equal(0, app.Dialogs.SaveCalls);
        Assert.Contains(app.Dialogs.Asked, q => q.Title == "Couldn't save the project");

        settings.RemediationsFolder = "RelativeRemediations";
        app.Vm.GoToSection("remediation");
        var intune = Assert.IsType<IntuneHubViewModel>(app.Vm.CurrentPage).Intune;
        await intune.ExportRemediationCommand.ExecuteAsync(null);
        Assert.Contains("full path", intune.ExportError, StringComparison.OrdinalIgnoreCase);

        // Use default commands restore Documents\Packwright paths.
        settings.UseDefaultProjectsFolderCommand.Execute(null);
        settings.UseDefaultOutputsFolderCommand.Execute(null);
        Assert.Equal(AppSettings.DefaultProjectsFolder, settings.ProjectsFolder);
        Assert.Equal(AppSettings.DefaultOutputsFolder, settings.OutputsFolder);
    }
}
