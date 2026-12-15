using System.IO.Compression;
using System.Text;
using Packwright.Core.Analysis;
using Packwright.Core.Generation;
using Packwright.Core.Models;

namespace Packwright.Core.Tests;

public class AnalysisTests
{
    [Fact]
    public void MsiReaderReadsPropertiesAndSummary()
    {
        var msi = MsiReader.Open(TestPaths.Msi);

        Assert.Equal("{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}", msi.Get("ProductCode"));
        Assert.Equal("{1A2B3C4D-5E6F-4A8B-9C0D-1E2F3A4B5C6D}", msi.Get("UpgradeCode"));
        Assert.Equal("Contoso Agent 2.4.1 (x64)", msi.Get("ProductName"));
        Assert.Equal("2.4.1", msi.Get("ProductVersion"));
        Assert.Equal("Contoso Ltd.", msi.Get("Manufacturer"));
        Assert.Equal("https://contoso.example/agent", msi.Get("ARPURLINFOABOUT"));
        Assert.Equal("x64;1033", msi.Template);
        Assert.Contains("Property", msi.Tables);
    }

    [Fact]
    public void MsiAnalysisDescribesTheInstaller()
    {
        var a = InstallerAnalyzer.Analyze(TestPaths.Msi);

        Assert.Equal(InstallerKind.Msi, a.Kind);
        Assert.Equal("x64", a.Architecture);
        Assert.Equal("EN", a.Language);
        Assert.Equal("2.4.1", a.BestVersion);
        Assert.Equal("Contoso Ltd.", a.BestPublisher);
        Assert.Equal("{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}", a.ProductCode);
    }

    [Fact]
    public void SquirrelDefaultsToTheSignedInUserWithUserDetection()
    {
        var path = Path.Combine(TestPaths.NewTempDirectory(), "NotesSetup.exe");
        File.WriteAllText(path, "SquirrelSetup");
        var project = ProjectFactory.CreateFromInstaller(path);

        Assert.Equal(InstallerFramework.Squirrel, project.Files[0].Analysis!.Framework);
        Assert.Equal("user", project.Intune.InstallExperience);
        Assert.False(project.App.RequireAdmin);
        Assert.Contains("HKCU:", Generation.DetectionScriptGenerator.ForProject(project));
    }

    [Theory]
    [InlineData("arm64", "arm64")]
    [InlineData("x86", "x64")]
    public void NativeArm64InstallersTargetArm64ButX86StubsDoNotLimitThePayload(string stub, string target)
    {
        var project = ProjectFactory.CreateEmpty();
        var analysis = InstallerAnalyzer.Analyze(TestPaths.NsisExe);
        analysis.Architecture = stub;
        ProjectFactory.AddInstaller(project, TestPaths.NsisExe, analysis, populateMetadata: true);
        Assert.Equal(target, project.App.Architecture);
        Assert.Equal(target, project.Detection.Requirements.Architecture);
    }

    [Fact]
    public void NsisInstallerIsRecognised()
    {
        var a = InstallerAnalyzer.Analyze(TestPaths.NsisExe);

        Assert.Equal(InstallerKind.Exe, a.Kind);
        Assert.Equal(InstallerFramework.Nsis, a.Framework);
        Assert.Equal("/S", a.SilentInstallArgs);
        Assert.Equal("Fabrikam Notes", a.BestName);
        Assert.Equal("5.2.0", a.BestVersion);
        Assert.Equal("Fabrikam, Inc.", a.BestPublisher);
    }

    [Fact]
    public void PeInfoReadsVersionResources()
    {
        var pe = PeInfo.TryRead(TestPaths.NsisExe);

        Assert.NotNull(pe);
        Assert.Equal("Fabrikam Notes", pe!.Get("ProductName"));
        Assert.Equal(new Version(5, 2, 0, 0), pe.FileVersion);
        Assert.True(pe.OverlayOffset > 0);
        Assert.False(pe.IsDotNet);
    }

    [Fact]
    public void PeInfoRecognisesManagedAssemblies()
    {
        var pe = PeInfo.TryRead(typeof(PeInfo).Assembly.Location);
        Assert.NotNull(pe);
        Assert.True(pe!.IsDotNet);
    }

    [Fact]
    public void ProjectFromMsiHasStepsDetectionAndMetadata()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Jordan", "Contoso IT");

        Assert.Equal("Contoso", project.App.Vendor);
        Assert.Equal("Agent", project.App.Name);
        Assert.Equal("2.4.1", project.App.Version);
        Assert.Equal("x64", project.App.Architecture);
        Assert.Contains(project.Install.Main, s => s.Type == "msi" && s.Get("FilePath") == "ContosoAgent-2.4.1-x64.msi");
        Assert.Contains(project.Uninstall.Main, s => s.Type == "msi" && s.Get("Action") == "Uninstall");
        var rule = Assert.Single(project.Detection.Rules);
        Assert.Equal(DetectionKind.Msi, rule.Kind);
        Assert.Equal("{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}", rule.ProductCode);
    }

    [Fact]
    public void ProjectFromExeUsesSilentSwitchesAndUninstallEntryDetection()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);

        Assert.Equal("Fabrikam", project.App.Vendor);
        Assert.Equal("Notes", project.App.Name);
        var install = Assert.Single(project.Install.Main);
        Assert.Equal("exe", install.Type);
        Assert.Equal("/S", install.Get("ArgumentList"));
        var uninstall = Assert.Single(project.Uninstall.Main);
        Assert.Equal("uninstall-app", uninstall.Type);
        Assert.Equal("Fabrikam Notes", uninstall.Get("Name"));
        var rule = Assert.Single(project.Detection.Rules);
        Assert.Equal(DetectionKind.UninstallEntry, rule.Kind);
        Assert.Equal("Fabrikam Notes*", rule.DisplayName);
    }

    [Theory]
    [InlineData("Contoso Ltd.", "Contoso")]
    [InlineData("Fabrikam, Inc.", "Fabrikam")]
    [InlineData("Northwind Traders GmbH", "Northwind Traders")]
    public void VendorNamesAreCleaned(string input, string expected) => Assert.Equal(expected, ProjectFactory.CleanVendor(input));

    [Theory]
    [InlineData("Contoso Agent 2.4.1 (x64)", "Contoso", "2.4.1", "Agent")]
    [InlineData("Contoso Agent 2.4.1 (x64)", "", "2.4.1", "Contoso Agent")]
    [InlineData("Fabrikam Notes Setup", "Fabrikam", "5.2.0", "Notes")]
    [InlineData("Northwind Viewer v3.1", "", "3.1", "Northwind Viewer")]
    [InlineData("Citrix Workspace Full Installer (x64)", "Citrix Systems", "26.10.0", "Citrix Workspace")]
    [InlineData("MyApp_x64", "", "", "MyApp")]
    [InlineData("x64dbg", "", "", "x64dbg")]
    public void ProductNamesAreCleaned(string name, string vendor, string version, string expected) =>
        Assert.Equal(expected, ProjectFactory.CleanProductName(name, vendor, version));

    [Theory]
    [InlineData("CitrixWorkspaceFullInstaller_x64.exe", "", "Citrix Workspace")]
    [InlineData("ContosoWorkspace-4.2.0-setup.exe", "", "Contoso Workspace")]
    [InlineData("NotesSetup.exe", "", "Notes")]
    [InlineData("7-Zip-24.08-x64.exe", "", "7-Zip")]
    [InlineData("setup.exe", "", "setup")]
    [InlineData("teamsbootstrapper.exe", "Microsoft Teams", "Microsoft Teams")]
    public void MissingMetadataFallsBackToKnownAppOrCleanedFilename(string fileName, string knownApp, string expected)
    {
        var analysis = new InstallerAnalysis { FileName = fileName, KnownApp = knownApp };
        Assert.Equal(expected, analysis.BestName);
    }

    [Fact]
    public void PeInfoReadsVersionInfoAndManifestFromAResourceSectionLargerThan64Mb()
    {
        const uint rsrcSize = 256u * 1024 * 1024;
        const uint versionRelOffset = 200u * 1024 * 1024;
        const uint manifestRelOffset = 201u * 1024 * 1024;

        var versionBytes = BuildVersionInfo(
            new Version(26, 10, 0, 31),
            new Version(26, 10, 0, 31),
            [
                ("040904b0", [
                    ("CompanyName", "Citrix Systems, Inc."),
                    ("ProductName", "Citrix Workspace"),
                    ("ProductVersion", "26.10.0.31"),
                    ("FileVersion", "26.10.0.31"),
                ]),
            ]);
        var manifestBytes = Encoding.UTF8.GetBytes("<assembly xmlns=\"urn:schemas-microsoft-com:asm.v1\"><description>Citrix Workspace</description></assembly>");

        using var stream = BuildSparsePeWithResources(
            rsrcSize,
            [(0x0409, versionRelOffset, versionBytes)],
            [(0x0409, manifestRelOffset, manifestBytes)]);

        var info = PeInfo.Read(stream);

        Assert.NotNull(info);
        Assert.Equal("Citrix Workspace", info!.Get("ProductName"));
        Assert.Equal("Citrix Systems, Inc.", info.Get("CompanyName"));
        Assert.Equal("26.10.0.31", info.Get("ProductVersion"));
        Assert.Equal(new Version(26, 10, 0, 31), info.FileVersion);
        Assert.Equal(new Version(26, 10, 0, 31), info.ProductVersion);
        Assert.Contains("Citrix Workspace", info.Manifest);
        Assert.True(stream.BytesRead < 64 * 1024, $"Expected streaming resource read, but read {stream.BytesRead} bytes.");
    }

    [Fact]
    public void PeInfoPrefersEnglishVersionInfoAndFillsBlankFieldsFromOtherLanguages()
    {
        var german = BuildVersionInfo(
            new Version(26, 10, 0, 31),
            new Version(26, 10, 0, 31),
            [
                ("040704b0", [
                    ("ProductName", "Citrix Workspace (DE)"),
                    ("CompanyName", "Citrix Systems, Inc."),
                ]),
            ]);
        var english = BuildVersionInfo(
            new Version(26, 10, 0, 31),
            new Version(26, 10, 0, 31),
            [
                ("040904b0", [
                    ("ProductName", "Citrix Workspace"),
                    ("CompanyName", ""),
                    ("ProductVersion", "26.10.0.31"),
                ]),
            ]);

        using var stream = BuildSparsePeWithResources(
            0x4000,
            [(0x0407, 0x400, german), (0x0409, 0x1000, english)],
            []);

        var info = PeInfo.Read(stream);

        Assert.NotNull(info);
        Assert.Equal("Citrix Workspace", info!.Get("ProductName"));
        Assert.Equal("Citrix Systems, Inc.", info.Get("CompanyName"));
        Assert.Equal("26.10.0.31", info.Get("ProductVersion"));
    }

    [Fact]
    public void PeInfoSurvivesCyclicAndOversizedResources()
    {
        var dir = new byte[0x200];
        // Root directory: 0 named, 1 ID entry (RT_VERSION = 16 -> cyclic subdirectory offset 0).
        BitConverter.TryWriteBytes(dir.AsSpan(14), (ushort)1);
        BitConverter.TryWriteBytes(dir.AsSpan(16), 16u);
        BitConverter.TryWriteBytes(dir.AsSpan(20), 0x80000000u);

        using var stream = BuildPeStream(0x2000, 0x2000, [(0x400, dir)]);
        var info = PeInfo.Read(stream);

        Assert.NotNull(info);
        Assert.Empty(info!.VersionStrings);
    }

    [Fact]
    public void CitrixExePopulatesPublisherVersionDetectionAndIntuneName()
    {
        var dir = TestPaths.NewTempDirectory();
        try
        {
            var exe = Path.Combine(dir, "CitrixWorkspaceFullInstaller_x64.exe");
            var versionBytes = BuildVersionInfo(
                new Version(26, 10, 0, 31),
                new Version(26, 10, 0, 31),
                [
                    ("040904b0", [
                        ("CompanyName", "Citrix Systems, Inc."),
                        ("ProductName", "Citrix Workspace"),
                        ("ProductVersion", "26.10.0.31"),
                        ("FileVersion", "26.10.0.31"),
                    ]),
                ]);
            using var peStream = BuildSparsePeWithResources(0x4000, [(0x0409, 0x400, versionBytes)], []);
            var peBytes = new byte[peStream.Length];
            peStream.Position = 0;
            peStream.ReadExactly(peBytes);
            var marker = Encoding.ASCII.GetBytes("TrolleyExpress");
            File.WriteAllBytes(exe, [.. peBytes, .. marker]);

            var project = ProjectFactory.CreateFromInstaller(exe);

            Assert.Equal(InstallerFramework.CitrixSetup, project.Files[0].Analysis!.Framework);
            Assert.Equal("Citrix Workspace", project.Files[0].Analysis!.KnownApp);
            Assert.Equal("Citrix Systems", project.App.Vendor);
            Assert.Equal("Citrix Workspace", project.App.Name);
            Assert.Equal("26.10.0.31", project.App.Version);
            Assert.Equal("Citrix Workspace", IntuneArtifacts.DisplayName(project));
            Assert.Equal("Citrix Systems", IntuneArtifacts.Publisher(project));
            var rule = Assert.Single(project.Detection.Rules);
            Assert.Equal(DetectionKind.UninstallEntry, rule.Kind);
            Assert.Equal("Citrix Workspace*", rule.DisplayName);
            Assert.Equal("26.10.0.31", rule.MinimumVersion);
            Assert.Equal("Citrix Workspace", Assert.Single(project.Uninstall.Main).Get("Name"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ZeroFixedProductVersionFallsBackToFileVersion()
    {
        var dir = TestPaths.NewTempDirectory();
        try
        {
            var exe = Path.Combine(dir, "SampleSetup.exe");
            var versionBytes = BuildVersionInfo(new Version(26, 10, 0, 31), new Version(0, 0, 0, 0), []);
            using var peStream = BuildSparsePeWithResources(0x4000, [(0x0409, 0x400, versionBytes)], []);
            var peBytes = new byte[peStream.Length];
            peStream.Position = 0;
            peStream.ReadExactly(peBytes);
            File.WriteAllBytes(exe, peBytes);

            var analysis = InstallerAnalyzer.Analyze(exe);

            Assert.Equal(string.Empty, analysis.ProductVersion);
            Assert.Equal("26.10.0.31", analysis.FileVersion);
            Assert.Equal("26.10.0.31", analysis.BestVersion);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MsixBundleWithBackslashInnerPathReadsDisplayName()
    {
        var dir = TestPaths.NewTempDirectory();
        var bundle = Path.Combine(dir, "Contoso.msixbundle");

        byte[] innerMsix;
        using (var innerStream = new MemoryStream())
        {
            using (var innerZip = new ZipArchive(innerStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                var manifest = innerZip.CreateEntry("AppxManifest.xml");
                using var writer = new StreamWriter(manifest.Open(), Encoding.UTF8);
                writer.Write("""
                    <?xml version="1.0" encoding="utf-8"?>
                    <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
                      <Identity Name="Contoso.Workspace" Publisher="CN=Contoso" Version="3.1.0.0" ProcessorArchitecture="x64" />
                      <Properties>
                        <DisplayName>Contoso Workspace</DisplayName>
                        <PublisherDisplayName>Contoso Ltd</PublisherDisplayName>
                      </Properties>
                    </Package>
                    """);
            }

            innerMsix = innerStream.ToArray();
        }

        using (var fs = File.Create(bundle))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var bundleManifest = zip.CreateEntry("AppxMetadata/AppxBundleManifest.xml");
            using (var writer = new StreamWriter(bundleManifest.Open(), Encoding.UTF8))
            {
                writer.Write("""
                    <?xml version="1.0" encoding="utf-8"?>
                    <Bundle xmlns="http://schemas.microsoft.com/appx/2013/bundle">
                      <Identity Name="Contoso.Workspace" Publisher="CN=Contoso" Version="3.1.0.0" />
                      <Packages>
                        <Package Type="application" Architecture="x64" FileName="Packages\Contoso_x64.msix" />
                      </Packages>
                    </Bundle>
                    """);
            }

            var innerEntry = zip.CreateEntry("Packages/Contoso_x64.msix");
            using var s = innerEntry.Open();
            s.Write(innerMsix);
        }

        var analysis = InstallerAnalyzer.Analyze(bundle);
        Assert.Equal(InstallerKind.Msix, analysis.Kind);
        Assert.Equal("Contoso Workspace", analysis.ProductName);
        Assert.Equal("Contoso Ltd", analysis.Manufacturer);
        Assert.Equal("3.1.0.0", analysis.ProductVersion);
    }

    // ------------------------------------------------------------------ PE test helpers

    private static SparseStream BuildSparsePeWithResources(
        uint rsrcRawSize,
        IReadOnlyList<(uint LangId, uint RelativeOffset, byte[] Payload)> versions,
        IReadOnlyList<(uint LangId, uint RelativeOffset, byte[] Payload)> manifests)
    {
        const uint rsrcRva = 0x2000;
        const long rsrcFileOffset = 0x400;

        var types = new List<(uint TypeId, IReadOnlyList<(uint LangId, uint RelativeOffset, byte[] Payload)> Leaves)>();
        if (versions.Count > 0)
        {
            types.Add((16u, versions));
        }

        if (manifests.Count > 0)
        {
            types.Add((24u, manifests));
        }

        using var dir = new MemoryStream();
        void WriteU16(ushort v) => dir.Write(BitConverter.GetBytes(v));
        void WriteU32(uint v) => dir.Write(BitConverter.GetBytes(v));
        void WriteDirHeader(ushort idCount)
        {
            WriteU32(0); // Characteristics
            WriteU32(0); // TimeDateStamp
            WriteU16(0); // MajorVersion
            WriteU16(0); // MinorVersion
            WriteU16(0); // NumberOfNamedEntries
            WriteU16(idCount);
        }

        // Lay out root directory, name directories, language directories, and IMAGE_RESOURCE_DATA_ENTRY structs.
        var rootSize = 16 + (types.Count * 8);
        var nameDirOffsets = new int[types.Count];
        var langDirOffsets = new int[types.Count];
        var dataEntryOffsets = new List<int>[types.Count];
        var cursor = rootSize;
        for (var t = 0; t < types.Count; t++)
        {
            nameDirOffsets[t] = cursor;
            cursor += 16 + 8; // 1 name/ID entry (ID = 1)
            langDirOffsets[t] = cursor;
            cursor += 16 + (types[t].Leaves.Count * 8);
            dataEntryOffsets[t] = [];
            for (var l = 0; l < types[t].Leaves.Count; l++)
            {
                dataEntryOffsets[t].Add(cursor);
                cursor += 16;
            }
        }

        WriteDirHeader((ushort)types.Count);
        for (var t = 0; t < types.Count; t++)
        {
            WriteU32(types[t].TypeId);
            WriteU32(0x80000000u | (uint)nameDirOffsets[t]);
        }

        for (var t = 0; t < types.Count; t++)
        {
            WriteDirHeader(1);
            WriteU32(1u);
            WriteU32(0x80000000u | (uint)langDirOffsets[t]);

            WriteDirHeader((ushort)types[t].Leaves.Count);
            for (var l = 0; l < types[t].Leaves.Count; l++)
            {
                WriteU32(types[t].Leaves[l].LangId);
                WriteU32((uint)dataEntryOffsets[t][l]);
            }

            for (var l = 0; l < types[t].Leaves.Count; l++)
            {
                var leaf = types[t].Leaves[l];
                WriteU32(rsrcRva + leaf.RelativeOffset);
                WriteU32((uint)leaf.Payload.Length);
                WriteU32(0u);
                WriteU32(0u);
            }
        }

        var chunks = new List<(long Offset, byte[] Data)> { (rsrcFileOffset, dir.ToArray()) };
        foreach (var (_, leaves) in types)
        {
            foreach (var (_, relOffset, payload) in leaves)
            {
                chunks.Add((rsrcFileOffset + relOffset, payload));
            }
        }

        return BuildPeStream(rsrcRva, rsrcRawSize, chunks);
    }

    private static SparseStream BuildPeStream(uint rsrcRva, uint rsrcRawSize, IReadOnlyList<(long Offset, byte[] Data)> rsrcChunks)
    {
        const uint rsrcFileOffset = 0x400;
        var header = new byte[0x400];
        header[0] = (byte)'M';
        header[1] = (byte)'Z';
        BitConverter.TryWriteBytes(header.AsSpan(0x3C), 0x80);
        header[0x80] = (byte)'P';
        header[0x81] = (byte)'E';
        // COFF header: Machine = x64 (0x8664), NumberOfSections = 1, SizeOfOptionalHeader = 0xF0
        BitConverter.TryWriteBytes(header.AsSpan(0x84), (ushort)0x8664);
        BitConverter.TryWriteBytes(header.AsSpan(0x86), (ushort)1);
        BitConverter.TryWriteBytes(header.AsSpan(0x94), (ushort)0xF0);
        // Optional header PE32+ (0x20B) at 0x98, NumberOfRvaAndSizes = 16 at 0x98 + 0x6C
        BitConverter.TryWriteBytes(header.AsSpan(0x98), (ushort)0x020B);
        BitConverter.TryWriteBytes(header.AsSpan(0x98 + 0x6C), 16u);
        // DataDirectory[2] = ResourceTableDirectory at 0x98 + 0x70 + (2 * 8) = 0x118
        BitConverter.TryWriteBytes(header.AsSpan(0x118), rsrcRva);
        BitConverter.TryWriteBytes(header.AsSpan(0x11C), rsrcRawSize);
        // Section header at 0x98 + 0xF0 = 0x188: ".rsrc"
        Encoding.ASCII.GetBytes(".rsrc").CopyTo(header.AsSpan(0x188));
        BitConverter.TryWriteBytes(header.AsSpan(0x188 + 8), rsrcRawSize);    // VirtualSize
        BitConverter.TryWriteBytes(header.AsSpan(0x188 + 12), rsrcRva);       // VirtualAddress
        BitConverter.TryWriteBytes(header.AsSpan(0x188 + 16), rsrcRawSize);   // SizeOfRawData
        BitConverter.TryWriteBytes(header.AsSpan(0x188 + 20), rsrcFileOffset); // PointerToRawData

        var totalLength = rsrcFileOffset + (long)rsrcRawSize;
        var allChunks = new List<(long Offset, byte[] Data)> { (0, header) };
        allChunks.AddRange(rsrcChunks);
        return new SparseStream(totalLength, allChunks);
    }

    private static byte[] BuildVersionInfo(Version fileVersion, Version productVersion, IReadOnlyList<(string TableKey, IReadOnlyList<(string Key, string Value)> Strings)> tables)
    {
        static byte[] Block(string key, ushort type, byte[] value, ushort valueLengthField, IReadOnlyList<byte[]> children)
        {
            static void Pad4(MemoryStream ms)
            {
                while ((ms.Length & 3) != 0)
                {
                    ms.WriteByte(0);
                }
            }

            using var ms = new MemoryStream();
            ms.Write(new byte[6]); // placeholder for wLength, wValueLength, wType
            ms.Write(Encoding.Unicode.GetBytes(key + "\0"));
            Pad4(ms);
            if (value.Length > 0)
            {
                ms.Write(value);
                Pad4(ms);
            }

            foreach (var child in children)
            {
                Pad4(ms);
                ms.Write(child);
            }

            var bytes = ms.ToArray();
            BitConverter.TryWriteBytes(bytes.AsSpan(0), (ushort)bytes.Length);
            BitConverter.TryWriteBytes(bytes.AsSpan(2), valueLengthField);
            BitConverter.TryWriteBytes(bytes.AsSpan(4), type);
            return bytes;
        }

        var fixedInfo = new byte[52];
        BitConverter.TryWriteBytes(fixedInfo.AsSpan(0), 0xFEEF04BDu);
        BitConverter.TryWriteBytes(fixedInfo.AsSpan(8), (uint)((fileVersion.Major << 16) | (fileVersion.Minor & 0xFFFF)));
        BitConverter.TryWriteBytes(fixedInfo.AsSpan(12), (uint)((fileVersion.Build << 16) | (fileVersion.Revision & 0xFFFF)));
        BitConverter.TryWriteBytes(fixedInfo.AsSpan(16), (uint)((productVersion.Major << 16) | (productVersion.Minor & 0xFFFF)));
        BitConverter.TryWriteBytes(fixedInfo.AsSpan(20), (uint)((productVersion.Build << 16) | (productVersion.Revision & 0xFFFF)));

        var children = new List<byte[]>();
        if (tables.Count > 0)
        {
            var tableBlocks = tables.Select(t =>
            {
                var strBlocks = t.Strings.Select(s =>
                {
                    var text = s.Value + "\0";
                    return Block(s.Key, 1, Encoding.Unicode.GetBytes(text), (ushort)text.Length, []);
                }).ToList();
                return Block(t.TableKey, 1, [], 0, strBlocks);
            }).ToList();
            children.Add(Block("StringFileInfo", 1, [], 0, tableBlocks));
        }

        return Block("VS_VERSION_INFO", 0, fixedInfo, 52, children);
    }

    private sealed class SparseStream(long length, IReadOnlyList<(long Offset, byte[] Data)> chunks) : Stream
    {
        private long _position;

        public long BytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => _position = value; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= length || count <= 0)
            {
                return 0;
            }

            var toRead = (int)Math.Min(count, length - _position);
            Array.Clear(buffer, offset, toRead);
            var end = _position + toRead;
            foreach (var (chunkOffset, data) in chunks)
            {
                var overlapStart = Math.Max(_position, chunkOffset);
                var overlapEnd = Math.Min(end, chunkOffset + data.Length);
                if (overlapStart < overlapEnd)
                {
                    var len = (int)(overlapEnd - overlapStart);
                    Buffer.BlockCopy(data, (int)(overlapStart - chunkOffset), buffer, offset + (int)(overlapStart - _position), len);
                }
            }

            _position += toRead;
            BytesRead += toRead;
            return toRead;
        }

        public override long Seek(long offset, SeekOrigin origin) => _position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
