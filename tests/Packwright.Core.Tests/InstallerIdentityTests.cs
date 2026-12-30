using System.IO.Compression;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Text;
using System.Text.RegularExpressions;
using OpenMcdf;
using Packwright.Core.Analysis;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Validation;
using static Packwright.Core.Tests.InstallerWriter;

namespace Packwright.Core.Tests;

/// <summary>What installers say about themselves: their name, version and scope, as Installed apps will show them.</summary>
public class InstallerIdentityTests
{
    private const uint LocalMachine = 0x80000002, CurrentUser = 0x80000001, Either = 0;
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Contoso Notes";

    private static readonly NsisValue[] Values =
    [
        new(LocalMachine, @"Software\Contoso", "DisplayName", "Not the entry"),
        new(LocalMachine, Key, "DisplayName", "Contoso Notes (64-bit x64)"),
        new(LocalMachine, Key, "Publisher", "Contoso Team"),
        new(LocalMachine, Key, "DisplayVersion", "8.9.9.1"),
        new(LocalMachine, Key, "UninstallString", "\u0003\u8095\\uninstall.exe"),
    ];

    [Theory]
    [InlineData(Packing.Stored, true)]
    [InlineData(Packing.Deflate, true)]
    [InlineData(Packing.SolidDeflate, true)]
    [InlineData(Packing.Lzma, true)]
    [InlineData(Packing.SolidLzma, true)]
    [InlineData(Packing.Deflate, false)]
    internal void AnNsisScriptGivesTheEntryItWrites(Packing packing, bool unicode)
    {
        using var stream = new MemoryStream(Nsis(Values.Select(v => unicode ? v : v with { Data = v.Data.Replace("\u0003\u8095", "\u0003\u0095\u0080", StringComparison.Ordinal) }).ToList(), packing, unicode: unicode));
        var script = NsisScript.TryRead(stream, 512);

        Assert.NotNull(script);
        Assert.False(script.IsElectron);
        var entry = Assert.IsType<DeclaredEntry>(script.Entry);
        Assert.Equal(("Contoso Notes", "Contoso Notes (64-bit x64)", "8.9.9.1", "Contoso Team", DeclaredEntry.Machine),
            (entry.Key, entry.DisplayName, entry.DisplayVersion, entry.Publisher, entry.Scope));
    }

    [Fact]
    public void AnNsisNameComesFromTheEnglishTextWhenTheScriptHasSeveralLanguages()
    {
        using var stream = new MemoryStream(Nsis([new(LocalMachine, Key + @"\", "DisplayName", "#2"), new(LocalMachine, Key + @"\", "DisplayVersion", "1.12.0")], Packing.Deflate,
            languages: [(1031, ["", "Installation", "Contoso Notizen 1.12.0"]), (1033, ["", "Setup", "Contoso Notes 1.12.0"])]));

        Assert.Equal("Contoso Notes 1.12.0", NsisScript.TryRead(stream, 512)?.Entry?.DisplayName);
    }

    [Fact]
    public void ANameThatEndsWithAVariableKeepsItsStartAndAnUnknownVersionStaysEmpty()
    {
        using var stream = new MemoryStream(Nsis([new(Either, Key, "DisplayName", "Contoso Notes\u0003\u8081"), new(Either, Key, "DisplayVersion", "\u0003\u8081")], Packing.Deflate));
        var entry = NsisScript.TryRead(stream, 512)!.Entry!;

        Assert.Equal(("Contoso Notes", "", ""), (entry.DisplayName, entry.DisplayVersion, entry.Scope));
    }

    [Theory]
    [InlineData("/allusers", "/S /allusers", false)]
    [InlineData("", "/S", true)]
    public void AnElectronInstallerIsRecognisedByItsPackedScript(string allUsers, string install, bool forOneUser)
    {
        using var stream = new MemoryStream(Nsis([new(Either, Key, "DisplayName", "Contoso Notes")], Packing.Deflate, strings: ["\u0003\u8095\\app-64.7z", allUsers]));
        var script = NsisScript.TryRead(stream, 512)!;
        var analysis = new InstallerAnalysis { Kind = InstallerKind.Exe, FileName = "notes.exe", Entry = script.Entry };
        InstallerAnalyzer.Detect(analysis, null, new InstallerAnalyzer.ScanResult("", "", HasNsisOverlay: true, Has7zSignature: false), new InstallerFacts { Nsis = script, Entry = script.Entry });

        Assert.Equal(InstallerFramework.ElectronNsis, analysis.Framework);
        Assert.Equal(install, analysis.SilentInstallArgs);
        Assert.Equal(forOneUser, analysis.InstallsForOneUser);
    }

    [Fact]
    public void AScriptForOneUserOrEveryoneDoesNotSayWhichFirst()
    {
        NsisValue[] Write(uint root) => [new(root, Key, "DisplayName", "Contoso Notes"), new(root, Key, "DisplayVersion", "1.0")];
        string Scope(params uint[] roots)
        {
            using var stream = new MemoryStream(Nsis(roots.SelectMany(Write).ToList(), Packing.Deflate));
            return NsisScript.TryRead(stream, 512)!.Entry!.Scope;
        }

        Assert.Equal("", Scope(CurrentUser, LocalMachine));
        Assert.Equal("", Scope(LocalMachine, CurrentUser));
        Assert.Equal(DeclaredEntry.User, Scope(0xA0000001));
        Assert.Equal(DeclaredEntry.Machine, Scope(0xA0000002));
    }

    [Fact]
    public void AnOlderUnicodeScriptUsesItsOwnCodes()
    {
        // U+E003 and a number is a text of the language table, U+E001 a variable.
        using var stream = new MemoryStream(Nsis([new(LocalMachine, Key, "DisplayName", "\uE003\u8002"), new(LocalMachine, Key, "Publisher", "Contoso \uE001\u8016")], Packing.Deflate,
            languages: [(1033, ["", "Setup", "Contoso Notes 1.12.0"])]));
        var entry = NsisScript.TryRead(stream, 512)!.Entry!;

        Assert.Equal(("Contoso Notes 1.12.0", ""), (entry.DisplayName, entry.Publisher));
    }

    [Fact]
    public void AScriptMadeToTakeForeverIsGivenUpQuickly()
    {
        // Each text is made of a thousand others.
        var nested = string.Concat(Enumerable.Repeat("\u0001\u8081", 1000));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        foreach (var data in new[]
        {
            Nsis([new(LocalMachine, Key, "DisplayName", "\u0001\u8081")], Packing.Deflate, languages: [(1033, ["", nested])]),
            Nsis(Enumerable.Repeat(new NsisValue(LocalMachine, new string('k', 20_000), new string('n', 20_000), "x"), 300).ToList(), Packing.Deflate),
        })
        {
            using var stream = new MemoryStream(data);
            Assert.Null(NsisScript.TryRead(stream, 512)?.Entry);
        }

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"Took {watch.Elapsed}.");
    }

    [Fact]
    public void SettingsOfAnyLengthAreReadInOneGo()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(InstallerFacts.Checked(InstallerFacts.AdobePackage("DisplayName=Reader" + new string(' ', 1_000_000) + "x", x64: true)!).VendorPackage);
        Assert.Equal("setup.exe", UntrustedData.Settings(new string('\n', 1_000_000) + "RunProgram=\"setup.exe\"")["RunProgram"]);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"Took {watch.Elapsed}.");
    }

    [Fact]
    public void TextsInstalledAppsCouldNotShowAreLeftOut()
    {
        InstallerFacts With(string name, string version = "1.0") => InstallerFacts.Checked(new InstallerFacts { Entry = new DeclaredEntry { DisplayName = name, DisplayVersion = version, Key = "Notes" } });

        Assert.Null(With("a" + new string(' ', 300_000) + "b").Entry);
        Assert.Null(With("Notes \uE001").Entry);
        Assert.Null(With("Notes\u0007").Entry);
        Assert.Equal(("Notes", ""), (With("Notes", new string('1', 300)).Entry!.DisplayName, With("Notes", new string('1', 300)).Entry!.DisplayVersion));
    }

    [Theory]
    [InlineData("no", "yes")]
    [InlineData("yes", "no")]
    public void ASetupThatAddsNoEntryHasNone(string registers, string uninstallable)
    {
        var texts = InnoTexts("Notes Patch", "Notes Patch 2.4", "NotesPatch", "Contoso", "2.4", @"{pf}\Notes");
        (texts[24], texts[25]) = (registers, uninstallable);
        using var stream = new MemoryStream(Inno("6.4.0.1", texts));
        Assert.Null(InnoSetupHeader.TryRead(stream));
    }

    [Fact]
    public void AnInnoSetupNameAndKeyAreWrittenAsSetupWritesThem()
    {
        using var stream = new MemoryStream(Inno("6.4.0.1", InnoTexts("Contoso Notes", "", "Contoso Notes for Windows Desktop, Enterprise Edition, 64-bit", "Contoso", "2.4", @"{pf}\Notes")));
        var entry = InnoSetupHeader.TryRead(stream)!;

        Assert.Equal(("Contoso Notes version 2.4", "Contoso Notes for Windows Desktop, Enterprise Ed~2899412F_is1"), (entry.DisplayName, entry.Key));
    }

    [Fact]
    public void ASquirrelPackageWithoutATitleShowsItsDescription()
    {
        using var stream = new MemoryStream(Squirrel("<package><metadata><id>ContosoNotes</id><version>1.0</version><authors>Contoso</authors><description>Contoso Notes for teams</description></metadata></package>"));
        Assert.Equal("Contoso Notes for teams", SquirrelPackage.TryRead(stream)?.DisplayName);
    }

    [Fact]
    public void ASquirrelPackageThatUnpacksToGigabytesIsGivenUp()
    {
        using var stream = new MemoryStream(Squirrel($"<package><metadata><id>Notes</id><title>{new string('a', 3 << 20)}</title></metadata></package>"));
        Assert.Null(SquirrelPackage.TryRead(stream));
    }

    [Fact]
    public void DamagedInstallersGiveNoEntryInsteadOfFailing()
    {
        var nsis = Nsis(Values, Packing.SolidLzma);
        var inno = Inno("6.4.0.1", InnoTexts("Notes", "Notes 1.0", "Notes", "Contoso", "1.0", @"{pf}\Notes"));
        var squirrel = Squirrel("<package><metadata><id>Notes</id></metadata></package>");
        foreach (var data in new[] { nsis, inno, squirrel })
        {
            for (var cut = 0; cut < data.Length; cut += Math.Max(1, data.Length / 40))
            {
                using var truncated = new MemoryStream(data[..cut]);
                _ = NsisScript.TryRead(truncated, 512);
                _ = InnoSetupHeader.TryRead(truncated);
                _ = SquirrelPackage.TryRead(truncated);
                _ = BurnManifest.TryRead(truncated, 100);
                _ = Analysis.SelfExtractor.TryRead(truncated, 100);

                var damaged = data.ToArray();
                damaged.AsSpan(cut, Math.Min(6, damaged.Length - cut)).Fill(0xA5);
                using var changed = new MemoryStream(damaged);
                _ = NsisScript.TryRead(changed, 512);
                _ = InnoSetupHeader.TryRead(changed);
                _ = SquirrelPackage.TryRead(changed);
            }
        }
    }

    [Theory]
    [InlineData("6.4.0.1", true, false)]
    [InlineData("6.7.0", true, true)]
    [InlineData("5.5.7", false, false)]
    public void AnInnoSetupScriptGivesItsNameAndKey(string version, bool compressed, bool newLayout)
    {
        var texts = InnoTexts("Notes", "Contoso Notes", "{{EA457B21-F73E-494C-ACAB-524FDE069978}", "Contoso Ltd", "1.151.1", @"{pf}\Contoso Notes");
        using var stream = new MemoryStream(Inno(version, texts, compressed, newLayout));
        var entry = Assert.IsType<DeclaredEntry>(InnoSetupHeader.TryRead(stream));

        Assert.Equal(("{EA457B21-F73E-494C-ACAB-524FDE069978}_is1", "Contoso Notes", "1.151.1", "Contoso Ltd", DeclaredEntry.Machine),
            (entry.Key, entry.DisplayName, entry.DisplayVersion, entry.Publisher, entry.Scope));
    }

    [Theory]
    [InlineData("Contoso Notes 2.4", "", @"{autopf}\Notes", "Contoso Notes 2.4", "")]
    [InlineData("Contoso Notes 2.4", "Notes for Teams", @"{localappdata}\Notes", "Notes for Teams", DeclaredEntry.User)]
    [InlineData("{code:GetName}", "", @"{userpf}\Notes", "Notes", DeclaredEntry.User)]
    public void AnInnoSetupEntryUsesTheNameInstalledAppsShows(string nameWithVersion, string uninstallName, string folder, string expected, string scope)
    {
        using var stream = new MemoryStream(Inno("6.4.0.1", InnoTexts("Notes", nameWithVersion, "Notes", "Contoso", "2.4", folder, uninstallName)));
        var entry = Assert.IsType<DeclaredEntry>(InnoSetupHeader.TryRead(stream));

        Assert.Equal((expected, scope, "Notes_is1"), (entry.DisplayName, entry.Scope, entry.Key));
    }

    [Theory]
    [InlineData("yes", "no", DeclaredEntry.Machine)]
    [InlineData("no", "no", DeclaredEntry.User)]
    [InlineData("no", "yes", "")]
    public void ABundleSaysWhatItAddsAndForWhom(string bundlePerMachine, string packagePerMachine, string scope)
    {
        var manifest = $"""
            <BurnManifest xmlns="http://wixtoolset.org/schemas/v4/2008/Burn">
              <Registration Id="{"{8236CF61-3298-424E-A51F-55A352490E5C}"}" PerMachine="{bundlePerMachine}" Version="0.103.3551.0">
                <Arp DisplayName="Contoso Toys (Preview) x64" DisplayVersion="0.103.3551.0" Publisher="Contoso Ltd" />
              </Registration>
              <Chain>
                <ExePackage Id="Runtime" PerMachine="yes" Permanent="yes" />
                <BundlePackage Id="Parts" PerMachine="{packagePerMachine}" />
                <MsiPackage Id="Toys" PerMachine="{packagePerMachine}" Permanent="no" />
              </Chain>
            </BurnManifest>
            """;
        byte[] installer = [.. new byte[100], .. CabWriter.Write([("0", Encoding.UTF8.GetBytes(manifest)), ("u1", new byte[50])], CabWriter.Method.MsZip)];
        using var stream = new MemoryStream(installer);
        var entry = Assert.IsType<DeclaredEntry>(BurnManifest.TryRead(stream, 100));

        Assert.Equal(("{8236CF61-3298-424E-A51F-55A352490E5C}", "Contoso Toys (Preview) x64", "0.103.3551.0", "Contoso Ltd", scope),
            (entry.Key, entry.DisplayName, entry.DisplayVersion, entry.Publisher, entry.Scope));
        Assert.Equal(bundlePerMachine == "no", entry.RegistersForAccount);
    }

    [Fact]
    public void ASquirrelInstallerTakesItsNameFromThePackageAndNotTheDescription()
    {
        using var stream = new MemoryStream(Squirrel("""
            <?xml version="1.0"?>
            <package xmlns="http://schemas.microsoft.com/packaging/2011/08/nuspec.xsd"><metadata><id>ContosoDesktop</id><version>4.0.1</version>
            <title>Contoso Desktop</title><authors>Contoso, Inc.</authors><description>Simple collaboration from your desktop</description></metadata></package>
            """));
        var entry = Assert.IsType<DeclaredEntry>(SquirrelPackage.TryRead(stream));

        Assert.Equal(("ContosoDesktop", "Contoso Desktop", "4.0.1", "Contoso, Inc.", DeclaredEntry.User),
            (entry.Key, entry.DisplayName, entry.DisplayVersion, entry.Publisher, entry.Scope));
    }

    [Fact]
    public void ASelfExtractorGivesTheVersionOfTheAppInside()
    {
        var installer = SelfExtractor("Title=\"Contoso Browser\"\r\nRunProgram=\"setup.exe\"",
            ("core/readme.txt", "hello"u8.ToArray()),
            ("core/application.ini", "; settings\r\n[App]\r\nVendor=Contoso\r\nName=Browser\r\nVersion=162.0.2\r\nBuildID=1\r\n"u8.ToArray()),
            ("setup.exe", new byte[40]));
        using var stream = new MemoryStream(installer);

        Assert.Equal(new PackedApp("Browser", "162.0.2", "Contoso"), Analysis.SelfExtractor.TryRead(stream, 256));
    }

    [Theory]
    [InlineData("firefox", "Mozilla Firefox")]
    [InlineData("firefox-dev", "Firefox Developer Edition")]
    [InlineData("something-new", "")]
    public void EachFirefoxEditionHasItsOwnNameInInstalledApps(string channel, string expected) =>
        Assert.Equal(expected, Analysis.SelfExtractor.Mozilla($"[App]\nVendor=Mozilla\nName=Firefox\nRemotingName={channel}\nVersion=162.0.2\n")?.EntryName);

    [Fact]
    public void AnArchiveThatCountsMoreFilesThanFitIsNotOpened()
    {
        var installer = SelfExtractor("RunProgram=\"setup.exe\"", ("setup.exe", new byte[40]));
        var archive = installer.AsSpan().IndexOf(new byte[] { 0x37, 0x7A, 0xBC, 0xAF });
        using (var good = new MemoryStream(installer[archive..]))
        {
            Assert.True(SevenZipHeader.IsPlausible(good));
        }

        // The file count comes after the marker for the list of files, 05. This one claims four billion files.
        var at = Array.LastIndexOf(installer, (byte)5, installer.Length - 1);
        byte[] huge = [.. installer[archive..(at + 1)], 0xF0, 0xFF, 0xFF, 0xFF, 0xFF, .. installer[(at + 2)..]];
        BitConverter.GetBytes(BitConverter.ToInt64(huge, 20) + 4).CopyTo(huge, 20);
        using var bad = new MemoryStream(huge);
        Assert.False(SevenZipHeader.IsPlausible(bad));
    }

    [Fact]
    public void ASelfExtractorThatOnlyUnpacksHasNoApp()
    {
        using var stream = new MemoryStream(SelfExtractor("Title=\"Files\"", ("a.txt", "a"u8.ToArray())));
        Assert.Null(Analysis.SelfExtractor.TryRead(stream, 256));
    }

    [Theory]
    [InlineData("7-Zip 23.01 (x64 edition)", "Igor Pavlov", "23.01.00.0", "7-Zip")]
    [InlineData("PowerToys (Preview) x64", "Microsoft", "0.103.3551.0", "PowerToys (Preview)")]
    [InlineData("Python 3.13.17 (64-bit)", "Python Software Foundation", "3.13.17150.0", "Python 3.13")]
    [InlineData("Discord - https://discord.com/", "Discord", "1.0.9275", "Discord")]
    [InlineData("Bitwarden Password Manager", "Bitwarden", "2026.11.2.0", "Bitwarden Password Manager")]
    [InlineData("Zoom Workplace (64-bit)", "Zoom", "7.3.55624", "Zoom Workplace")]
    [InlineData("Dell Command | Update", "Dell", "5.7.2", "Dell Command | Update")]
    [InlineData("Microsoft Visual Studio Code", "Microsoft", "1.151.1", "Visual Studio Code")]
    [InlineData("Notepad++ (64-bit x64)", "Notepad++ Team", "8.9.9.1", "Notepad++")]
    [InlineData("SoapUI 5.10.1", "SmartBear Software", "5.10.1", "SoapUI")]
    [InlineData("GIMP 2.10.36-1", "The GIMP Team", "2.10.36", "GIMP")]
    [InlineData("GIMP 3.0.8", "The GIMP Team", "3.0.8.0", "GIMP")]
    [InlineData("Beyond Compare 5.0.1", "Scooter Software", "5.0.1.29877", "Beyond Compare")]
    [InlineData("Windows 11 Agent", "Contoso", "11.2", "Windows 11 Agent")]
    [InlineData("Contoso Notes version 2.4", "Fabrikam", "2.4", "Contoso Notes")]
    [InlineData("PowerShell 7-x64", "Microsoft", "7.6.11.0", "PowerShell 7")]
    [InlineData("Contoso Agent (2.4.1)", "Contoso", "2.4.1", "Agent")]
    public void RealProductNamesAreCleaned(string name, string vendor, string version, string expected) =>
        Assert.Equal(expected, ProjectFactory.CleanProductName(name, vendor, version));

    [Theory]
    [InlineData("Don HO don.h@free.fr", "Don HO")]
    [InlineData("Notepad++ team (MSI installer)", "Notepad++ team")]
    [InlineData("Contoso Ltd (https://contoso.com)", "Contoso")]
    [InlineData("Bitwarden Inc", "Bitwarden")]
    public void ContactDetailsAreNotPartOfTheVendor(string vendor, string expected) => Assert.Equal(expected, ProjectFactory.CleanVendor(vendor));

    [Theory]
    [InlineData("HandBrake_1.12.0_Machine_X64_nullsoft_en-US.exe", "HandBrake", "1.12.0")]
    [InlineData("Dell Command _ Update_5.7.2_Machine_X64_exe_en-US.exe", "Dell Command | Update", "5.7.2")]
    [InlineData("Microsoft.WindowsTerminal_1.25.3551.0_X64_msix.msix", "Microsoft.WindowsTerminal", "1.25.3551.0")]
    [InlineData("contoso_notes_x64.exe", "contoso notes", "")]
    public void AFileNamedByWingetDownloadGivesItsNameAndVersion(string file, string name, string version)
    {
        var analysis = new InstallerAnalysis { FileName = file };
        Assert.Equal((name, version), (analysis.BestName, analysis.BestVersion));
    }

    [Theory]
    [InlineData("Python 3.13.17 (64-bit)", "3.13.17150.0", "Python 3.13*")]
    [InlineData("SoapUI 5.10.1", "5.10.1", "SoapUI*")]
    [InlineData("Contoso Notes version 2.4", "2.4", "Contoso Notes*")]
    [InlineData("XAMPP 8.2.12", "8.2.12-0", "XAMPP*")]
    [InlineData("Everything 1.4.1.1032 (x64)", "1.4.1.1032", "Everything*")]
    public void ADetectionNameKeepsTheSeriesWhenTheNameHasItsOwnVersion(string name, string version, string expected) =>
        Assert.Equal(expected, InstalledAppNames.DetectionName(name, version));

    [Fact]
    public void DetectionAndUninstallUseTheNameTheInstallerSaysItAdds()
    {
        var project = Project(new InstallerAnalysis
        {
            Kind = InstallerKind.Exe, Framework = InstallerFramework.InnoSetup, FileName = "setup.exe", ProductName = "Contoso Visual Notes", ProductVersion = "1.151.1", Manufacturer = "Contoso",
            Entry = new DeclaredEntry { Key = "{EA457B21-F73E-494C-ACAB-524FDE069978}_is1", DisplayName = "Contoso Visual Notes", DisplayVersion = "1.151.1.4", Source = "the setup script inside it" },
        });
        var rule = Assert.Single(project.Detection.Rules);

        Assert.Equal((DetectionKind.UninstallEntry, "Contoso Visual Notes*", "1.151.1.4"), (rule.Kind, rule.DisplayName, rule.MinimumVersion));
        Assert.Equal("Contoso Visual Notes", Assert.Single(project.Uninstall.Main).Get("Name"));
        var registry = DetectionSuggestions.Create(project, DetectionKind.Registry);
        Assert.EndsWith(@"Uninstall\{EA457B21-F73E-494C-ACAB-524FDE069978}_is1", registry.Rule.Path, StringComparison.Ordinal);
        Assert.False(registry.IsGuess);
        Assert.Equal("The name setup.exe adds to Installed apps, according to the setup script inside it.", DetectionSuggestions.Create(project, DetectionKind.UninstallEntry).Source);
    }

    [Fact]
    public void FirefoxIsDetectedByItsNameInInstalledApps()
    {
        var analysis = new InstallerAnalysis { Kind = InstallerKind.Exe, FileName = "Firefox Setup 162.0.2.exe", ProductName = "Firefox", ProductVersion = "162.0.2", CompanyName = "Mozilla", Manufacturer = "Mozilla" };
        KnownInstallers.Apply(analysis);

        Assert.Equal("Mozilla Firefox*", Assert.Single(Project(analysis).Detection.Rules).DisplayName);
    }

    [Theory]
    [InlineData("Discord", "Discord Inc.", "Discord_1.0.9275_User_X64_exe_en-US.exe", "Discord")]
    [InlineData("Zoom Workplace (64-bit)", "Zoom", "Zoom Workplace_7.3.55624_Machine_X64_msi_en-US.msi", "Zoom Workplace")]
    [InlineData("Slack", "Slack Technologies", "slack-4.53.304.exe", "Slack")]
    public void KnownAppsAreRecognisedWhateverTheFileIsCalled(string product, string company, string file, string app) =>
        Assert.Equal(app, KnownInstallers.Find(new InstallerAnalysis { ProductName = product, CompanyName = company, Manufacturer = company, FileName = file })?.App);

    [Fact]
    public void AnyDeskIsRemovedWithoutAWindow()
    {
        // --remove alone uninstalls the app, then waits for someone to close its window, which nobody sees as System.
        var analysis = new InstallerAnalysis { Kind = InstallerKind.Exe, FileName = "AnyDesk.exe", ProductName = "AnyDesk", Manufacturer = "AnyDesk Software GmbH" };
        KnownInstallers.Apply(analysis);

        Assert.Equal("--silent --remove", Assert.Single(Project(analysis).Uninstall.Main).Get("ArgumentList"));
    }

    [Fact]
    public void ASeparateAppFromAKnownVendorIsNotTakenForTheKnownOne()
    {
        Assert.Null(KnownInstallers.Find(new InstallerAnalysis { ProductName = "Zoom Rooms", CompanyName = "Zoom", FileName = "ZoomRooms.exe" }));
        Assert.Null(KnownInstallers.Find(new InstallerAnalysis { ProductName = "1Password CLI", CompanyName = "AgileBits", FileName = "op.exe" }));
    }

    [Fact]
    public void AProjectSavedBeforePackwrightReadTheEntryStillAcceptsItsInstaller()
    {
        var earlier = new InstallerAnalysis { Kind = InstallerKind.Exe, FileSize = 100, ProductName = "Simple collaboration from your desktop", FileDescription = "Contoso Setup", CompanyName = "Contoso", ProductVersion = "8.991" };
        var now = new InstallerAnalysis
        {
            Kind = InstallerKind.Exe, FileSize = 100, ProductName = "Contoso Desktop", FileDescription = "Contoso Setup", CompanyName = "Contoso", ProductVersion = "8.9.9.1",
            Entry = new DeclaredEntry { DisplayName = "Contoso Desktop" },
        };

        now.Reader = InstallerAnalysis.CurrentReader;
        Assert.True(now.IsSameFileAs(earlier));
        now.FileSize = 101;
        Assert.False(now.IsSameFileAs(earlier));
        Assert.False(new InstallerAnalysis { Kind = InstallerKind.Exe, FileSize = 100, ProductName = "Other" }.IsSameFileAs(new InstallerAnalysis { Kind = InstallerKind.Exe, FileSize = 100, ProductName = "Contoso" }));
    }

    [Theory]
    [InlineData("Python 3.13.17 (64-bit)", "3.13.17150.0", "Python 3.13.17*", "Python 3.13*")]
    [InlineData("Contoso Toys (Preview) x64", "0.103.3551.0", "Contoso Toys (Preview*", "Contoso Toys (Preview)*")]
    public void ARuleAnEarlierReleaseFilledInStillFollowsTheInstaller(string name, string version, string earlier, string now)
    {
        var project = Project(new InstallerAnalysis { Kind = InstallerKind.Exe, FileName = "setup.exe", ProductName = name, ProductVersion = version });
        project.Detection.Rules[0].DisplayName = earlier;
        Assert.True(DetectionSuggestions.HasDefaultRule(project));
        Assert.Single(DetectionSuggestions.FilledIn(project));

        project.Detection.Rules[0].DisplayName = "Something else*";
        Assert.False(DetectionSuggestions.HasDefaultRule(project));

        // What this release reads is only compared with what this release fills in.
        project.Files[0].Analysis!.Reader = InstallerAnalysis.CurrentReader;
        project.Detection.Rules[0].DisplayName = earlier;
        Assert.False(DetectionSuggestions.HasDefaultRule(project));
        project.Detection.Rules[0].DisplayName = now;
        Assert.True(DetectionSuggestions.HasDefaultRule(project));
    }

    [Fact]
    public void AScriptAnEarlierReleaseFilledInStillFollowsTheVersion()
    {
        var project = Project(new InstallerAnalysis { Kind = InstallerKind.Exe, FileName = "setup.exe", ProductName = "Notes", ProductVersion = "22.5.0" });
        var script = DetectionSuggestions.Create(project, DetectionKind.Script).Rule;
        script.Script = string.Join("\r\n", script.Script.Split("\r\n").Where(l => !l.Contains("text before their version", StringComparison.Ordinal) && !l.TrimStart().StartsWith("$Value = $Value.Trim()", StringComparison.Ordinal)));
        Assert.NotEqual(DetectionSuggestions.Create(project, DetectionKind.Script).Rule.Script, script.Script);

        Assert.True(DetectionSuggestions.IsFilledIn(project, script));
        script.Script += "# mine";
        Assert.False(DetectionSuggestions.IsFilledIn(project, script));
    }

    [Theory]
    [InlineData("Zoom", "Zoom Workplace", "Zoom Workplace 7.3")]
    [InlineData("Obsidian", "Obsidian", "Obsidian 7.3")]
    [InlineData("Microsoft", "Visual Studio Code", "Microsoft Visual Studio Code 7.3")]
    [InlineData("Zoo", "Zoom Workplace", "Zoo Zoom Workplace 7.3")]
    public void TheVendorIsNotSaidTwice(string vendor, string name, string expected) =>
        Assert.Equal(expected, new PackageProject { App = { Vendor = vendor, Name = name, Version = "7.3" } }.App.DisplayTitle);

    [Theory]
    [InlineData("Contoso 2.4 Tools", "2.4", "Contoso [0-9]* Tools*", "Wildcard")]
    [InlineData("Contoso Tools 2.4 (x64)", "2.4", "Contoso Tools", "")]
    [InlineData("Notepad++ (64-bit x64)", "8.9", "Notepad++", "")]
    public void TheUninstallLooksForANameTheEntryHas(string entry, string version, string name, string match) =>
        Assert.Equal((name, match), ProjectFactory.UninstallName(entry, version));

    [Fact]
    public void ABundleShowsTheAppsVersionAndIsDetectedByItsOwn()
    {
        const string publisher = "CN=Contoso Ltd, O=Contoso Ltd, C=GB";
        byte[] Package(string architecture, string version) => Zip(("AppxManifest.xml", Encoding.UTF8.GetBytes($"""
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"><Identity Name="Contoso.FieldNotes" Publisher="{publisher}" Version="{version}" ProcessorArchitecture="{architecture}" />
            <Properties><DisplayName>ms-resource:AppName</DisplayName><PublisherDisplayName>Contoso Ltd</PublisherDisplayName></Properties></Package>
            """)));
        var bundle = Zip(
            ("Notes_arm64.msix", Package("arm64", "7.7.1.0")), ("Notes_x64.msix", Package("x64", "7.7.1.0")),
            ("AppxMetadata/AppxBundleManifest.xml", Encoding.UTF8.GetBytes($"""
            <Bundle xmlns="http://schemas.microsoft.com/appx/2013/bundle"><Identity Name="Contoso.FieldNotes" Publisher="{publisher}" Version="2026.1204.1957.0" />
            <Packages><Package Type="application" Version="7.7.0.0" Architecture="arm64" FileName="Notes_arm64.msix" /><Package Type="application" Version="7.7.1.0" Architecture="x64" FileName="Notes_x64.msix" /></Packages></Bundle>
            """)));
        using var temp = TestPaths.Temp();
        var file = Path.Combine(temp, "Notes.msixbundle");
        File.WriteAllBytes(file, bundle);
        var project = ProjectFactory.CreateFromInstaller(file);

        Assert.Equal(("Field Notes", "Contoso", "7.7.1.0", "x64"), (project.App.Name, project.App.Vendor, project.App.Version, project.App.Architecture));
        Assert.Equal("2026.1204.1957.0", project.Files[0].Analysis!.ProvisionedVersion);
        Assert.Equal(DetectionScriptGenerator.MsixScript("Contoso.FieldNotes", "2026.1204.1957.0"), Assert.Single(project.Detection.Rules).Script);
    }

    [Fact]
    public void APackageInABundleIsReadWhereItIs()
    {
        // The bundle says where its package starts. Its file name leads nowhere, so only reading in place can find the name.
        var package = Zip(("AppxManifest.xml", "<Package><Identity Name=\"Contoso.Notes\" Version=\"7.7.1.0\" /><Properties><DisplayName>Notes in Place</DisplayName></Properties></Package>"u8.ToArray()));
        byte[] Bundle(int offset)
        {
            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                using (var stored = zip.CreateEntry("Notes_x64.msix", CompressionLevel.NoCompression).Open())
                {
                    stored.Write(package);
                }

                using var manifest = zip.CreateEntry("AppxMetadata/AppxBundleManifest.xml").Open();
                manifest.Write(Encoding.UTF8.GetBytes($"<Bundle><Identity Name=\"Contoso.Notes\" Publisher=\"CN=Contoso\" Version=\"2026.1.0.0\" /><Packages><Package Type=\"application\" Version=\"7.7.1.0\" Architecture=\"x64\" FileName=\"Elsewhere.msix\" Offset=\"{offset}\" Size=\"{package.Length}\" /></Packages></Bundle>"));
            }

            return stream.ToArray();
        }

        using var temp = TestPaths.Temp();
        var file = Path.Combine(temp, "Notes.msixbundle");
        File.WriteAllBytes(file, Bundle(Bundle(0).AsSpan().IndexOf(package)));
        var analysis = InstallerAnalyzer.Analyze(file);
        Assert.Equal(("Notes in Place", "7.7.1.0"), (analysis.ProductName, analysis.ProductVersion));

        // A wrong offset doesn't lose what the bundle itself says.
        File.WriteAllBytes(file, Bundle(3));
        analysis = InstallerAnalyzer.Analyze(file);
        Assert.Equal(("Contoso.Notes", "7.7.1.0"), (analysis.ProductName, analysis.ProductVersion));
    }

    [Fact]
    public void APatchGivesTheAppAndVersionItBrings()
    {
        using var stream = new MemoryStream();
        using (var root = RootStorage.Create(stream, OpenMcdf.Version.V3, StorageModeFlags.LeaveOpen))
        {
            string[] strings = ["TargetProductName", "Contoso Reader", "ManufacturerName", "Contoso, Inc.", "DisplayName", "Contoso Reader (26.003.22210)"];
            using var pool = new MemoryStream();
            using var data = new MemoryStream();
            pool.Write([0xE9, 0xFD, 0, 0]);
            foreach (var s in strings)
            {
                pool.Write([(byte)s.Length, 0, 1, 0]);
                data.Write(Encoding.UTF8.GetBytes(s));
            }

            void Write(string name, byte[] content)
            {
                using var s = root.CreateStream(name);
                s.Write(content);
            }

            Write("\u4840_StringPool", pool.ToArray());
            Write("\u4840_StringData", data.ToArray());
            Write("\u4840MsiPatchMetadata", [0, 0, 0, 0, 0, 0, 1, 0, 3, 0, 5, 0, 2, 0, 4, 0, 6, 0]);
        }

        using var temp = TestPaths.Temp();
        var file = Path.Combine(temp, "ReaderUpd2600322210.msp");
        File.WriteAllBytes(file, stream.ToArray());
        var project = ProjectFactory.CreateFromInstaller(file);

        Assert.Equal(("Contoso Reader", "Contoso", "26.003.22210"), (project.App.Name, project.App.Vendor, project.App.Version));
        var rule = Assert.Single(project.Detection.Rules);
        Assert.Equal((DetectionKind.UninstallEntry, "Contoso Reader*", "26.003.22210"), (rule.Kind, rule.DisplayName, rule.MinimumVersion));
    }

    [Fact]
    public void ABundleThatRegistersForItsAccountIsNotLookedForUnderTheWholePc()
    {
        var project = Project(new InstallerAnalysis
        {
            Kind = InstallerKind.Exe, Framework = InstallerFramework.WixBurn, FileName = "python.exe", ProductName = "Contoso Script 3.13.17 (64-bit)", ProductVersion = "3.13.17150.0",
            SilentUninstallArgs = "/uninstall /quiet", Manufacturer = "Contoso",
            Entry = new DeclaredEntry { Key = "{9b3415f5-afcc-46ea-9954-a8000df10f86}", DisplayName = "Contoso Script 3.13.17 (64-bit)", DisplayVersion = "3.13.17150.0", RegistersForAccount = true },
        });

        var registry = DetectionSuggestions.Create(project, DetectionKind.Registry);
        Assert.True(registry.IsGuess);
        Assert.Contains("registers the app for the account that runs it", registry.Caution, StringComparison.Ordinal);
        Assert.Equal("Contoso Script 3.13*", Assert.Single(project.Detection.Rules).DisplayName);
        Assert.Equal("Script 3.13", project.App.Name);

        // Its uninstall command names a folder that 64-bit programs don't see, so the installer removes its own app.
        var uninstall = Assert.Single(project.Uninstall.Main);
        Assert.Equal(("exe", "python.exe", "/uninstall /quiet"), (uninstall.Type, uninstall.Get("FilePath"), uninstall.Get("ArgumentList")));
        Assert.Contains(RemovalPlan.For(project).Names, n => Regex.IsMatch("Contoso Script 3.13.17 (64-bit)", n.Pattern) && n.Arguments == "/uninstall /quiet");
        project.Upgrade.Older = OlderVersionAction.Remove;
        Assert.Equal("/uninstall /quiet", Assert.Single(UpgradePlan.For(project).Rules).Arguments);
    }

    [Fact]
    public void WhatXamppsInstallerForgetsIsPutRightAfterTheInstall()
    {
        var analysis = new InstallerAnalysis { Kind = InstallerKind.Exe, Framework = InstallerFramework.InstallBuilder, FileName = "xampp.exe", ProductName = "XAMPP", CompanyName = "Apache Friends" };
        KnownInstallers.Apply(analysis);
        var project = Project(analysis);
        var step = Assert.Single(project.Install.Post);
        Assert.True(step.ContinueOnError);
        Assert.NotEmpty(step.Note);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(ScriptGenerator.Generate(project)));

        var folder = TestPaths.NewTempDirectory();
        try
        {
            const string call = "cmd.exe /C start \"\" /MIN call \"{0}\\killprocess.bat\" \"httpd.exe\"\r\n";
            File.WriteAllText(Path.Combine(folder, "apache_stop.bat"), string.Format(call, "@@BITROCK_INSTALLDIR@@"));
            using var ps = PowerShell.Create(InitialSessionState.CreateDefault2());
            ps.AddScript("function Get-ItemProperty($LiteralPath, $ErrorAction) { [pscustomobject]@{ InstallLocation = $args0 } }".Replace("$args0", $"'{folder}'") + "\n" + step.Get("Script")).Invoke();
            Assert.Empty(ps.Streams.Error);
            Assert.Equal(string.Format(call, folder), File.ReadAllText(Path.Combine(folder, "apache_stop.bat")));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        // Another file added to the package later isn't a new install of it.
        ProjectFactory.AddInstaller(project, "xampp-2.exe", analysis, populateMetadata: true);
        Assert.Single(project.Install.Post);
    }

    [Theory]
    [InlineData(InstallerFramework.Nsis, "/S", "", true)]
    [InlineData(InstallerFramework.SevenZipSfx, "/S", "", true)]
    [InlineData(InstallerFramework.InstallBuilder, "--mode unattended", "", true)]
    [InlineData(InstallerFramework.Generic, "", "", true)]
    [InlineData(InstallerFramework.DellUpdatePackage, "", "MSI", false)]
    public void TheUninstallWaitsUntilTheAppIsGoneBecauseItsUninstallerMayEndEarly(InstallerFramework framework, string arguments, string type, bool waits)
    {
        var project = Project(new InstallerAnalysis { Kind = InstallerKind.Exe, Framework = framework, FileName = "notes.exe", ProductName = "Notes", SilentUninstallArgs = arguments, KnownUninstallType = type });
        var step = Assert.Single(project.Uninstall.Main);

        // Waiting for everything the uninstaller starts could last for ever, so it looks for the app for a limited time.
        Assert.Equal(waits, step.GetBool("WaitUntilRemoved"));
        var script = ScriptGenerator.Generate(project);
        Assert.DoesNotContain("-WaitForChildProcesses", script, StringComparison.Ordinal);
        Assert.Equal(waits, script.Contains("for ($waited = 0; $waited -lt 300 -and ((Get-ADTApplication -Name 'Notes'", StringComparison.Ordinal));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));

        // A step from before Packwright set this is still the same uninstall.
        step.Set("WaitUntilRemoved", string.Empty);
        ProjectFactory.AddDefaultSteps(project, project.Files[0], project.Files[0].Analysis!);
        Assert.Single(project.Uninstall.Main);
    }

    [Theory]
    [InlineData("", "Contoso Brake", "Contoso Brake")]
    [InlineData("Contoso", "Contoso Brake", "")]
    public void AnEntryWithoutAPublisherIsKnownByItsKey(string publisher, string key, string expected)
    {
        var project = Project(new InstallerAnalysis
        {
            Kind = InstallerKind.Exe, Framework = InstallerFramework.Nsis, FileName = "brake.exe", ProductName = "Contoso Brake 1.12.0", ProductVersion = "1.12.0", Manufacturer = "Contoso Team",
            Entry = new DeclaredEntry { Key = key, DisplayName = "Contoso Brake 1.12.0", DisplayVersion = "1.12.0", Publisher = publisher },
        });
        project.Upgrade.Older = OlderVersionAction.Remove;

        Assert.Equal(expected.Length > 0 ? [expected] : [], RemovalPlan.For(project).EntryKeys);
        Assert.Equal(expected, Assert.Single(UpgradePlan.For(project).Rules).EntryKey);
        Assert.Contains(expected.Length > 0 ? $"$entryKeys = @('{expected}')" : "$entryKeys = @()", RemovalRemediation.DetectionScript(project, RemovalPlan.For(project)), StringComparison.Ordinal);
    }

    [Fact]
    public void AdobesSelfExtractorIsDetectedAndRemovedByItsProductCode()
    {
        const string code = "{AC76BA86-1033-FF00-7760-BC15014EA700}";
        var facts = InstallerFacts.AdobePackage($"[INSTALL]\r\nDisplayName=Adobe Acrobat DC\r\nProductCode={code}\r\nSetupFiles=AcroPro.msi,AcroRdrDCx64Upd2600322210_MUI.msp,Setup.exe\r\n[STRING]\r\n", x64: true)!;
        Assert.Equal(new PackedApp("Adobe Acrobat Reader", "26.003.22210", "Adobe"), facts.VendorPackage);
        var analysis = new InstallerAnalysis { Kind = InstallerKind.Exe, FileName = "AcroRdr.exe", ProductName = facts.VendorPackage!.Name, ProductVersion = facts.VendorPackage.Version, Manufacturer = "Adobe", Entry = facts.Entry };
        InstallerAnalyzer.Detect(analysis, null, new InstallerAnalyzer.ScanResult("", "", HasNsisOverlay: false, Has7zSignature: true), facts);
        var project = Project(analysis);

        Assert.Equal(InstallerFramework.AdobeSelfExtractor, analysis.Framework);
        Assert.Equal(("Acrobat Reader", "Adobe"), (project.App.Name, project.App.Vendor));
        var rule = Assert.Single(project.Detection.Rules);
        Assert.Equal((DetectionKind.Msi, code, "26.003.22210"), (rule.Kind, rule.ProductCode, rule.ProductVersion));
        var uninstall = Assert.Single(project.Uninstall.Main);
        Assert.Equal((code, "", "MSI"), (uninstall.Get("ProductCode"), uninstall.Get("Name"), uninstall.Get("ApplicationType")));
        Assert.DoesNotContain(ProjectValidator.Validate(project, checkFilesOnDisk: false), i => i.Severity == IssueSeverity.Error);

        // The paid Acrobat has the same name in Installed apps, so removing the Reader mustn't look for it.
        Assert.DoesNotContain(RemovalPlan.For(project).Names, n => Regex.IsMatch("Adobe Acrobat (64-bit)", n.Pattern, RegexOptions.IgnoreCase));
    }

    [Fact]
    public void ADellUpdatePackageThatNeedsARestartIsASuccess()
    {
        var analysis = new InstallerAnalysis { Kind = InstallerKind.Exe, FileName = "Dell-Command-Update.exe", ProductName = "Dell Command | Update", Manufacturer = "Dell Inc." };
        InstallerAnalyzer.Detect(analysis, null, new InstallerAnalyzer.ScanResult("", "", HasNsisOverlay: false, Has7zSignature: false), new InstallerFacts { VendorFramework = InstallerFramework.DellUpdatePackage });
        var project = Project(analysis);

        Assert.Equal("/s", Assert.Single(project.Install.Main).Get("ArgumentList"));
        var uninstall = Assert.Single(project.Uninstall.Main);
        Assert.Equal(("Dell Command | Update", "MSI"), (uninstall.Get("Name"), uninstall.Get("ApplicationType")));
        Assert.Equal("1641, 3010, 2, 6", project.App.RebootExitCodes);
        Assert.Contains(project.Intune.ReturnCodes, r => r is { Code: 2, Type: "softReboot" });
        Assert.Contains(project.Intune.ReturnCodes, r => r is { Code: 6, Type: "hardReboot" });
        Assert.DoesNotContain(new PackageProject().Intune.ReturnCodes, r => r.Code == 2);
    }

    [Fact]
    public void AnInstallerForOneUserInstallsAsTheSignedInUser()
    {
        Assert.True(new InstallerAnalysis { Kind = InstallerKind.Exe, Framework = InstallerFramework.WixBurn, Entry = new DeclaredEntry { DisplayName = "Toys", Scope = DeclaredEntry.User } }.InstallsForOneUser);
        Assert.True(new InstallerAnalysis { Kind = InstallerKind.Exe, Framework = InstallerFramework.Squirrel }.InstallsForOneUser);
        Assert.False(new InstallerAnalysis { Kind = InstallerKind.Exe, Framework = InstallerFramework.WixBurn, Entry = new DeclaredEntry { DisplayName = "Python" } }.InstallsForOneUser);
    }

    [Fact]
    public void ANameWithItsArchitectureTwiceIsStillFoundForRemoval()
    {
        var project = Project(new InstallerAnalysis { Kind = InstallerKind.Exe, FileName = "notes.exe", ProductName = "Contoso Notes (64-bit x64)", ProductVersion = "8.9.9.1", Manufacturer = "Fabrikam" });
        var names = RemovalPlan.For(project).Names;
        bool Finds(string name) => names.Any(n => Regex.IsMatch(name, n.Pattern, RegexOptions.IgnoreCase));

        Assert.True(Finds("Contoso Notes (64-bit x64)"));
        Assert.True(Finds("Contoso Notes (32-bit x86)"));
        Assert.True(Finds("Contoso Notes (x64)"));
        Assert.False(Finds("Contoso Notes (64-bit x64) Plugin"));
    }

    [Fact]
    public void APatchForOneProductIsDetectedByItsProductCode()
    {
        const string product = "<TargetProduct MinMsiVersion=\"500\"><TargetProductCode Validate=\"true\">{0}</TargetProductCode><TargetVersion>21.001.20135</TargetVersion><UpdatedVersion>26.003.22210</UpdatedVersion></TargetProduct>";
        const string first = "{AC76BA86-1033-FFFF-7760-BC15014EA700}", second = "{0F1E2D3C-4B5A-6978-8796-A5B4C3D2E1F0}";
        string Patch(params string[] codes) => $"<MsiPatch xmlns=\"http://www.microsoft.com/msi/patch_applicability.xsd\">{string.Concat(codes.Select(c => product.Replace("{0}", c, StringComparison.Ordinal)))}</MsiPatch>";
        PackageProject For(string xml)
        {
            var (targets, version) = PatchDetails.Parse(xml);
            return Project(new InstallerAnalysis { Kind = InstallerKind.Msp, FileName = "reader.msp", ProductName = "Contoso Reader", ProductVersion = version, PatchTargets = targets });
        }

        var rule = Assert.Single(For(Patch(first)).Detection.Rules);
        Assert.Equal((DetectionKind.Msi, first, true, "26.003.22210"), (rule.Kind, rule.ProductCode, rule.CheckProductVersion, rule.ProductVersion));

        Assert.False(RemovalPlan.For(For(Patch(first))).CanFind);

        var several = For(Patch(first, second));
        Assert.Equal((DetectionKind.UninstallEntry, "Contoso Reader*"), (Assert.Single(several.Detection.Rules).Kind, several.Detection.Rules[0].DisplayName));
        Assert.Equal([first, second], DetectionSuggestions.MsiCandidates(several).Select(c => c.ProductCode));
        Assert.All(DetectionSuggestions.MsiCandidates(several), c => Assert.NotEmpty(c.Caution));

        Assert.Empty(PatchDetails.Parse("not xml").Targets);
        Assert.Empty(For("<MsiPatch />").Detection.Rules);
    }

    [Fact]
    public void AnInstalledAppsRuleIsNotOfferedForAnMsix()
    {
        var project = Project(new InstallerAnalysis { Kind = InstallerKind.Msix, FileName = "notes.msix", ProductName = "Field Notes", ProductVersion = "7.7.1.0", PackageIdentityName = "Contoso.FieldNotes" });
        var fill = DetectionSuggestions.Create(project, DetectionKind.UninstallEntry);
        Assert.False(fill.IsFilled);
        Assert.Contains("custom script", fill.Problem, StringComparison.Ordinal);
        Assert.All([DetectionKind.File, DetectionKind.Registry], k => Assert.DoesNotContain("Installed apps entry is safer", DetectionSuggestions.Create(project, k).Caution, StringComparison.Ordinal));

        project.Detection.Rules.Clear();
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.UninstallEntry, DisplayName = "Field Notes*" });
        Assert.Contains(ProjectValidator.Validate(project, checkFilesOnDisk: false), i => i.Severity == IssueSeverity.Error && i.Message.StartsWith("Windows doesn't add MSIX apps", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(InstallerKind.Msi, "1", "", true)]
    [InlineData(InstallerKind.Msi, "1", "ALLUSERS=\"\"", false)]
    [InlineData(InstallerKind.Msi, "", "", true)]
    [InlineData(InstallerKind.Msix, "", "", true)]
    public void AnInstallForEveryoneWarnsWhenThePackageRunsAsTheSignedInUser(InstallerKind kind, string allUsers, string arguments, bool warns)
    {
        var project = Project(new InstallerAnalysis { Kind = kind, FileName = kind == InstallerKind.Msi ? "notes.msi" : "notes.msix", ProductName = "Notes", AllUsers = allUsers, PackageIdentityName = "Contoso.Notes" });
        if (arguments.Length > 0)
        {
            project.Install.Main[0].Set("AdditionalArgumentList", arguments);
        }

        bool Warned() => ProjectValidator.Validate(project, checkFilesOnDisk: false).Any(i => i.Severity == IssueSeverity.Warning && i.Message.Contains("Choose System on Overview", StringComparison.Ordinal));
        Assert.False(Warned());
        project.Intune.InstallExperience = "user";
        Assert.Equal(warns, Warned());
    }

    private static PackageProject Project(InstallerAnalysis analysis)
    {
        var project = ProjectFactory.CreateEmpty();
        ProjectFactory.AddInstaller(project, @"C:\Installers\" + analysis.FileName, analysis, populateMetadata: true);
        return project;
    }
}
