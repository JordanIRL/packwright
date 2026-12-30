using Packwright.App.ViewModels;
using Packwright.Core.Analysis;
using Packwright.Core.Models;

namespace Packwright.Core.Tests;

/// <summary>Locating one source reconnects the others that moved with it.</summary>
[Collection("Presentation")]
public class SourceRelocationTests
{
    private static PackageFile Source(PackageProject project, string path, bool isDirectory = false)
    {
        var file = new PackageFile { SourcePath = path, IsDirectory = isDirectory };
        project.Files.Add(file);
        return file;
    }

    private static string Text(string path, string text = "text")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static List<(PackageFile, string)> Moved(PackageProject project, PackageFile located, string newPath) =>
        SourceRelocation.FindMoved(SourceRelocation.Capture(project), located, newPath).Select(m => (m.File, m.Path)).ToList();

    [Fact]
    public void FilesFoldersAndSubfoldersThatMovedTogetherAreFound()
    {
        using var work = TestPaths.Temp();
        var project = ProjectFactory.CreateEmpty();
        var old = Path.Combine(work, "Old", "Agent");
        var readme = Source(project, Path.Combine(old, "readme.txt"));
        var config = Source(project, Path.Combine(old, "Config", "agent.json"));
        var plugins = Source(project, Path.Combine(old, "Plugins"), isDirectory: true);
        var elsewhere = Source(project, Path.Combine(work, "Other", "notes.txt"));

        var moved = Path.Combine(work, "New", "Contoso");
        Text(Path.Combine(moved, "readme.txt"));
        Text(Path.Combine(moved, "Config", "agent.json"));
        Text(Path.Combine(moved, "Plugins", "one.dll"));

        Assert.Equal([(config, Path.Combine(moved, "Config", "agent.json")), (plugins, Path.Combine(moved, "Plugins"))],
            Moved(project, readme, Path.Combine(moved, "readme.txt")));
        Assert.Equal(Path.Combine(work, "Other", "notes.txt"), elsewhere.SourcePath);

        // Locating the one in the subfolder finds those above it too.
        Assert.Equal([(readme, Path.Combine(moved, "readme.txt")), (plugins, Path.Combine(moved, "Plugins"))],
            Moved(project, config, Path.Combine(moved, "Config", "agent.json")));
    }

    [Fact]
    public void ARenamedDriveOrShareReconnectsFoldersBesideTheLocatedOne()
    {
        // Folders stand in for the drives and shares here. What both paths end with is what stays the same.
        using var work = TestPaths.Temp();
        var project = ProjectFactory.CreateEmpty();
        var agent = Source(project, @"\\127.0.0.1\packwright-old-share\Agent\2.4.1\readme.txt");
        var common = Source(project, @"\\127.0.0.1\packwright-old-share\Common\logo.txt");
        var share = Path.Combine(work, "share");
        Text(Path.Combine(share, "Agent", "2.4.1", "readme.txt"));
        Text(Path.Combine(share, "Common", "logo.txt"));

        Assert.Equal([(common, Path.Combine(share, "Common", "logo.txt"))], Moved(project, agent, Path.Combine(share, "Agent", "2.4.1", "readme.txt")));

        project.Files.Clear();
        var onDrive = Source(project, @"Q:\Agent\readme.txt");
        var root = Source(project, @"Q:\logo.txt");
        Text(Path.Combine(share, "logo.txt"));
        Text(Path.Combine(share, "Agent", "readme.txt"));
        Assert.Equal([(root, Path.Combine(share, "logo.txt"))], Moved(project, onDrive, Path.Combine(share, "Agent", "readme.txt")));
    }

    [Fact]
    public void ADifferentInstallerWithTheSameNameStaysMissing()
    {
        using var work = TestPaths.Temp();
        var project = ProjectFactory.CreateEmpty();
        var old = Path.Combine(work, "Old");
        var readme = Source(project, Path.Combine(old, "readme.txt"));
        var same = Source(project, Path.Combine(old, "agent.msi"));
        same.Analysis = InstallerAnalyzer.Analyze(TestPaths.Msi);
        var other = Source(project, Path.Combine(old, "notes.exe"));
        other.Analysis = InstallerAnalyzer.Analyze(TestPaths.NsisExe);

        var moved = Directory.CreateDirectory(Path.Combine(work, "New")).FullName;
        Text(Path.Combine(moved, "readme.txt"));
        File.Copy(TestPaths.Msi, Path.Combine(moved, "agent.msi"));
        File.WriteAllBytes(Path.Combine(moved, "notes.exe"), [.. File.ReadAllBytes(TestPaths.NsisExe), 1, 2, 3]);

        Assert.Equal([(same, Path.Combine(moved, "agent.msi"))], Moved(project, readme, Path.Combine(moved, "readme.txt")));
    }

    [Fact]
    public void ASourceThatIsStillThereKeepsItsPath()
    {
        using var work = TestPaths.Temp();
        var project = ProjectFactory.CreateEmpty();
        var old = Path.Combine(work, "Old");
        var gone = Source(project, Path.Combine(old, "gone.txt"));
        Source(project, Text(Path.Combine(old, "kept.txt")));
        var moved = Path.Combine(work, "New");
        Text(Path.Combine(moved, "gone.txt"));
        Text(Path.Combine(moved, "kept.txt"));

        Assert.Empty(Moved(project, gone, Path.Combine(moved, "gone.txt")));
    }

    [Fact]
    public async Task LocatingTheInstallerReconnectsTheRestAndLeavesTheStepsAlone()
    {
        using var app = new AppHarness();
        var old = Directory.CreateDirectory(Path.Combine(app.Work, "Sources", "Agent")).FullName;
        var msi = Path.Combine(old, "ContosoAgent-2.4.1-x64.msi");
        File.Copy(TestPaths.Msi, msi);
        var project = await app.CreateAsync(msi);
        Source(project, Text(Path.Combine(old, "settings.json")));
        Source(project, Text(Path.Combine(old, "Docs", "guide.txt")));
        Source(project, Text(Path.Combine(app.Work, "Sources", "Unrelated", "gone.txt")));
        app.Dialogs.SavePath = Path.Combine(app.Work, "Projects", "Agent.pwproj");
        Assert.True(await app.Vm.SaveAsync());
        var steps = project.AllSteps().Select(s => (s.Step.Id, string.Join('|', s.Step.Values))).ToList();

        var moved = Path.Combine(app.Work, "Sources", "Agent 2.4.1");
        Directory.Move(old, moved);
        Directory.Delete(Path.Combine(app.Work, "Sources", "Unrelated"), recursive: true);
        app.Vm.GoToSection("files");
        var files = Assert.IsType<InstallerHubViewModel>(app.Vm.CurrentPage).Files;
        Assert.Equal(4, files.Files.Count(f => !f.Exists));

        app.Dialogs.OpenPath = Path.Combine(moved, Path.GetFileName(msi));
        await files.LocateCommand.ExecuteAsync(files.Files[0]);

        Assert.Equal("Located ContosoAgent-2.4.1-x64.msi and 2 other items. 1 is still missing.", app.Vm.Toast);
        Assert.Equal([true, true, true, false], files.Files.Select(f => f.Exists));
        Assert.Equal(Path.Combine(moved, "Docs", "guide.txt"), files.Files[2].SourcePath);
        Assert.Equal(steps, project.AllSteps().Select(s => (s.Step.Id, string.Join('|', s.Step.Values))));
        Assert.True(app.Vm.Session!.IsDirty);
    }
}
