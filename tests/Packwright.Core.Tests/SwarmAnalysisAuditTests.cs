using System.Buffers.Binary;
using System.IO.Compression;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Text;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public class SwarmAnalysisAuditTests
{
    [Fact]
    public void LzxDecoderRejectsInvalidRepeatLengthSymbolAndNegativeIntelHeaderSizeWithoutOutOfRangeCrash()
    {
        // Build an LZX block (type 1 = verbatim) whose pre-tree assigns 1-bit code 0 to symbol 19 and 1-bit code 1 to symbol 0,
        // then emits symbol 19, 1-bit repeat count 0, and symbol 19 as the delta (> 16), which previously underflowed to (byte)254
        // and threw IndexOutOfRangeException inside LzxTree.Build.
        var bits = new List<byte>();
        var writer = new LzxBitStreamWriter(bits);
        writer.Write(0, 1); // no Intel E8 header
        writer.Write(1, 3); // blockType = 1 (verbatim)
        writer.Write(0, 16);
        writer.Write(16, 8); // blockLength = 16

        // 20 pre-tree 4-bit lengths: symbol 0 -> length 1, symbols 1..18 -> length 0, symbol 19 -> length 1.
        writer.Write(1, 4);
        for (var i = 1; i < 19; i++)
        {
            writer.Write(0, 4);
        }

        writer.Write(1, 4);

        // Canonical codes: symbol 0 = 0b0, symbol 19 = 0b1.
        // Emit symbol 19 (1), repeat extra bit (0), then invalid delta symbol 19 (1).
        writer.Write(1, 1);
        writer.Write(0, 1);
        writer.Write(1, 1);
        writer.FlushPad(32);

        var pos = 0;
        var badTreeDecoder = new LzxDecoder(15, () => pos < bits.Count ? bits[pos++] : -1);
        Assert.Throws<CompressedDataException>(() => badTreeDecoder.DecodeFrame(new byte[16]));

        // Negative 32-bit Intel E8 header size (0xFF000000) on an uncompressed block containing 0xE8 must not alter payload bytes.
        var payload = Enumerable.Range(0, 64).Select(i => i == 10 ? (byte)0xE8 : (byte)(i + 1)).ToArray();
        BitConverter.TryWriteBytes(payload.AsSpan(11), -5); // would satisfy absOff >= -curPos && absOff < negativeSize if negative size were active

        var rawStream = new List<byte>();
        var rawBits = new LzxBitStreamWriter(rawStream);
        rawBits.Write(1, 1); // has Intel E8 size
        rawBits.Write(0xFF00, 16); // hi -> negative 32-bit _intelFileSize
        rawBits.Write(0x0000, 16); // lo
        rawBits.Write(3, 3); // blockType = 3 (uncompressed)
        rawBits.Write(0, 16);
        rawBits.Write(payload.Length, 8);
        rawBits.AlignToWord();
        foreach (var r in new[] { 1, 1, 1 })
        {
            rawStream.AddRange(BitConverter.GetBytes(r));
        }

        rawStream.AddRange(payload);
        var rawPos = 0;
        var e8Decoder = new LzxDecoder(15, () => rawPos < rawStream.Count ? rawStream[rawPos++] : -1);
        var decoded = new byte[payload.Length];
        e8Decoder.DecodeFrame(decoded);
        Assert.Equal(payload, decoded);
    }

    [Fact]
    public void SubStreamRejectsNegativePositionsAndOverflowingSeeksWithoutReadingBeforeWindow()
    {
        var backing = "SECRET_PREFIX_WINDOW_DATA"u8.ToArray();
        using var parent = new MemoryStream(backing);
        Assert.Throws<ArgumentOutOfRangeException>(() => new SubStream(parent, -1, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SubStream(parent, 0, -1));

        using var window = new SubStream(parent, 14, 11);
        Assert.Throws<ArgumentOutOfRangeException>(() => window.Position = -5);
        Assert.Throws<IOException>(() => window.Seek(-1, SeekOrigin.Begin));
        Assert.Throws<IOException>(() => window.Seek(long.MinValue, SeekOrigin.Current));
        Assert.Throws<ArgumentOutOfRangeException>(() => window.Seek(0, (SeekOrigin)99));

        window.Position = 1;
        Assert.Throws<IOException>(() => window.Seek(long.MaxValue, SeekOrigin.Current));

        window.Position = 0;
        var read = new byte[11];
        Assert.Equal(11, window.Read(read));
        Assert.Equal("WINDOW_DATA", Encoding.ASCII.GetString(read));
    }

    [Fact]
    public void PeInfoStopsAtZeroPaddedVersionBlocksAndRecoversIconsPastInvalidOrOversizedGroups()
    {
        // Program with two icon groups where the first group header has type = 2 (cursor, not icon) and the second is valid.
        var validPng = IconWriter.Png(64, IconWriter.Teal);
        var twoGroupsPe = IconWriter.Program([validPng], [validPng]);
        // Flip the first RT_GROUP_ICON directory's idType (offset 2 of its 6-byte GRPICONDIR) from 1 (icon) to 2 (cursor).
        var cursorPattern = new byte[] { 0, 0, 1, 0, 1, 0 };
        var groupAt = twoGroupsPe.AsSpan(0x400).IndexOf(cursorPattern);
        Assert.True(groupAt >= 0);
        twoGroupsPe[0x400 + groupAt + 2] = 2;

        using var peStream = new MemoryStream(twoGroupsPe);
        var extractedIco = PeInfo.ReadIcon(peStream);
        Assert.NotNull(extractedIco);
        var decodedIcon = IconImage.FromIcon(extractedIco);
        Assert.NotNull(decodedIcon);
        Assert.Equal(64, decodedIcon!.Width);

        // PE with a StringTable whose wLength leaves zero-padded bytes followed by trailing bytes must stop at wLength == 0
        // instead of marching 8 bytes at a time into misaligned trailing bytes.
        var realExe = File.ReadAllBytes(TestPaths.NsisExe);
        var strTableKey = Encoding.Unicode.GetBytes("StringFileInfo\0");
        var sfiKeyAt = realExe.AsSpan().IndexOf(strTableKey);
        if (sfiKeyAt >= 6)
        {
            var patchedExe = (byte[])realExe.Clone();
            var prodNameKey = Encoding.Unicode.GetBytes("ProductName\0");
            var pnKeyAt = patchedExe.AsSpan(sfiKeyAt).IndexOf(prodNameKey);
            if (pnKeyAt >= 6)
            {
                // Zero out the String record starting at ProductName so wLength == 0 terminates the StringTable loop cleanly.
                var recordStart = sfiKeyAt + pnKeyAt - 6;
                patchedExe.AsSpan(recordStart, 6).Clear();
                using var patchedStream = new MemoryStream(patchedExe);
                var parsedPe = PeInfo.Read(patchedStream);
                Assert.NotNull(parsedPe);
            }
        }
    }

    [Fact]
    public void SevenZipHeaderRejectsCumulativeSubstreamCountBombsAndMalformedLzmaCoderProperties()
    {
        // Two folders in a 100-byte header where each folder claims 80 substreams (individually <= header.Length, sum 160 > header.Length).
        byte[] bombHeader =
        [
            0x01, // kHeader
            0x04, // kMainStreamsInfo
            0x06, 0x00, 0x02, 0x09, 0x01, 0x01, 0x00, // kPackInfo: 2 packed streams of 1 byte
            0x07, 0x0B, 0x02, 0x00, // kUnPackInfo: 2 folders
            0x01, 0x01, 0x00, // folder 0: copy coder
            0x01, 0x01, 0x00, // folder 1: copy coder
            0x0C, 0x01, 0x01, 0x00, // kCodersUnPackSize
            0x08, 0x0D, 80, 80, 0x00, // kSubStreamsInfo -> kNumUnPackStream: 80 + 80 = 160 > header.Length
            0x00, // kEnd MainStreamsInfo
            0x05, 0x01, 0x00, // kFilesInfo: 1 file
            0x00, // kEnd Header
        ];
        // Pad header to 100 bytes so 80 <= header.Length (100) but 80 + 80 = 160 > 100.
        Array.Resize(ref bombHeader, 100);
        using (var bombArchive = new MemoryStream(Wrap7zArchive(new byte[2], bombHeader)))
        {
            Assert.False(SevenZipHeader.IsPlausible(bombArchive));
        }

        // LZMA coder [3, 1, 1] with 2-byte properties instead of the mandatory 5 bytes must be rejected.
        byte[] badLzmaPropsHeader =
        [
            0x01, 0x04,
            0x06, 0x00, 0x01, 0x09, 0x05, 0x00,
            0x07, 0x0B, 0x01, 0x00,
            0x01, 0x23, 0x03, 0x01, 0x01, 0x02, 0x5D, 0x00, // coder flags 0x23 (3 method bytes + properties), props length = 2 != 5
            0x0C, 0x05, 0x00,
            0x00,
            0x05, 0x01, 0x00,
            0x00,
        ];
        using var badPropsArchive = new MemoryStream(Wrap7zArchive(new byte[5], badLzmaPropsHeader));
        Assert.False(SevenZipHeader.IsPlausible(badPropsArchive));
    }

    [Fact]
    public void UntrustedDataValidatesLzmaSettingsStripsUtf8BomAndKeepsLimitedStreamSafeOnRepeatedReads()
    {
        using var empty = new MemoryStream();
        Assert.Throws<InvalidDataException>(() => UntrustedData.OpenLzma([0x5D, 0, 0], empty, 10, 10));
        Assert.Throws<InvalidDataException>(() => UntrustedData.OpenLzma([0x5D, 0, 0, 0x10, 0], empty, -1, 10));
        Assert.Throws<InvalidDataException>(() => UntrustedData.OpenLzma([0x5D, 0, 0, 0x10, 0], empty, 10, 0));

        // UTF-8 BOM at the start of key=value settings must not corrupt the first key name.
        var settings = UntrustedData.Settings("\uFEFFRunProgram=\"setup.exe\"\r\nTitle=\"Contoso\"");
        Assert.Equal("setup.exe", settings["RunProgram"]);

        var adobe = InstallerFacts.AdobePackage("\uFEFFDisplayName=Adobe Acrobat DC\r\nSetupFiles=AcroRdrDCx64Upd2600322210_MUI.msp", x64: true);
        Assert.NotNull(adobe?.VendorPackage);
        Assert.Equal("Adobe Acrobat Reader", adobe!.VendorPackage!.Name);

        // LimitedStream must continue throwing InvalidDataException (never ArgumentOutOfRangeException) on repeated reads or negative limits.
        using var negativeLimit = new LimitedStream(new MemoryStream([1, 2, 3]), -1);
        Assert.Throws<InvalidDataException>(() => negativeLimit.Read(new byte[4]));

        using var smallLimit = new LimitedStream(new MemoryStream([1, 2, 3, 4, 5]), 2);
        Assert.Throws<InvalidDataException>(() => smallLimit.Read(new byte[4]));
        Assert.Throws<InvalidDataException>(() => smallLimit.Read(new byte[4]));
    }

    [Fact]
    public void NsisScriptInnoSetupHeaderAndSelfExtractorSurviveCorruptPayloadsAndRootApplicationIni()
    {
        // NSIS header whose Block(4) language offset points past header.Length still decodes strings and registry values.
        var nsisBytes = InstallerWriter.Nsis(
            [new(0x80000002, @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Contoso", "DisplayName", "Contoso App")],
            InstallerWriter.Packing.Stored);
        // Header starts at offset 512 + 28 + 4 = 544; Block(4).Offset is at header + 4 + 4*8 = header + 36.
        BitConverter.TryWriteBytes(nsisBytes.AsSpan(544 + 36), 999_999);
        using (var nsisStream = new MemoryStream(nsisBytes))
        {
            var parsed = NsisScript.TryRead(nsisStream, 512);
            Assert.NotNull(parsed?.Entry);
            Assert.Equal("Contoso App", parsed!.Entry!.DisplayName);
        }

        // NSIS non-solid LZMA header claiming packed length < 5 (0x80000002) returns null cleanly.
        var shortLzmaNsis = InstallerWriter.Nsis(
            [new(0x80000002, @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Contoso", "DisplayName", "Contoso App")],
            InstallerWriter.Packing.Lzma);
        BitConverter.TryWriteBytes(shortLzmaNsis.AsSpan(512 + 28), 0x80000002u);
        shortLzmaNsis[512 + 32] = 0x5D;
        shortLzmaNsis[512 + 33] = 0;
        shortLzmaNsis[512 + 34] = 0;
        using (var badLzmaStream = new MemoryStream(shortLzmaNsis))
        {
            Assert.Null(NsisScript.TryRead(badLzmaStream, 512));
        }

        // Inno Setup stream with a trailing marker whose stored size is 2 bytes (< 5 LZMA property bytes) still recovers the valid earlier marker.
        var validInno = InstallerWriter.Inno("6.4.0.1", InstallerWriter.InnoTexts("Contoso Notes", "Contoso Notes 2.4", "ContosoNotes", "Contoso", "2.4", @"{pf}\Contoso"));
        byte[] fakeTailHead = [.. BitConverter.GetBytes(2u), 1];
        byte[] fakeTailMarker =
        [
            .. Encoding.ASCII.GetBytes("Inno Setup Setup Data (6.4.0.1)".PadRight(64, '\0')),
            .. BitConverter.GetBytes(InnoSetupHeader.Crc32(fakeTailHead)),
            .. fakeTailHead,
            0, 0,
        ];
        using (var innoWithFakeTail = new MemoryStream([.. validInno, .. fakeTailMarker]))
        {
            var entry = InnoSetupHeader.TryRead(innoWithFakeTail);
            Assert.NotNull(entry);
            Assert.Equal("Contoso Notes 2.4", entry!.DisplayName);
        }

        // 7-Zip SelfExtractor with UTF-8 BOM before RunProgram and application.ini at the archive root reads Mozilla app details,
        // and returns null rather than throwing when the packed archive bytes are corrupted.
        var sfx = InstallerWriter.SelfExtractor(
            "RunProgram=\"setup.exe\"",
            ("application.ini", "[App]\r\nVendor=Mozilla\r\nName=Firefox\r\nRemotingName=firefox-esr\r\nVersion=128.4.0\r\n"u8.ToArray()),
            ("setup.exe", new byte[32]));
        var withBom = new byte[256]
            .Concat(Encoding.UTF8.GetPreamble())
            .Concat(Encoding.UTF8.GetBytes("RunProgram=\"setup.exe\"\r\n"))
            .Concat(sfx[sfx.AsSpan().IndexOf(new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C })..])
            .ToArray();
        using (var sfxStream = new MemoryStream(withBom))
        {
            var app = SelfExtractor.TryRead(sfxStream, 256);
            Assert.Equal(new PackedApp("Firefox", "128.4.0", "Mozilla", "Mozilla Firefox ESR"), app);
        }

        // Truncating the packed stream while keeping the header plausible in memory causes entry reading to fail,
        // which SelfExtractor.TryRead must catch and turn into null rather than throwing.
        var corruptedSfx = (byte[])withBom.Clone();
        var sigAt = corruptedSfx.AsSpan().IndexOf(new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C });
        // Corrupt the stored file CRC inside the 7z header so SharpCompress throws on extraction.
        var crcPattern = BitConverter.GetBytes(InnoSetupHeader.Crc32("[App]\r\nVendor=Mozilla\r\nName=Firefox\r\nRemotingName=firefox-esr\r\nVersion=128.4.0\r\n"u8));
        var crcAt = corruptedSfx.AsSpan(sigAt + 32).LastIndexOf(crcPattern);
        if (crcAt >= 0)
        {
            corruptedSfx[sigAt + 32 + crcAt] ^= 0xFF;
            using var badSfxStream = new MemoryStream(corruptedSfx);
            Assert.Null(SelfExtractor.TryRead(badSfxStream, 256));
        }
    }

    [Fact]
    public void MsiReaderAndMsixIconsMatchCaseInsensitiveCabinetEntriesAndNormalisedManifestLogoPaths()
    {
        // Blank image has 0 opaque pixels, so NeedsBackground must be false rather than dividing/comparing 0 >= 0.
        var blankPng = IconWriter.Png(64, 64, (_, _) => IconWriter.Clear);
        var blankImage = IconImage.FromPng(blankPng);
        Assert.NotNull(blankImage);
        Assert.True(blankImage!.IsBlank);
        Assert.False(blankImage.NeedsBackground);

        // MSI whose Shortcut references Icon "APP.ICO" and File key "MainExe", while the Icon stream is "Icon.app.ico"
        // and the embedded cabinet stores "mainexe" in lower case, still finds both icons; exact case-sensitive matches
        // also stay distinct when MIME-encoded streams for both "Icon.a" (\u4824) and "Icon.A" (\u480A), or "dup" and "DUP"
        // in a cabinet, exist side by side.
        var orangeIcon = IconWriter.Ico(IconWriter.Png(32, IconWriter.Orange));
        var tealIcon = IconWriter.Ico(IconWriter.Png(64, IconWriter.Teal));
        var tealProgram = IconWriter.Program([[IconWriter.Png(64, IconWriter.Teal)]]);
        var msiWithMixedCase = IconWriter.Msi(
            icons: [("app.ico", orangeIcon)],
            shortcuts: [new IconWriter.Shortcut("Contoso Notes", Icon: "APP.ICO", File: "MainExe")],
            files: [("MainExe", tealProgram)]);
        using var msiStream = new MemoryStream();
        msiStream.Write(msiWithMixedCase);
        msiStream.Position = 0;
        using (var root = OpenMcdf.RootStorage.Open(msiStream, OpenMcdf.StorageModeFlags.LeaveOpen))
        {
            using (var lowerIcon = root.CreateStream("Icon.\u4824"))
            {
                lowerIcon.Write(orangeIcon);
            }

            using (var upperIcon = root.CreateStream("Icon.\u480A"))
            {
                upperIcon.Write(tealIcon);
            }

            using var cabStream = root.OpenStream("app.cab");
            var lowerCab = CabWriter.Write([("mainexe", tealProgram), ("dup", "lower"u8.ToArray()), ("DUP", "UPPER"u8.ToArray())], CabWriter.Method.MsZip);
            cabStream.SetLength(lowerCab.Length);
            cabStream.Position = 0;
            cabStream.Write(lowerCab);
        }

        msiStream.Position = 0;
        var reader = MsiReader.Open(msiStream);
        Assert.Equal(orangeIcon, reader.ReadIcon(msiStream, "a"));
        Assert.Equal(tealIcon, reader.ReadIcon(msiStream, "A"));
        Assert.Equal(orangeIcon, reader.ReadIcon(msiStream, "APP.ICO"));
        Assert.Equal("lower"u8.ToArray(), reader.ReadFile(msiStream, "dup", 1024, 1 << 20));
        Assert.Equal("UPPER"u8.ToArray(), reader.ReadFile(msiStream, "DUP", 1024, 1 << 20));
        Assert.Equal("lower"u8.ToArray(), reader.ReadFile(msiStream, "Dup", 1024, 1 << 20));
        var icon = InstallerIcon.FromMsi(msiStream, reader);
        Assert.NotNull(icon);
        var unpackedIcon = IconImage.FromPng(icon);
        Assert.NotNull(unpackedIcon);
        Assert.Equal(64, unpackedIcon!.Width);

        // MSIX manifest whose logo path has a leading backslash, "./" prefix, URL-escaped space, and an extensionless fallback logo.
        var msixBytes = InstallerWriter.Zip(
            ("AppxManifest.xml", """
                <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10" xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10">
                  <Identity Name="Contoso.Notes" Publisher="CN=Contoso" Version="2.4.1.0" ProcessorArchitecture="x64" />
                  <Properties><DisplayName>Contoso Notes</DisplayName><Logo>Assets\NoExtension</Logo></Properties>
                  <Applications><Application Id="App">
                    <uap:VisualElements DisplayName="Contoso Notes" BackgroundColor="#0078D4" Square150x150Logo="\Assets\Tile.png" Square44x44Logo="./Assets/Small%20Logo.png" />
                  </Application></Applications>
                </Package>
                """u8.ToArray()),
            ("Assets/NoExtension.txt", "not an image"u8.ToArray()),
            ("Assets/Small%20Logo.targetsize-64_altform-unplated.png", IconWriter.Png(64, IconWriter.Orange)));
        using var zip = new ZipArchive(new MemoryStream(msixBytes), ZipArchiveMode.Read);
        using var manifestStream = zip.GetEntry("AppxManifest.xml")!.Open();
        var msixIcon = InstallerIcon.FromPackage(zip, System.Xml.Linq.XDocument.Load(manifestStream));
        Assert.NotNull(msixIcon);
        Assert.NotNull(IconImage.FromPng(msixIcon));
    }

    [Fact]
    public void MsixBundlesKeepApplicationArchitectureAlongsideNeutralResourcePacksAndBlockOversizedManifests()
    {
        using var temp = TestPaths.Temp();
        var arm64Inner = InstallerWriter.Zip(
            ("AppxManifest.xml", """
                <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
                  <Identity Name="Contoso.ArmNotes" Publisher="CN=Contoso" Version="3.1.0.0" ProcessorArchitecture="arm64" />
                  <Properties><DisplayName>Contoso ARM Notes</DisplayName><PublisherDisplayName>Contoso</PublisherDisplayName></Properties>
                </Package>
                """u8.ToArray()));
        var bundleBytes = InstallerWriter.Zip(
            ("ArmNotes_arm64.msix", arm64Inner),
            ("AppxMetadata/AppxBundleManifest.xml", """
                <Bundle xmlns="http://schemas.microsoft.com/appx/2013/bundle">
                  <Identity Name="Contoso.ArmNotes" Publisher="CN=Contoso" Version="2026.5.0.0" />
                  <Packages>
                    <Package Type="application" Version="3.1.0.0" Architecture="arm64" FileName="ArmNotes_arm64.msix" />
                    <Package Type="resource" Version="3.1.0.0" Architecture="neutral" ResourceId="scale-200" FileName="ArmNotes_scale-200.msix" />
                  </Packages>
                </Bundle>
                """u8.ToArray()));

        var bundlePath = Path.Combine(temp, "ContosoArmNotes.msixbundle");
        File.WriteAllBytes(bundlePath, bundleBytes);
        var project = ProjectFactory.CreateFromInstaller(bundlePath);
        Assert.Equal("arm64", project.Files[0].Analysis!.Architecture);
        Assert.Equal("Contoso ARM Notes", project.Files[0].Analysis!.ProductName);
        Assert.Equal("arm64", project.App.Architecture);
        Assert.Equal("arm64", project.Detection.Requirements.Architecture);
        Assert.Equal("ARM Notes", project.App.Name);

        // Oversized (> 16 MB) compressed AppxManifest.xml is stopped safely without throwing out of Analyze.
        var oversizedXml = "<Package><!--" + new string('A', 17 * 1024 * 1024) + "--></Package>";
        var bombMsixPath = Path.Combine(temp, "Bomb.msix");
        File.WriteAllBytes(bombMsixPath, InstallerWriter.Zip(("AppxManifest.xml", Encoding.UTF8.GetBytes(oversizedXml))));
        var bombAnalysis = InstallerAnalyzer.Analyze(bombMsixPath);
        Assert.Equal(InstallerKind.Msix, bombAnalysis.Kind);
        Assert.NotEmpty(bombAnalysis.Notes);
    }

    [Fact]
    public void UntrustedDollarExpressionsInFilenamesProductNamesPackageIdentitiesWingetSwitchesAndHelpChoicesNeverExpandInGeneratedScripts()
    {
        // 1. EXE project with $(...) in filename, product/entry DisplayName, Winget switches, and packed help option choice.
        var exeAnalysis = new InstallerAnalysis
        {
            Kind = InstallerKind.Exe,
            Framework = InstallerFramework.Nsis,
            FileName = "Setup$(1+1)$secret.exe",
            FileSize = 2048,
            Architecture = "x64",
            ProductName = "Cash$App $(2+2)",
            ProductVersion = "1.0.0",
            CompanyName = "Contoso",
            Manufacturer = "Contoso",
            SilentInstallArgs = "/S",
            SilentUninstallArgs = "/S",
            Entry = new DeclaredEntry { DisplayName = "Cash$App $(2+2)", DisplayVersion = "1.0.0", Source = "the install script inside it" },
            SwitchCandidates = [new SwitchCandidate { Label = "NSIS", Install = "/S", Uninstall = "/S", Source = SwitchSource.Framework, Confidence = Confidence.High }],
        };

        WingetCatalog.Apply(exeAnalysis, new WingetFinding
        {
            Found = true,
            ExactFile = true,
            Id = "Contoso.CashApp",
            Version = "1.0.0",
            InstallerType = "exe",
            SwitchesListed = true,
            Silent = "/S /TOKEN=$(3+3) /KEY=$secret",
        });

        var helpOptions = InstallerOptions.FromHelp("""
            /silent             Install silently
            /norestart          Do not restart
            /CHANNEL=<name>     Select update channel (stable) or (beta)
            setup.exe /silent CHANNEL=$(4+4)
            """, "help.txt");
        var channelOption = Assert.Single(helpOptions, o => o.Name == "CHANNEL");
        var injectedChoice = Assert.Single(channelOption.Choices, c => c.Label == "$(4+4)");
        exeAnalysis.SilentInstallArgs = InstallerOptions.Apply(exeAnalysis.SilentInstallArgs, channelOption, injectedChoice.Value);

        var exeProject = ProjectFactory.CreateEmpty();
        var exeFile = ProjectFactory.AddInstaller(exeProject, @"C:\Installers\Setup$(1+1)$secret.exe", exeAnalysis, populateMetadata: true);
        Assert.Same(exeProject.Install.Main[0], InstallerSwitches.InstallStep(exeProject, exeFile));

        // Renaming via ProjectLinks preserves $-escaping on the uninstall-app step while keeping plain text on AppInfo.
        var oldAppName = exeProject.App.Name;
        exeProject.App.Name = "Vault$Pro $(5+5)";
        ProjectLinks.Follow(exeProject, nameof(AppInfo.Name), oldAppName, exeProject.App.Name);

        var exeScript = ScriptGenerator.Generate(exeProject);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(exeScript));
        Assert.DoesNotContain("-FilePath \"Setup$(1+1)", exeScript, StringComparison.Ordinal);

        // Verify PowerShell evaluates every emitted parameter literal strictly as literal text without executing $(...) or expanding $secret.
        var installInvocation = StepEmitter.GetInvocation(exeProject.Install.Main[0])!.Value;
        var uninstallInvocation = StepEmitter.GetInvocation(exeProject.Uninstall.Main[0])!.Value;
        using (var ps = PowerShell.Create(InitialSessionState.CreateDefault2()))
        {
            var evalFile = Assert.Single(ps.AddScript("$secret = 'LEAKED'\n" + installInvocation.Parameters.Single(p => p.Name == "FilePath").Value).Invoke<string>());
            Assert.Equal("Setup$(1+1)$secret.exe", evalFile);

            ps.Commands.Clear();
            var evalArgs = Assert.Single(ps.AddScript("$secret = 'LEAKED'\n" + installInvocation.Parameters.Single(p => p.Name == "ArgumentList").Value).Invoke<string>());
            Assert.Equal("/S /TOKEN=$(3+3) /KEY=$secret /CHANNEL=$(4+4)", evalArgs);

            ps.Commands.Clear();
            var evalUninstallName = Assert.Single(ps.AddScript("$secret = 'LEAKED'\n" + uninstallInvocation.Parameters.Single(p => p.Name == "Name").Value).Invoke<string>());
            Assert.Contains("$(", evalUninstallName, StringComparison.Ordinal);
            Assert.DoesNotContain("LEAKED", evalUninstallName, StringComparison.Ordinal);
        }

        // 2. MSIX project + InstallerUpdate with $ in filename and PackageIdentityName.
        var msixV1 = new InstallerAnalysis
        {
            Kind = InstallerKind.Msix,
            FileName = "Portal$v1.msix",
            FileSize = 1024,
            PackageIdentityName = "Contoso.Portal$Prod",
            PackagePublisher = "CN=Contoso",
            ProductName = "Contoso Portal",
            ProductVersion = "1.0.0.0",
            Architecture = "x64",
        };
        var msixProject = ProjectFactory.CreateEmpty();
        ProjectFactory.AddInstaller(msixProject, "Portal$v1.msix", msixV1, populateMetadata: true);

        var msixV2 = new InstallerAnalysis
        {
            Kind = InstallerKind.Msix,
            FileName = "Portal$(9+9)$v2.msix",
            FileSize = 1024,
            PackageIdentityName = "Contoso.Portal$Prod",
            PackagePublisher = "CN=Contoso",
            ProductName = "Contoso Portal",
            ProductVersion = "2.0.0.0",
            Architecture = "x64",
        };
        var updatedMsix = InstallerUpdate.Preview(msixProject, @"Sub\Portal$(9+9)$v2.msix", msixV2).Updated;
        var msixScript = ScriptGenerator.Generate(updatedMsix);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(msixScript));
        Assert.Contains("'Contoso.Portal$Prod'", msixScript, StringComparison.Ordinal);
        Assert.Contains("Portal`$(9+9)`$v2.msix", msixScript, StringComparison.Ordinal);
    }

    [Fact]
    public void UpdatingAnMspPatchUpdatesMsiDetectionRulesAndWarnsOnChangedOrUnversionedTargets()
    {
        const string targetA = "{11111111-2222-3333-4444-555555555555}";
        const string targetB = "{66666666-7777-8888-9999-AAAAAAAAAAAA}";

        static InstallerAnalysis Msp(string file, string version, params string[] targets) => new()
        {
            Kind = InstallerKind.Msp,
            Framework = InstallerFramework.WindowsInstaller,
            FileName = file,
            FileSize = 4096,
            ProductName = "Contoso Reader",
            Manufacturer = "Contoso",
            ProductVersion = version,
            ProductCode = targets[0],
            PatchTargets = [.. targets],
        };

        var project = ProjectFactory.CreateEmpty();
        ProjectFactory.AddInstaller(project, "ReaderPatch-2.4.1.msp", Msp("ReaderPatch-2.4.1.msp", "2.4.1", targetA), populateMetadata: true);
        var initialRule = Assert.Single(project.Detection.Rules);
        Assert.Equal(DetectionKind.Msi, initialRule.Kind);
        Assert.Equal(targetA, initialRule.ProductCode);
        Assert.Equal("2.4.1", initialRule.ProductVersion);

        // Same target product code with newer patch version updates ProductVersion cleanly.
        var sameTargetUpdate = InstallerUpdate.Preview(project, "ReaderPatch-2.4.2.msp", Msp("ReaderPatch-2.4.2.msp", "2.4.2", targetA));
        var updatedRule = Assert.Single(sameTargetUpdate.Updated.Detection.Rules);
        Assert.Equal(1, sameTargetUpdate.RulesChanged);
        Assert.Equal(targetA, updatedRule.ProductCode);
        Assert.Equal("2.4.2", updatedRule.ProductVersion);
        Assert.Empty(sameTargetUpdate.Warnings);

        // Single new target product code rolls over both ProductCode and ProductVersion.
        var newSingleTargetUpdate = InstallerUpdate.Preview(project, "ReaderPatch-2.5.0.msp", Msp("ReaderPatch-2.5.0.msp", "2.5.0", targetB));
        var rolledRule = Assert.Single(newSingleTargetUpdate.Updated.Detection.Rules);
        Assert.Equal(targetB, rolledRule.ProductCode);
        Assert.Equal("2.5.0", rolledRule.ProductVersion);

        // Multi-target patch that no longer includes the previous ProductCode warns instead of guessing.
        var multiTargetUpdate = InstallerUpdate.Preview(
            project,
            "ReaderPatch-Multi.msp",
            Msp("ReaderPatch-Multi.msp", "2.5.0", targetB, "{BBBBBBBB-CCCC-DDDD-EEEE-FFFFFFFFFFFF}"));
        Assert.Contains(multiTargetUpdate.Warnings, w => w.Contains("different MSI product codes", StringComparison.Ordinal));

        // Patch without readable target version keeps the version check intact and warns to review it.
        var unversionedUpdate = InstallerUpdate.Preview(project, "ReaderPatch-NoVer.msp", Msp("ReaderPatch-NoVer.msp", string.Empty, targetA));
        Assert.Equal("2.4.1", Assert.Single(unversionedUpdate.Updated.Detection.Rules).ProductVersion);
        Assert.Contains(unversionedUpdate.Warnings, w => w.Contains("version", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AccountRegisteredExeBundlesAdoptSwitchSuggestionsAndFollowUninstallUpdatesAndRemediations()
    {
        static InstallerAnalysis AccountBundle(string file, string version, string install = "/quiet /norestart", string uninstall = "/uninstall /quiet /norestart") => new()
        {
            Kind = InstallerKind.Exe,
            Framework = InstallerFramework.WixBurn,
            FileName = file,
            FileSize = 4096,
            Architecture = "x64",
            ProductName = $"Contoso Python {version} (64-bit)",
            ProductVersion = version,
            CompanyName = "Contoso",
            Manufacturer = "Contoso",
            SilentInstallArgs = install,
            SilentUninstallArgs = uninstall,
            Entry = new DeclaredEntry
            {
                Key = "{9B3415F5-AFCC-46EA-9954-A8000DF10F86}",
                DisplayName = $"Contoso Python {version} (64-bit)",
                DisplayVersion = version,
                RegistersForAccount = true,
                Source = "the bundle's own manifest",
            },
            SwitchCandidates =
            [
                new SwitchCandidate { Label = "Quiet", Install = install, Uninstall = uninstall, Source = SwitchSource.Framework, Confidence = Confidence.High },
                new SwitchCandidate { Label = "Passive", Install = "/passive /norestart", Uninstall = "/uninstall /passive /norestart", Source = SwitchSource.Framework, Confidence = Confidence.Medium },
            ],
        };

        var project = ProjectFactory.CreateEmpty();
        var installer = ProjectFactory.AddInstaller(project, "python-3.13.1.exe", AccountBundle("python-3.13.1.exe", "3.13.1"), populateMetadata: true);
        Assert.Equal("exe", Assert.Single(project.Uninstall.Main).Type);

        // Selecting or adopting a switch candidate updates the bundle's own exe uninstall step as well as the install step.
        var previous = installer.Analysis!.SwitchCandidates[0];
        var wingetCandidate = new SwitchCandidate
        {
            Label = "winget catalogue",
            Install = "/quiet InstallAllUsers=1",
            Uninstall = "/uninstall /quiet",
            Source = SwitchSource.Winget,
            Confidence = Confidence.High,
        };
        installer.Analysis.SwitchCandidates.Insert(0, wingetCandidate);
        Assert.True(InstallerSwitches.TryAdoptSuggestion(project, installer, previous));
        Assert.Equal("/quiet InstallAllUsers=1", project.Install.Main[0].Get("ArgumentList"));
        Assert.Equal("/uninstall /quiet", project.Uninstall.Main[0].Get("ArgumentList"));

        InstallerSwitches.Use(project, installer, installer.Analysis.SwitchCandidates.Last());
        Assert.Equal("/passive /norestart", project.Install.Main[0].Get("ArgumentList"));
        Assert.Equal("/uninstall /passive /norestart", project.Uninstall.Main[0].Get("ArgumentList"));

        // FindUntouched recognises the bundle's exe uninstall step, updates its FilePath on version update without double-counting,
        // and converts it to uninstall-app when switched to a removal remediation.
        var untouched = UninstallDefaults.FindUntouched(project, installer.Analysis);
        Assert.Same(project.Uninstall.Main[0], untouched);

        var updated = InstallerUpdate.Preview(project, "python-3.13.2.exe", AccountBundle("python-3.13.2.exe", "3.13.2"));
        Assert.Equal(2, updated.StepsChanged);
        Assert.Equal("python-3.13.2.exe", updated.Updated.Install.Main[0].Get("FilePath"));
        Assert.Equal("python-3.13.2.exe", updated.Updated.Uninstall.Main[0].Get("FilePath"));

        project.RemediationOnly = true;
        Assert.True(UninstallDefaults.Follow(project, untouched!, installer, installer.Analysis, keepSwitches: false));
        Assert.Equal("uninstall-app", project.Uninstall.Main[0].Type);

        // Empty paths never falsely match an unconfigured step.
        Assert.False(InstallerSwitches.IsSameFile(string.Empty, new PackageFile()));
    }

    [Fact]
    public void PublicMetadataHelpersHandleNullAndEmptyStringsAndDetectionSkipsRootOnlyMainFilePaths()
    {
        Assert.Equal(string.Empty, ProjectFactory.CleanVendor(null));
        Assert.Equal(string.Empty, ProjectFactory.CleanVendor("   "));
        Assert.Equal(string.Empty, ProjectFactory.CleanProductName(null, null, null));

        Assert.False(InstalledAppNames.IsPrerequisite(null));
        Assert.False(InstalledAppNames.IsDotNet(null));
        Assert.False(InstalledAppNames.StaysBesideOthers(null));
        Assert.Equal(string.Empty, InstalledAppNames.DetectionName(null, null));

        var project = ProjectFactory.CreateEmpty();
        project.App.Vendor = "Contoso";
        project.App.Name = "Agent";
        var analysis = new InstallerAnalysis
        {
            Kind = InstallerKind.Exe,
            FileName = "AgentSetup.exe",
            ProductName = "Contoso Agent",
            ProductVersion = "1.2.0",
            InstalledApp = new InstalledAppRecord
            {
                DisplayName = "Contoso Agent",
                DisplayVersion = "1.2.0",
                MainFile = @"C:\",
                InstallLocation = @"C:\Program Files\Contoso\Agent",
            },
        };
        ProjectFactory.AddInstaller(project, "AgentSetup.exe", analysis, populateMetadata: false);

        var fileFill = DetectionSuggestions.Create(project, DetectionKind.File);
        Assert.True(fileFill.IsFilled);
        Assert.Equal("%ProgramFiles%\\Contoso", fileFill.Rule.Path);
        Assert.Equal("Agent", fileFill.Rule.Item);
    }

    [Fact]
    public async Task InstallerHelpDrainsConsoleOutputWithinBoundedTimeout()
    {
        using var temp = TestPaths.Temp();
        var script = Path.Combine(temp, "help-test.cmd");
        File.WriteAllText(script, "@echo off\r\necho Usage: setup.exe /quiet /norestart /uninstall\r\n");

        var finding = await InstallerHelp.ReadAsync(script, "/?");
        Assert.Contains("/quiet", finding.Switches);
        Assert.Contains("/norestart", finding.Switches);
        Assert.Contains("/uninstall", finding.Switches);
        Assert.Equal(string.Empty, finding.Problem);
    }

    private static byte[] Wrap7zArchive(byte[] packedData, byte[] header)
    {
        Span<byte> startHeader = stackalloc byte[20];
        BinaryPrimitives.WriteInt64LittleEndian(startHeader, packedData.Length);
        BinaryPrimitives.WriteInt64LittleEndian(startHeader[8..], header.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(startHeader[16..], InnoSetupHeader.Crc32(header));

        Span<byte> sigHeader = stackalloc byte[32];
        new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0x00, 0x04 }.CopyTo(sigHeader);
        BinaryPrimitives.WriteUInt32LittleEndian(sigHeader[8..], InnoSetupHeader.Crc32(startHeader));
        startHeader.CopyTo(sigHeader[12..]);
        return [.. sigHeader, .. packedData, .. header];
    }

    private sealed class LzxBitStreamWriter(List<byte> output)
    {
        private int _word;
        private int _bits;

        public void Write(int value, int count)
        {
            for (var i = count - 1; i >= 0; i--)
            {
                _word = (_word << 1) | ((value >> i) & 1);
                if (++_bits == 16)
                {
                    FlushWord();
                }
            }
        }

        public void AlignToWord()
        {
            if (_bits == 0)
            {
                output.Add(0);
                output.Add(0);
                return;
            }

            _word <<= 16 - _bits;
            FlushWord();
        }

        public void FlushPad(int extraWords)
        {
            if (_bits > 0)
            {
                _word <<= 16 - _bits;
                FlushWord();
            }

            for (var i = 0; i < extraWords; i++)
            {
                output.Add(0);
                output.Add(0);
            }
        }

        private void FlushWord()
        {
            output.Add((byte)(_word & 0xFF));
            output.Add((byte)(_word >> 8));
            _word = 0;
            _bits = 0;
        }
    }
}
