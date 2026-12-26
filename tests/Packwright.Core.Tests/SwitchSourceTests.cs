using System.Text;
using Packwright.Core.Analysis;
using Packwright.Core.Models;

namespace Packwright.Core.Tests;

public class SwitchTextTests
{
    [Fact]
    public void UsageTextInsideAnInstallerIsFound()
    {
        var binary = "\0\0garbage\x01Usage: setup.exe [/silent] [/norestart] [/uninstall] [/log <file>]\0\0more";
        var mentions = SwitchText.FromBinary([binary], "setup.exe");
        Assert.Equal(["/silent", "/norestart", "/uninstall", "/log"], mentions.Switches);
        Assert.Single(mentions.Lines);
    }

    [Fact]
    public void Utf16TextIsReadToo()
    {
        var bytes = Encoding.Unicode.GetBytes("/quiet  Installs without any user interface.");
        var unicode = Encoding.Unicode.GetString(bytes);
        var mentions = SwitchText.FromBinary(["\0\0", unicode]);
        Assert.Contains("/quiet", mentions.Switches);
    }

    [Theory]
    [InlineData("msiexec.exe /i \"%s\" /qn /norestart")]
    [InlineData("vc_redist.x64.exe /quiet /norestart")]
    [InlineData("C:\\Program Files/silent/data.bin")]
    [InlineData("https://example.com/download/silent")]
    [InlineData("This installer runs in silent mode by default")]
    public void SwitchesThatBelongToSomethingElseAreIgnored(string text)
    {
        Assert.False(SwitchText.FromBinary([text]).Any);
    }

    [Fact]
    public void TheInstallersOwnNameDoesNotCountAsAnotherProgram()
    {
        var mentions = SwitchText.FromBinary(["CitrixWorkspaceApp.exe /silent /noreboot"], "CitrixWorkspaceApp.exe");
        Assert.Equal(["/silent", "/noreboot"], mentions.Switches);
    }

    [Fact]
    public void ASuggestionIsBuiltFromTheSilentSwitches()
    {
        var mentions = SwitchText.FromHelp("""
            Usage:
              /silent       Installs without showing anything
              /noreboot     Doesn't restart
              /uninstall    Removes the app
              /? or /help   Shows this message
            """);
        var candidate = SwitchText.Suggest(mentions, SwitchSource.InstallerHelp, "From help.");
        Assert.NotNull(candidate);
        Assert.Equal("/silent /noreboot", candidate.Install);
        Assert.Equal("/silent /noreboot /uninstall", candidate.Uninstall);
        Assert.Equal(Confidence.Medium, candidate.Confidence);
    }

    [Fact]
    public void InnoStyleSwitchesKeepTheirCompanions()
    {
        var mentions = SwitchText.FromHelp("/SP- /SILENT /VERYSILENT /SUPPRESSMSGBOXES /LOG /NORESTART /DIR=\"x:\\dirname\"");
        var candidate = SwitchText.Suggest(mentions, SwitchSource.InstallerHelp, string.Empty)!;
        Assert.Equal("/VERYSILENT /SUPPRESSMSGBOXES /SP- /NORESTART", candidate.Install);
    }

    [Fact]
    public void NoSilentSwitchMeansNoSuggestion()
    {
        Assert.Null(SwitchText.Suggest(SwitchText.FromHelp("/help  shows help\n/log  writes a log"), SwitchSource.InstallerHelp, string.Empty));
    }

    [Fact]
    public void ListsReadAsASentence()
    {
        Assert.Equal("/silent", SwitchText.List(["/silent"]));
        Assert.Equal("/silent and /noreboot", SwitchText.List(["/silent", "/noreboot"]));
        Assert.Equal("/a, /b and /c", SwitchText.List(["/a", "/b", "/c"]));
        Assert.Equal("/a, /b and 2 more", SwitchText.List(["/a", "/b", "/c", "/d"], 2));
    }
}

public class FrameworkDetectionTests
{
    private static InstallerAnalysis Detect(string text, PeInfo? pe = null, string file = "setup.exe")
    {
        var unicode = Encoding.Unicode.GetString(Encoding.Unicode.GetBytes(text));
        var r = new InstallerAnalysis { Kind = InstallerKind.Exe, FileName = file };
        InstallerAnalyzer.Detect(r, pe, new InstallerAnalyzer.ScanResult("MZ\0\0" + text, unicode, false, false));
        return r;
    }

    [Fact]
    public void CitrixSetupIsRecognisedByItsEngine()
    {
        var r = Detect("RunPackage:  TrolleyExpress CUpdatePackage::Run Failed");
        Assert.Equal(InstallerFramework.CitrixSetup, r.Framework);
        Assert.Equal("/silent", r.SilentInstallArgs);
        Assert.Equal("/silent /uninstall", r.SilentUninstallArgs);
        Assert.Equal(Confidence.High, r.Confidence);
    }

    [Fact]
    public void IExpressPackagesAreRecognised()
    {
        var r = Detect("CABINET\0RUNPROGRAM\0POSTRUNPROGRAM\0FINISHMSG");
        Assert.Equal(InstallerFramework.IExpress, r.Framework);
        Assert.Equal("/Q", r.SilentInstallArgs);
    }

    [Fact]
    public void AnUnknownInstallerUsesTheSwitchesItsTextMentions()
    {
        var r = Detect("Usage: setup.exe [/silent] [/norestart] [/uninstall]");
        Assert.Equal(InstallerFramework.Generic, r.Framework);
        Assert.Equal("/silent /norestart", r.SilentInstallArgs);
        Assert.Equal(SwitchSource.InstallerText, r.SwitchCandidates[0].Source);
        Assert.Equal(Confidence.Medium, r.Confidence);
        Assert.Contains(r.Evidence, e => e.Contains("Its own text mentions /silent, /norestart and /uninstall", StringComparison.Ordinal));
    }

    [Fact]
    public void AnUnknownInstallerWithoutMentionsStaysAGuess()
    {
        var r = Detect("nothing to see here");
        Assert.Equal(Confidence.Low, r.Confidence);
        Assert.Equal(SwitchSource.Common, r.SwitchCandidates[0].Source);
        Assert.Empty(r.MentionedSwitches);
    }

    [Fact]
    public void TextThatAgreesWithTheFrameworkCreditsIt()
    {
        var r = Detect("Inno Setup Setup Data (6.3.0)\0/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- usage");
        Assert.Equal(InstallerFramework.InnoSetup, r.Framework);
        var first = r.SwitchCandidates[0];
        Assert.Equal(SwitchSource.Framework, first.Source);
        Assert.Contains("The installer's own text mentions the same switches.", first.Reason, StringComparison.Ordinal);
        Assert.Single(r.SwitchCandidates, c => SwitchSuggestions.Same(c.Install, first.Install));
    }
}

public class SwitchSuggestionTests
{
    [Fact]
    public void SuggestionsAreOrderedByHowMuchTheirSourceIsTrusted()
    {
        var a = new InstallerAnalysis();
        a.SwitchCandidates.Add(new SwitchCandidate { Install = "/S", Source = SwitchSource.Common, Confidence = Confidence.Low });
        SwitchSuggestions.Add(a, new SwitchCandidate { Install = "/silent", Source = SwitchSource.InstallerText, Confidence = Confidence.Medium }, "x");
        SwitchSuggestions.Add(a, new SwitchCandidate { Install = "/quiet", Source = SwitchSource.Winget, Confidence = Confidence.High }, "x");
        SwitchSuggestions.Add(a, new SwitchCandidate { Install = "/q", Source = SwitchSource.InstallerHelp, Confidence = Confidence.Medium }, "x");
        Assert.Equal(["/quiet", "/q", "/silent", "/S"], a.SwitchCandidates.Select(c => c.Install));
        Assert.Equal("/quiet", a.SilentInstallArgs);
        Assert.Equal(Confidence.High, a.Confidence);
    }

    [Fact]
    public void NsisSwitchesKeepTheirCase()
    {
        Assert.False(SwitchSuggestions.Same("/S", "/s"));
        Assert.True(SwitchSuggestions.Same("/silent  /norestart", "/SILENT /norestart"));
    }
}

public class WingetCatalogTests
{
    private static string Fixture(string name) => File.ReadAllText(Path.Combine(TestPaths.Fixtures, "Winget", name));

    [Fact]
    public void ManifestSwitchesAndInstallersAreRead()
    {
        var m = WingetManifest.Parse(Fixture("Citrix.Workspace.installer.yaml"));
        Assert.Equal("Citrix.Workspace", m.Id);
        Assert.Equal("26.10.0.31", m.Version);
        Assert.Equal(2, m.Installers.Count);
        var x64 = m.Installers.Single(i => i.Architecture == "x64");
        Assert.Equal("exe", x64.InstallerType);
        Assert.Equal("machine", x64.Scope);
        Assert.Equal("/silent /norestart", x64.Silent);
        Assert.Equal("65A7E2D4F5A39B8A432BC4A2095ECA5740153D804032275CB79CC35398EE0F75", x64.Sha256);
    }

    [Fact]
    public void EachInstallerCanHaveItsOwnType()
    {
        var m = WingetManifest.Parse(Fixture("Notepad++.Notepad++.installer.yaml"));
        Assert.Contains(m.Installers, i => i.InstallerType == "nullsoft");
        Assert.Contains(m.Installers, i => i.InstallerType == "wix");
    }

    [Theory]
    [InlineData("Citrix.Workspace", "manifests/c/Citrix/Workspace")]
    [InlineData("Adobe.Acrobat.Reader.64-bit", "manifests/a/Adobe/Acrobat/Reader/64-bit")]
    [InlineData("7zip.7zip", "manifests/7/7zip/7zip")]
    [InlineData("Microsoft.VisualStudio…", null)]
    [InlineData("nodots", null)]
    public void IdentifiersMapToCatalogueFolders(string id, string? path) => Assert.Equal(path, WingetCatalog.PathOf(id));

    [Theory]
    [InlineData("26.10.0.31", "26.10.0.31")]
    [InlineData("26.10.0.31.0", "26.10.0.31")]
    [InlineData("26.3.5", "26.3.11.10")]
    [InlineData("27.1", "26.10.0.31")]
    [InlineData("", "26.10.0.31")]
    public void TheMatchingVersionIsPicked(string wanted, string expected) =>
        Assert.Equal(expected, WingetCatalog.PickVersion(["25.11.10.50", "26.3.0.188", "26.3.11.10", "26.10.0.31", "26.3.10.69"], wanted));

    [Fact]
    public void WingetSearchOutputGivesIdentifiers()
    {
        const string output = "   - \r   \\ \r\nName                   Id                      Version       Match       Source\n" +
            "------------------------------------------------------------------------------------\n" +
            "Citrix Workspace       Citrix.Workspace        26.10.0.31                winget\n" +
            "Citrix Workspace LTSR  Citrix.Workspace.LTSR   25.3.12.5     Tag: ltsr   winget\n" +
            "A very long name tha…  Contoso.VeryLongIdenti… 1.0                       winget\n";
        Assert.Equal(["Citrix.Workspace", "Citrix.Workspace.LTSR"], WingetCatalog.ParseSearchOutput(output));
    }

    private sealed class FakeRepo : IWingetRepository
    {
        public Dictionary<string, string[]> Folders { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

        public Task<IReadOnlyList<string>> ListAsync(string path, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(Folders.TryGetValue(path, out var f) ? f : []);

        public Task<string?> ReadAsync(string path, CancellationToken ct) => Task.FromResult(Files.GetValueOrDefault(path));

        public string UrlOf(string path) => "https://example.test/" + path;
    }

    private FakeRepo CitrixRepo()
    {
        var repo = new FakeRepo();
        repo.Folders["manifests/c"] = ["Canonical", "Cisco", "Citrix", "CitrixSystems2"];
        repo.Folders["manifests/c/Citrix"] = ["Workspace"];
        repo.Folders["manifests/c/Citrix/Workspace"] = ["25.11.10.50", "26.10.0.31", "LTSR"];
        repo.Folders["manifests/c/Citrix/Workspace/LTSR"] = ["25.3.12.5"];
        repo.Files["manifests/c/Citrix/Workspace/26.10.0.31/Citrix.Workspace.installer.yaml"] = Fixture("Citrix.Workspace.installer.yaml");
        return repo;
    }

    private static InstallerAnalysis Citrix() => new()
    {
        Kind = InstallerKind.Exe,
        Framework = InstallerFramework.CitrixSetup,
        Confidence = Confidence.High,
        FileName = "CitrixWorkspaceFullInstaller_x64.exe",
        ProductName = "Citrix Workspace",
        CompanyName = "Citrix Systems, Inc.",
        Manufacturer = "Citrix Systems, Inc.",
        ProductVersion = "26.10.0.31",
        Architecture = "x86",
        SilentInstallArgs = "/silent",
        SilentUninstallArgs = "/silent /uninstall",
        SwitchCandidates = [new SwitchCandidate { Install = "/silent", Uninstall = "/silent /uninstall", Source = SwitchSource.Framework, Confidence = Confidence.High }],
    };

    [Fact]
    public async Task TheAppIsFoundByItsPublisherAndName()
    {
        var finding = await WingetCatalog.FindAsync(Citrix(), null, CitrixRepo());
        Assert.True(finding.Found, finding.Problem);
        Assert.Equal("Citrix.Workspace", finding.Id);
        Assert.Equal("26.10.0.31", finding.Version);
        Assert.True(finding.VersionMatched);
        Assert.False(finding.ExactFile);
        Assert.Equal("exe", finding.InstallerType);
        Assert.Equal("/silent /norestart", finding.Silent);
        Assert.True(finding.SwitchesListed);
        Assert.EndsWith("26.10.0.31/Citrix.Workspace.installer.yaml", finding.ManifestUrl, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheCatalogueSuggestionIsAddedWithItsSource()
    {
        var a = Citrix();
        WingetCatalog.Apply(a, await WingetCatalog.FindAsync(a, null, CitrixRepo()));
        Assert.Equal(["/silent /norestart", "/silent"], a.SwitchCandidates.Select(c => c.Install));
        var winget = a.SwitchCandidates[0];
        Assert.Equal(SwitchSource.Winget, winget.Source);
        Assert.Equal(Confidence.High, winget.Confidence);
        Assert.Equal("The winget catalogue lists these for Citrix.Workspace 26.10.0.31.", winget.Reason);
        Assert.Equal("/silent /uninstall", winget.Uninstall);
    }

    [Fact]
    public async Task AKnownIdentifierSkipsTheSearch()
    {
        var repo = CitrixRepo();
        repo.Folders.Remove("manifests/c");
        var finding = await WingetCatalog.FindAsync(Citrix(), null, repo, ["Citrix.Workspace"]);
        Assert.Equal("Citrix.Workspace", finding.Id);
    }

    [Fact]
    public async Task TheExactFileIsRecognisedByItsHash()
    {
        var file = Path.Combine(Path.GetTempPath(), $"pw-{Guid.NewGuid():N}.exe");
        await File.WriteAllTextAsync(file, "pretend installer");
        try
        {
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("pretend installer")));
            var repo = CitrixRepo();
            repo.Files["manifests/c/Citrix/Workspace/26.10.0.31/Citrix.Workspace.installer.yaml"] =
                Fixture("Citrix.Workspace.installer.yaml").Replace("6A3C158EF66C64E7186B014AFFE75C00332907D61E28A82998008B0B8BA20BEE", hash, StringComparison.Ordinal);
            var finding = await WingetCatalog.FindAsync(Citrix(), file, repo);
            Assert.True(finding.ExactFile);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void ThePackageNamedLikeTheAppIsTriedBeforeOthersTheSearchFinds()
    {
        List<string> Order(string name, string company, string version, params string[] ids) =>
            WingetCatalog.BestFirst(ids.Select(id => WingetCatalog.PathOf(id)!).ToList(), new InstallerAnalysis { ProductName = name, Manufacturer = company, ProductVersion = version });

        Assert.Equal("manifests/f/Fabrikam/Browser", Order("Browser", "Fabrikam", "162.0.2", "Fabrikam.CrashBrowserIntentionally", "Fabrikam.Browser.DeveloperEdition", "Fabrikam.Browser")[0]);
        Assert.Equal("manifests/c/Contoso/Stack/8/2", Order("Stack", "Contoso", "8.2.12", "Contoso.Stack.8.1", "Contoso.Stack.8.2")[0]);
    }

    [Fact]
    public async Task AnotherAppWithTheSameVersionNumberIsNotTakenForThisOne()
    {
        var repo = new FakeRepo();
        void Add(string path, string id, string version)
        {
            repo.Folders[path] = [version];
            repo.Files[$"{path}/{version}/{id}.installer.yaml"] = $"PackageIdentifier: {id}\nPackageVersion: {version}\nInstallerType: exe\nInstallerSwitches:\n  Silent: /quiet\nInstallers:\n- Architecture: x64\n";
        }

        Add("manifests/c/Contoso/Notes", "Contoso.Notes", "1.1");
        Add("manifests/c/Contoso/NotesServer", "Contoso.NotesServer", "1.2");
        Add("manifests/c/Contoso/Stack/8/1", "Contoso.Stack.8.1", "8.1.25");
        Add("manifests/c/Contoso/Stack/8/2", "Contoso.Stack.8.2", "8.2.12");
        InstallerAnalysis App(string name, string version) => new() { Kind = InstallerKind.Exe, FileName = "setup.exe", ProductName = name, Manufacturer = "Contoso", ProductVersion = version };

        var finding = await WingetCatalog.FindAsync(App("Notes", "1.2"), null, repo, ["Contoso.NotesServer", "Contoso.Notes"]);
        Assert.Equal(("Contoso.Notes", false), (finding.Id, finding.VersionMatched));
        finding = await WingetCatalog.FindAsync(App("Stack", "8.2.12"), null, repo, ["Contoso.Stack.8.1", "Contoso.Stack.8.2"]);
        Assert.Equal(("Contoso.Stack.8.2", true), (finding.Id, finding.VersionMatched));
    }

    [Theory]
    [InlineData(false, "/S /allusers", "machine")]
    [InlineData(true, "/S /currentuser", "user")]
    public async Task AFileListedForOneUserAndForTheDeviceGetsTheSwitchesThatFitThePackage(bool forOneUser, string silent, string scope)
    {
        using var temp = TestPaths.Temp();
        var file = Path.Combine(temp, "notes.exe");
        await File.WriteAllTextAsync(file, "pretend installer");
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("pretend installer")));
        var repo = new FakeRepo();
        repo.Folders["manifests/c/Contoso/Notes"] = ["1.15.1"];
        repo.Files["manifests/c/Contoso/Notes/1.15.1/Contoso.Notes.installer.yaml"] = "PackageIdentifier: Contoso.Notes\nPackageVersion: 1.15.1\nInstallerType: nullsoft\nInstallers:\n"
            + string.Concat(new[] { ("x64", "user", "/currentuser"), ("x64", "machine", "/allusers"), ("arm64", "machine", "/allusers") }
                .Select(i => $"- Architecture: {i.Item1}\n  Scope: {i.Item2}\n  InstallerSha256: {hash}\n  InstallerSwitches:\n    Custom: {i.Item3}\n"));
        var a = new InstallerAnalysis { Kind = InstallerKind.Exe, FileName = "notes.exe", ProductName = "Notes", Manufacturer = "Contoso", ProductVersion = "1.15.1" };
        var finding = await WingetCatalog.FindAsync(a, file, repo, ["Contoso.Notes"], forOneUser: forOneUser);

        Assert.True(finding.ExactFile);
        Assert.Equal((silent, scope), (finding.Silent, finding.Scope));
    }

    [Fact]
    public void SwitchesForOneUserDoNotReplaceTheOnesForTheWholeDevice()
    {
        var a = new InstallerAnalysis { Kind = InstallerKind.Exe, Framework = InstallerFramework.ElectronNsis, SilentInstallArgs = "/S /allusers" };
        a.SwitchCandidates.Add(new SwitchCandidate { Install = "/S /allusers", Uninstall = "/S", Source = SwitchSource.Framework, Confidence = Confidence.High });
        WingetCatalog.Apply(a, new WingetFinding { Found = true, ExactFile = true, VersionMatched = true, Id = "Contoso.Notes", Version = "1.15.1", InstallerType = "nullsoft", Scope = "user", Silent = "/S /currentuser" });

        Assert.Equal("/S /allusers", a.SilentInstallArgs);
        Assert.Contains(a.Notes, n => n.Contains("only lists this file for one user", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(Confidence.Medium, false, "/silent /launch=0")]
    [InlineData(Confidence.High, true, "/silent /launch=0")]
    [InlineData(Confidence.High, false, "-y")]
    public void SwitchesListedForTheExactFileBeatAGuess(Confidence framework, bool forOneUser, string expected)
    {
        var a = new InstallerAnalysis { Kind = InstallerKind.Exe, Framework = InstallerFramework.SevenZipSfx, SilentInstallArgs = "-y" };
        a.SwitchCandidates.Add(new SwitchCandidate { Install = "-y", Source = SwitchSource.Framework, Confidence = framework });
        WingetCatalog.Apply(a, new WingetFinding { Found = true, ExactFile = true, VersionMatched = true, SwitchesListed = true, Id = "Contoso.Notes", Version = "1.0", InstallerType = "exe", Scope = "user", Silent = "/silent /launch=0" }, forOneUser);

        Assert.Equal(expected, a.SilentInstallArgs);
    }

    [Fact]
    public async Task SubPackagesAreFollowedWhenTheNameAsksForThem()
    {
        var repo = CitrixRepo();
        repo.Files["manifests/c/Citrix/Workspace/LTSR/25.3.12.5/Citrix.Workspace.LTSR.installer.yaml"] = "PackageIdentifier: Citrix.Workspace.LTSR\nPackageVersion: 25.3.12.5\nInstallerType: exe\nInstallerSwitches:\n  Silent: /silent\nInstallers:\n- Architecture: x64\n";
        var a = Citrix();
        a.ProductName = "Citrix Workspace LTSR";
        a.ProductVersion = "25.3.12.5";
        var finding = await WingetCatalog.FindAsync(a, null, repo);
        Assert.Equal("Citrix.Workspace.LTSR", finding.Id);
    }

    [Fact]
    public async Task AnAppTheCatalogueDoesNotHaveIsReportedPlainly()
    {
        var a = Citrix();
        a.ProductName = "Contoso Agent";
        a.CompanyName = a.Manufacturer = "Contoso Ltd";
        var finding = await WingetCatalog.FindAsync(a, null, CitrixRepo());
        Assert.False(finding.Found);
        Assert.Equal("The catalogue has no entry that matches Contoso Agent from Contoso Ltd.", finding.Problem);
    }

    [Fact]
    public async Task AnMsiEntryDoesNotSuggestSwitchesForAnExe()
    {
        var repo = new FakeRepo();
        repo.Folders["manifests/z"] = ["Zoom"];
        repo.Folders["manifests/z/Zoom"] = ["Zoom"];
        repo.Folders["manifests/z/Zoom/Zoom"] = ["7.2.51704"];
        repo.Files["manifests/z/Zoom/Zoom/7.2.51704/Zoom.Zoom.installer.yaml"] = "PackageIdentifier: Zoom.Zoom\nPackageVersion: 7.2.51704\nInstallerType: msi\nInstallers:\n- Architecture: x64\n";
        var a = new InstallerAnalysis { Kind = InstallerKind.Exe, ProductName = "Zoom", CompanyName = "Zoom Video Communications, Inc.", Manufacturer = "Zoom Video Communications, Inc.", FileName = "ZoomInstallerFull.exe" };
        var finding = await WingetCatalog.FindAsync(a, null, repo);
        Assert.True(finding.Found);
        WingetCatalog.Apply(a, finding);
        Assert.DoesNotContain(a.SwitchCandidates, c => c.Source == SwitchSource.Winget);
        Assert.Contains(a.Notes, n => n.Contains("lists Zoom.Zoom as an MSI", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Citrix Systems, Inc.", new[] { "citrix", "systems" })]
    [InlineData("The Wireshark developer community, https://www.wireshark.org", new[] { "wireshark", "developer", "community" })]
    [InlineData("Don HO don.h@free.fr", new[] { "don", "ho" })]
    public void CompanyNamesLoseLegalEndingsAndAddresses(string company, string[] words) => Assert.Equal(words, WingetCatalog.CompanyWords(company));

    [Theory]
    [InlineData(new[] { "workspace" }, "Workspace", 1.5)]
    [InlineData(new[] { "vlc", "media", "player" }, "VLC", 1.1)]
    [InlineData(new[] { "keepass", "password", "safe" }, "KeePass", 1.1)]
    [InlineData(new[] { "visual", "studio", "code" }, "VisualStudioCode", 1.5)]
    [InlineData(new[] { "apps" }, "PowerAppsCLI", 0)]
    public void FolderNamesAreComparedWithTheProductsWords(string[] wanted, string folder, double expected) =>
        Assert.Equal(expected, WingetCatalog.Similarity(wanted, folder), 3);
}

public class InstallerHelpTests
{
    [Fact]
    public void HelpTextBecomesAFindingAndASuggestion()
    {
        var finding = InstallerHelp.FromText("/?", "Citrix Workspace\r\n\r\nUsage:\r\n  /silent\tSilent install\r\n  /noreboot\tSuppress reboot\r\n  /uninstall\tUninstall\r\nOK\r\n");
        Assert.Equal(["/silent", "/noreboot", "/uninstall"], finding.Switches);
        Assert.Empty(finding.Problem);
        Assert.DoesNotContain("\r", finding.Text, StringComparison.Ordinal);

        var a = new InstallerAnalysis { Kind = InstallerKind.Exe, SwitchCandidates = [new SwitchCandidate { Install = "/S", Source = SwitchSource.Common, Confidence = Confidence.Low }] };
        InstallerHelp.Apply(a, finding);
        Assert.Equal(SwitchSource.InstallerHelp, a.SwitchCandidates[0].Source);
        Assert.Equal("/silent /noreboot", a.SilentInstallArgs);
        Assert.Same(finding, a.Help);
    }

    [Fact]
    public void AWindowWithoutSwitchesIsExplained()
    {
        var finding = InstallerHelp.FromText("/?", "Welcome to the Contoso Setup Wizard\nNext >\nCancel");
        Assert.Empty(finding.Switches);
        Assert.Equal("It showed a window when started with /?, but no list of switches.", finding.Problem);
        Assert.Equal("It didn't print or show anything when started with /?.", InstallerHelp.FromText("/?", "  \r\n").Problem);
    }

    [Theory]
    [InlineData(InstallerFramework.Squirrel, null)]
    [InlineData(InstallerFramework.ElectronNsis, null)]
    [InlineData(InstallerFramework.Nsis, null)]
    [InlineData(InstallerFramework.QtInstaller, "--help")]
    [InlineData(InstallerFramework.CitrixSetup, "/?")]
    [InlineData(InstallerFramework.Generic, "/?")]
    public void OnlyInstallersThatAnswerHelpSafelyAreAsked(InstallerFramework framework, string? argument)
    {
        Assert.Equal(argument, InstallerHelp.ArgumentFor(new InstallerAnalysis { Kind = InstallerKind.Exe, Framework = framework }, out var reason));
        Assert.Equal(argument is null, reason.Length > 0);
    }
}
