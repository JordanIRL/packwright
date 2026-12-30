using System.Text.Json.Nodes;
using Packwright.App.Services;
using Packwright.App.ViewModels;
using Packwright.Core.Models;
using Packwright.Core.Serialization;

namespace Packwright.Core.Tests;

/// <summary>Unsaved work survives a window that stops, and only that.</summary>
[Collection("Presentation")]
public sealed class RecoveryTests : IDisposable
{
    private readonly AppHarness _app = new();
    private readonly List<MainWindowViewModel> _windows = [];

    public RecoveryTests() => _app.Vm.RecoveryInterval = TimeSpan.Zero;

    public void Dispose()
    {
        foreach (var window in _windows)
        {
            window.Dispose();
        }

        _app.Dispose();
    }

    private MainWindowViewModel Vm => _app.Vm;

    private string Folder => Path.Combine(_app.Work, "Recovery");

    private string[] Copies => Directory.Exists(Folder) ? Directory.GetFiles(Folder, "*.json") : [];

    private string ProjectPath => Path.Combine(_app.Work, "Projects", "Agent.pwproj");

    /// <summary>A project saved with a source beside it, then edited.</summary>
    private async Task EditSavedAsync(string description = "Not saved yet")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ProjectPath)!);
        var msi = Path.Combine(Path.GetDirectoryName(ProjectPath)!, "ContosoAgent-2.4.1-x64.msi");
        File.Copy(TestPaths.Msi, msi);
        await _app.CreateAsync(msi);
        _app.Dialogs.SavePath = ProjectPath;
        Assert.True(await Vm.SaveAsync());
        await EditAsync(description);
    }

    private async Task EditAsync(string description)
    {
        Vm.Session!.Project.App.Description = description;
        Vm.RefreshSession(force: true);
        await Vm.SaveRecoveryCopyAsync();
    }

    /// <summary>Makes the copies look like those of a window that stopped, as this process goes on.</summary>
    private void StopWindow()
    {
        foreach (var copy in Copies)
        {
            var json = JsonNode.Parse(File.ReadAllText(copy))!;
            json["processStarted"] = DateTime.UtcNow.AddDays(-1);
            File.WriteAllText(copy, json.ToJsonString());
        }
    }

    /// <summary>Starts another window on the same settings.</summary>
    private async Task<MainWindowViewModel> StartAsync()
    {
        var window = new MainWindowViewModel(_app.Dialogs, _app.Settings, _app.Vm.Toolkits) { RecoveryInterval = TimeSpan.Zero };
        _windows.Add(window);
        await window.Home.WaitForRecoveredRefreshAsync();
        return window;
    }

    private static async Task RestoreAsync(MainWindowViewModel window)
    {
        await window.Home.RestoreRecoveredCommand.ExecuteAsync(Assert.Single(window.Home.Recovered));
        await window.Home.WaitForRecoveredRefreshAsync();
    }

    [Fact]
    public async Task AnEditIsCopiedAndTheProjectFileIsNotTouched()
    {
        await EditSavedAsync();

        var copy = JsonNode.Parse(File.ReadAllText(Assert.Single(Copies)))!;
        Assert.Equal("Not saved yet", (string?)copy["project"]!["app"]!["description"]);
        Assert.Equal(ProjectPath, (string?)copy["projectPath"]);
        Assert.NotEqual("Not saved yet", ProjectSerializer.Load(ProjectPath).App.Description);

        // Nothing goes in that the project file wouldn't hold.
        Assert.Equal(["fileTime", "processId", "processStarted", "project", "projectPath", "savedAt"], copy.AsObject().Select(p => p.Key).Order());
        var expected = JsonNode.Parse(ProjectSerializer.Serialize(Vm.Session!.Project))!.AsObject().Select(p => p.Key);
        Assert.Equal(expected, copy["project"]!.AsObject().Select(p => p.Key));
    }

    [Fact]
    public async Task ManyEditsInARowWriteOneCopyUntilTheIntervalIsOver()
    {
        await EditSavedAsync("First");
        Vm.RecoveryInterval = TimeSpan.FromMinutes(5);
        var written = File.ReadAllText(Copies[0]);

        await EditAsync("Second");
        Assert.Equal(written, File.ReadAllText(Assert.Single(Copies)));

        Vm.RecoveryInterval = TimeSpan.Zero;
        await Vm.SaveRecoveryCopyAsync();
        Assert.Contains("Second", File.ReadAllText(Assert.Single(Copies)));
    }

    [Fact]
    public async Task SavingDeletesTheCopy()
    {
        await EditSavedAsync();
        Assert.True(await Vm.SaveAsync());
        Assert.Empty(Copies);

        await Vm.SaveRecoveryCopyAsync();
        Assert.Empty(Copies);
    }

    [Fact]
    public async Task ASaveThatFailsKeepsTheCopy()
    {
        await EditSavedAsync();
        using (new FileStream(ProjectPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.False(await Vm.SaveAsync());
        }

        await Vm.SaveRecoveryCopyAsync();
        Assert.Single(Copies);
    }

    [Fact]
    public async Task ChoosingNotToSaveDeletesTheCopyWhenTheProjectOrTheWindowCloses()
    {
        await EditSavedAsync();
        _app.Dialogs.Answer = 1;
        await Vm.CloseProjectCommand.ExecuteAsync(null);
        Assert.Null(Vm.Session);
        Assert.Empty(Copies);

        await Vm.OpenProjectAsync(ProjectPath);
        await EditAsync("Again");
        Assert.Single(Copies);
        Assert.True(await Vm.ConfirmDiscardAsync());
        await Vm.SaveRecoveryCopyAsync();
        Vm.Dispose();
        Assert.Empty(Copies);
    }

    [Fact]
    public async Task AWindowThatStopsWithoutAskingKeepsTheCopy()
    {
        await EditSavedAsync();
        Vm.Dispose();
        Assert.Single(Copies);
    }

    [Fact]
    public async Task CancellingACloseKeepsTheCopy()
    {
        await EditSavedAsync();
        _app.Dialogs.Answer = 2;
        await Vm.CloseProjectCommand.ExecuteAsync(null);
        await Vm.SaveRecoveryCopyAsync();
        Assert.NotNull(Vm.Session);
        Assert.Single(Copies);
    }

    [Fact]
    public async Task RestoredWorkIsUnsavedAndFindsItsSourcesUntilItIsSaved()
    {
        await EditSavedAsync();
        var onDisk = File.ReadAllBytes(ProjectPath);
        StopWindow();

        var window = await StartAsync();
        Assert.True(window.Home.HasRecovered);
        Assert.Matches(@"^Unsaved changes to Agent 2\.4\.1 from \d\d:\d\d$", window.Home.Recovered[0].Title);
        Assert.Equal(ProjectPath, window.Home.Recovered[0].Detail);
        await RestoreAsync(window);

        var session = window.Session!;
        Assert.Equal(ProjectPath, session.FilePath);
        Assert.Equal("Not saved yet", session.Project.App.Description);
        Assert.True(session.IsDirty);
        Assert.False(session.IsSavedAndClean);
        Assert.Equal(Path.Combine(_app.Work, "Projects", "ContosoAgent-2.4.1-x64.msi"), session.Project.ResolvePath(session.Project.Files[0].SourcePath));
        Assert.Equal(onDisk, File.ReadAllBytes(ProjectPath));
        Assert.False(window.Home.HasRecovered);
        Assert.Single(Copies);

        var asked = _app.Dialogs.Asked.Count;
        Assert.True(await window.SaveAsync());
        Assert.Equal(asked, _app.Dialogs.Asked.Count);
        Assert.Empty(Copies);
        var saved = ProjectSerializer.Load(ProjectPath);
        Assert.Equal("Not saved yet", saved.App.Description);
        Assert.Equal("ContosoAgent-2.4.1-x64.msi", saved.Files[0].SourcePath);
    }

    [Fact]
    public async Task APackageThatWasNeverSavedComesBackWithoutAFile()
    {
        await _app.CreateAsync(TestPaths.Msi);
        await EditAsync("Only in memory");
        StopWindow();

        var window = await StartAsync();
        Assert.Equal("This was never saved as a project.", window.Home.Recovered[0].Detail);
        await RestoreAsync(window);

        Assert.Null(window.Session!.FilePath);
        Assert.True(window.Session.IsDirty);
        Assert.Equal("Only in memory", window.Session.Project.App.Description);
        Assert.Equal(TestPaths.Msi, window.Session.Project.Files[0].SourcePath);
    }

    [Fact]
    public async Task WorkThatIsOpenInARunningWindowIsNeverOffered()
    {
        await EditSavedAsync();
        var second = await StartAsync();
        Assert.False(second.Home.HasRecovered);

        // Two windows can both see what a third left behind. Only the first one gets it.
        StopWindow();
        second.Home.RefreshRecovered();
        await second.Home.WaitForRecoveredRefreshAsync();
        var third = await StartAsync();
        var (item, same) = (Assert.Single(second.Home.Recovered), Assert.Single(third.Home.Recovered));
        await second.Home.RestoreRecoveredCommand.ExecuteAsync(item);
        Assert.NotNull(second.Session);

        await third.Home.RestoreRecoveredCommand.ExecuteAsync(same);
        Assert.Null(third.Session);
        Assert.Equal("Couldn't restore the changes", _app.Dialogs.Asked[^1].Title);

        _app.Dialogs.Answer = 0;
        await third.Home.DeleteRecoveredCommand.ExecuteAsync(same);
        Assert.Single(Copies);
    }

    [Fact]
    public async Task AWindowThatStopsAgainAfterRestoringStillLeavesTheWork()
    {
        await EditSavedAsync();
        StopWindow();
        var window = await StartAsync();
        await RestoreAsync(window);
        window.Session!.Project.App.Description = "Edited after restoring";
        window.RefreshSession(force: true);
        await window.SaveRecoveryCopyAsync();
        window.Dispose();
        StopWindow();

        var next = await StartAsync();
        Assert.Equal(ProjectPath, Assert.Single(next.Home.Recovered).Detail);
        await RestoreAsync(next);
        Assert.Equal("Edited after restoring", next.Session!.Project.App.Description);
    }

    [Fact]
    public async Task SavingRestoredWorkAsksBeforeItReplacesAProjectFileThatChanged()
    {
        await EditSavedAsync();
        StopWindow();
        var other = ProjectSerializer.Load(ProjectPath);
        other.App.Description = "Saved by someone else";
        ProjectSerializer.Save(other, ProjectPath);
        File.SetLastWriteTimeUtc(ProjectPath, DateTime.UtcNow.AddMinutes(1));

        var window = await StartAsync();
        Assert.Equal($"{ProjectPath} has been saved again since then.", window.Home.Recovered[0].Detail);
        await RestoreAsync(window);

        // A publish saves its record by itself, but not over work that nobody looked at.
        window.RecordPublication(window.Session!, new PublishedApp { AppId = "app-1" });
        Assert.Equal("Saved by someone else", ProjectSerializer.Load(ProjectPath).App.Description);

        _app.Dialogs.Answer = 2;
        Assert.False(await window.SaveAsync());
        Assert.Equal("Replace the changed project file?", _app.Dialogs.Asked[^1].Title);
        Assert.Equal("Saved by someone else", ProjectSerializer.Load(ProjectPath).App.Description);
        Assert.Single(Copies);

        _app.Dialogs.Answer = 1;
        Assert.True(await window.SaveAsync());
        Assert.Equal("Not saved yet", ProjectSerializer.Load(ProjectPath).App.Description);
        Assert.Empty(Copies);

        // Once saved, it's an ordinary project again.
        var asked = _app.Dialogs.Asked.Count;
        window.Session!.Project.App.Description = "Later";
        Assert.True(await window.SaveAsync());
        Assert.Equal(asked, _app.Dialogs.Asked.Count);
    }

    [Fact]
    public async Task RestoringAsksAboutTheOpenProjectFirstAndKeepsBothUntilThen()
    {
        await EditSavedAsync();
        StopWindow();
        var window = await StartAsync();
        window.OpenSession(ProjectFactory.CreateFromInstaller(TestPaths.NsisExe), null);
        await window.SaveRecoveryCopyAsync();
        Assert.Equal(2, Copies.Length);

        _app.Dialogs.Answer = 2;
        await RestoreAsync(window);
        Assert.Null(window.Session!.FilePath);
        Assert.Equal(2, Copies.Length);
        Assert.True(window.Home.HasRecovered);

        _app.Dialogs.Answer = 1;
        await RestoreAsync(window);
        Assert.Equal(ProjectPath, window.Session!.FilePath);
        Assert.Contains("Not saved yet", File.ReadAllText(Assert.Single(Copies)));
    }

    [Fact]
    public async Task ADeletedProjectFileCanStillBeRestoredAndSaved()
    {
        await EditSavedAsync();
        StopWindow();
        File.Delete(ProjectPath);

        var window = await StartAsync();
        Assert.Equal($"The project file isn't at {ProjectPath} any more.", window.Home.Recovered[0].Detail);
        await RestoreAsync(window);
        Assert.True(window.Session!.IsDirty);
        Assert.False(File.Exists(ProjectPath));

        Assert.True(await window.SaveAsync());
        Assert.Equal("Not saved yet", ProjectSerializer.Load(ProjectPath).App.Description);
    }

    [Fact]
    public async Task DeletingAsksFirst()
    {
        await EditSavedAsync();
        StopWindow();
        var window = await StartAsync();

        _app.Dialogs.Answer = 1;
        await window.Home.DeleteRecoveredCommand.ExecuteAsync(window.Home.Recovered[0]);
        Assert.Single(Copies);

        _app.Dialogs.Answer = 0;
        await window.Home.DeleteRecoveredCommand.ExecuteAsync(window.Home.Recovered[0]);
        await window.Home.WaitForRecoveredRefreshAsync();
        Assert.Empty(Copies);
        Assert.False(window.Home.HasRecovered);
    }

    [Fact]
    public async Task ADamagedCopyIsIgnoredAndLeftAlone()
    {
        await EditSavedAsync();
        StopWindow();
        var good = Assert.Single(Copies);
        File.WriteAllText(Path.Combine(Folder, "cut-short.json"), File.ReadAllText(good)[..200]);
        File.WriteAllText(Path.Combine(Folder, "empty.json"), "{}");
        File.WriteAllText(Path.Combine(Folder, "wrong.json"), """{ "processId": "x", "processStarted": 4, "savedAt": [], "project": 1 }""");
        File.WriteAllText(Path.Combine(Folder, "list.json"), "[]");

        var window = await StartAsync();

        Assert.Equal(Path.GetFileNameWithoutExtension(good), Assert.Single(window.Home.Recovered).Id);
        Assert.Equal(5, Copies.Length);
    }

    [Fact]
    public async Task AnInstallerUpdateSavedAsANewProjectLeavesNoCopyBehind()
    {
        await EditSavedAsync();
        Vm.Session!.Project.App.Version = "2.3.0";
        Vm.Session.Project.Files[0].Analysis!.ProductVersion = "2.3.0";
        await EditAsync("Goes into the new project");
        Assert.Single(Copies);

        _app.Dialogs.UpdateChoice = InstallerUpdateChoice.KeepPrevious;
        _app.Dialogs.OpenPath = TestPaths.Msi;
        Vm.GoToSection("installer");
        await Assert.IsType<InstallerHubViewModel>(Vm.CurrentPage).Installer.UpdateInstallerCommand.ExecuteAsync(null);

        Assert.NotEqual(ProjectPath, Vm.Session!.FilePath);
        Assert.Equal("Goes into the new project", ProjectSerializer.Load(Vm.Session.FilePath!).App.Description);
        Assert.Empty(Copies);
    }

    [Fact]
    public async Task NothingIsKeptWhenSettingsAreNot()
    {
        var settings = new AppSettings { StorageFolder = Path.Combine(_app.Work, "Quiet"), PersistChanges = false };
        using var window = new MainWindowViewModel(_app.Dialogs, settings, _app.Vm.Toolkits) { RecoveryInterval = TimeSpan.Zero };
        window.OpenSession(ProjectFactory.CreateFromInstaller(TestPaths.Msi), null);
        await window.SaveRecoveryCopyAsync();
        Assert.False(Directory.Exists(Path.Combine(settings.StorageFolder, "Recovery")));
    }

    [Fact]
    public async Task ACopyThatIsBeingReadIsStillReplacedAndDeleted()
    {
        await EditSavedAsync("First");
        var path = Assert.Single(Copies);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            await EditAsync("Second");
        }

        Assert.Contains("Second", File.ReadAllText(Assert.Single(Copies)));

        // A virus scanner can keep it for a moment without sharing it.
        var scan = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var done = Task.Delay(40).ContinueWith(_ => scan.Dispose(), TaskScheduler.Default);
        Assert.True(await Vm.SaveAsync());
        await done;
        Assert.Empty(Copies);
    }

    [Fact]
    public async Task WorkIsOfferedWhenAWindowsServiceHasTheOldProcessId()
    {
        await EditSavedAsync();
        var path = Assert.Single(Copies);
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        json["processId"] = System.Diagnostics.Process.GetProcessesByName("services")[0].Id;
        json["processStarted"] = DateTime.UtcNow.AddDays(-30);
        File.WriteAllText(path, json.ToJsonString());

        Assert.Single(Vm.Recovery.List());
    }
}
