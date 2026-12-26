using System.Text.Json.Nodes;
using Packwright.App.ViewModels;
using Packwright.Core.Analysis;
using Packwright.Core.Import;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;
using Packwright.Core.Workflow;
using static Packwright.Core.Tests.IconWriter;

namespace Packwright.Core.Tests;

/// <summary>The app's icon, as it comes out of an installer and as a project uses it.</summary>
public class InstallerIconTests
{
    /// <summary>Reads a PNG with Windows' own decoder, so a mistake in Packwright's can't hide itself.</summary>
    private static System.Drawing.Bitmap Open(byte[]? png)
    {
        Assert.NotNull(png);
        return new System.Drawing.Bitmap(new MemoryStream(png));
    }

    private static (int Size, Colour Middle, Colour Corner) Look(byte[]? png)
    {
        using var image = Open(png);
        Colour At(int x, int y) => image.GetPixel(x, y) is var c && c.A == 0 ? Clear : new Colour(c.R, c.G, c.B, c.A);
        Assert.Equal(image.Width, image.Height);
        return (image.Width, At(image.Width / 2, image.Height / 2), At(0, 0));
    }

    private static byte[]? IconOf(byte[] installer, string extension)
    {
        using var temp = TestPaths.Temp();
        return InstallerAnalyzer.Analyze(Write(temp, installer, "setup" + extension)).Icon;
    }

    private static string Write(string folder, byte[] installer, string name)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, installer);
        return path;
    }

    private static byte[] TealIcon => Ico(Png(256, Teal));

    // ------------------------------------------------------------------ pictures

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(24)]
    [InlineData(32)]
    public void ABitmapOfAnyDepthKeepsItsColoursAndWhatIsSeeThrough(int depth)
    {
        // Three colours don't fit in one bit, so that one has a see-through edge in the colour of the square.
        Colour Pixel(int x, int y) => Square(48, Teal)(x, y) is { Alpha: 0 } ? new Colour(0, 0, 0, 0) : depth > 1 && x > 24 ? Orange : Teal;
        var png = IconImage.FromIcon(Ico(Bitmap(48, depth, Pixel)))!.ToPng();

        using var image = Open(png);
        Assert.Equal((48, 48), (image.Width, image.Height));
        for (var y = 0; y < 48; y++)
        {
            for (var x = 0; x < 48; x++)
            {
                var (wanted, c) = (Pixel(x, y), image.GetPixel(x, y));
                Assert.Equal(wanted.Alpha, c.A);
                Assert.True(wanted.Alpha == 0 || (wanted.Red, wanted.Green, wanted.Blue) == (c.R, c.G, c.B), $"{x},{y} is {c}");
            }
        }
    }

    [Fact]
    public void A32BitPictureWithoutTransparencyOfItsOwnUsesTheMask()
    {
        var png = IconImage.FromIcon(Ico(Bitmap(48, 32, Square(48, Teal), alpha: false)))!.ToPng();
        Assert.Equal((48, Teal, Clear), Look(png));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 4)]
    [InlineData(0, 8)]
    [InlineData(0, 16)]
    [InlineData(2, 8)]
    [InlineData(2, 16)]
    [InlineData(3, 2)]
    [InlineData(3, 4)]
    [InlineData(3, 8)]
    [InlineData(4, 8)]
    [InlineData(4, 16)]
    [InlineData(6, 8)]
    [InlineData(6, 16)]
    public void EveryKindOfPngIsReadAsWindowsReadsIt(int type, int depth)
    {
        Colour Pixel(int x, int y) => type is 0 or 4
            ? (x + y) % 3 == 0 ? White : new Colour(0, 0, 0)
            : ((x / 5 + y / 3) % 3) switch { 0 => Teal, 1 => Orange, _ => type == 2 ? White : Clear };
        foreach (var interlaced in new[] { false, true })
        {
            var source = Png(37, 41, Pixel, type, depth, interlaced);
            using var expected = Open(source);
            using var actual = Open(IconImage.FromPng(source)!.ToPng());
            Assert.Equal(expected.Size, actual.Size);
            for (var y = 0; y < 41; y++)
            {
                for (var x = 0; x < 37; x++)
                {
                    var (e, a) = (expected.GetPixel(x, y), actual.GetPixel(x, y));
                    Assert.True(e == a || (e.A == 0 && a.A == 0), $"{x},{y} is {a} instead of {e}");
                }
            }
        }
    }

    [Fact]
    public void AFilteredPngComesBackAsItWas()
    {
        // The toolkit's own picture uses every filter, as pictures from real tools do.
        var source = File.ReadAllBytes(Path.Combine(TestPaths.ToolkitTemplate, "Assets", "AppIcon.png"));
        using var expected = Open(source);
        var image = IconImage.FromPng(source)!;
        Assert.Equal((expected.Width, expected.Height), (image.Width, image.Height));
        using var actual = Open(image.ToPng());
        for (var y = 0; y < expected.Height; y += 7)
        {
            for (var x = 0; x < expected.Width; x += 5)
            {
                var (e, a) = (expected.GetPixel(x, y), actual.GetPixel(x, y));
                Assert.True(e == a || (e.A == 0 && a.A == 0), $"{x},{y} is {a} instead of {e}");
            }
        }
    }

    [Fact]
    public void ALargePictureIsScaledDownWithoutDarkEdges()
    {
        var image = IconImage.FromPng(Png(1000, Teal))!.Fit();
        Assert.Equal((256, Teal, Clear), Look(image.ToPng()));

        // A half-covered edge is half see-through, and still teal.
        for (var i = 0; i < image.Pixels.Length; i += 4)
        {
            Assert.True(image.Pixels[i + 3] == 0 || (image.Pixels[i], image.Pixels[i + 1], image.Pixels[i + 2]) == (0, 128, 128));
        }
    }

    [Fact]
    public void DamagedPicturesAndProgramsGiveNoIconInsteadOfAnError()
    {
        byte[][] files = [Ico(Png(48, Teal), Bitmap(48, 8, Square(48, Orange)), Bitmap(32, 32, Square(32, Teal))), Program([Png(48, Teal), Bitmap(32, 4, Square(32, Orange))])];
        var random = new Random(7);
        foreach (var file in files)
        {
            for (var i = 0; i < 1500; i++)
            {
                var damaged = file.ToArray();
                for (var n = 0; n < 1 + (i % 6); n++)
                {
                    // Most sizes and positions are near the start.
                    damaged[random.Next(i % 2 == 0 ? Math.Min(1600, damaged.Length) : damaged.Length)] = (byte)random.Next(256);
                }

                damaged = i % 3 == 0 ? damaged[..random.Next(damaged.Length)] : damaged;
                using var stream = new MemoryStream(damaged);
                _ = InstallerIcon.FromProgram(stream);
                _ = IconImage.FromIcon(damaged)?.ToPng();
            }
        }

        // Many entries for one large picture that shows nothing would take a long time each.
        var blank = Png(1024, 1024, (_, _) => Clear);
        var list = Ico(blank);
        byte[] entries = [.. list[..4], 64, 0, .. Enumerable.Repeat(list[6..18].Concat(BitConverter.GetBytes(6 + (64 * 16))), 64).SelectMany(e => e), .. blank];
        var started = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(IconImage.FromIcon(entries));
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(3), $"It took {started.Elapsed}.");

        // Sizes that would need gigabytes.
        var huge = Png(48, Teal);
        huge[16] = huge[20] = 0x7F;
        Assert.Null(IconImage.FromPng(huge));
        Assert.Null(IconImage.FromIcon(Ico(huge)));
    }

    // ------------------------------------------------------------------ installers

    [Fact]
    public void AProgramGivesTheLargestPictureOfItsFirstIcon()
    {
        var program = Program(
            [Bitmap(16, 4, Square(16, Orange)), Bitmap(48, 8, Square(48, Orange)), Bitmap(48, 32, Square(48, Orange)), Png(256, Teal)],
            [Png(256, Orange)]);
        Assert.Equal((256, Teal, Clear), Look(IconOf(program, ".exe")));
    }

    [Fact]
    public void ADamagedLargePictureLeavesTheNextOne()
    {
        var broken = Png(256, Orange)[..200];
        Assert.Equal((48, Teal, Clear), Look(IconOf(Program([broken, Bitmap(48, 32, Square(48, Teal))]), ".exe")));
    }

    [Fact]
    public void TheIconOfTheToolThatMadeTheInstallerIsNotTheApps()
    {
        // Built with NSIS without choosing an icon.
        using (var program = File.OpenRead(TestPaths.NsisExe))
        {
            Assert.NotNull(PeInfo.ReadIcon(program));
        }

        Assert.Null(InstallerAnalyzer.Analyze(TestPaths.NsisExe).Icon);
        Assert.Null(InstallerAnalyzer.FindIcon(TestPaths.NsisExe));
    }

    [Fact]
    public void APictureTooSmallForCompanyPortalIsLeftOut() => Assert.Null(IconOf(Program([Bitmap(16, 32, Square(16, Teal))]), ".exe"));

    [Fact]
    public void AnMsiGivesTheIconItShowsInInstalledApps()
    {
        var other = ("Other.ico", Ico(Png(256, Orange)));
        Assert.Equal((256, Teal, Clear), Look(IconOf(Msi("App.ico", [other, ("App.ico", TealIcon)], [new("Contoso Notes", "Other.ico")]), ".msi")));

        // Some tools store it as a small program with only the icon in it.
        Assert.Equal((256, Teal, Clear), Look(IconOf(Msi("ARPPRODUCTICON.exe", [other, ("ARPPRODUCTICON.exe", Program([Png(256, Teal)]))]), ".msi")));
    }

    [Fact]
    public void AnMsiWithoutAnIconForInstalledAppsGivesTheOneOfItsMainShortcut()
    {
        var msi = Msi("", [("Remove.ico", Ico(Png(256, Orange))), ("Tools.ico", Ico(Png(256, Orange))), ("App.ico", TealIcon)],
            [new("Uninstall Contoso Notes", "Remove.ico"), new("Command line", "Tools.ico"), new("Contoso Notes", "App.ico")]);
        Assert.Equal((256, Teal, Clear), Look(IconOf(msi, ".msi")));
    }

    [Fact]
    public void AnMsiWithoutAnIconTableGivesTheOneOfTheProgramItsShortcutStarts()
    {
        (string, byte[])[] files = [("Helper", Program([Png(256, Orange)])), ("Notes", Program([Png(256, Teal)]))];
        var msi = Msi(files: files, shortcuts: [new("Contoso Notes Help", File: "Helper"), new("Contoso Notes", File: "Notes")]);
        Assert.Equal((256, Teal, Clear), Look(IconOf(msi, ".msi")));

        // The program's icon is better than a tiny one, and a tiny one is better than none.
        var small = ("Small.ico", Ico(Bitmap(32, 32, Square(32, Orange))));
        Assert.Equal((256, Teal, Clear), Look(IconOf(Msi("Small.ico", [small], [new("Contoso Notes", File: "Notes")], files), ".msi")));
        Assert.Equal((32, Orange, Clear), Look(IconOf(Msi("Small.ico", [small]), ".msi")));
        Assert.Null(IconOf(Msi(), ".msi"));
    }

    [Fact]
    public void AnIconForAGuideOrToolNeverReplacesTheAppsOwn()
    {
        var guide = ("Book.ico", Ico(Png(256, Orange)));
        (string, byte[])[] files = [("Notes", Program([Png(256, Teal)]))];

        // Windows shows the program's icon for a shortcut without one of its own.
        var msi = Msi("", [guide], [new("Getting Started", "Book.ico"), new("Contoso Notes", File: "Notes")], files);
        Assert.Equal((256, Teal, Clear), Look(IconOf(msi, ".msi")));

        // A larger picture isn't a better one when it's for something else.
        var small = ("App.ico", Ico(Bitmap(32, 32, Square(32, Teal))));
        msi = Msi("App.ico", [small, guide], [new("Contoso Notes", "App.ico"), new("Getting Started", "Book.ico")]);
        Assert.Equal((32, Teal, Clear), Look(IconOf(msi, ".msi")));

        // It's still better than none.
        Assert.Equal((256, Orange, Clear), Look(IconOf(Msi("", [guide], [new("Contoso Notes"), new("Getting Started", "Book.ico")]), ".msi")));
    }

    [Fact]
    public void AnAppCalledHelpDeskKeepsItsOwnShortcut()
    {
        (string, byte[])[] icons = [("App.ico", TealIcon), ("Other.ico", Ico(Png(256, Orange)))];
        Shortcut[] shortcuts = [new("Report viewer", "Other.ico"), new("Uninstall Contoso Help Desk", "Other.ico"), new("Contoso Help Desk", "App.ico")];
        Assert.Equal((256, Teal, Clear), Look(IconOf(Msi("", icons, shortcuts, product: "Contoso Help Desk"), ".msi")));
    }

    [Fact]
    public void AnMsixGivesItsLargestLogoWithoutTheEmptySpaceAroundIt()
    {
        var files = new[]
        {
            ("Assets/Small.scale-100.png", Png(44, Orange)), ("Assets/Small.targetsize-48.png", Png(48, Orange)),
            ("Assets/Small.targetsize-256_altform-unplated.png", Png(256, Teal)), ("Assets/Small.targetsize-256_contrast-black.png", Png(256, 256, (_, _) => Orange)),
            ("Assets/SmallPrint.png", Png(256, 256, (_, _) => Orange)), ("Assets/Tile.scale-100.png", Png(150, Orange)),
        };
        Assert.Equal((192, Teal, Teal), Look(IconOf(Msix("transparent", files), ".msix")));
    }

    [Fact]
    public void AWhiteMsixLogoGetsTheColourOfItsTile()
    {
        var white = ("Assets/Small.targetsize-256.png", Png(256, White));
        Assert.Equal((256, White, Orange), Look(IconOf(Msix("#FF8000", white), ".msix")));
        Assert.Equal((256, White, new Colour(0, 0x78, 0xD4)), Look(IconOf(Msix("transparent", white), ".msix")));

        Assert.Equal((256, White, new Colour(0, 0, 0)), Look(IconOf(Msix("black", white), ".msix")));

        // One made for a light background needs none, even when it's smaller.
        var dark = ("Assets/Small.targetsize-48_altform-lightunplated.png", Png(48, Teal));
        Assert.Equal((36, Teal, Teal), Look(IconOf(Msix("#FF8000", white, dark), ".msix")));
    }

    [Fact]
    public void AnExeWithoutAnIconOfItsOwnGivesTheOneOfTheMsiInsideIt()
    {
        using var temp = TestPaths.Temp();
        var cabinet = CabWriter.Write(
        [
            ("vcredist.msi", Msi("App.ico", [("App.ico", Ico(Png(256, White)))], product: "Microsoft Visual C++ 2022 X64 Minimum Runtime")),
            ("plugin.msi", Msi("App.ico", [("App.ico", Ico(Png(256, Orange)))], product: "Contoso Spelling")),
            ("notes.msi", Msi("App.ico", [("App.ico", TealIcon)], product: "Contoso Notes")),
        ], CabWriter.Method.MsZip);
        byte[] stub = [.. "MZ"u8, .. new byte[4000]];
        var path = Write(temp, [.. stub, .. cabinet], "Contoso Notes Setup.exe");

        Assert.Null(InstallerAnalyzer.Analyze(path).Icon);
        Assert.Equal((256, Teal, Clear), Look(InstallerAnalyzer.FindIcon(path)));
    }

    // ------------------------------------------------------------------ projects

    private static PackageProject Notes(string folder, Colour colour, string name = "Notes.msi") =>
        ProjectFactory.CreateFromInstaller(Write(folder, Msi("App.ico", [("App.ico", Ico(Png(256, colour)))]), name));

    [Fact]
    public async Task ANewPackageUsesTheInstallersIconEverywhereWithoutAnotherFile()
    {
        using var work = TestPaths.Temp();
        var project = Notes(work, Teal);
        Assert.True(project.App.UsesInstallerIcon);
        Assert.Equal(string.Empty, project.App.IconPath);
        Assert.DoesNotContain(ProjectValidator.Validate(project), i => i.Message.Contains("icon", StringComparison.OrdinalIgnoreCase));

        // The default logo is for packages without an icon.
        var logo = Path.Combine(TestPaths.ToolkitTemplate, "Assets", "AppIcon.png");
        var result = await PackageBuilder.BuildAsync(project, new BuildOptions
        {
            ToolkitPath = TestPaths.CreateToolkit(), OutputPath = Path.Combine(work, "Output"), DefaultLogoPath = logo, DefaultDarkLogoPath = logo,
        });
        Assert.Equal(project.App.InstallerIcon, File.ReadAllBytes(Path.Combine(result.PackagePath, "Assets", "Logo.png")));
        Assert.False(File.Exists(Path.Combine(result.PackagePath, "Assets", "LogoDark.png")));
        Assert.Contains("Added the installer's icon for dialogs and Company Portal", result.Log);
        var config = File.ReadAllText(Path.Combine(result.PackagePath, "Config", "config.psd1"));
        Assert.Contains(@"..\Assets\Logo.png", config);
        Assert.Equal(project.App.InstallerIcon, File.ReadAllBytes(Path.Combine(result.IntunePath, "Icon.png")));
        Assert.Contains("\"Icon.png\"", string.Concat(Directory.GetFiles(result.IntunePath, "*.json").Select(File.ReadAllText)));

        // The build counts as current until the icon changes.
        Assert.Equal(result.Fingerprint, ProjectFingerprint.Compute(project));
        project.App.InstallerIcon = Png(64, Orange);
        Assert.NotEqual(result.Fingerprint, ProjectFingerprint.Compute(project));
    }

    [Fact]
    public void TheIconStaysWithTheProjectWhenItIsSavedAndMoved()
    {
        using var work = TestPaths.Temp();
        var project = Notes(work, Teal);
        var icon = project.App.InstallerIcon;
        var first = Path.Combine(work, "Notes.pwproj");
        ProjectSerializer.Save(project, first);
        Assert.Equal(icon, project.App.InstallerIcon);

        File.Delete(Path.Combine(work, "Notes.msi"));
        var moved = Path.Combine(Directory.CreateDirectory(Path.Combine(work, "Elsewhere")).FullName, "Notes.pwproj");
        File.Move(first, moved);
        Assert.Equal(icon, ProjectSerializer.Load(moved).App.InstallerIcon);
    }

    [Fact]
    public void ProjectsWithoutAnInstallerIconAreSavedAsBefore()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        Assert.False(project.App.HasIcon);
        Assert.DoesNotContain("nstallerIcon", ProjectSerializer.Serialize(project));

        // Something else in its place is dropped rather than used.
        var json = JsonNode.Parse(ProjectSerializer.Serialize(project))!;
        json["app"]!["installerIcon"] = Convert.ToBase64String("not a picture"u8);
        Assert.Null(ProjectSerializer.Deserialize(json.ToJsonString()).App.InstallerIcon);
    }

    [Fact]
    public void AnImageOfTheProjectsOwnReplacesTheInstallersIcon()
    {
        using var work = TestPaths.Temp();
        var project = Notes(work, Teal);
        project.App.IconPath = Write(work, Png(64, Orange), "own.png");
        Assert.Null(project.App.InstallerIcon);
        Assert.True(project.App.HasIcon);
        Assert.False(project.App.UsesInstallerIcon);

        // Reading an installer doesn't change that.
        ProjectFactory.TakeIcon(project, new InstallerAnalysis { Kind = InstallerKind.Msi, Icon = Png(256, Teal) });
        Assert.False(project.App.UsesInstallerIcon);
    }

    [Fact]
    public void AnotherInstallerInPlaceOfTheFirstBringsItsOwnIcon()
    {
        using var work = TestPaths.Temp();
        var project = Notes(work, Orange, "Wrong.msi");
        PackageFile Add(byte[] msi, string name) => ProjectFactory.AddInstaller(project, Path.Combine(work, name), InstallerAnalyzer.Analyze(Write(work, msi, name)), populateMetadata: true);

        // One beside it, such as a plug-in, doesn't.
        Add(Msi("App.ico", [("App.ico", TealIcon)]), "Plugin.msi");
        Assert.Equal((256, Orange, Clear), Look(project.App.InstallerIcon));

        project.Files.Clear();
        Add(Msi("App.ico", [("App.ico", TealIcon)]), "Right.msi");
        Assert.Equal((256, Teal, Clear), Look(project.App.InstallerIcon));

        project.Files.Clear();
        Add(Msi(), "Plain.msi");
        Assert.False(project.App.HasIcon);
    }

    [Fact]
    public void UpdatingTheInstallerTakesItsNewIconAndLeavesAnOwnImageOrNoneAlone()
    {
        using var work = TestPaths.Temp();
        var project = Notes(work, Teal);
        var next = Write(work, Msi("App.ico", [("App.ico", Ico(Png(256, Orange)))]), "Notes-2.msi");
        InstallerUpdate Update() => InstallerUpdate.Preview(project, next, InstallerAnalyzer.Analyze(next));

        var update = Update();
        Assert.Equal((256, Orange, Clear), Look(update.Updated.App.InstallerIcon));
        Assert.Contains(update.Changes, c => c.Label == "App icon");
        Assert.Equal((256, Teal, Clear), Look(project.App.InstallerIcon));

        // The same icon isn't a change, and a release without one keeps the last.
        project.App.InstallerIcon = update.Updated.App.InstallerIcon;
        Assert.DoesNotContain(Update().Changes, c => c.Label == "App icon");
        File.WriteAllBytes(next, Msi());
        Assert.True(Update().Updated.App.UsesInstallerIcon);

        File.WriteAllBytes(next, Msi("App.ico", [("App.ico", TealIcon)]));
        project.App.InstallerIcon = null;
        Assert.False(Update().Updated.App.HasIcon);
        project.App.IconPath = @"C:\Icons\own.png";
        Assert.Equal((@"C:\Icons\own.png", null), (Update().Updated.App.IconPath, Update().Updated.App.InstallerIcon));
    }

    [Fact]
    public void AnImportedPackageTakesTheInstallersIconUnlessItHasALogo()
    {
        using var work = TestPaths.Temp();
        ToolkitLibrary.CopyDirectory(TestPaths.ToolkitTemplate, work);
        Directory.CreateDirectory(Path.Combine(work, "Files"));
        Write(Path.Combine(work, "Files"), Msi("App.ico", [("App.ico", TealIcon)]), "Notes.msi");
        var script = Path.Combine(work, "Invoke-AppDeployToolkit.ps1");
        File.WriteAllText(script, File.ReadAllText(script).Replace("## <Perform Installation tasks here>", "Start-ADTMsiProcess -Action Install -FilePath 'Notes.msi'", StringComparison.Ordinal));
        Assert.Equal((256, Teal, Clear), Look(ScriptImporter.ImportFolder(work).Project.App.InstallerIcon));

        // The app isn't always what's installed first.
        Write(Path.Combine(work, "Files"), Msi("App.ico", [("App.ico", Ico(Png(256, Orange)))], product: "Fabrikam Runtime"), "Base.msi");
        var one = File.ReadAllText(script);
        var both = one.Replace("Start-ADTMsiProcess -Action Install -FilePath 'Notes.msi'", "Start-ADTMsiProcess -Action Install -FilePath 'Base.msi'\n    Start-ADTMsiProcess -Action Install -FilePath 'Notes.msi'", StringComparison.Ordinal);
        File.WriteAllText(script, both.Replace("AppName = ''", "AppName = 'Contoso Notes'", StringComparison.Ordinal));
        var imported = ScriptImporter.ImportFolder(work).Project;
        Assert.Equal("Contoso Notes", imported.App.Name);
        Assert.Equal("Base.msi", imported.Install.Main[0].Get("FilePath"));
        Assert.Equal((256, Teal, Clear), Look(imported.App.InstallerIcon));

        // When nothing says which one it is, no icon is better than the wrong one.
        File.WriteAllText(script, both.Replace("AppName = ''", "AppName = 'Something else'", StringComparison.Ordinal));
        Assert.False(ScriptImporter.ImportFolder(work).Project.App.HasIcon);
        File.WriteAllText(script, one);

        Write(Path.Combine(work, "Assets"), Png(64, Orange), "Own.png");
        var config = Path.Combine(work, "Config", "config.psd1");
        File.WriteAllText(config, File.ReadAllText(config).Replace(@"Logo = '..\Assets\AppIcon.png'", @"Logo = '..\Assets\Own.png'", StringComparison.Ordinal));
        var branded = ScriptImporter.ImportFolder(work).Project;
        Assert.Equal((Path.Combine(work, "Assets", "Own.png"), null), (branded.App.IconPath, branded.App.InstallerIcon));
    }

    // ------------------------------------------------------------------ the app

    [Fact]
    public async Task TheIconShowsAtOnceAndCanBeReplacedRemovedAndTakenBack()
    {
        using var app = new AppHarness();
        var project = await app.CreateAsync(Write(app.Work, Msi("App.ico", [("App.ico", TealIcon)]), "Notes.msi"));
        var icon = app.Vm.AppIcon!;
        Assert.True(icon is { HasIcon: true, HasPreview: true, IsFromInstaller: true, HasProblem: false, CanUseInstallerIcon: false });
        Assert.Equal("Icon from the installer", icon.StatusText);
        Assert.Equal(project.App.InstallerIcon, File.ReadAllBytes(icon.PreviewPath));

        var own = Write(app.Work, Png(64, Orange), "own.png");
        app.Dialogs.OpenPath = own;
        await icon.BrowseCommand.ExecuteAsync(null);
        Assert.True(icon is { IsFromInstaller: false, CanUseInstallerIcon: true });
        Assert.Equal(("own.png", own), (icon.StatusText, icon.PreviewPath));

        await icon.UseInstallerIconCommand.ExecuteAsync(null);
        Assert.True(icon is { IsFromInstaller: true, CanUseInstallerIcon: false, IsReadingInstaller: false });
        Assert.Equal((string.Empty, (256, Teal, Clear)), (project.App.IconPath, Look(project.App.InstallerIcon)));

        icon.ClearCommand.Execute(null);
        Assert.False(project.App.HasIcon);
        Assert.True(icon is { HasIcon: false, HasPreview: false, CanUseInstallerIcon: true });
        Assert.Equal("No icon set", icon.StatusText);
    }

    [Fact]
    public async Task ADefaultLogoIsOnlyForAppsWithoutAnIcon()
    {
        using var app = new AppHarness();
        app.Settings.DefaultLogoPath = Write(app.Work, Png(64, Orange), "company.png");
        await app.CreateAsync(Write(app.Work, Msi("App.ico", [("App.ico", TealIcon)]), "Notes.msi"));
        var icon = app.Vm.AppIcon!;
        Assert.True(icon is { IsFromInstaller: true, IsUsingDefaultLogo: false });

        icon.ClearCommand.Execute(null);
        Assert.True(icon is { IsFromInstaller: false, IsUsingDefaultLogo: true, CanUseInstallerIcon: true });
        Assert.Equal(app.Settings.DefaultLogoPath, icon.PreviewPath);
    }

    [Fact]
    public async Task AnInstallerThatCannotGiveAnIconSaysWhyAndChangesNothing()
    {
        using var app = new AppHarness();
        var installer = Write(app.Work, Msi(), "Notes.msi");
        var project = await app.CreateAsync(installer);
        var icon = app.Vm.AppIcon!;
        Assert.True(icon is { HasIcon: false, CanUseInstallerIcon: true });

        await icon.UseInstallerIconCommand.ExecuteAsync(null);
        Assert.Equal("Notes.msi has no icon of the app. Choose an image instead.", app.Vm.Toast);

        File.Delete(installer);
        await icon.UseInstallerIconCommand.ExecuteAsync(null);
        Assert.Contains("isn't where the project expects it", app.Vm.Toast);
        Assert.False(project.App.HasIcon);
        Assert.True(icon.CanUseInstallerIcon);
    }

    [Fact]
    public async Task AnInstallerInUseIsNotReportedAsHavingNoIcon()
    {
        using var app = new AppHarness();
        var installer = Write(app.Work, Msi("App.ico", [("App.ico", TealIcon)]), "Notes.msi");
        var project = await app.CreateAsync(installer);
        var icon = app.Vm.AppIcon!;
        icon.ClearCommand.Execute(null);
        using (File.Open(installer, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await icon.UseInstallerIconCommand.ExecuteAsync(null);
        }

        Assert.StartsWith("Couldn't read Notes.msi: ", app.Vm.Toast);
        await icon.UseInstallerIconCommand.ExecuteAsync(null);
        Assert.True(project.App.UsesInstallerIcon);
    }

    [Fact]
    public async Task ABuildWaitsForTheIconAndASaveMeanwhileDoesNotLoseIt()
    {
        using var app = new AppHarness();
        var project = await app.CreateAsync(Write(app.Work, Msi("App.ico", [("App.ico", TealIcon)]), "Notes.msi"));
        project.App.IconPath = Write(app.Work, Png(64, Orange), "own.png");
        var saved = Path.Combine(app.Work, "Notes.pwproj");
        await app.Vm.Session!.CheckSourcesAsync(full: true);
        app.Vm.RefreshSession(force: true);
        var icon = app.Vm.AppIcon!;
        var build = app.Vm.NavItems.Select(n => n.Page).OfType<BuildPageViewModel>().Single();
        Assert.True(build.BuildCommand.CanExecute(null));

        // What follows the read waits here, as it does while the window's thread is busy.
        var held = new HeldContext();
        var before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(held);
        try
        {
            var reading = icon.UseInstallerIconCommand.ExecuteAsync(null);
            Assert.True(icon.IsReadingInstaller);
            Assert.Equal("Reading the installer…", icon.InstallerIconLabel);
            Assert.False(build.BuildCommand.CanExecute(null));
            app.Vm.Session.Save(saved);
            Assert.Equal("own.png", project.App.IconPath);
            held.Finish(reading);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }

        Assert.True(project.App.UsesInstallerIcon);
        Assert.True(build.BuildCommand.CanExecute(null));
    }

    /// <summary>Keeps what's posted to it until it's told to go on.</summary>
    private sealed class HeldContext : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Callback, object? State)> _posted = [];

        public override void Post(SendOrPostCallback d, object? state) => _posted.Add((d, state));

        public void Finish(Task task)
        {
            while (!task.IsCompleted)
            {
                Assert.True(_posted.TryTake(out var next, TimeSpan.FromSeconds(30)), "Nothing more happens.");
                next.Callback(next.State);
            }

            task.GetAwaiter().GetResult();
        }
    }

    /// <summary>An EXE without an icon that carries an MSI with one.</summary>
    private static byte[] Bundle(Colour colour, string version = "2.4.1") =>
    [
        .. "MZ"u8, .. new byte[4000], .. System.Text.Encoding.ASCII.GetBytes("Nullsoft Install System " + version + "\0"),
        .. CabWriter.Write([("notes.msi", Msi("App.ico", [("App.ico", Ico(Png(256, colour)))]))], CabWriter.Method.MsZip),
    ];

    private static async Task LookInside(AppHarness app)
    {
        app.Vm.GoToSection("installer");
        var installer = Assert.IsType<InstallerHubViewModel>(app.Vm.CurrentPage).Installer;
        installer.StopChecks();
        await installer.ScanOptionsCommand.ExecuteAsync(null);
        Assert.NotNull(installer.Analysis!.Options);
    }

    [Fact]
    public async Task ANewExeWithoutAnIconGetsTheOneOfTheMsiInsideItOnce()
    {
        using var app = new AppHarness();
        var project = await app.CreateAsync(Write(app.Work, Bundle(Teal), "Contoso Notes Setup.exe"));
        Assert.True(project.App.HasIcon || project.Files[0].Analysis!.WantsIcon);
        await LookInside(app);
        Assert.Equal((256, Teal, Clear), Look(project.App.InstallerIcon));

        // Someone who removed it doesn't get it back by looking again.
        app.Vm.AppIcon!.ClearCommand.Execute(null);
        await LookInside(app);
        Assert.False(project.App.HasIcon);
    }

    [Fact]
    public async Task OpeningAnEarlierProjectNeverGivesItAnIconSoItsBuildStillCounts()
    {
        using var app = new AppHarness();
        var installer = Write(app.Work, Bundle(Teal), "Contoso Notes Setup.exe");
        var project = ProjectFactory.CreateFromInstaller(installer);
        project.App.InstallerIcon = null;
        project.Status.LastBuildFingerprint = ProjectFingerprint.Compute(project);
        var path = Path.Combine(app.Work, "Notes.pwproj");
        ProjectSerializer.Save(project, path);

        await app.Vm.OpenProjectAsync(path);
        await LookInside(app);
        var opened = app.Vm.Session!.Project;
        Assert.False(opened.App.HasIcon);
        Assert.True(ProjectFingerprint.Matches(opened, opened.Status.LastBuildFingerprint));
    }

    [Fact]
    public async Task AnIconFromInsideAnExeFollowsAnUpdateAndARemovedOneStaysAway()
    {
        using var app = new AppHarness();
        var project = await app.CreateAsync(Write(app.Work, Bundle(Teal), "Contoso Notes Setup.exe"));
        await LookInside(app);
        Assert.True(project.App.UsesInstallerIcon);

        async Task UpdateTo(byte[] bundle)
        {
            app.Dialogs.OpenPath = Write(app.Work, bundle, $"Contoso Notes Setup {Guid.NewGuid():N}.exe");
            var update = InstallerUpdate.Preview(app.Vm.Session!.Project, app.Dialogs.OpenPath, InstallerAnalyzer.Analyze(app.Dialogs.OpenPath) is var a && a.Architecture.Length == 0 ? With(a) : a);
            app.Vm.ApplyInstallerUpdate(update);
            await LookInside(app);
        }

        // The small stand-in for a program has no kind of processor, which an update asks for.
        static InstallerAnalysis With(InstallerAnalysis a)
        {
            a.Architecture = "x64";
            return a;
        }

        await UpdateTo(Bundle(Orange, "2.5.0"));
        Assert.Equal((256, Orange, Clear), Look(app.Vm.Session!.Project.App.InstallerIcon));

        app.Vm.AppIcon!.ClearCommand.Execute(null);
        await UpdateTo(Bundle(Teal, "2.6.0"));
        Assert.False(app.Vm.Session!.Project.App.HasIcon);
    }

    [Fact]
    public async Task StepsForASecondInstallerLeaveTheIconAlone()
    {
        using var app = new AppHarness();
        var project = await app.CreateAsync(Write(app.Work, Msi(), "Notes.msi"));
        app.Vm.GoToSection("files");
        var files = Assert.IsType<InstallerHubViewModel>(app.Vm.CurrentPage).Files;
        await files.AddPathsAsync([Write(app.Work, Msi("App.ico", [("App.ico", TealIcon)], product: "Contoso Plug-in"), "Plugin.msi")]);
        files.UseAsMainInstallerCommand.Execute(files.Files.Single(f => f.Name == "Plugin.msi"));
        Assert.False(project.App.HasIcon);
        Assert.Equal(2, project.Install.Main.Count);
    }
}
