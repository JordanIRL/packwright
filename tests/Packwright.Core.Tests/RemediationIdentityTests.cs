using System.Text;
using System.Text.Json.Nodes;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;

namespace Packwright.Core.Tests;

/// <summary>Which installers share one removal remediation, and which folder of the library it keeps.</summary>
public class RemediationIdentityTests
{
    private const string TeamsPlugIn = "Microsoft Teams VDI Citrix plugin";
    private const string ZoomPlugIn = "Zoom VDI Plugin Management(64bit)";
    private const string ContosoScript = "11111111-1111-1111-1111-111111111111";
    private const string CodeA = "{A1111111-2222-3333-4444-555555555555}";
    private const string CodeB = "{B1111111-2222-3333-4444-555555555555}";
    private const string Upgrade = "{C1111111-2222-3333-4444-555555555555}";

    /// <summary>An Inno Setup installer that says its name and publisher in its script.</summary>
    private static string Inno(string work, string name, string publisher, string version = "1.0")
    {
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(work, $"{publisher} {version}".Trim('.', ' '))).FullName, name + ".exe");
        File.WriteAllBytes(path, [.. AnalysisImportImprovementTests.BuildSimpleResourcePe([], "<assembly><description>JR.Inno.Setup</description></assembly>"u8.ToArray()), .. InstallerWriter.Inno("6.3.0", InstallerWriter.InnoTexts(name, $"{name} {version}", name, publisher, version, $@"{{autopf}}\{name}"), compressed: false)]);
        return path;
    }

    private static PackageProject Exe(string name, string publisher, string version = "1.0", InstallerFramework framework = InstallerFramework.InnoSetup) =>
        ProjectFactory.CreateForRemovalFromInstaller("setup.exe", new InstallerAnalysis
        {
            Kind = InstallerKind.Exe, Framework = framework, FileName = "setup.exe", ProductName = name, ProductVersion = version, CompanyName = publisher,
            SilentInstallArgs = "/silent", SilentUninstallArgs = "/silent",
        });

    private static PackageProject Msi(string name, string publisher, string productCode, string upgradeCode) =>
        ProjectFactory.CreateForRemovalFromInstaller("setup.msi", new InstallerAnalysis
        {
            Kind = InstallerKind.Msi, FileName = "setup.msi", ProductName = name, ProductVersion = "1.0", Manufacturer = publisher, ProductCode = productCode, UpgradeCode = upgradeCode,
        });

    private static PackageProject Msix(string name, string publisher, string identity) =>
        ProjectFactory.CreateForRemovalFromInstaller("app.msix", new InstallerAnalysis
        {
            Kind = InstallerKind.Msix, FileName = "app.msix", ProductName = name, ProductVersion = "1.0", PackagePublisher = publisher, PackageIdentityName = identity,
        });

    /// <summary>Citrix Workspace with the steps Packwright adds for the plug-ins it can carry.</summary>
    private static PackageProject Workspace(string publisher = "Citrix Systems, Inc.", string version = "24.9.0.225")
    {
        var project = Exe("Citrix Workspace", publisher, version, InstallerFramework.CitrixSetup);
        var cleanup = StepCatalog.Create("remove-leftovers", new Dictionary<string, string> { ["Folders"] = @"$envProgramFilesX86\Citrix" });
        project.Uninstall.Post.Add(cleanup);
        LeftoverAnalysis.AddMissingPlugIns(cleanup, project);
        return project;
    }

    private static string Save(string root, PackageProject project, string? projectPath = null, params PublishedRemediation[] published)
    {
        var plan = RemovalPlan.For(project);
        using var built = TestPaths.Temp();
        RemovalRemediation.WriteTo(built, project, plan);
        return RemediationLibrary.Save(root, built, plan, projectPath, published)!;
    }

    private static PublishedRemediation Published(string id = ContosoScript) =>
        new() { TenantId = "tenant", ScriptId = id, PublishedAt = new DateTimeOffset(2026, 3, 1, 9, 0, 0, TimeSpan.Zero), ScriptsHash = "sent", Scope = nameof(RemovalScope.Everywhere) };

    /// <summary>Makes the record one that an earlier release wrote.</summary>
    private static void MakeOlder(string folder)
    {
        var path = Path.Combine(folder, RemediationLibrary.RecordFile);
        var record = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.True(record.Remove("publisher"));
        Assert.True(record.Remove("fromProject"));
        Assert.True(record.Remove("codes"));
        File.WriteAllText(path, record.ToJsonString());
        Assert.Null(RemediationLibrary.ReadSavedRecord(folder)!.Publisher);
    }

    private static string Detect(string folder) => File.ReadAllText(Path.Combine(folder, RemovalRemediation.DetectionFile));

    private static string Name(string? folder) => Path.GetFileName(folder)!;

    private static void AssertHasBothPlugIns(RemovalPlan plan)
    {
        var teams = Assert.Single(plan.Names, r => RemovalPlan.Matches(r.Pattern, TeamsPlugIn));
        Assert.Matches(teams.Publisher, "Microsoft");
        Assert.DoesNotMatch(teams.Publisher, "Citrix Systems");
        var zoom = Assert.Single(plan.Names, r => RemovalPlan.Matches(r.Pattern, ZoomPlugIn));
        Assert.Matches(zoom.Publisher, "Zoom Communications, Inc.");
        Assert.DoesNotMatch(zoom.Publisher, "Citrix Systems");
        var app = plan.Names.Where(r => RemovalPlan.Matches(r.Pattern, "Citrix Workspace 2409")).ToList();
        Assert.NotEmpty(app);
        Assert.All(app, rule =>
        {
            Assert.Matches(rule.Publisher, "Citrix Systems, Inc.");
            Assert.DoesNotMatch(rule.Publisher, "Zoom");
            Assert.DoesNotMatch(rule.Publisher, "Microsoft");
        });
    }

    // ------------------------------------------------------------------ two companies, one name

    [Fact]
    public async Task AppsOfTwoCompaniesWithTheSameNameGetTheirOwnRemediationsInAnyOrder()
    {
        using var work = TestPaths.Temp();
        var contoso = Inno(work, "Notes", "Contoso");
        var wingtips = Inno(work, "Notes", "Wingtips Toys");
        var root = Path.Combine(work, "Library");

        var first = await BulkRemediation.GenerateAsync([contoso, wingtips], root);

        Assert.Equal(2, first.CreatedCount);
        Assert.Equal(["Contoso", "Wingtips Toys"], first.Items.Select(i => i.Publisher));
        Assert.Equal(["Notes", "Notes (2)"], first.Items.Select(i => Name(i.OutputFolder)));
        Assert.Empty(first.Items[0].Warnings);
        Assert.Contains(first.Items[1].Warnings, w => w.Contains("'Notes (2)'", StringComparison.Ordinal));
        var (contosoFolder, wingtipsFolder) = (first.Items[0].OutputFolder!, first.Items[1].OutputFolder!);
        Assert.DoesNotContain("Wingtips", Detect(contosoFolder), StringComparison.Ordinal);
        Assert.DoesNotContain("Contoso", Detect(wingtipsFolder), StringComparison.Ordinal);
        RemediationLibrary.AddPublication(contosoFolder, Published());

        // Again, the other way round and one at a time: each finds its own folder, and only Contoso's has been published.
        var again = await BulkRemediation.GenerateAsync([wingtips, contoso], root);
        Assert.All(again.Items, i => Assert.Equal(BulkRemediationOutcome.Unchanged, i.Outcome));
        Assert.Equal([wingtipsFolder, contosoFolder], again.Items.Select(i => i.OutputFolder));
        var alone = Assert.Single((await BulkRemediation.GenerateAsync([wingtips], root, new BulkRemediationOptions { RestartIntuneAfterRemoval = true })).Items);
        Assert.Equal((BulkRemediationOutcome.Updated, wingtipsFolder), (alone.Outcome, alone.OutputFolder));
        Assert.Empty(RemediationLibrary.ReadRecord(wingtipsFolder).Published);
        Assert.Equal(ContosoScript, Assert.Single(RemediationLibrary.ReadRecord(contosoFolder).Published).ScriptId);
    }

    [Fact]
    public async Task OneCompanyWrittenInTwoWaysMakesOneRemediationAndSoDoInstallersWithoutAPublisher()
    {
        using var work = TestPaths.Temp();
        var result = await BulkRemediation.GenerateAsync(
            [Inno(work, "Notes", "Contoso"), Inno(work, "Notes", "Contoso Ltd", "2.0"), Inno(work, "Tasks", ""), Inno(work, "Tasks", "", "2.0")],
            Path.Combine(work, "Library"));

        Assert.Equal(["Notes", "Tasks"], result.Items.Select(i => i.AppName));
        Assert.All(result.Items, i => Assert.Equal(2, i.SourcePaths.Count));
    }

    [Fact]
    public void AMissingPublisherOnlyMatchesWithACodeOfTheAppItself()
    {
        var named = RemovalPlan.For(Msi("Notes", "Contoso", CodeA, Upgrade));

        Assert.False(RemovalPlan.SameApp(named, RemovalPlan.For(Exe("Notes", ""))));
        Assert.False(RemovalPlan.SameApp(named, RemovalPlan.For(Msi("Notes", "", CodeB, "{D1111111-2222-3333-4444-555555555555}"))));
        Assert.True(RemovalPlan.SameApp(named, RemovalPlan.For(Msi("Notes", "", CodeB, Upgrade))));
        Assert.True(RemovalPlan.SameApp(named, RemovalPlan.For(Msi("Notes", "Fabrikam", CodeA, ""))));
        Assert.False(RemovalPlan.SameApp(named, RemovalPlan.For(Msi("Tasks", "Contoso", CodeA, Upgrade))));

        // A code that the package removes along with its app isn't the app's own.
        var other = Exe("Notes", "Wingtips Toys");
        other.Uninstall.Post.Add(StepCatalog.Create("uninstall-app", new Dictionary<string, string> { ["ProductCode"] = CodeA }));
        var otherPlan = RemovalPlan.For(other);
        Assert.Contains(CodeA, otherPlan.ProductCodes);
        Assert.False(RemovalPlan.SameApp(named, otherPlan));
    }

    [Fact]
    public void MsixPackagesOfTwoCompaniesWithOnePackageNameStayApart()
    {
        using var work = TestPaths.Temp();
        var contoso = Msix("Notes", "Contoso", "Notes");
        Assert.False(RemovalPlan.SameApp(RemovalPlan.For(contoso), RemovalPlan.For(Msix("Notes", "Wingtips Toys", "Notes"))));
        Assert.True(RemovalPlan.SameApp(RemovalPlan.For(contoso), RemovalPlan.For(Msix("Notes", "", "Notes"))));

        var folder = Save(work, contoso);
        Assert.Equal("Notes (2)", Name(RemediationLibrary.FolderFor(work, RemovalPlan.For(Msix("Notes", "Wingtips Toys", "Notes")))));
        MakeOlder(folder);
        Assert.Equal(folder, RemediationLibrary.FolderFor(work, RemovalPlan.For(contoso)));
    }

    // ------------------------------------------------------------------ the folder in the library

    [Fact]
    public void AnAppKeepsItsFolderAfterAnotherAppsFolderBeforeItIsDeleted()
    {
        using var work = TestPaths.Temp();
        var first = Save(work, Exe("Notes", "Contoso"));
        var second = Save(work, Exe("Notes", "Wingtips Toys"), published: Published());
        Assert.Equal("Notes (2)", Name(second));

        RemediationLibrary.Delete(work, first);

        Assert.Equal(second, Save(work, Exe("Notes", "Wingtips Toys")));
        Assert.Single(RemediationLibrary.ReadRecord(second).Published);
        Assert.Equal(first, RemediationLibrary.FolderFor(work, RemovalPlan.For(Exe("Notes", "Contoso"))));
    }

    [Fact]
    public void AnOlderRecordIsUpdatedForItsOwnAppAndNotForAnotherCompanys()
    {
        using var work = TestPaths.Temp();
        var folder = Save(work, Exe("Caf\u00E9 Notes", "Contoso Caf\u00E9"), published: Published());
        MakeOlder(folder);

        Assert.Equal("Caf\u00E9 Notes (2)", Name(RemediationLibrary.FolderFor(work, RemovalPlan.For(Exe("Caf\u00E9 Notes", "Wingtips Toys")))));
        Assert.Equal("Caf\u00E9 Notes (2)", Name(RemediationLibrary.FolderFor(work, RemovalPlan.For(Exe("Caf\u00E9 Notes", "")))));
        Assert.Equal(folder, Save(work, Exe("Caf\u00E9 Notes", "Contoso Caf\u00E9 Ltd", "2.0")));
        var record = RemediationLibrary.ReadRecord(folder);
        Assert.Equal("Contoso Caf\u00E9", record.Publisher);
        Assert.Single(record.Published);
    }

    [Fact]
    public void ScriptsThatDontSayWhichAppTheyAreForAreNotReplaced()
    {
        using var work = TestPaths.Temp();
        var folder = Save(work, Exe("Notes", "Contoso"));
        MakeOlder(folder);
        File.WriteAllText(Path.Combine(folder, RemovalRemediation.DetectionFile), "exit 0");
        Assert.Equal("Notes (2)", Name(RemediationLibrary.FolderFor(work, RemovalPlan.For(Exe("Notes", "Contoso")))));

        // Without a record, the script itself says whose it is.
        var other = Save(work, Exe("Tasks", "Contoso"));
        File.Delete(Path.Combine(other, RemediationLibrary.RecordFile));
        Assert.Equal(other, RemediationLibrary.FolderFor(work, RemovalPlan.For(Exe("Tasks", "Contoso"))));
        Assert.Equal("Tasks (2)", Name(RemediationLibrary.FolderFor(work, RemovalPlan.For(Exe("Tasks", "Wingtips Toys")))));
    }

    [Fact]
    public void CorrectingThePublisherInASavedProjectKeepsItsFolderAndHistory()
    {
        using var work = TestPaths.Temp();
        var path = Path.Combine(work, "Notes.pwproj");
        var project = Exe("Notes", "Contoso");
        var folder = Save(work, project, path, Published());

        project.App.Vendor = "Fabrikam";
        Assert.Equal("Notes (2)", Name(RemediationLibrary.FolderFor(work, RemovalPlan.For(project))));
        Assert.Equal(folder, RemediationLibrary.FolderFor(work, RemovalPlan.For(project), path));
        Assert.Equal(folder, Save(work, project, path));
        var record = RemediationLibrary.ReadRecord(folder);
        Assert.Equal("Fabrikam", record.Publisher);
        Assert.Single(record.Published);
    }

    // ------------------------------------------------------------------ plug-ins and renamed companies

    [Fact]
    public void CitrixWorkspaceKeepsBothPlugInsWithTheirOwnPublishersWhenMergedSavedAndSavedAgain()
    {
        using var work = TestPaths.Temp();
        var project = Workspace();
        var plan = RemovalPlan.For(project);
        Assert.Equal("Citrix Systems", plan.Publisher);
        AssertHasBothPlugIns(plan);

        // A later release under the company's new name, without the plug-ins, is the same app.
        var renamed = RemovalPlan.For(Exe("Citrix Workspace", "Cloud Software Group, Inc.", "25.3.0.0", InstallerFramework.CitrixSetup));
        Assert.True(RemovalPlan.SameApp(plan, renamed));
        AssertHasBothPlugIns(RemovalPlan.Merge([renamed, plan]));
        AssertHasBothPlugIns(RemovalPlan.Merge([plan, renamed]));

        var folder = Save(work, project, published: Published());
        var script = Detect(folder);
        Assert.Contains("Microsoft Teams VDI Citrix plugin", script, StringComparison.Ordinal);
        Assert.Contains("Zoom VDI Plugin Management", script, StringComparison.Ordinal);
        foreach (var older in new[] { false, true })
        {
            if (older)
            {
                MakeOlder(folder);
            }

            Assert.Equal(folder, RemediationLibrary.FolderFor(work, renamed));

            // The plug-ins' publishers are in the script too. They don't make it Zoom's or Microsoft's app.
            foreach (var maker in new[] { "Zoom Communications, Inc.", "Microsoft Corporation" })
            {
                var other = RemovalPlan.For(Exe("Citrix Workspace", maker));
                Assert.False(RemovalPlan.SameApp(plan, other));
                Assert.Equal("Citrix Workspace (2)", Name(RemediationLibrary.FolderFor(work, other)));
            }

            Assert.Equal(folder, Save(work, project));
            Assert.Equal(script, Detect(folder));
            Assert.Single(RemediationLibrary.ReadRecord(folder).Published);
        }
    }

    [Fact]
    public async Task ABulkRunKeepsTheProjectsPlugInRulesForCitrixWorkspace()
    {
        using var work = TestPaths.Temp();
        var root = Path.Combine(work, "Library");
        var folder = Save(root, Workspace());
        var script = Detect(folder);

        var item = Assert.Single((await BulkRemediation.GenerateAsync([Inno(work, "Citrix Workspace", "Cloud Software Group, Inc.", "25.3")], root)).Items);

        Assert.Equal((BulkRemediationOutcome.Skipped, folder), (item.Outcome, item.OutputFolder));
        Assert.Equal(script, Detect(folder));
    }

    [Fact]
    public async Task CitrixWorkspaceAndZoomStaySeparateRemediations()
    {
        using var work = TestPaths.Temp();
        var result = await BulkRemediation.GenerateAsync(
            [Inno(work, "Citrix Workspace", "Citrix Systems, Inc."), Inno(work, "Zoom Workplace", "Zoom Communications, Inc.")],
            Path.Combine(work, "Library"));

        Assert.Equal(["Citrix Workspace", "Zoom Workplace"], result.Items.Select(i => Name(i.OutputFolder)));
        Assert.Equal(["Citrix Systems", "Zoom Communications"], result.Items.Select(i => i.Publisher));
        Assert.False(RemovalPlan.SameApp(RemovalPlan.For(Workspace()), RemovalPlan.For(Exe("Zoom Workplace", "Zoom Communications, Inc."))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ZoomReleasesUnderTheOldAndNewCompanyNameMergeAndUpdateInPlace(bool olderRecord)
    {
        using var work = TestPaths.Temp();
        var root = Path.Combine(work, "Library");
        var before = Inno(work, "Zoom Workplace", "Zoom Video Communications, Inc.", "5.17");
        var after = Inno(work, "Zoom Workplace", "Zoom Communications, Inc.", "6.2");

        var folder = Assert.Single((await BulkRemediation.GenerateAsync([before], root)).Items).OutputFolder!;
        RemediationLibrary.AddPublication(folder, Published());
        if (olderRecord)
        {
            MakeOlder(folder);
        }

        var updated = Assert.Single((await BulkRemediation.GenerateAsync([after], root)).Items);
        Assert.Equal((BulkRemediationOutcome.Updated, folder), (updated.Outcome, updated.OutputFolder));
        Assert.Single(RemediationLibrary.ReadRecord(folder).Published);

        var merged = Assert.Single((await BulkRemediation.GenerateAsync([before, after], Path.Combine(work, "Merged"))).Items);
        Assert.Equal(2, merged.SourcePaths.Count);
    }

    /// <summary>Wingtips' app, which uninstalls an MSI that is Contoso's.</summary>
    private static PackageProject WingtipsWithContososMsi()
    {
        var project = Exe("Notes", "Wingtips Toys");
        project.Uninstall.Post.Add(StepCatalog.Create("uninstall-app", new Dictionary<string, string> { ["ProductCode"] = CodeA }));
        return project;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACodeThatAnotherCompanysRemediationAlsoRemovesDoesNotTakeItsFolder(bool madeByAnEarlierRelease)
    {
        using var work = TestPaths.Temp();
        var first = Save(work, WingtipsWithContososMsi(), @"C:\p\Wingtips.pwproj", Published());
        if (madeByAnEarlierRelease)
        {
            MakeOlder(first);
        }

        var second = Save(work, Msi("Notes", "Contoso", CodeA, Upgrade), @"C:\p\Contoso.pwproj");

        Assert.Equal(("Notes", "Notes (2)"), (Name(first), Name(second)));
        Assert.Contains("Wingtips", Detect(first), StringComparison.Ordinal);
        Assert.Single(RemediationLibrary.ReadRecord(first).Published);
        Assert.Empty(RemediationLibrary.ReadRecord(second).Published);
    }

    [Fact]
    public void AnAppsOwnNumberedFolderWinsOverAnEarlierOneThatListsItsCode()
    {
        using var work = TestPaths.Temp();
        Save(work, Exe("Notes", "Wingtips Toys"), @"C:\p\Wingtips.pwproj", Published());
        var own = Save(work, Msi("Notes", "Contoso", CodeA, Upgrade));
        Save(work, WingtipsWithContososMsi(), @"C:\p\Wingtips.pwproj");

        Assert.Equal("Notes (2)", Name(own));
        Assert.Equal(own, Save(work, Msi("Notes", "Contoso", CodeA, Upgrade)));
    }

    [Fact]
    public void ACompanyThatChangedItsNameKeepsItsFolderByTheCodeOfItsOwnApp()
    {
        using var work = TestPaths.Temp();
        var first = Save(work, Msi("Notes", "Contoso", CodeA, Upgrade), null, Published());

        Assert.Equal(first, Save(work, Msi("Notes", "Adatum", CodeB, Upgrade)));
        Assert.Single(RemediationLibrary.ReadRecord(first).Published);
    }

    [Fact]
    public void NotepadPlusPlusAsExeAndMsiIsOneApp()
    {
        var exe = new InstallerAnalysis { Kind = InstallerKind.Exe, Framework = InstallerFramework.Nsis, FileName = "npp.8.8.1.Installer.x64.exe", ProductName = "Notepad++", ProductVersion = "8.8.1", CompanyName = "Don HO don.h@free.fr" };
        var msi = new InstallerAnalysis { Kind = InstallerKind.Msi, FileName = "npp.msi", ProductName = "Notepad++ (64-bit x64)", ProductVersion = "8.8.1", Manufacturer = "Notepad++ Team", ProductCode = CodeA, UpgradeCode = Upgrade };
        KnownInstallers.Apply(exe);
        KnownInstallers.Apply(msi);

        Assert.True(RemovalPlan.SameApp(
            RemovalPlan.For(ProjectFactory.CreateForRemovalFromInstaller(exe.FileName, exe)),
            RemovalPlan.For(ProjectFactory.CreateForRemovalFromInstaller(msi.FileName, msi))));
    }

    [Theory]
    [InlineData(1, 2, 3)]
    [InlineData(1, 3, 2)]
    [InlineData(2, 1, 3)]
    [InlineData(3, 2, 1)]
    public async Task InstallersLinkedByACodeAreCombinedInAnyOrder(params int[] order)
    {
        using var work = TestPaths.Temp();
        var files = new[]
        {
            EditedMsi(work, 1, "Contoso", CodeA, Upgrade),
            EditedMsi(work, 2, "Wingtips Toys", CodeB, CodeB),
            EditedMsi(work, 3, "Contoso", Upgrade, CodeB),
        };

        var result = await BulkRemediation.GenerateAsync(order.Select(n => files[n - 1]).ToList(), Path.Combine(work, "Library"));

        Assert.Equal(3, Assert.Single(result.Items).SourcePaths.Count);
    }

    private static string EditedMsi(string work, int number, string publisher, string productCode, string upgradeCode)
    {
        var path = Path.Combine(work, $"{number}.msi");
        File.Copy(TestPaths.Msi, path);
        File.SetAttributes(path, FileAttributes.Normal);
        dynamic installer = Activator.CreateInstance(Type.GetTypeFromProgID("WindowsInstaller.Installer", throwOnError: true)!)!;
        dynamic database = installer.OpenDatabase(path, 1);
        foreach (var (property, value) in new[] { ("ProductName", "Notes"), ("Manufacturer", publisher), ("ProductCode", productCode), ("UpgradeCode", upgradeCode) })
        {
            dynamic view = database.OpenView($"UPDATE `Property` SET `Value` = '{value}' WHERE `Property` = '{property}'");
            view.Execute();
            view.Close();
            System.Runtime.InteropServices.Marshal.FinalReleaseComObject(view);
        }

        database.Commit();
        System.Runtime.InteropServices.Marshal.FinalReleaseComObject(database);
        System.Runtime.InteropServices.Marshal.FinalReleaseComObject(installer);
        return path;
    }
}
