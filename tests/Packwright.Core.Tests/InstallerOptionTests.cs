using System.Text;
using Packwright.Core.Analysis;
using Packwright.Core.Models;

namespace Packwright.Core.Tests;

public class CabinetTests
{
    private static List<(string Name, byte[] Data)> SampleFiles()
    {
        var random = new Random(42);
        var noise = new byte[150_000];
        random.NextBytes(noise);
        var text = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("Contoso Workspace setup reads its options here. ", 900)));
        return [("first.bin", noise), ("second.txt", text), ("empty.dat", []), ("last.txt", "the end"u8.ToArray())];
    }

    [Theory]
    [InlineData(CabWriter.Method.None, "None")]
    [InlineData(CabWriter.Method.MsZip, "MSZIP")]
    [InlineData(CabWriter.Method.LzxUncompressed, "LZX:21")]
    public void CabinetsInsideAnInstallerAreFoundAndUnpacked(CabWriter.Method method, string compression)
    {
        var files = SampleFiles();
        var cab = CabWriter.Write(files, method);
        var installer = new byte[1000].Concat("MSCF but not a cabinet"u8.ToArray()).Concat(cab).Concat(new byte[500]).ToArray();

        using var stream = new MemoryStream(installer);
        var cabinet = Assert.Single(Cabinet.FindAll(stream));
        Assert.Equal(1000 + 22, cabinet.Offset);
        Assert.Equal(cab.Length, cabinet.Size);
        Assert.Equal([compression], cabinet.Compression);
        Assert.Equal(files.Select(f => f.Name), cabinet.Files.Select(f => f.Name));
        Assert.Equal(files.Select(f => (long)f.Data.Length), cabinet.Files.Select(f => f.Size));

        var unpacked = new Dictionary<string, byte[]>();
        cabinet.Extract(_ => true, _ => new MemoryStream(), (entry, s) => unpacked[entry.Name] = ((MemoryStream)s).ToArray());
        foreach (var (name, data) in files)
        {
            Assert.Equal(data, unpacked[name]);
        }
    }

    [Fact]
    public void UnpackingStopsAfterTheLastFileAskedFor()
    {
        var files = SampleFiles();
        using var stream = new MemoryStream(CabWriter.Write(files, CabWriter.Method.LzxUncompressed, lzxBlockSize: 7777));
        var cabinet = Cabinet.FindAll(stream)[0];
        var seen = new List<string>();
        CabinetProgress? last = null;
        cabinet.Extract(e => e.Name == "first.bin", _ => new MemoryStream(), (e, s) =>
        {
            seen.Add(e.Name);
            Assert.Equal(0, s.Position);
            Assert.Equal(files[0].Data, ((MemoryStream)s).ToArray());
        }, new SyncProgress<CabinetProgress>(p => last = p));

        Assert.Equal(["first.bin"], seen);
        Assert.Equal(files[0].Data.Length, last?.Total);
    }

    [Fact]
    public void CompressionPackwrightCantReadIsReported()
    {
        var cab = CabWriter.Write(SampleFiles(), CabWriter.Method.MsZip);
        cab[36 + 6] = 2;
        using var stream = new MemoryStream(cab);
        var cabinet = Cabinet.FindAll(stream)[0];
        Assert.Equal(["Quantum"], cabinet.Compression);
        Assert.Throws<CompressedDataException>(() => cabinet.Extract(_ => true, _ => new MemoryStream(), (_, _) => { }));
    }

    [Fact]
    public void BytesThatOnlyLookLikeACabinetAreIgnored()
    {
        var fake = new byte[4096];
        "MSCF"u8.CopyTo(fake.AsSpan(100));
        fake[100 + 8] = 0xFF;
        fake[100 + 9] = 0xFF;
        using var stream = new MemoryStream(fake);
        Assert.Empty(Cabinet.FindAll(stream));
    }
}

public class BinaryStringsTests
{
    private static string HelperDll => Path.Combine(TestPaths.Fixtures, "Options", "ContosoSetupHelper.dll");

    [Fact]
    public void LiteralsNamesAndComparisonsAreReadFromADotNetProgram()
    {
        var strings = BinaryStrings.Read(File.ReadAllBytes(HelperDll));
        Assert.Contains("installchatplugin", strings.Literals);
        Assert.Contains("CommandLineParser : reading the command line", strings.Literals);
        Assert.Contains("CommandLineParameter_InstallChatPlugin", strings.Identifiers);
        Assert.Contains(strings.LiteralRuns, run => run.Count >= 2 && run[0] == "INSTALLCHATPLUGIN" && run[1] == "Y");
    }

    [Fact]
    public void Utf16AndAsciiTextIsReadFromNativePrograms()
    {
        var bytes = new List<byte>(new byte[64]);
        bytes.AddRange(Encoding.Unicode.GetBytes("InstallWidgetPlugin\0"));
        bytes.Add(0);
        bytes.AddRange(Encoding.ASCII.GetBytes("Commandline parameter detected\0"));
        var strings = BinaryStrings.Read(bytes.ToArray());
        Assert.Empty(strings.Literals);
        Assert.Empty(strings.Identifiers);
        Assert.Contains("InstallWidgetPlugin", strings.Native);
        Assert.Contains("Commandline parameter detected", strings.Native);
    }
}

public class InstallerOptionTests
{
    private static string OptionsFolder => Path.Combine(TestPaths.Fixtures, "Options");

    private static string SampleInstaller => Path.Combine(TestPaths.Fixtures, "Installers", "ContosoWorkspace-4.2.0-setup.exe");

    private static string UsageText()
    {
        var xml = File.ReadAllText(Path.Combine(OptionsFolder, "Localized_en.xml"));
        var start = xml.IndexOf("<![CDATA[", StringComparison.Ordinal) + 9;
        return xml[start..xml.IndexOf("]]>", StringComparison.Ordinal)];
    }

    private static InstallerOption Find(IEnumerable<InstallerOption> options, string name) =>
        options.Single(o => string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void UsageTextGivesOptionsWithChoicesAndDefaults()
    {
        var text = UsageText();
        Assert.Contains("\r\n", text);
        Assert.True(InstallerOptions.LooksLikeHelp(text));
        Assert.True(InstallerOptions.MentionsMsiProperties(text));

        var options = InstallerOptions.FromHelp(text, "Localized_en.xml");
        Assert.DoesNotContain(options, o => o.Name is "silent" or "noreboot" or "help" or "log");
        Assert.Equal(["/help", "/silent", "/noreboot", "/includeSSO", "/UpdateChannel", "/EnableTelemetry", "/log"], InstallerOptions.SwitchesIn(text));

        var sso = Find(options, "includeSSO");
        Assert.Equal(OptionKind.Flag, sso.Kind);
        Assert.Equal("/", sso.Prefix);
        Assert.Equal("Includes the single sign-on component.", sso.Description);

        var channel = Find(options, "UpdateChannel");
        Assert.Equal(OptionKind.Value, channel.Kind);
        Assert.Equal(["Stable channel (stable)", "Preview channel (preview)"], channel.Choices.Select(c => c.Label));

        var telemetry = Find(options, "EnableTelemetry");
        Assert.Equal("true", telemetry.Default);
        Assert.Equal(["true", "false"], telemetry.Choices.Select(c => c.Value));
        Assert.DoesNotContain("defaults", telemetry.Description);

        var folder = Find(options, "INSTALLDIR");
        Assert.Equal(string.Empty, folder.Prefix);
        Assert.Equal("Install folder", folder.Label);
        Assert.Equal(@"C:\Program Files\Contoso Workspace", folder.Example);

        var shortcut = Find(options, "DESKTOPSHORTCUT");
        Assert.Equal("Yes", shortcut.Default);
        Assert.Equal(["Yes", "No"], shortcut.Choices.Select(c => c.Value));
        Assert.Equal("Start menu folder", Find(options, "STARTMENUFOLDER").Label);
    }

    [Fact]
    public void ProseIsNotTakenForHelp()
    {
        const string text = "Contoso Workspace connects you to your apps.\r\nRun setup to install it.\r\n/silent is not explained here.";
        Assert.False(InstallerOptions.LooksLikeHelp(text));
        Assert.Empty(InstallerOptions.FromHelp(text, "readme.txt"));
    }

    [Fact]
    public void BurnBundlesListTheVariablesTheyLetTheCommandLineSet()
    {
        const string data = """<BootstrapperApplicationData><WixStdbaOverridableVariable Name="InstallFolder" /><WixStdbaOverridableVariable Name="DESKTOPSHORTCUT" /></BootstrapperApplicationData>""";
        var options = InstallerOptions.FromHelp(data, "BootstrapperApplicationData.xml");
        Assert.Equal(["InstallFolder", "DESKTOPSHORTCUT"], options.Select(o => o.Name));
        Assert.All(options, o => Assert.Equal(string.Empty, o.Prefix));
    }

    [Fact]
    public void OptionsTheInstallersOwnCodeChecksAreFound()
    {
        var helper = BinaryStrings.Read(File.ReadAllBytes(Path.Combine(OptionsFolder, "ContosoSetupHelper.dll")));
        var options = InstallerOptions.FromCode([("ContosoSetupHelper.dll", helper)], ["Contoso", "Workspace"]);

        var chat = Find(options, "InstallChatPlugin");
        Assert.Equal(OptionOrigin.Code, chat.Origin);
        Assert.Equal(OptionKind.Value, chat.Kind);
        Assert.Equal("/", chat.Prefix);
        Assert.Equal("Chat plug-in", chat.Label);
        Assert.Equal(["Install (Y)", "Don't install (N)"], chat.Choices.Select(c => c.Label));
        Assert.True(chat.Confidence >= Confidence.Medium);
        Assert.Equal(["ContosoSetupHelper.dll"], chat.FoundIn);

        Assert.Equal("Meetings plug-in", Find(options, "InstallMeetingsPlugin").Label);
        Assert.DoesNotContain(options, o => o.Name.Contains("CommandLine", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(options, o => o.Name is "TEMP" or "Contoso" or "Setup" or "Y" or "N");
    }

    [Fact]
    public void TheSameOptionFromSeveralPlacesIsListedOnce()
    {
        var help = new InstallerOption { Name = "InstallChatPlugin", Origin = OptionOrigin.Help, Kind = OptionKind.Flag, Description = "Installs the chat plug-in.", FoundIn = ["Localized_en.xml"], Confidence = Confidence.High };
        var code = new InstallerOption
        {
            Name = "installchatplugin",
            Origin = OptionOrigin.Code,
            Kind = OptionKind.Value,
            Choices = [new OptionChoice { Value = "Y", Label = "Install (Y)" }, new OptionChoice { Value = "N", Label = "Don't install (N)" }],
            FoundIn = ["ContosoSetupHelper.dll"],
            Confidence = Confidence.Medium,
        };
        var merged = Assert.Single(InstallerOptions.Merge([help], [code], []));
        Assert.Equal(OptionOrigin.Help, merged.Origin);
        Assert.Equal("Installs the chat plug-in.", merged.Description);
        Assert.Equal(["Localized_en.xml", "ContosoSetupHelper.dll"], merged.FoundIn);
        Assert.Equal(["Y", "N"], merged.Choices.Select(c => c.Value));
    }

    [Fact]
    public void WeakCodeGuessesAreDroppedWithoutChangingSavedSwitches()
    {
        var guess = new InstallerOption { Name = "PossibleOption", Origin = OptionOrigin.Code, Confidence = Confidence.Low };
        var known = new InstallerOption { Name = "InstallChatPlugin", Origin = OptionOrigin.Code, Confidence = Confidence.Medium };
        Assert.Same(known, Assert.Single(InstallerOptions.Merge([], [guess, known], [])));

        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var installer = project.Files[0];
        installer.Analysis!.Options = new OptionFinding { Options = [guess, known] };
        InstallerSwitches.SetInstallArguments(project, installer, "/S /PossibleOption");

        var reopened = Serialization.ProjectSerializer.Snapshot(project);
        var file = reopened.Files[0];
        Assert.Equal(known.Name, Assert.Single(file.Analysis!.Options!.Options).Name);
        Assert.Equal("/S /PossibleOption", InstallerSwitches.InstallStep(reopened, file)!.Get("ArgumentList"));
    }

    [Fact]
    public void MsiSettingsSkipTheStandardProperties()
    {
        var options = InstallerOptions.FromMsi("ContosoPlugins.msi", new Dictionary<string, string>
        {
            ["ENABLE_SCREEN_SHARING"] = "TRUE",
            ["PLUGIN_CACHE_DIR"] = @"%LOCALAPPDATA%\Contoso\Cache",
            ["ARPNOMODIFY"] = "1",
            ["ProductName"] = "Contoso Workspace Plug-ins",
            ["ALLUSERS"] = "1",
            ["WIXUI_INSTALLDIR"] = "INSTALLDIR",
        });

        Assert.Equal(["ENABLE_SCREEN_SHARING", "PLUGIN_CACHE_DIR"], options.Select(o => o.Name).Order());
        var sharing = Find(options, "ENABLE_SCREEN_SHARING");
        Assert.Equal("Screen sharing", sharing.Label);
        Assert.Equal("TRUE", sharing.Default);
        Assert.Equal(["TRUE", "FALSE"], sharing.Choices.Select(c => c.Value));
        Assert.Equal("Plug-in cache folder", Find(options, "PLUGIN_CACHE_DIR").Label);
    }

    [Theory]
    [InlineData("InstallMSTeamsPlugin", "Install MS Teams Plugin")]
    [InlineData("installzoomplugin", "install zoom plugin")]
    [InlineData("STARTMENUFOLDER", "START MENU FOLDER")]
    [InlineData("ENABLE_DYNAMIC_CLIENT_NAME", "ENABLE DYNAMIC CLIENT NAME")]
    [InlineData("SkipThirdPartyVCCheck", "Skip Third Party VC Check")]
    public void NamesAreSplitIntoWords(string name, string words) =>
        Assert.Equal(words, string.Join(' ', InstallerOptions.Words(name)));

    private static InstallerOption Choice(string name, string prefix = "/") => new()
    {
        Name = name,
        Prefix = prefix,
        Kind = OptionKind.Value,
        Choices = [new OptionChoice { Value = "Y" }, new OptionChoice { Value = "N" }],
    };

    [Fact]
    public void OptionsAlreadyInTheSwitchesAreReadWhateverTheirCase()
    {
        const string switches = "/silent /noreboot Installzoomplugin=N /InstallMSTeamsPlugin=Y";
        var zoom = Choice("InstallZoomPlugin");
        var teams = Choice("InstallMSTeamsPlugin");
        Assert.Equal("N", InstallerOptions.CurrentValue(switches, zoom));
        Assert.Equal("Y", InstallerOptions.CurrentValue(switches, teams));
        Assert.Null(InstallerOptions.CurrentValue(switches, Choice("InstallChatPlugin")));

        var flag = new InstallerOption { Name = "includeSSON", Kind = OptionKind.Flag };
        Assert.Equal("on", InstallerOptions.CurrentValue("/silent /IncludeSSON", flag));
        Assert.Null(InstallerOptions.CurrentValue("/silent /IncludeSSONx", flag));
    }

    [Fact]
    public void PickingAChoiceReplacesWhatWasThere()
    {
        var zoom = Choice("InstallZoomPlugin");
        var teams = Choice("InstallMSTeamsPlugin");
        var switches = InstallerOptions.Apply("/silent /noreboot", zoom, "N");
        switches = InstallerOptions.Apply(switches, teams, "Y");
        Assert.Equal("/silent /noreboot /InstallZoomPlugin=N /InstallMSTeamsPlugin=Y", switches);

        Assert.Equal("/silent /noreboot /InstallMSTeamsPlugin=Y /InstallZoomPlugin=Y", InstallerOptions.Apply("/silent /noreboot Installzoomplugin=N /InstallMSTeamsPlugin=Y", zoom, "Y"));
        Assert.Equal("/silent /noreboot /InstallMSTeamsPlugin=Y", InstallerOptions.Apply("/silent /noreboot Installzoomplugin=N /InstallMSTeamsPlugin=Y", zoom, null));

        var folder = new InstallerOption { Name = "INSTALLDIR", Prefix = string.Empty, Kind = OptionKind.Value };
        switches = InstallerOptions.Apply("/silent", folder, @"C:\Program Files\Contoso");
        Assert.Equal(@"/silent INSTALLDIR=""C:\Program Files\Contoso""", switches);
        Assert.Equal(@"C:\Program Files\Contoso", InstallerOptions.CurrentValue(switches, folder));

        var flag = new InstallerOption { Name = "includeSSON", Kind = OptionKind.Flag };
        Assert.Equal("/silent /includeSSON", InstallerOptions.Apply("/silent", flag, "on"));
        Assert.Equal("/silent", InstallerOptions.Apply("/silent /includeSSON", flag, null));
    }

    [Fact]
    public void TheSampleInstallerIsUnpackedAndItsOptionsRead()
    {
        var stages = new List<string>();
        var finding = InstallerContents.FindOptions(SampleInstaller, null, new SyncProgress<OptionScanProgress>(p => stages.Add(p.Stage)));

        Assert.Equal(string.Empty, finding.Problem);
        Assert.Equal(5, finding.FilesInside);
        Assert.Contains("Localized_en.xml", finding.FilesRead);
        Assert.Contains("ContosoSetupHelper.dll", finding.FilesRead);
        Assert.Contains("ContosoPlugins.msi", finding.FilesRead);
        Assert.DoesNotContain("Localized_de.xml", finding.FilesRead);
        Assert.DoesNotContain("eula.txt", finding.FilesRead);
        Assert.Contains("Unpacking", stages);
        Assert.True(finding.PassesMsiProperties);

        var options = finding.Options;
        Assert.DoesNotContain(options, o => o.Name is "UpdateChannelDe" or "accepteula");
        Assert.Equal(OptionOrigin.Help, Find(options, "UpdateChannel").Origin);

        var chat = Find(options, "InstallChatPlugin");
        Assert.Equal(OptionOrigin.Code, chat.Origin);
        Assert.Equal(["Install (Y)", "Don't install (N)"], chat.Choices.Select(c => c.Label));
        Assert.Equal("/InstallChatPlugin=N", InstallerOptions.Token(chat, "N"));

        var sharing = Find(options, "ENABLE_SCREEN_SHARING");
        Assert.Equal(OptionOrigin.Msi, sharing.Origin);
        Assert.Equal(["ContosoPlugins.msi"], sharing.FoundIn);
    }

    [Fact]
    public void TheSilentSwitchesThePackedUsageTextListsAreSuggested()
    {
        var finding = InstallerContents.FindOptions(SampleInstaller);
        Assert.Equal("Localized_en.xml", finding.SwitchesFrom);
        Assert.Contains("/silent", finding.Switches);
        Assert.Contains("/noreboot", finding.Switches);

        var analysis = InstallerAnalyzer.Analyze(SampleInstaller);
        InstallerContents.Apply(analysis, finding);
        Assert.Same(finding, analysis.Options);
        var best = analysis.SwitchCandidates[0];
        Assert.Equal(SwitchSource.PackedHelp, best.Source);
        Assert.Equal("/silent /noreboot", best.Install);
        Assert.Equal("/silent /noreboot", analysis.SilentInstallArgs);

        // Applying again replaces the suggestion rather than adding a second one.
        InstallerContents.Apply(analysis, finding);
        Assert.Single(analysis.SwitchCandidates, c => c.Source == SwitchSource.PackedHelp);
    }

    [Fact]
    public void AnMsiOnItsOwnIsReadDirectly()
    {
        var finding = InstallerContents.FindOptions(Path.Combine(OptionsFolder, "ContosoPlugins.msi"));
        Assert.Equal(["ContosoPlugins.msi"], finding.FilesRead);
        Assert.Equal(["ENABLE_SCREEN_SHARING", "PLUGIN_CACHE_DIR"], finding.Options.Select(o => o.Name).Order());
    }

    [Fact]
    public void AnInstallerWithNothingPackedInsideSaysSo()
    {
        var finding = InstallerContents.FindOptions(TestPaths.NsisExe);
        Assert.Empty(finding.Options);
        Assert.NotEqual(string.Empty, finding.Problem);
    }

    [Fact]
    public void LookingInsideCanBeStopped()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => InstallerContents.FindOptions(SampleInstaller, null, null, cts.Token));
    }
}

/// <summary>Reports progress on the calling thread, so tests see every report before the call returns.</summary>
internal sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
