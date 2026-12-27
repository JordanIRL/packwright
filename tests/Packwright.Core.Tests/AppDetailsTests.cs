using Packwright.App.ViewModels;
using Packwright.Core.Analysis;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;
using static Packwright.Core.Tests.IconWriter;

namespace Packwright.Core.Tests;

/// <summary>The description and links Company Portal shows, from the installer and the winget catalogue.</summary>
public class AppDetailsTests
{
    private const string Text = "Takes notes and keeps them in order.";
    private const string Info = "https://notes.contoso.example/";
    private const string Privacy = "https://contoso.example/privacy";

    private static InstallerAnalysis Notes(string name = "Contoso Notes", string publisher = "Contoso Ltd.", string version = "2.4.1") =>
        new() { Kind = InstallerKind.Msi, ProductName = name, Manufacturer = publisher, ProductVersion = version, FileName = "notes.msi" };

    private static async Task<AppDetails> Find(FakeCatalogue catalogue, InstallerAnalysis? analysis = null, bool exact = false)
    {
        analysis ??= Notes();
        var finding = new WingetFinding { Found = true, Id = "Contoso.Notes", Version = "2.4.1", ExactFile = exact };
        return await WingetCatalog.FindDetailsAsync(analysis, finding, catalogue);
    }

    // ------------------------------------------------------------------ texts and links

    [Theory]
    [InlineData("https://contoso.example/a?b=c", true)]
    [InlineData("http://contoso.example", true)]
    [InlineData(" https://contoso.example/ ", true)]
    [InlineData("contoso.example", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("file:///C:/Windows/notepad.exe", false)]
    [InlineData("https://user:secret@contoso.example/", false)]
    [InlineData("https://contoso.example/ and more", false)]
    [InlineData("https://intranet/", false)]
    [InlineData("", false)]
    public void OnlyFullWebAddressesAreTakenAsLinks(string link, bool isTaken)
    {
        Assert.Equal(isTaken ? link.Trim() : string.Empty, new AppDetails(informationUrl: link).InformationUrl);
        Assert.Equal(isTaken ? link.Trim() : string.Empty, new AppDetails(privacyUrl: link).PrivacyUrl);
    }

    [Fact]
    public void ADescriptionIsOneParagraphOfPlainText()
    {
        Assert.Equal("Takes notes. Keeps them.", new AppDetails("  Takes\u0007 notes.\r\n\r\n\tKeeps\u202E them. ").Description);
        var cut = new AppDetails(string.Concat(Enumerable.Repeat("notes ", 400))).Description;
        Assert.EndsWith("notes…", cut);
        Assert.InRange(cut.Length, 900, 1001);
    }

    [Fact]
    public void ADescriptionFromTheCatalogueCannotEndTheCommentItIsIn()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        ProjectFactory.FillDetails(project, new AppDetails("Notes #> Remove-Item C:\\ <# $(throw 1)"));
        var script = ScriptGenerator.Generate(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        Assert.Contains("Notes # > Remove-Item", script);
    }

    // ------------------------------------------------------------------ the catalogue

    [Fact]
    public async Task AnEntryGivesItsDescriptionAndLinks()
    {
        Assert.Equal(new AppDetails(Text, Info, Privacy), await Find(FakeCatalogue.Notes()));

        // Without a page for the app, the publisher's own is the next best.
        Assert.Equal(new AppDetails("Takes notes.", "https://contoso.example/"), await Find(FakeCatalogue.Notes("ShortDescription: Takes notes.\nPublisherUrl: https://contoso.example/")));
    }

    [Theory]
    [InlineData("Contoso", "Contoso Reader")]
    [InlineData("Fabrikam", "Contoso Notes")]
    [InlineData("Contoso", "Contoso Notes Server Management Console")]
    public async Task AnEntryForAnotherAppGivesNothing(string publisher, string name)
    {
        Assert.True((await Find(FakeCatalogue.Notes(publisher: publisher, name: name))).IsEmpty);

        // The very same file is the same app, whatever it's called.
        Assert.Equal(Text, (await Find(FakeCatalogue.Notes(publisher: publisher, name: name), exact: true)).Description);
    }

    [Theory]
    [InlineData("Contoso Systems Ltd", "Bicom Systems")]
    [InlineData("Contoso Software", "DigitalVolcano Software Ltd")]
    [InlineData("Contoso s.r.o.", "Fabrikam s.r.o.")]
    [InlineData("Contoso A/S", "Fabrikam A/S")]
    [InlineData("Contoso sp. z o.o.", "Fabrikam sp. z o.o.")]
    [InlineData("Red Hat, Inc.", "Red Gate Software Ltd")]
    [InlineData("The Software Group", "Software Systems")]
    [InlineData("", "Fabrikam")]
    public async Task CompaniesThatOnlyShareACommonWordAreNotTheSame(string publisher, string listed) =>
        Assert.True((await Find(FakeCatalogue.Notes(publisher: listed, name: "Communicator"), Notes("Communicator", publisher))).IsEmpty);

    [Theory]
    [InlineData("Zoom", "Zoom Communications, Inc.")]
    [InlineData("Citrix Systems, Inc.", "Citrix")]
    [InlineData("Notepad++ Team (MSI installer)", "Notepad++ Team")]
    [InlineData("The Software Group", "The Software Group")]
    public async Task ACompanyIsTheSameUnderALongerName(string publisher, string listed) =>
        Assert.Equal(Text, (await Find(FakeCatalogue.Notes(publisher: listed, name: "Communicator"), Notes("Communicator", publisher))).Description);

    [Theory]
    [InlineData("Microsoft SQL Server 2019 Management Objects (x64)", "Microsoft SQL Server Management Studio", false)]
    [InlineData("Microsoft Visual Studio Installer", "Microsoft Visual Studio Code", false)]
    [InlineData("Firefox", "Mozilla Firefox (en-US)", true)]
    [InlineData("PowerShell 7-x64", "PowerShell", true)]
    [InlineData("PuTTY release 0.86 (64-bit)", "PuTTY", true)]
    [InlineData("Notes (MSI)", "Contoso Notes", true)]
    public async Task EveryWordOfTheNameCountsApartFromNotesAboutTheRelease(string name, string listed, bool isSame)
    {
        var publisher = listed.Split(' ')[0];
        var found = await Find(FakeCatalogue.Notes(publisher: publisher, name: listed), Notes(name, publisher + " Corporation", "1.0"));
        Assert.Equal(isSame ? Text : string.Empty, found.Description);
    }

    [Theory]
    [InlineData("Contoso Kinesis (x86)", "setup.exe", "x86", "Contoso.Kinesis.x86")]
    [InlineData("Contoso Kinesis (x64)", "setup.exe", "x86", "Contoso.Kinesis.x64")]
    [InlineData("Contoso Kinesis", "Kinesis_x64.exe", "x86", "Contoso.Kinesis.x64")]
    [InlineData("Contoso Kinesis", "setup.exe", "arm64", "Contoso.Kinesis.arm64")]
    public void ThePackageForTheInstallersKindOfProcessorGoesFirst(string name, string file, string architecture, string first)
    {
        var app = Notes(name);
        (app.Kind, app.FileName, app.Architecture) = (InstallerKind.Exe, file, architecture);
        var packages = new[] { "Contoso.Kinesis.arm64", "Contoso.Kinesis.x64", "Contoso.Kinesis.x86" }.OrderBy(p => p == first).Select(p => WingetCatalog.PathOf(p)!).ToList();
        Assert.Equal(WingetCatalog.PathOf(first), WingetCatalog.BestFirst(packages, app)[0]);
    }

    [Theory]
    [InlineData("Contoso Notes 2.4.1 (x64)", "Contoso Ltd.")]
    [InlineData("Notes (64-bit)", "Contoso, Inc.")]
    [InlineData("Contoso Notes Setup", "Contoso")]
    public async Task VersionsProcessorsAndLegalFormsDoNotMakeItAnotherApp(string name, string publisher) =>
        Assert.Equal(Text, (await Find(FakeCatalogue.Notes(), Notes(name, publisher))).Description);

    [Fact]
    public async Task ADescriptionInAnotherLanguageIsLeftOutUnlessTheAppIsInIt()
    {
        FakeCatalogue German() => new FakeCatalogue()
            .Add("Contoso.Notes", "2.4.1", "", "PackageIdentifier: Contoso.Notes\nDefaultLocale: de-DE\nManifestType: version\n")
            .Add("Contoso.Notes", "2.4.1", ".locale.de-DE", $"PackageLocale: de-DE\nPublisher: Contoso\nPackageName: Contoso Notes\nShortDescription: Macht Notizen.\nPackageUrl: {Info}\nManifestType: defaultLocale\n");
        Assert.Equal(new AppDetails(null, Info), await Find(German()));

        var app = Notes();
        app.Language = "DE";
        Assert.Equal("Macht Notizen.", (await Find(German(), app)).Description);

        // An English translation only has what differs, so the rest comes from the main one.
        var both = German().Add("Contoso.Notes", "2.4.1", ".locale.en-US", $"PackageLocale: en-US\nPublisher: Contoso\nShortDescription: {Text}\nManifestType: locale\n");
        Assert.Equal(new AppDetails(Text, Info), await Find(both));
    }

    [Fact]
    public async Task OlderEntriesWithOneFileAndDamagedOnesAreHandled()
    {
        var single = new FakeCatalogue().Add("Contoso.Notes", "2.4.1", "", $"PackageIdentifier: Contoso.Notes\nPackageLocale: en-US\nPublisher: Contoso\nPackageName: Contoso Notes\nShortDescription: {Text}\nManifestType: singleton\n");
        Assert.Equal(Text, (await Find(single)).Description);
        Assert.True((await Find(new FakeCatalogue().Add("Contoso.Notes", "2.4.1", ".locale.en-US", "Publisher: [unfinished"))).IsEmpty);
        Assert.True((await Find(new FakeCatalogue())).IsEmpty);
    }

    [Theory]
    [InlineData("Zoom Workplace (64-bit)", "Zoom Workplace")]
    [InlineData("7-Zip 24.09 (x64 edition)", "7-Zip")]
    [InlineData("Contoso Notes x64", "Contoso Notes")]
    public void TheKindOfProcessorIsNotPartOfTheNameToSearchFor(string name, string words) => Assert.Equal(words, WingetCatalog.SearchWords(name));

    // ------------------------------------------------------------------ installers

    [Fact]
    public void AnInstallersOwnLinkAndDescriptionAreUsedAtOnce()
    {
        var msi = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        Assert.Equal((string.Empty, "https://contoso.example/agent", string.Empty), (msi.App.Description, msi.Intune.InformationUrl, msi.Intune.PrivacyUrl));

        using var temp = TestPaths.Temp();
        string Package(string description)
        {
            var path = Path.Combine(temp, Guid.NewGuid().ToString("N") + ".msix");
            File.WriteAllBytes(path, Msix("transparent", description));
            return path;
        }

        Assert.Equal(Text, ProjectFactory.CreateFromInstaller(Package(Text)).App.Description);

        // Many packages only repeat their name there.
        Assert.Equal(string.Empty, ProjectFactory.CreateFromInstaller(Package("Contoso Notes")).App.Description);
    }

    // ------------------------------------------------------------------ the app

    private static AppHarness App(FakeCatalogue catalogue)
    {
        var app = new AppHarness();
        app.Vm.Winget = catalogue.Lookup;
        return app;
    }

    private static string Installer(AppHarness app, string name = "Notes.msi")
    {
        var path = Path.Combine(app.Work, name);
        File.WriteAllBytes(path, Msi());
        return path;
    }

    private static (string, string, string) Shown(PackageProject project) => (project.App.Description, project.Intune.InformationUrl, project.Intune.PrivacyUrl);

    private static ApplicationPageViewModel Details(AppHarness app)
    {
        app.Vm.GoToSection("application");
        return Assert.IsType<OverviewPageViewModel>(app.Vm.CurrentPage).Application;
    }

    [Fact]
    public async Task ANewMsiPackageIsFilledInFromTheCatalogue()
    {
        var catalogue = FakeCatalogue.Notes();
        using var app = App(catalogue);
        var project = await app.CreateAsync(Installer(app), finishChecks: true);
        Assert.Equal((Text, Info, Privacy), Shown(project));
        Assert.False(Details(app).LacksDetails);
        Assert.Null(project.Files[0].Analysis!.Winget);

        // Showing the page again doesn't ask again.
        var asked = catalogue.Asked.Count;
        project.App.Description = string.Empty;
        app.Vm.GoToSection("overview");
        app.Vm.GoToSection("installer");
        Assert.Equal((asked, string.Empty), (catalogue.Asked.Count, project.App.Description));
    }

    [Fact]
    public void WhatSomeoneTypedStaysAndTheInstallersOwnWordsGiveWay()
    {
        var project = new PackageProject();
        var own = new AppDetails("Contoso Notes for Windows", "http://contoso.example/old");
        ProjectFactory.FillDetails(project, own);
        project.Intune.PrivacyUrl = "https://typed.example/";

        Assert.Equal(["description", "information link"], ProjectFactory.FillDetails(project, new AppDetails(Text, Info, Privacy), replaces: own));
        Assert.Equal((Text, Info, "https://typed.example/"), Shown(project));

        project.App.Description = "Typed";
        Assert.Empty(ProjectFactory.FillDetails(project, new AppDetails("Another", "https://another.example/"), replaces: own));
        Assert.Equal(("Typed", Info, "https://typed.example/"), Shown(project));
    }

    [Fact]
    public async Task AnEarlierProjectIsOnlyFilledInWhenSomeoneAsks()
    {
        var catalogue = FakeCatalogue.Notes();
        using var app = App(catalogue);
        var project = ProjectFactory.CreateFromInstaller(Installer(app));
        project.App.Description = "Typed";
        project.Status.LastBuildFingerprint = ProjectFingerprint.Compute(project);
        var path = Path.Combine(app.Work, "Notes.pwproj");
        ProjectSerializer.Save(project, path);

        await app.Vm.OpenProjectAsync(path);
        app.Vm.GoToSection("installer");
        var opened = app.Vm.Session!.Project;
        Assert.Empty(catalogue.Asked);
        Assert.True(ProjectFingerprint.Matches(opened, opened.Status.LastBuildFingerprint));

        var page = Details(app);
        Assert.True(page.LacksDetails);
        await page.FindDetailsCommand.ExecuteAsync(null);
        Assert.Equal(("Typed", Info, Privacy), Shown(opened));
        Assert.Equal("Filled in the information link and privacy link from the winget catalogue. Check them before you publish.", app.Vm.Toast);
        Assert.False(page.LacksDetails);
    }

    [Fact]
    public async Task AskingSaysWhyNothingWasFound()
    {
        using var app = App(new FakeCatalogue());
        var project = await app.CreateAsync(Installer(app), finishChecks: true);
        Assert.Null(app.Vm.Toast is { Length: > 0 } toast && toast.Contains("catalogue", StringComparison.Ordinal) ? toast : null);

        var page = Details(app);
        await page.FindDetailsCommand.ExecuteAsync(null);
        Assert.Equal("The catalogue has no entry that matches Contoso Notes from Contoso.", app.Vm.Toast);

        app.Vm.Winget = FakeCatalogue.Notes(name: "Contoso Reader").Lookup;
        await page.FindDetailsCommand.ExecuteAsync(null);
        Assert.Equal("The winget catalogue has no details that are surely for Contoso Notes.", app.Vm.Toast);

        app.Vm.Winget = new FakeCatalogue { Problem = "Couldn't reach GitHub." }.Lookup;
        await page.FindDetailsCommand.ExecuteAsync(null);
        Assert.Equal("Couldn't reach GitHub.", app.Vm.Toast);
        Assert.Equal((string.Empty, string.Empty, string.Empty), Shown(project));
        Assert.True(page.FindDetailsCommand.CanExecute(null));
    }

    [Fact]
    public async Task ANewExePackageIsFilledInWithTheLookUpOfItsSwitches()
    {
        using var app = App(new FakeCatalogue());
        var project = await app.CreateAsync(TestPaths.NsisExe);
        var a = project.Files[0].Analysis!;
        (a.ProductName, a.Manufacturer, a.ProductVersion, a.Winget, a.WantsDetails) = ("Contoso Notes", "Contoso", "2.4.1", null, true);
        app.Vm.Winget = FakeCatalogue.Notes().Lookup;
        await Assert.IsType<InstallerHubViewModel>(app.Vm.CurrentPage).Installer.CheckWingetCommand.ExecuteAsync(null);
        Assert.Equal((Text, Info, Privacy), Shown(project));

        // Someone who empties a field doesn't get it back by checking again.
        project.App.Description = string.Empty;
        await Assert.IsType<InstallerHubViewModel>(app.Vm.CurrentPage).Installer.CheckWingetCommand.ExecuteAsync(null);
        Assert.Equal(string.Empty, project.App.Description);
    }

    [Fact]
    public async Task ARemovalRemediationIsNotLookedUpUntilItBecomesAPackage()
    {
        var catalogue = FakeCatalogue.Notes();
        using var app = App(catalogue);
        await app.Vm.CreateRemediationFromInstallerAsync(Installer(app));
        Assert.Empty(catalogue.Asked);
        app.Vm.ConvertToPackageCommand.Execute(null);
        for (var i = 0; i < 3000 && app.Vm.InstallerPage!.IsCheckingInstaller; i++)
        {
            await Task.Delay(10);
        }

        Assert.Equal((Text, Info, Privacy), Shown(app.Vm.Session!.Project));
    }

    [Fact]
    public async Task UpdatingTheInstallerLeavesTheDetailsAlone()
    {
        var catalogue = FakeCatalogue.Notes();
        using var app = App(catalogue);
        var project = await app.CreateAsync(Installer(app), finishChecks: true);
        project.App.Description = string.Empty;
        var asked = catalogue.Asked.Count;
        var next = Installer(app, "Notes-2.msi");
        app.Vm.ApplyInstallerUpdate(InstallerUpdate.Preview(project, next, InstallerAnalyzer.Analyze(next)));
        app.Vm.GoToSection("installer");
        Assert.Equal((string.Empty, Info, Privacy), Shown(app.Vm.Session!.Project));
        Assert.Equal(asked, catalogue.Asked.Count);
    }

    // ------------------------------------------------------------------ packages with more than one installer, and checks that take a while

    /// <summary>A package folder whose first step installs a runtime.</summary>
    private static string PackageWithRuntime(AppHarness app, string name = "Contoso Notes")
    {
        var folder = Path.Combine(app.Work, "Imported " + Guid.NewGuid().ToString("N"));
        Packaging.ToolkitLibrary.CopyDirectory(TestPaths.ToolkitTemplate, folder);
        var files = Directory.CreateDirectory(Path.Combine(folder, "Files")).FullName;
        File.WriteAllBytes(Path.Combine(files, "A-Runtime.msi"), Msi("App.ico", [("App.ico", Ico(Png(256, Orange)))], product: "Contoso Runtime"));
        File.WriteAllBytes(Path.Combine(files, "Notes.msi"), Msi("App.ico", [("App.ico", Ico(Png(256, Teal)))]));
        var script = Path.Combine(folder, "Invoke-AppDeployToolkit.ps1");
        File.WriteAllText(script, File.ReadAllText(script).Replace("AppName = ''", $"AppName = '{name}'", StringComparison.Ordinal)
            .Replace("## <Perform Installation tasks here>", "Start-ADTMsiProcess -Action Install -FilePath 'A-Runtime.msi'\n    Start-ADTMsiProcess -Action Install -FilePath 'Notes.msi'", StringComparison.Ordinal));
        return folder;
    }

    private static async Task Finish(AppHarness app)
    {
        for (var i = 0; app.Vm.InstallerPage!.IsCheckingInstaller; i++)
        {
            Assert.True(i < 3000, "The checks didn't finish.");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task AnImportedPackageIsLookedUpAtOnceForTheAppAndNotForItsRuntime()
    {
        using var app = App(FakeCatalogue.Notes());
        await app.Vm.ImportPackageAsync(PackageWithRuntime(app));
        await Finish(app);
        var project = app.Vm.Session!.Project;
        Assert.Equal("A-Runtime.msi", InstallerSwitches.MainInstaller(project)!.FileName);
        Assert.Equal("Notes.msi", InstallerSwitches.AppInstaller(project)!.FileName);
        Assert.Equal((Text, Info, Privacy), Shown(project));

        // The icon comes from the same installer, also when someone asks for it again.
        var icon = project.App.InstallerIcon;
        Assert.NotNull(icon);
        app.Vm.AppIcon!.ClearCommand.Execute(null);
        await app.Vm.AppIcon.UseInstallerIconCommand.ExecuteAsync(null);
        Assert.Equal(icon, project.App.InstallerIcon);

        // Opening the page of the installer later changes nothing, so a package built by then still counts.
        project.App.Description = string.Empty;
        project.Status.LastBuildFingerprint = ProjectFingerprint.Compute(project);
        app.Vm.GoToSection("installer");
        await Finish(app);
        Assert.True(ProjectFingerprint.Matches(project, project.Status.LastBuildFingerprint));
    }

    [Fact]
    public async Task APackageThatDoesNotSayWhichInstallerIsTheAppsIsLeftAlone()
    {
        var catalogue = FakeCatalogue.Notes();
        using var app = App(catalogue);
        await app.Vm.ImportPackageAsync(PackageWithRuntime(app, "Payroll"));
        await Finish(app);
        Assert.Empty(catalogue.Asked);
        Assert.Equal((string.Empty, string.Empty, string.Empty), Shown(app.Vm.Session!.Project));
        Assert.False(Details(app).LacksDetails);
        Assert.False(app.Vm.AppIcon!.CanUseInstallerIcon);
    }

    [Fact]
    public async Task UpdatingARuntimeInThePackageKeepsTheAppsIcon()
    {
        using var app = App(FakeCatalogue.Notes());
        await app.Vm.ImportPackageAsync(PackageWithRuntime(app));
        await Finish(app);
        var project = app.Vm.Session!.Project;
        var next = Path.Combine(app.Work, "B-Runtime.msi");
        File.WriteAllBytes(next, Msi("App.ico", [("App.ico", Ico(Png(256, White)))], product: "Contoso Runtime"));
        Assert.Equal(project.App.InstallerIcon, InstallerUpdate.Preview(project, next, InstallerAnalyzer.Analyze(next)).Updated.App.InstallerIcon);
    }

    [Fact]
    public async Task ARemovalRemediationForAnotherAppDoesNotKeepTheFirstOnesLinks()
    {
        using var app = App(new FakeCatalogue());
        await app.Vm.CreateRemediationFromInstallerAsync(TestPaths.Msi);
        var project = app.Vm.Session!.Project;
        Assert.Equal((string.Empty, string.Empty, string.Empty), Shown(project));

        ProjectFactory.PopulateRemovalFromInstaller(project, Installer(app));
        app.Vm.ConvertToPackageCommand.Execute(null);
        await Finish(app);
        Assert.Equal((string.Empty, string.Empty, string.Empty), Shown(project));
    }

    [Fact]
    public async Task AVersionTheCatalogueNoLongerHasIsLookedUpAgain()
    {
        using var app = App(FakeCatalogue.Notes());
        var project = await app.CreateAsync(TestPaths.NsisExe, finishChecks: true);
        var a = project.Files[0].Analysis!;
        var saved = new WingetFinding { Found = true, Id = "Contoso.Notes", Version = "1.0.0", ExactFile = true };
        (a.ProductName, a.Manufacturer, a.ProductVersion, a.Winget) = ("Contoso Notes", "Contoso", "2.4.1", saved);
        project.App.Description = string.Empty;
        await Details(app).FindDetailsCommand.ExecuteAsync(null);
        Assert.Equal((Text, Info, Privacy), Shown(project));

        // Only the texts come from the newer entry. Switches and detection stay with the one they were made from.
        Assert.Same(saved, a.Winget);
    }

    [Fact]
    public async Task ABuildWaitsForTheLookUpAndSkippingItLeavesTheFieldsAlone()
    {
        var catalogue = FakeCatalogue.Notes();
        catalogue.Hold = new TaskCompletionSource();
        using var app = App(catalogue);
        await app.Vm.CreateFromInstallerAsync(Installer(app));
        var project = app.Vm.Session!.Project;
        var page = Details(app);
        var build = app.Vm.NavItems.Select(n => n.Page).OfType<BuildPageViewModel>().Single();

        // While it's going on, everything says so.
        Assert.True(app.Vm.InstallerPage!.IsFindingDetails);
        Assert.False(build.BuildCommand.CanExecute(null));
        Assert.False(page.FindDetailsCommand.CanExecute(null));
        Assert.Equal("Looking in the winget catalogue…", page.FindDetailsLabel);
        Assert.StartsWith("Looking for the app's description and links", app.Vm.InstallerPage.CheckingText);

        build.SkipChecksCommand.Execute(null);
        catalogue.Hold.SetResult();
        await Task.Delay(100);
        Assert.Equal((string.Empty, string.Empty, string.Empty), Shown(project));
        Assert.True(build.BuildCommand.CanExecute(null));
        Assert.True(page.FindDetailsCommand.CanExecute(null));
        Assert.Equal("Find description and links", page.FindDetailsLabel);
    }

    [Fact]
    public async Task AFieldSomeoneEmptiesAfterAskingStaysEmpty()
    {
        using var app = App(FakeCatalogue.Notes());
        var project = await app.CreateAsync(TestPaths.NsisExe, finishChecks: true);
        var a = project.Files[0].Analysis!;
        (a.ProductName, a.Manufacturer, a.ProductVersion, a.Winget, a.WantsDetails) = ("Contoso Notes", "Contoso", "2.4.1", null, true);
        await Details(app).FindDetailsCommand.ExecuteAsync(null);
        Assert.Equal((Text, Info, Privacy), Shown(project));

        project.App.Description = string.Empty;
        await app.Vm.InstallerPage!.CheckWingetCommand.ExecuteAsync(null);
        Assert.Equal(string.Empty, project.App.Description);
    }
}
