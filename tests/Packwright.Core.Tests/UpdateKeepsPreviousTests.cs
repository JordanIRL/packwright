using System.Security.Cryptography;
using Packwright.App.Services;
using Packwright.App.ViewModels;
using Packwright.Core.Analysis;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;

namespace Packwright.Core.Tests;

/// <summary>An installer update can leave the earlier version's project and package alone.</summary>
[Collection("Presentation")]
public sealed class UpdateKeepsPreviousTests : IDisposable
{
    private readonly AppHarness _app = new();
    private readonly string _folder;
    private readonly string _path;

    public UpdateKeepsPreviousTests()
    {
        _folder = Directory.CreateDirectory(Path.Combine(_app.Work, "Contoso")).FullName;
        _path = Path.Combine(_folder, "Contoso Agent 2.3.0.pwproj");
        _app.Dialogs.OpenPath = Path.Combine(_folder, "ContosoAgent-2.4.1-x64.msi");
        File.Copy(TestPaths.Msi, _app.Dialogs.OpenPath);
        _app.Dialogs.UpdateChoice = InstallerUpdateChoice.KeepPrevious;
    }

    public void Dispose() => _app.Dispose();

    private MainWindowViewModel Vm => _app.Vm;

    private PackageProject Project => Vm.Session!.Project;

    private BuildPageViewModel Build => Vm.NavItems.Select(n => n.Page).OfType<BuildPageViewModel>().Single();

    /// <summary>Opens a saved project of version 2.3.0, with a source beside it.</summary>
    private async Task OpenPreviousAsync(bool build = true, string? output = null)
    {
        var msi = Path.Combine(_folder, "ContosoAgent-2.3.0-x64.msi");
        File.Copy(TestPaths.Msi, msi);
        File.WriteAllText(Path.Combine(_folder, "settings.json"), "{}");
        var old = InstallerAnalyzer.Analyze(msi);
        old.ProductName = "Contoso Agent 2.3.0 (x64)";
        old.ProductVersion = "2.3.0";
        old.ProductCode = "{C70F1731-61FE-41E2-8A78-B237E4A4CD52}";
        var project = ProjectFactory.CreateEmpty();
        ProjectFactory.AddInstaller(project, msi, old, populateMetadata: true);
        project.Files.Add(new PackageFile { SourcePath = Path.Combine(_folder, "settings.json"), Folder = PackageFolder.SupportFiles });
        project.Publishing.History.Add(new PublishedApp { AppId = "app-1", DisplayName = "Contoso Agent", Version = "2.3.0", BuildId = Guid.NewGuid() });
        project.Intune.OutputFolder = output ?? ProjectSession.DefaultOutput(_path);
        ProjectSerializer.Save(project, _path);
        SynchronizationContext.SetSynchronizationContext(null);
        await Vm.OpenProjectAsync(_path);
        if (build)
        {
            await Build.BuildCommand.ExecuteAsync(null);
            Assert.Null(Build.BuildError);
            Assert.NotNull(Project.Status.LastBuildId);
        }
    }

    private async Task UpdateAsync()
    {
        await Build.Installer.UpdateInstallerCommand.ExecuteAsync(null);
        Build.Installer.StopChecks();
    }

    private static Dictionary<string, string> Contents(string folder) => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
        .ToDictionary(f => Path.GetRelativePath(folder, f), f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));

    [Theory]
    [InlineData(null)]
    [InlineData("Output")] // Where projects from earlier releases build. A folder inside it is the next one's own.
    public async Task KeepingThePreviousVersionLeavesItsProjectAndPackageUntouchedThroughTheNextBuild(string? folder)
    {
        await OpenPreviousAsync(output: folder);
        var output = Project.Status.LastBuildOutput;
        var (project, built) = (File.ReadAllBytes(_path), Contents(output));

        await UpdateAsync();

        Assert.Equal("Keep 2.3.0 and save 2.4.1 as a new project", _app.Dialogs.KeepOffer!.Label);
        Assert.Equal(Path.Combine(_folder, "Agent 2.4.1.pwproj"), Vm.Session!.FilePath);
        Assert.Equal("2.4.1", Project.App.Version);
        Assert.Contains("as a new project. 2.3.0 is still in its own.", Vm.Toast);

        // The earlier package is ready for an upgrade test, and nothing of its build counts for the new version.
        Assert.Equal(Path.Combine(output, "Package"), Project.Status.PreviousPackage);
        Assert.Null(Project.Status.LastBuildId);
        await Build.RefreshPreviousAsync();
        Assert.True(Build.HasPrevious, Build.PreviousProblem);

        await Build.BuildCommand.ExecuteAsync(null);
        Assert.Null(Build.BuildError);
        Assert.NotEqual(output, Project.Status.LastBuildOutput);
        await Build.RefreshPreviousAsync();
        Assert.True(Build.HasPrevious, Build.PreviousProblem);

        Assert.Equal(project, File.ReadAllBytes(_path));
        var after = Contents(output);
        Assert.Empty(built.Except(after));
        Assert.All(after.Except(built), f => Assert.StartsWith(@"Agent 2.4.1\", f.Key));
        Assert.Equal(folder is null, after.Count == built.Count);
    }

    [Fact]
    public async Task TheNewProjectFindsItsSourcesAndKnowsWhatWasPublished()
    {
        _app.Settings.ProjectsFolder = Path.Combine(_app.Work, "Projects");
        await OpenPreviousAsync(build: false);

        await UpdateAsync();

        var path = Vm.Session!.FilePath!;
        Assert.Equal(_app.Settings.ProjectsFolder, Path.GetDirectoryName(path));
        var saved = ProjectSerializer.Load(path);
        Assert.Equal([_app.Dialogs.OpenPath!, Path.Combine(_folder, "settings.json")], saved.Files.Select(f => saved.ResolvePath(f.SourcePath)));
        Assert.Equal("app-1", Assert.Single(saved.Publishing.History).AppId);
        Assert.Empty(saved.Status.PreviousPackage);
        Assert.Equal("2.3.0", ProjectSerializer.Load(_path).App.Version);
        Assert.Equal([path, _path], _app.Settings.RecentProjects);
    }

    [Fact]
    public async Task ACustomOutputFolderStaysWithThePreviousVersion()
    {
        await OpenPreviousAsync(output: "Shared builds");
        var output = Path.Combine(_folder, "Shared builds");
        Assert.Equal(output, Project.Status.LastBuildOutput);

        await UpdateAsync();

        Assert.Equal(ProjectSession.DefaultOutput(Vm.Session!.FilePath!), Project.Intune.OutputFolder);
        Assert.EndsWith("The new one builds to the default output folder.", Vm.Toast);
        Assert.Equal("Shared builds", ProjectSerializer.Load(_path).Intune.OutputFolder);
    }

    [Fact]
    public async Task UnsavedChangesGoIntoTheNewProjectAndTheDialogSaysSo()
    {
        await OpenPreviousAsync(build: false);
        Project.App.Description = "Typed but not saved";
        Vm.RefreshSession(force: true);

        await UpdateAsync();

        Assert.Equal("The new project is saved straight away, with your unsaved changes. The 2.3.0 project stays as you last saved it.", _app.Dialogs.KeepOffer!.KeepNote);
        Assert.Equal("Typed but not saved", ProjectSerializer.Load(Vm.Session!.FilePath!).App.Description);
        Assert.NotEqual("Typed but not saved", ProjectSerializer.Load(_path).App.Description);
    }

    [Fact]
    public async Task WithoutKeepingTheOpenProjectChangesAndIsSavedByHand()
    {
        await OpenPreviousAsync();
        var (project, output) = (File.ReadAllBytes(_path), Project.Status.LastBuildOutput);
        _app.Dialogs.UpdateChoice = InstallerUpdateChoice.Apply;

        await UpdateAsync();

        Assert.EndsWith("Saving replaces the 2.3.0 project, and the next build replaces its package.", _app.Dialogs.KeepOffer!.ReplaceNote);
        Assert.Equal(_path, Vm.Session!.FilePath);
        Assert.True(Vm.Session.IsDirty);
        Assert.Equal(output, Project.Status.LastBuildOutput);
        Assert.Equal(project, File.ReadAllBytes(_path));
        Assert.Single(Directory.GetFiles(_folder, "*.pwproj"));
    }

    [Fact]
    public async Task AProjectThatWasNeverSavedOrKeepsItsVersionHasNothingToKeep()
    {
        await _app.CreateAsync(_app.Dialogs.OpenPath!);
        await UpdateAsync();
        Assert.Null(_app.Dialogs.KeepOffer);
        Assert.Null(Vm.Session!.FilePath);

        _app.Dialogs.SavePath = Path.Combine(_folder, "Agent.pwproj");
        Assert.True(await Vm.SaveAsync());
        await UpdateAsync();
        Assert.Null(_app.Dialogs.KeepOffer);
        Assert.Equal(_app.Dialogs.SavePath, Vm.Session!.FilePath);
        Assert.Single(Directory.GetFiles(_folder, "*.pwproj"));
    }

    [Fact]
    public async Task ANewProjectThatCannotBeSavedLeavesTheOpenOneAsItWas()
    {
        await OpenPreviousAsync(build: false);
        _app.Settings.ProjectsFolder = Path.Combine(_app.Work, "blocked");
        File.WriteAllText(_app.Settings.ProjectsFolder, "a file, not a folder");
        var session = Vm.Session;

        await UpdateAsync();

        Assert.Equal("Couldn't update the installer", _app.Dialogs.Asked[^1].Title);
        Assert.Same(session, Vm.Session);
        Assert.Equal("2.3.0", Project.App.Version);
        Assert.False(session!.IsDirty);
    }

    [Fact]
    public async Task KeepingIsNotOfferedWhenTheProjectFileIsGone()
    {
        await OpenPreviousAsync(build: false);
        File.Delete(_path);

        await UpdateAsync();

        Assert.Null(_app.Dialogs.KeepOffer);
        Assert.Equal(_path, Vm.Session!.FilePath);
        Assert.True(Vm.Session.IsDirty);
    }
}
