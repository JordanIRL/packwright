using Packwright.App.ViewModels;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;

namespace Packwright.Core.Tests;

/// <summary>The list of saved projects on the Packages page.</summary>
[Collection("Presentation")]
public sealed class ProjectLibraryTests
{
    private static readonly DateTimeOffset Day = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private static string Save(string folder, string name, Action<PackageProject>? change = null, string version = "1.0.0")
    {
        var project = new PackageProject();
        (project.App.Vendor, project.App.Name, project.App.Version) = ("Contoso", name, version);
        change?.Invoke(project);
        var path = Path.Combine(folder, name + ProjectSerializer.Extension);
        ProjectSerializer.Save(project, path);
        return path;
    }

    private static Guid Built(PackageProject project)
    {
        var id = Guid.NewGuid();
        (project.Status.LastBuilt, project.Status.LastBuildId, project.Status.LastBuildFingerprint) = (Day, id, "a:b");
        return id;
    }

    private static TestSummary Test(Guid build, int failed = 0) =>
        new() { BuildId = build, Fingerprint = "a:b", Finished = Day.AddHours(1), Passed = 5, Failed = failed };

    private static async Task<PackagesPageViewModel> ShowAsync(AppHarness app)
    {
        app.Vm.GoToSection("packages");
        var page = Assert.IsType<PackagesPageViewModel>(app.Vm.CurrentPage);
        await page.WaitForRefreshAsync();
        return page;
    }

    private static string[] Names(PackagesPageViewModel page) => page.Entries.Select(e => e.Entry.Name).ToArray();

    [Fact]
    public void ProjectsAreReadFromTheFolderItselfAndNotFromTheFoldersInside()
    {
        using var work = TestPaths.Temp();
        Save(work, "Agent");
        Save(Path.Combine(work, "Output"), "Copy");
        File.WriteAllText(Path.Combine(work, "notes.txt"), "Not a project.");

        var found = ProjectLibrary.List(work);

        Assert.Equal(("Agent", "1.0.0", "Contoso"), Assert.Single(found.Entries) is var e ? (e.Name, e.Version, e.Publisher) : default);
        Assert.Empty(found.Problem);
    }

    [Theory]
    [InlineData("{ \"app\": { \"name\": ", "The file is damaged or incomplete at line 1.")]
    [InlineData("{ \"schemaVersion\": 1, \"detection\": { \"rules\": [ { \"kind\": \"somethingNew\" } ", "The file is damaged or incomplete at line 1.")]
    [InlineData("{ \"schemaVersion\": 9999 }", "newer version of Packwright")]
    [InlineData("{ \"detection\": { \"rules\": [ { \"kind\": \"somethingNew\" } ] }, \"schemaVersion\": 9999 }", "This project was saved by a newer version of Packwright (schema 9999).")]
    [InlineData("{ \"schemaVersion\": 1,\n\"detection\": { \"rules\": [ { \"kind\": \"somethingNew\" } ] } }", "Packwright doesn't know the value at line 2. A newer version may have saved it.")]
    public void AProjectThatCannotBeReadIsListedWithTheReason(string content, string reason)
    {
        using var work = TestPaths.Temp();
        Save(work, "Agent");
        File.WriteAllText(Path.Combine(work, "Broken.pwproj"), content);

        var found = ProjectLibrary.List(work).Entries;

        Assert.Equal(2, found.Count);
        var broken = Assert.Single(found, e => !e.IsReadable);
        Assert.Equal("Broken", broken.Name);
        Assert.Contains(reason, broken.Problem);
    }

    [Fact]
    public void TheStatesFollowTheRecordOfTheLatestBuild()
    {
        using var work = TestPaths.Temp();
        Save(work, "New");
        Save(work, "Built", p => Built(p));
        Save(work, "Tested", p => p.Status.LastTest = Test(Built(p)));
        Save(work, "Failed", p => p.Status.LastTest = Test(Built(p), failed: 1));
        Save(work, "Rebuilt", p =>
        {
            Built(p);
            p.Status.LastTest = Test(Guid.NewGuid());
            p.Publishing.History.Add(new PublishedApp { AppId = "1", BuildId = Guid.NewGuid(), PublishedAt = Day });
        });
        Save(work, "Published", p =>
        {
            var id = Built(p);
            p.Publishing.History.Add(new PublishedApp { AppId = "1", BuildId = id, PublishedAt = Day.AddHours(2) });
        });

        var found = ProjectLibrary.List(work).Entries.ToDictionary(e => e.Name);

        (bool Built, bool Tested, bool Failed, bool Published, bool Ever) Of(string name) =>
            found[name] is var e ? (e.LastBuilt is not null, e.IsTested, e.TestFailed, e.IsPublished, e.LastPublished is not null) : default;
        Assert.Equal((false, false, false, false, false), Of("New"));
        Assert.Equal((true, false, false, false, false), Of("Built"));
        Assert.Equal((true, true, false, false, false), Of("Tested"));
        Assert.Equal((true, false, true, false, false), Of("Failed"));
        Assert.Equal((true, false, false, false, true), Of("Rebuilt"));
        Assert.Equal((true, false, false, true, true), Of("Published"));
        Assert.Equal(Day.AddHours(1), found["Tested"].LastTested);
        Assert.Equal(Day.AddHours(2), found["Published"].LastPublished);
    }

    [Fact]
    public void ListingLeavesProjectsAsTheyWereAndLetsOthersSaveThem()
    {
        using var work = TestPaths.Temp();
        var path = Save(work, "Agent");
        File.SetLastWriteTimeUtc(path, Day.UtcDateTime);
        var before = File.ReadAllBytes(path);

        // Someone has it open for writing, which a plain read would refuse.
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            Assert.True(Assert.Single(ProjectLibrary.List(work).Entries).IsReadable);
        }

        File.SetAttributes(path, FileAttributes.ReadOnly);
        Assert.True(Assert.Single(ProjectLibrary.List(work).Entries).IsReadable);
        File.SetAttributes(path, FileAttributes.Normal);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(Day.UtcDateTime, File.GetLastWriteTimeUtc(path));
        Assert.Equal([path], Directory.GetFileSystemEntries(work));
    }

    [Fact]
    public void OnlyFilesThatChangedAreReadAgain()
    {
        using var work = TestPaths.Temp();
        Save(work, "Agent");
        var notes = Save(work, "Notes");
        var first = ProjectLibrary.List(work).Entries;
        Save(work, "Notes", version: "2.0.0-changed");

        var second = ProjectLibrary.List(work, first).Entries;

        Assert.Same(first.Single(e => e.Name == "Agent"), second.Single(e => e.Name == "Agent"));
        Assert.Equal("2.0.0-changed", second.Single(e => e.Path == notes).Version);
    }

    [Fact]
    public void AMissingFolderIsEmptyButAMissingDriveIsAProblem()
    {
        using var work = TestPaths.Temp();
        Assert.Equal((0, string.Empty), ProjectLibrary.List(Path.Combine(work, "Projects")) is var none ? (none.Entries.Count, none.Problem) : default);

        var drive = Enumerable.Range('A', 26).Select(c => $@"{(char)c}:\").Except(DriveInfo.GetDrives().Select(d => d.Name)).First(d => !Directory.Exists(d));
        Assert.StartsWith($"Packwright can't reach {drive}", ProjectLibrary.List(Path.Combine(drive, "Projects")).Problem);
        Assert.Contains("full path", ProjectLibrary.List("Projects").Problem);
    }

    [Fact]
    public async Task ThePageFindsProjectsTheRecentListHasForgottenAndOnesOutsideTheFolder()
    {
        using var app = new AppHarness();
        var projects = Path.Combine(app.Work, "Projects");
        var paths = Enumerable.Range(1, 20).Select(i => Save(projects, $"App {i:00}")).ToList();
        var elsewhere = Save(Path.Combine(app.Work, "Elsewhere"), "Agent");
        app.Settings.ProjectsFolder = projects;
        app.Settings.RecentProjects = [paths[0].ToUpperInvariant(), elsewhere, Path.Combine(app.Work, "Gone.pwproj")];

        var page = await ShowAsync(app);

        Assert.Equal("21 projects", page.CountText);
        Assert.Equal(paths.Append(elsewhere).Order(), page.Entries.Select(e => e.Entry.Path).Order());
        Assert.False(page.IsReading);

        // One that's deleted goes, and the rows of the others stay.
        var kept = page.Entries.Single(e => e.Entry.Path == paths[5]);
        File.Delete(paths[6]);
        page.Refresh();
        await page.WaitForRefreshAsync();
        Assert.Equal("20 projects", page.CountText);
        Assert.Same(kept, page.Entries.Single(e => e.Entry.Path == paths[5]));
    }

    [Fact]
    public async Task ProjectsCanBeSearchedSortedAndNarrowedToWhatIsLeftToDo()
    {
        using var app = new AppHarness();
        var projects = Path.Combine(app.Work, "Projects");
        app.Settings.ProjectsFolder = projects;
        var paths = new[]
        {
            Save(projects, "Zebra", p => p.App.Vendor = "Fabrikam"),
            Save(projects, "Agent", p => p.Status.LastTest = Test(Built(p))),
            Save(projects, "Notes", p =>
            {
                var id = Built(p);
                p.Publishing.History.Add(new PublishedApp { AppId = "1", BuildId = id, PublishedAt = Day });
            }),
            Save(projects, "Removal", p => p.RemediationOnly = true),
        };
        for (var i = 0; i < paths.Length; i++)
        {
            File.SetLastWriteTimeUtc(paths[i], Day.UtcDateTime.AddHours(-i));
        }

        File.WriteAllText(Path.Combine(projects, "Broken.pwproj"), "{");
        var page = await ShowAsync(app);

        Assert.Equal(["Broken", "Zebra", "Agent", "Notes", "Removal"], Names(page));
        page.SelectedSort = page.SortChoices.Single(c => c.Value == "Name");
        Assert.Equal(["Agent", "Broken", "Notes", "Removal", "Zebra"], Names(page));

        // A removal remediation has no Sandbox test, and nothing is known about the damaged file.
        page.SelectedShow = page.ShowChoices.Single(c => c.Display == "Not tested");
        Assert.Equal(["Notes", "Zebra"], Names(page));
        page.SelectedShow = page.ShowChoices.Single(c => c.Display == "Not published");
        Assert.Equal(["Agent", "Removal", "Zebra"], Names(page));
        Assert.Equal("3 of 5 projects", page.CountText);

        page.Filter = " fabrikam ";
        Assert.Equal(["Zebra"], Names(page));
        page.Filter = "nothing";
        Assert.True(page.ShowEmpty);
        Assert.Equal("No projects match \"nothing\" and \"Not published\".", page.EmptyText);
    }

    [Fact]
    public async Task ARowSaysWhereItsProjectIsAndLabelsRemovalOnlyOnes()
    {
        using var app = new AppHarness();
        app.Settings.ProjectsFolder = Path.Combine(app.Work, "Projects");
        Save(app.Settings.ProjectsFolder, "Agent", p => p.Status.LastTest = Test(Built(p), failed: 2), "2.4.1");
        Save(app.Settings.ProjectsFolder, "Notes", p => p.RemediationOnly = true);
        File.WriteAllText(Path.Combine(app.Settings.ProjectsFolder, "Broken.pwproj"), "{");
        var rows = (await ShowAsync(app)).Entries.ToDictionary(e => e.Entry.Name);

        Assert.Equal(("Agent 2.4.1", "Test failed", "Error"), (rows["Agent"].DisplayName, rows["Agent"].StatusText, rows["Agent"].StatusTone));
        Assert.Contains("Failed its test", rows["Agent"].History);
        Assert.EndsWith("Not published to Intune", rows["Agent"].History);
        Assert.Equal(("Remove Notes", "Removal remediation", "Not published to Intune"), (rows["Notes"].DisplayName, rows["Notes"].StatusText, rows["Notes"].History));
        Assert.Equal((false, true, "Can't be read"), (rows["Broken"].CanOpen, rows["Broken"].HasProblem, rows["Broken"].StatusText));
    }

    [Fact]
    public async Task OpeningARowOpensItsProjectAndStartLeadsToTheList()
    {
        using var app = new AppHarness();
        app.Settings.ProjectsFolder = Path.Combine(app.Work, "Projects");
        var path = Save(app.Settings.ProjectsFolder, "Agent");

        app.Vm.Home.PackagesCommand.Execute(null);
        var page = Assert.IsType<PackagesPageViewModel>(app.Vm.CurrentPage);
        await page.WaitForRefreshAsync();
        await page.OpenProjectCommand.ExecuteAsync(Assert.Single(page.Entries));

        Assert.Equal(path, app.Vm.Session!.FilePath);
        Assert.IsType<OverviewPageViewModel>(app.Vm.CurrentPage);

        // The page outlives the project it opened.
        Assert.Same(page, await ShowAsync(app));
        Assert.Single(page.Entries);
    }

    [Fact]
    public async Task WithoutAProjectsFolderTheRecentOnesAreListedAndChoosingAFolderReadsIt()
    {
        using var app = new AppHarness();
        app.Settings.RecentProjects = [Save(Path.Combine(app.Work, "Elsewhere"), "Agent")];
        var page = await ShowAsync(app);
        Assert.False(page.HasFolder);
        Assert.Equal(["Agent"], Names(page));

        var projects = Path.Combine(app.Work, "Projects");
        Save(projects, "Notes");
        app.Vm.SettingsPage.ProjectsFolder = projects;
        await page.WaitForRefreshAsync();
        Assert.True(page.HasFolder);
        Assert.Equal(["Agent", "Notes"], Names(page).Order());
    }

    [Fact]
    public async Task SavingTheOpenProjectOrFinishingItsBuildUpdatesItsRow()
    {
        using var app = new AppHarness();
        app.Settings.ProjectsFolder = Path.Combine(app.Work, "Projects");
        await app.Vm.OpenProjectAsync(Save(app.Settings.ProjectsFolder, "Agent"));
        var page = await ShowAsync(app);
        Assert.Equal(("Agent 1.0.0", "Not built"), Assert.Single(page.Entries) is var before ? (before.DisplayName, before.StatusText) : default);

        app.Vm.Session!.Project.App.Version = "9.9.9";
        Assert.True(await app.Vm.SaveAsync());
        await page.WaitForRefreshAsync();
        Assert.Equal("Agent 9.9.9", Assert.Single(page.Entries).DisplayName);

        app.Vm.RecordStatus(app.Vm.Session, status => (status.LastBuilt, status.LastBuildId, status.LastBuildFingerprint) = (Day, Guid.NewGuid(), "a:b"));
        await page.WaitForRefreshAsync();
        Assert.Equal("Built", Assert.Single(page.Entries).StatusText);
    }

    [Fact]
    public async Task HundredsOfProjectsAreListedWithoutHoldingUpTheWindow()
    {
        using var app = new AppHarness();
        app.Settings.ProjectsFolder = Path.Combine(app.Work, "Projects");
        var template = File.ReadAllText(Save(app.Settings.ProjectsFolder, "Agent"));
        for (var i = 1; i < 400; i++)
        {
            File.WriteAllText(Path.Combine(app.Settings.ProjectsFolder, $"Agent {i}.pwproj"), template);
        }

        app.Vm.GoToSection("packages");
        var page = app.Vm.PackagesPage;
        await page.WaitForRefreshAsync();
        Assert.Equal(400, page.Entries.Count);

        // Leaving the page stops the reading, and coming back starts it again.
        page.Refresh();
        app.Vm.GoToSection("settings-general");
        Assert.False(page.IsReading);
        Assert.Equal(400, (await ShowAsync(app)).Entries.Count);
    }
}
