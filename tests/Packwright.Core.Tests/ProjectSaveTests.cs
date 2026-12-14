using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;

namespace Packwright.Core.Tests;

public class ProjectSaveTests
{
    [Fact]
    public void BuildSnapshotKeepsItsOwnBaseDirectoryAndDeploymentSettings()
    {
        var folder = TestPaths.NewTempDirectory();
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.FilePath = Path.Combine(folder, "Original.pwproj");
        project.Files[0].SourcePath = "setup.msi";
        var fingerprint = ProjectFingerprint.Compute(project);

        var snapshot = ProjectSerializer.Snapshot(project);
        project.FilePath = Path.Combine(folder, "Copy", "Agent.pwproj");
        project.Files[0].SourcePath = "new.msi";
        project.Install.Main.Clear();

        Assert.Equal(fingerprint, ProjectFingerprint.Compute(snapshot));
        Assert.Equal(Path.Combine(folder, "setup.msi"), snapshot.ResolvePath(snapshot.Files[0].SourcePath));
        Assert.NotEmpty(snapshot.Install.Main);
    }

    [Fact]
    public async Task SaveAsKeepsTheOriginalSourcesEvenWhenTheNewFolderHasTheSameNames()
    {
        var root = TestPaths.NewTempDirectory();
        var source = Directory.CreateDirectory(Path.Combine(root, "Original")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(root, "Copy")).FullName;
        var msi = Path.Combine(source, "setup.msi");
        File.Copy(TestPaths.Msi, msi);
        File.WriteAllText(Path.Combine(destination, "setup.msi"), "Wrong installer");
        Directory.CreateDirectory(Path.Combine(source, "Data"));
        File.WriteAllText(Path.Combine(source, "Data", "settings.json"), "{}");
        var original = Path.Combine(source, "Agent.pwproj");
        var copy = Path.Combine(destination, "Agent.pwproj");
        var project = ProjectFactory.CreateFromInstaller(msi);
        project.Files.Add(new PackageFile { SourcePath = Path.Combine(source, "Data"), IsDirectory = true, Folder = PackageFolder.SupportFiles });
        project.Intune.IconPath = Path.Combine(source, "icon.png");
        project.Toolkit.LogoPath = Path.Combine(source, "logo.png");
        project.Toolkit.LogoDarkPath = Path.Combine(source, "dark.png");
        project.Toolkit.BannerPath = Path.Combine(source, "banner.png");
        ProjectSerializer.Save(project, original);
        var opened = ProjectSerializer.Load(original);
        Assert.Equal("setup.msi", opened.Files[0].SourcePath);
        Assert.Equal("Data", opened.Files[1].SourcePath);
        Assert.Equal("icon.png", opened.Intune.IconPath);
        Assert.Equal("logo.png", opened.Toolkit.LogoPath);

        ProjectSerializer.Save(opened, copy);
        var saved = ProjectSerializer.Load(copy);
        Assert.Equal(copy, opened.FilePath);
        Assert.Equal(ProjectSerializer.Serialize(opened), ProjectSerializer.Serialize(saved));
        Assert.Equal(msi, saved.Files[0].SourcePath);
        Assert.Equal(Path.Combine(source, "Data"), saved.Files[1].SourcePath);
        Assert.Equal(Path.Combine(source, "icon.png"), saved.Intune.IconPath);
        Assert.Equal(Path.Combine(source, "logo.png"), saved.Toolkit.LogoPath);
        Assert.Equal(Path.Combine(source, "dark.png"), saved.Toolkit.LogoDarkPath);
        Assert.Equal(Path.Combine(source, "banner.png"), saved.Toolkit.BannerPath);
        Assert.Equal("Output", saved.Intune.OutputFolder);
        Assert.Equal("setup.msi", ProjectSerializer.Load(original).Files[0].SourcePath);

        var result = await PackageBuilder.BuildAsync(saved, new BuildOptions
        {
            ToolkitPath = TestPaths.CreateToolkit(), OutputPath = Path.Combine(destination, "Output"),
        });
        Assert.Equal(File.ReadAllBytes(msi), File.ReadAllBytes(Path.Combine(result.PackagePath, "Files", "setup.msi")));
        Assert.True(File.Exists(Path.Combine(result.PackagePath, "SupportFiles", "Data", "settings.json")));
    }

    [Fact]
    public void FailedSaveAsDoesNotChangeTheOpenProjectOrLeaveATemporaryFile()
    {
        var dir = TestPaths.NewTempDirectory();
        var original = Path.Combine(dir, "Agent.pwproj");
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        ProjectSerializer.Save(project, original);
        var target = Directory.CreateDirectory(Path.Combine(dir, "Taken.pwproj")).FullName;
        project.App.Version = "2.0";
        var snapshot = ProjectSerializer.Serialize(project);

        var error = Record.Exception(() => ProjectSerializer.Save(project, target));

        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Equal(original, project.FilePath);
        Assert.Equal(snapshot, ProjectSerializer.Serialize(project));
        Assert.Equal(original, Assert.Single(Directory.GetFiles(dir)));
    }

    [Fact]
    public void SaveDoesNotOverwriteAnUnrelatedTemporaryFile()
    {
        var path = Path.Combine(TestPaths.NewTempDirectory(), "Agent.pwproj");
        File.WriteAllText(path + ".tmp", "keep");
        ProjectSerializer.Save(new PackageProject(), path);
        Assert.Equal("keep", File.ReadAllText(path + ".tmp"));
    }
}
