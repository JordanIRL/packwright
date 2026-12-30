using Packwright.App.ViewModels;
using Packwright.Core.Analysis;
using Packwright.Core.Models;
using Packwright.Core.Serialization;

namespace Packwright.Core.Tests;

/// <summary>Checking the winget catalogue for a later release of a packaged app.</summary>
[Collection("Presentation")]
public sealed class NewerVersionTests
{
    private const string Id = "Contoso.Notes";

    private static InstallerAnalysis Notes(string version = "2.4.1") =>
        new() { Kind = InstallerKind.Msi, ProductName = "Contoso Notes", Manufacturer = "Contoso Ltd.", ProductVersion = version, FileName = "notes.msi" };

    /// <summary>Contoso Notes 2.4.1 and the other versions given.</summary>
    private static FakeCatalogue Catalogue(params string[] versions)
    {
        var catalogue = FakeCatalogue.Notes();
        foreach (var version in versions)
        {
            catalogue.Add(Id, version, ".installer", $"PackageIdentifier: {Id}\nPackageVersion: {version}\n");
        }

        return catalogue;
    }

    private static Task<VersionCheck> Check(FakeCatalogue catalogue, InstallerAnalysis? analysis = null) =>
        catalogue.Lookup.FindNewerAsync(analysis ?? Notes(), null, forOneUser: false);

    [Theory]
    [InlineData("2.5.0", "2.4.2", "2.5.0")]
    [InlineData("10.0.0", "9.1.0", "10.0.0")]
    [InlineData("2.4.1.1", "1.9.0", "2.4.1.1")]
    [InlineData("2.4.2-1", "2.4.0", "2.4.2-1")]
    public async Task TheNewestLaterReleaseIsFoundWhateverSeriesItIsIn(string one, string other, string newest)
    {
        var found = await Check(Catalogue(one, other));
        Assert.Equal((VersionCheckOutcome.Newer, Id, "2.4.1", newest), (found.Outcome, found.Id, found.Current, found.Version));
        Assert.Equal($"https://example.test/manifests/c/Contoso/Notes/{newest}/{Id}.installer.yaml", found.ManifestUrl);
    }

    [Theory]
    [InlineData("2.4.0")]
    [InlineData("2.4.1.0")]
    [InlineData("1.99.0")]
    [InlineData("3.0.0-beta.1")]
    [InlineData("3.0.0rc1")]
    [InlineData("3.0.0.preview")]
    public async Task TheSameOlderAndPreReleaseVersionsAreNotNewer(string other)
    {
        var found = await Check(Catalogue(other));
        Assert.Equal((VersionCheckOutcome.UpToDate, Id), (found.Outcome, found.Id));
    }

    [Theory]
    // Numbers count as numbers, also with a letter after them.
    [InlineData("1.9", "1.10a", VersionCheckOutcome.Newer)]
    [InlineData("1.10a", "1.9", VersionCheckOutcome.UpToDate)]
    [InlineData("1.9b", "1.10a", VersionCheckOutcome.Newer)]
    [InlineData("1.10a", "1.9b", VersionCheckOutcome.UpToDate)]
    [InlineData("1.10a", "1.10b", VersionCheckOutcome.Newer)]
    [InlineData("1.10b", "1.10a", VersionCheckOutcome.UpToDate)]
    [InlineData("1.1.1", "1.1.1w", VersionCheckOutcome.Newer)]
    [InlineData("1.1.1w", "1.1.1", VersionCheckOutcome.UpToDate)]
    [InlineData("1.10", "1.10a", VersionCheckOutcome.PerhapsNewer)]
    [InlineData("24.08", "24.9", VersionCheckOutcome.Newer)]
    [InlineData("24.9", "24.08", VersionCheckOutcome.UpToDate)]
    [InlineData("24.9", "24.10", VersionCheckOutcome.Newer)]
    [InlineData("1.0", "1.0.0", VersionCheckOutcome.UpToDate)]
    [InlineData("1.0.0", "1.0", VersionCheckOutcome.UpToDate)]
    // A number after a dash is a later build, or the last part of the version.
    [InlineData("15.4", "15.4-1", VersionCheckOutcome.Newer)]
    [InlineData("15.4-1", "15.4", VersionCheckOutcome.UpToDate)]
    [InlineData("15.4-1", "15.4-2", VersionCheckOutcome.Newer)]
    [InlineData("15.4-2", "15.4-1", VersionCheckOutcome.UpToDate)]
    [InlineData("15.4-9", "15.4-10", VersionCheckOutcome.Newer)]
    [InlineData("15.4-1", "15.5", VersionCheckOutcome.Newer)]
    [InlineData("15.4-2", "15.4.1", VersionCheckOutcome.PerhapsNewer)]
    // Words that only say it's a release, and words both versions have.
    [InlineData("2.4.1-lts", "2.5.0-lts", VersionCheckOutcome.Newer)]
    [InlineData("2.5.0-lts", "2.4.1-lts", VersionCheckOutcome.UpToDate)]
    [InlineData("2.4.1", "2.5.0-stable", VersionCheckOutcome.Newer)]
    [InlineData("2.5.0", "2.5.0-stable", VersionCheckOutcome.UpToDate)]
    [InlineData("2.4.1-windows.1", "2.5.0-windows.1", VersionCheckOutcome.Newer)]
    [InlineData("2.5.0-windows.1", "2.5.0-windows.2", VersionCheckOutcome.Newer)]
    // Words nobody can be sure of.
    [InlineData("2.4.1", "2.5.0-windows.1", VersionCheckOutcome.PerhapsNewer)]
    [InlineData("2.4.1", "2.5.0-r1", VersionCheckOutcome.PerhapsNewer)]
    [InlineData("2.5.0", "2.5.0-windows.1", VersionCheckOutcome.PerhapsNewer)]
    [InlineData("2.5.1", "2.5.0-windows.1", VersionCheckOutcome.UpToDate)]
    [InlineData("2.4.1", "2.5.0-1a2b3c4", VersionCheckOutcome.PerhapsNewer)]
    [InlineData("17.0.9+8", "17.0.9+9", VersionCheckOutcome.PerhapsNewer)]
    [InlineData("21.0.5+11-LTS", "21.0.5+12-LTS", VersionCheckOutcome.PerhapsNewer)]
    [InlineData("21.0.5+12-LTS", "21.0.5+11-LTS", VersionCheckOutcome.UpToDate)]
    [InlineData("1.2.3+build.4", "1.2.3+build.5", VersionCheckOutcome.PerhapsNewer)]
    [InlineData("1.2.3+3f2c", "1.2.3+9ab1", VersionCheckOutcome.UpToDate)]
    // Pre-releases only count for a package that is one.
    [InlineData("2.4.1", "2.5.0-beta.1", VersionCheckOutcome.UpToDate)]
    [InlineData("2.4.1", "2.5.0-rc1", VersionCheckOutcome.UpToDate)]
    [InlineData("2.4.1", "2.5.0b2", VersionCheckOutcome.UpToDate)]
    [InlineData("2.5.0-beta.1", "2.5.0", VersionCheckOutcome.Newer)]
    [InlineData("2.5.0-beta.1", "2.5.0-beta.2", VersionCheckOutcome.Newer)]
    [InlineData("2.5.0-beta.1", "2.5.0-rc1", VersionCheckOutcome.PerhapsNewer)]
    [InlineData("2.5.0-rc1", "2.5.0-beta.1", VersionCheckOutcome.UpToDate)]
    public async Task VersionsAreComparedTheWayPublishersNumberThem(string package, string other, VersionCheckOutcome expected)
    {
        var catalogue = new FakeCatalogue().Add(Id, package, ".installer", "PackageVersion: 1").Add(Id, other, ".installer", "PackageVersion: 1");
        var analysis = Notes(package);
        (analysis.WingetId, analysis.WingetVersion) = (Id, package);

        var found = await Check(catalogue, analysis);

        Assert.Equal((expected, package, expected == VersionCheckOutcome.UpToDate ? string.Empty : other), (found.Outcome, found.Current, found.Version));
    }

    [Theory]
    [InlineData("2.5.0")]
    [InlineData("2.4.2-1")]
    public async Task ACertainReleaseComesBeforeALaterOneThatIsNotCertain(string certain)
    {
        var found = await Check(Catalogue("3.0.0-windows.1", certain, "3.1.0-beta.1"));
        Assert.Equal((VersionCheckOutcome.Newer, certain), (found.Outcome, found.Version));

        // Among those that aren't certain, it's the newest too.
        found = await Check(Catalogue("3.0.0-windows.1", "3.10.0-r1", "3.9.0-r2"));
        Assert.Equal((VersionCheckOutcome.PerhapsNewer, "3.10.0-r1"), (found.Outcome, found.Version));
    }

    [Fact]
    public async Task AFolderThatHoldsAnotherPackageIsNotAVersion()
    {
        var catalogue = Catalogue().Add(Id + ".17", "17.2", ".installer", "PackageIdentifier: Contoso.Notes.17\nPackageVersion: 17.2\n");
        Assert.Equal(VersionCheckOutcome.UpToDate, (await Check(catalogue)).Outcome);
    }

    [Fact]
    public async Task AnEntryThatIsNotSurelyTheAppIsNotGuessedAt()
    {
        // Another publisher, another app of the same publisher with the same version number, and a version that isn't listed.
        Assert.Equal(VersionCheckOutcome.Unsure, (await Check(FakeCatalogue.Notes(publisher: "Fabrikam").Add(Id, "2.5.0", ".installer", "PackageVersion: 2.5.0"))).Outcome);
        Assert.Equal(VersionCheckOutcome.Unsure, (await Check(FakeCatalogue.Notes(name: "Contoso Notes Server").Add(Id, "2.5.0", ".installer", "PackageVersion: 2.5.0"))).Outcome);
        Assert.Equal(VersionCheckOutcome.Unsure, (await Check(Catalogue("2.5.0"), Notes("2.3.9"))).Outcome);
        Assert.Equal(VersionCheckOutcome.Unsure, (await Check(new FakeCatalogue())).Outcome);
    }

    [Fact]
    public async Task TheSameProductCodeSettlesWhichEntryItIs()
    {
        var catalogue = FakeCatalogue.Notes(name: "Notes for Teams").Add(Id, "2.5.0", ".installer", "PackageVersion: 2.5.0");
        var analysis = Notes();
        analysis.Winget = new WingetFinding { Found = true, Id = Id, Version = "2.4.1", VersionMatched = true, ProductCode = "{AAAAAAAA-0000-0000-0000-000000000001}" };
        Assert.Equal(VersionCheckOutcome.Unsure, (await Check(catalogue, analysis)).Outcome);

        analysis.ProductCode = analysis.Winget.ProductCode.ToLowerInvariant();
        Assert.Equal("2.5.0", (await Check(catalogue, analysis)).Version);
    }

    [Fact]
    public async Task AKnownIdentifierNeedsNoSearchAndComparesAsTheCatalogueNumbersVersions()
    {
        // The catalogue has dropped 2.4.1, and the installer calls it 70.1.
        var catalogue = new FakeCatalogue().Add(Id, "2.5.0", ".installer", "PackageVersion: 2.5.0");
        var analysis = Notes("70.1");
        (analysis.WingetId, analysis.WingetVersion) = (Id, "2.4.1");
        var found = await Check(catalogue, analysis);
        Assert.Equal((VersionCheckOutcome.Newer, "2.4.1", "2.5.0"), (found.Outcome, found.Current, found.Version));
        Assert.Equal(["manifests/c/Contoso/Notes", $"manifests/c/Contoso/Notes/2.5.0/{Id}.installer.yaml"], catalogue.Asked);
    }

    [Fact]
    public async Task ACatalogueThatCannotBeReachedIsNotTakenForNoNewerVersion()
    {
        var catalogue = Catalogue("2.5.0");
        catalogue.Problem = "GitHub allows about 60 lookups an hour from one network, and that limit was reached.";
        var error = await Assert.ThrowsAsync<WingetUnavailableException>(() => Check(catalogue));
        Assert.Equal(catalogue.Problem, error.Message);
    }

    [Fact]
    public void WhichEntryTheAppIsNeverMakesABuildOutOfDate()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var (now, before) = (ProjectFingerprint.Compute(project), ProjectFingerprint.ComputeLegacy(project));
        var analysis = project.Files[0].Analysis!;
        Assert.DoesNotContain("wingetId", ProjectSerializer.Serialize(project));

        (analysis.WingetId, analysis.WingetVersion) = (Id, "2.4");
        Assert.Equal(now, ProjectFingerprint.Compute(project));
        Assert.Equal(before, ProjectFingerprint.ComputeLegacy(project));
        Assert.Equal((Id, "2.4"), ProjectSerializer.Snapshot(project).Files[0].Analysis is { } saved ? (saved.WingetId, saved.WingetVersion) : default);
    }

    // ------------------------------------------------------------------ the button on Overview

    private static async Task<(PackageProject Project, InstallerPageViewModel Page)> OpenAsync(AppHarness app, FakeCatalogue catalogue)
    {
        app.Vm.Winget = catalogue.Lookup;
        var project = await app.CreateAsync(TestPaths.Msi);
        var analysis = project.Files[0].Analysis!;
        (analysis.ProductName, analysis.Manufacturer, analysis.ProductVersion) = ("Contoso Notes", "Contoso", "2.4.1");
        app.Dialogs.SavePath = Path.Combine(app.Work, "Notes.pwproj");
        Assert.True(await app.Vm.SaveAsync());
        app.Vm.GoToSection("overview");
        catalogue.Asked.Clear();
        return (project, app.Vm.InstallerPage!);
    }

    [Fact]
    public async Task TheCheckOnlyRunsWhenItsButtonIsSelectedAndSaysWhatItFound()
    {
        using var app = new AppHarness();
        var catalogue = Catalogue("2.5.0");
        var (project, page) = await OpenAsync(app, catalogue);
        Assert.True(page.CanCheckVersion);
        Assert.False(page.HasVersionCheck);
        Assert.Empty(catalogue.Asked);

        await page.CheckVersionCommand.ExecuteAsync(null);

        Assert.Equal("Version 2.5.0 is in the winget catalogue. This package has 2.4.1.", page.VersionCheckText);
        Assert.True(page.HasListedVersion);
        Assert.False(page.IsCheckingVersion);
        Assert.Equal(Id, project.Files[0].Analysis!.WingetId);

        // The identifier is saved with a project that had nothing else to save.
        Assert.True(app.Vm.Session!.IsSavedAndClean);
        Assert.Equal(Id, ProjectSerializer.Load(app.Vm.Session.FilePath!).Files[0].Analysis!.WingetId);
    }

    [Fact]
    public async Task TheOtherResultsAreSaidPlainly()
    {
        using var app = new AppHarness();
        var (_, page) = await OpenAsync(app, Catalogue());
        await page.CheckVersionCommand.ExecuteAsync(null);
        Assert.Equal(("No newer version found in the winget catalogue. This package has 2.4.1.", "Success", false), (page.VersionCheckText, page.VersionCheckTone, page.HasListedVersion));

        app.Vm.Winget = Catalogue("2.5.0-windows.1").Lookup;
        await page.CheckVersionCommand.ExecuteAsync(null);
        Assert.Equal(("Version 2.5.0-windows.1 is in the winget catalogue. This package has 2.4.1. Packwright can't tell from the numbers which is newer.", "Warning", true),
            (page.VersionCheckText, page.VersionCheckTone, page.HasListedVersion));

        app.Vm.Winget = new FakeCatalogue { Problem = "Couldn't reach GitHub." }.Lookup;
        await page.CheckVersionCommand.ExecuteAsync(null);
        Assert.Equal(("Couldn't reach GitHub.", "Warning"), (page.VersionCheckText, page.VersionCheckTone));

        app.Vm.Winget = new FakeCatalogue().Lookup;
        await page.CheckVersionCommand.ExecuteAsync(null);
        Assert.Equal(("Packwright can't tell which catalogue entry is this app.", "Warning"), (page.VersionCheckText, page.VersionCheckTone));
    }

    /// <summary>Checks with a clean project whose file can't be saved, and expects the answer and nothing else.</summary>
    private static async Task CheckWithoutSavingAsync(AppHarness app, PackageProject project, InstallerPageViewModel page)
    {
        await page.CheckVersionCommand.ExecuteAsync(null);
        Assert.Equal("Version 2.5.0 is in the winget catalogue. This package has 2.4.1.", page.VersionCheckText);
        Assert.Empty(app.Dialogs.Asked);
        Assert.Null(project.Files[0].Analysis!.WingetId);
        Assert.Null(project.Files[0].Analysis!.WingetVersion);
        Assert.True(app.Vm.Session!.IsSavedAndClean);
        Assert.False(app.Vm.Session.IsDirty);
    }

    [Fact]
    public async Task CheckingForANewerVersionLeavesAProjectThatChangedOnDiskAlone()
    {
        using var app = new AppHarness();
        var (project, page) = await OpenAsync(app, Catalogue("2.5.0"));
        var path = app.Vm.Session!.FilePath!;
        var written = File.GetLastWriteTimeUtc(path);
        var other = ProjectSerializer.Load(path);
        other.App.Description = "Saved in the other window";
        ProjectSerializer.Save(other, path);

        // A copy tool or a sync client can keep the time, so that alone doesn't show the change.
        File.SetLastWriteTimeUtc(path, written);
        var onDisk = File.ReadAllBytes(path);

        await CheckWithoutSavingAsync(app, project, page);
        Assert.Equal(onDisk, File.ReadAllBytes(path));

        File.Delete(path);
        await CheckWithoutSavingAsync(app, project, page);
        Assert.False(File.Exists(path));

        // Not even its folder comes back.
        app.Dialogs.SavePath = Path.Combine(app.Work, "Moved", "Notes.pwproj");
        Assert.True(await app.Vm.SaveAsAsync());
        Directory.Delete(Path.Combine(app.Work, "Moved"), recursive: true);
        await CheckWithoutSavingAsync(app, project, page);
        Assert.False(Directory.Exists(Path.Combine(app.Work, "Moved")));
    }

    [Fact]
    public async Task AProjectOpenedFromItsFileIsSavedWithTheEntryOnlyWhileTheFileIsTheSame()
    {
        using var app = new AppHarness();
        await OpenAsync(app, Catalogue("2.5.0"));
        var path = app.Vm.Session!.FilePath!;

        // Written by hand, so it isn't how Packwright writes it, but it is what the window reads.
        File.WriteAllText(path, File.ReadAllText(path) + "\n\n");
        await app.Vm.OpenProjectAsync(path);
        app.Vm.GoToSection("overview");
        await app.Vm.InstallerPage!.CheckVersionCommand.ExecuteAsync(null);
        Assert.Equal(Id, ProjectSerializer.Load(path).Files[0].Analysis!.WingetId);
        Assert.True(app.Vm.Session!.IsSavedAndClean);
    }

    [Fact]
    public async Task AFileThatChangesWhileItIsSavedIsKept()
    {
        using var work = TestPaths.Temp();
        var path = Path.Combine(work, "Notes.txt");
        await File.WriteAllTextAsync(path, "The other window's");
        Assert.Throws<IOException>(() => Library.AtomicFile.WriteAllText(path, "Mine", beforeReplacing: () => throw new IOException("Changed.")));
        Assert.Equal("The other window's", await File.ReadAllTextAsync(path));
        Assert.Equal([path], Directory.GetFileSystemEntries(work));
    }

    [Fact]
    public async Task CheckingAReadOnlyProjectSaysNothingAboutSaving()
    {
        using var app = new AppHarness();
        var (project, page) = await OpenAsync(app, Catalogue("2.5.0"));
        var path = app.Vm.Session!.FilePath!;
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            await CheckWithoutSavingAsync(app, project, page);
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task TheVersionResultGoesWhenAnotherInstallerTakesItsPlace()
    {
        using var app = new AppHarness();
        var (project, page) = await OpenAsync(app, Catalogue("2.5.0"));
        await page.CheckVersionCommand.ExecuteAsync(null);
        app.Vm.GoToSection("files");
        var files = Assert.IsType<InstallerHubViewModel>(app.Vm.CurrentPage).Files;
        Assert.True(page.HasVersionCheck);

        files.RemoveCommand.Execute(files.Files.Single(f => f.File == project.Files[0]));
        var other = Path.Combine(app.Work, "Agent.msi");
        File.Copy(TestPaths.Msi, other);
        await files.AddPathsAsync([other]);

        app.Vm.GoToSection("overview");
        Assert.True(page.CanCheckVersion);
        Assert.False(page.HasVersionCheck);
        Assert.Empty(page.VersionCheckText);
    }

    [Fact]
    public async Task TheVersionResultGoesFromOverviewWhenTheAppIsAnotherInstallerNow()
    {
        using var app = new AppHarness();
        var (project, page) = await OpenAsync(app, Catalogue("2.5.0"));
        await page.CheckVersionCommand.ExecuteAsync(null);
        Assert.True(page.HasVersionCheck);

        // What's edited on Overview only refreshes Overview.
        project.Files[0].Analysis = Notes("7.0");
        app.Vm.CurrentPage!.OnProjectChanged();
        Assert.False(page.HasVersionCheck);
    }

    [Fact]
    public async Task TheCheckLeavesOtherUnsavedChangesUnsavedAndDoesNotHoldUpABuild()
    {
        using var app = new AppHarness();
        var catalogue = Catalogue("2.5.0");
        var (project, page) = await OpenAsync(app, catalogue);
        project.App.Description = "Takes notes.";
        catalogue.Hold = new TaskCompletionSource();
        var check = page.CheckVersionCommand.ExecuteAsync(null);
        Assert.True(page.IsCheckingVersion);
        Assert.False(page.IsCheckingInstaller);
        Assert.False(page.CheckVersionCommand.CanExecute(null));

        catalogue.Hold.SetResult();
        await check;
        Assert.True(page.HasListedVersion);
        Assert.False(app.Vm.Session!.IsSavedAndClean);
        Assert.Empty(ProjectSerializer.Load(app.Vm.Session.FilePath!).App.Description);

        // A build stops the checks that are still going, and this one lets go too.
        catalogue.Hold = new TaskCompletionSource();
        check = page.CheckVersionCommand.ExecuteAsync(null);
        page.StopChecks();
        await check;
        Assert.False(page.IsCheckingVersion);
        Assert.False(page.HasVersionCheck);
    }
}
