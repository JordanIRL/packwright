using System.IO.Compression;
using System.Text;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public class AnalysisImportImprovementTests
{
    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"packwright-imp-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void SafeDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void TruncatedLzxStreamsAndOverfullLongCodeHuffmanTablesThrowCompressedDataException()
    {
        var payload = new byte[40_000];
        new Random(17).NextBytes(payload);
        var validCab = CabWriter.Write([("payload.bin", payload)], CabWriter.Method.LzxUncompressed);

        // Truncate the single folder to 1 short CFDATA block so uncompressed payload bytes run out mid-frame.
        var truncatedPayloadCab = (byte[])validCab.Clone();
        var dataStart = BitConverter.ToInt32(truncatedPayloadCab, 36);
        BitConverter.TryWriteBytes(truncatedPayloadCab.AsSpan(36 + 4), (ushort)1); // 1 block instead of 2
        BitConverter.TryWriteBytes(truncatedPayloadCab.AsSpan(dataStart + 4), (ushort)32); // only 32 compressed bytes
        using var payloadStream = new MemoryStream(truncatedPayloadCab);
        var cab1 = Cabinet.TryOpen(payloadStream, 0)!;
        Assert.Throws<CompressedDataException>(() =>
            cab1.Extract(_ => true, _ => new MemoryStream(), (_, _) => { }));

        // Truncate inside the 12-byte R0/R1/R2 uncompressed block header.
        var truncatedHeaderCab = (byte[])validCab.Clone();
        BitConverter.TryWriteBytes(truncatedHeaderCab.AsSpan(36 + 4), (ushort)1);
        BitConverter.TryWriteBytes(truncatedHeaderCab.AsSpan(dataStart + 4), (ushort)10); // 6-byte bit header + 4 bytes (< 12 bytes of R0..R2)
        using var headerStream = new MemoryStream(truncatedHeaderCab);
        var cab2 = Cabinet.TryOpen(headerStream, 0)!;
        Assert.Throws<CompressedDataException>(() =>
            cab2.Extract(_ => true, _ => new MemoryStream(), (_, _) => { }));

        // Overfull Huffman tree at code lengths > 11 (violating Kraft's inequality beyond the 11-bit lookup table).
        var tree = new LzxTree(32);
        tree.Lengths[0] = 1; // uses half the code space (0b0)
        for (var s = 1; s <= 17; s++)
        {
            // At length 2..12: 2^(12-1) = 2048 codes available in the 0b1... subtree; 17 symbols of length 5 (> 16 available!).
            tree.Lengths[s] = 5;
        }

        Assert.Throws<CompressedDataException>(() => tree.Build());

        var longTree = new LzxTree(40);
        longTree.Lengths[0] = 1; // leaves 2048 codes at length 12, i.e. 16 codes if 7 symbols at length 2..11 take almost all
        longTree.Lengths[1] = 2;
        longTree.Lengths[2] = 3;
        longTree.Lengths[3] = 4;
        longTree.Lengths[4] = 5;
        longTree.Lengths[5] = 6;
        longTree.Lengths[6] = 7;
        longTree.Lengths[7] = 8;
        longTree.Lengths[8] = 9;
        longTree.Lengths[9] = 10;
        longTree.Lengths[10] = 11;
        // Only 2 codes remain at length 12; assigning 3 symbols at length 12 is overfull.
        longTree.Lengths[11] = 12;
        longTree.Lengths[12] = 12;
        longTree.Lengths[13] = 12;
        Assert.Throws<CompressedDataException>(() => longTree.Build());

        // Truncated LZX bitstream must throw when Remove consumes synthetic EOF padding bits.
        var bits = new LzxBits(() => -1);
        Assert.Throws<CompressedDataException>(() => bits.Read(1));
    }

    [Fact]
    public void EmbeddedCabinetCannotReadHeadersOrBlocksPastItsDeclaredSizeIntoTrailingExeBytes()
    {
        var cabBytes = CabWriter.Write([("inner.txt", "hello world"u8.ToArray())], CabWriter.Method.None);
        var trailing = Enumerable.Repeat((byte)'Z', 4096).ToArray();

        // Corrupt the CFDATA packed byte count so it reaches past cab.Offset + cab.Size into trailing EXE data.
        var badBlockExe = new byte[128].Concat(cabBytes).Concat(trailing).ToArray();
        var cabOffset = 128;
        var dataStart = BitConverter.ToInt32(cabBytes, 36);
        BitConverter.TryWriteBytes(badBlockExe.AsSpan(cabOffset + dataStart + 4), (ushort)500);
        using (var s = new MemoryStream(badBlockExe))
        {
            var cab = Cabinet.TryOpen(s, cabOffset)!;
            Assert.NotNull(cab);
            Assert.Throws<CompressedDataException>(() =>
                cab.Extract(_ => true, _ => new MemoryStream(), (_, _) => { }));
        }

        // Corrupt filesAt so the file entry string runs past cab.Offset + cab.Size into trailing non-null bytes.
        var badFilesExe = new byte[128].Concat(cabBytes).Concat(trailing).ToArray();
        BitConverter.TryWriteBytes(badFilesExe.AsSpan(cabOffset + 16), (uint)(cabBytes.Length - 16));
        using (var s = new MemoryStream(badFilesExe))
        {
            Assert.Null(Cabinet.TryOpen(s, cabOffset));
        }
    }

    [Fact]
    public void BinaryStringsSurvivesOverflowingPePointerAndTrailingUserStringPaddingWithoutLosingLiteralRuns()
    {
        // Overflowing e_lfanew pointer (near int.MaxValue) must not wrap to negative or throw.
        var overflowPe = new byte[128];
        overflowPe[0] = (byte)'M';
        overflowPe[1] = (byte)'Z';
        BitConverter.TryWriteBytes(overflowPe.AsSpan(0x3C), int.MaxValue - 4);
        var emptyResult = BinaryStrings.Read(overflowPe);
        Assert.False(emptyResult.IsDotNet);

        // Real .NET assembly with 0xFF padding at the end of its #US heap still preserves LiteralRuns.
        var dllBytes = File.ReadAllBytes(Path.Combine(TestPaths.Fixtures, "Options", "ContosoSetupHelper.dll"));
        var usName = Encoding.ASCII.GetBytes("#US\0");
        var bsjb = BitConverter.GetBytes(0x424A5342u);
        var rootIdx = dllBytes.AsSpan().IndexOf(bsjb);
        Assert.True(rootIdx > 0);
        var usHeaderIdx = dllBytes.AsSpan(rootIdx).IndexOf(usName);
        Assert.True(usHeaderIdx > 8);
        var usOffset = BitConverter.ToInt32(dllBytes, rootIdx + usHeaderIdx - 8);
        var usSize = BitConverter.ToInt32(dllBytes, rootIdx + usHeaderIdx - 4);
        dllBytes[rootIdx + usOffset + usSize - 1] = 0xFF;

        var parsed = BinaryStrings.Read(dllBytes);
        Assert.True(parsed.IsDotNet);
        Assert.Contains("installchatplugin", parsed.Literals);
        Assert.Contains(parsed.LiteralRuns, run => run.Count >= 2 && run[0] == "INSTALLCHATPLUGIN" && run[1] == "Y");
    }

    [Fact]
    public void MsiSummaryInformationReadsWideStringsAndSkipsTruncatedTrailingFiletimeSafely()
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write((ushort)0xFFFE); // byte order
        w.Write((ushort)0);
        w.Write(0u); // OS version
        w.Write(new byte[16]); // CLSID
        w.Write(1u); // cSections
        w.Write(new byte[16]); // FMTID
        w.Write(48u); // sectionOffset = 48

        // Section at offset 48: cbSection (placeholder), cProperties = 3
        // Header = 8 bytes + 3 * 8 bytes = 32 bytes -> property values start at relative offset 32.
        // Prop 0 (PID 3, Subject, VT_LPWSTR = 31) at rel 32: 4 (type) + 4 (char count = 8) + 16 ("Contoso\0" UTF-16LE) = 24 bytes -> rel 56
        // Prop 1 (PID 4, Author, VT_LPSTR = 30) at rel 56: 4 (type) + 4 (len = 5) + 8 ("Acme\0\0\0\0") = 16 bytes -> rel 72
        // Prop 2 (PID 12, CreateTime, VT_FILETIME = 64) at rel 72: truncated to ONLY 8 bytes (missing upper 4 bytes of FILETIME!)
        w.Write(80u); // cbSection
        w.Write(3u);  // cProperties
        w.Write(3u); w.Write(32u);
        w.Write(4u); w.Write(56u);
        w.Write(12u); w.Write(72u);

        // Rel 32: VT_LPWSTR "Contoso\0"
        w.Write(31u);
        w.Write(8u);
        w.Write(Encoding.Unicode.GetBytes("Contoso\0"));

        // Rel 56: VT_LPSTR "Acme\0" padded to 8
        w.Write(30u);
        w.Write(5u);
        w.Write("Acme\0\0\0\0"u8);

        // Rel 72: truncated VT_FILETIME (8 bytes total instead of 12)
        w.Write(64u);
        w.Write(12345u);
        w.Flush();

        var summary = new Dictionary<int, object>();
        MsiReader.ParseSummaryInformation(ms.ToArray(), summary);

        Assert.Equal("Contoso", summary[3]);
        Assert.Equal("Acme", summary[4]);
        Assert.False(summary.ContainsKey(12));
    }

    [Fact]
    public void PeInfoDecodesUtf16ApplicationManifestsAndBoundsUnterminatedVersionKeys()
    {
        var dir = CreateTempDir("pe-utf16");
        try
        {
            var utf16Manifest = Encoding.Unicode.GetPreamble()
                .Concat(Encoding.Unicode.GetBytes("<assembly><assemblyIdentity name=\"JR.Inno.Setup\" /></assembly>"))
                .ToArray();

            // Craft a VS_VERSIONINFO with a truncated child String block (key missing NUL within wLength) followed by a valid ProductName String block.
            var validStr = BuildStringBlock("ProductName", "Contoso UTF16 Installer");
            var truncatedKeyBytes = new byte[16];
            BitConverter.TryWriteBytes(truncatedKeyBytes.AsSpan(0), (ushort)16); // wLength = 16
            BitConverter.TryWriteBytes(truncatedKeyBytes.AsSpan(2), (ushort)0);
            BitConverter.TryWriteBytes(truncatedKeyBytes.AsSpan(4), (ushort)1);
            Encoding.Unicode.GetBytes("BadKe").CopyTo(truncatedKeyBytes.AsSpan(6)); // 10 bytes, NO null terminator before byte 16!

            var tableChildren = truncatedKeyBytes.Concat(validStr).ToArray();
            var stringTable = WrapVersionBlock("040904b0", 1, [], 0, tableChildren);
            var stringFileInfo = WrapVersionBlock("StringFileInfo", 1, [], 0, stringTable);
            var fixedInfo = new byte[52];
            BitConverter.TryWriteBytes(fixedInfo.AsSpan(0), 0xFEEF04BDu);
            var versionInfo = WrapVersionBlock("VS_VERSION_INFO", 0, fixedInfo, 52, stringFileInfo);

            var peBytes = BuildSimpleResourcePe(versionInfo, utf16Manifest);
            var exePath = Path.Combine(dir, "inno-utf16.exe");
            File.WriteAllBytes(exePath, peBytes);

            var analysis = InstallerAnalyzer.Analyze(exePath);
            Assert.Equal(InstallerFramework.InnoSetup, analysis.Framework);
            Assert.Equal("Contoso UTF16 Installer", analysis.ProductName);
        }
        finally
        {
            SafeDeleteDir(dir);
        }
    }

    [Fact]
    public void InstallerAnalyzerExtractsVersionsWithLeadingNonDigitsAndUtf8BomHelpFilesAreRecognised()
    {
        var dir = CreateTempDir("ver-bom");
        try
        {
            // ProductVersion starting with "." (such as ".NET 8.0.11") must fall back to embedded version 8.0.11 rather than "".
            var strBlock = BuildStringBlock("ProductVersion", ".NET 8.0.11");
            var stringTable = WrapVersionBlock("040904b0", 1, [], 0, strBlock);
            var stringFileInfo = WrapVersionBlock("StringFileInfo", 1, [], 0, stringTable);
            var fixedInfo = new byte[52];
            BitConverter.TryWriteBytes(fixedInfo.AsSpan(0), 0xFEEF04BDu);
            var versionInfo = WrapVersionBlock("VS_VERSION_INFO", 0, fixedInfo, 52, stringFileInfo);

            const string helpBody = """
                /silent            Install without prompts
                /noreboot          Suppress restart after setup
                /CHANNEL=<name>    Select update channel (stable) or (preview)
                """;
            var utf8BomHelp = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(helpBody)).ToArray();
            var cab = CabWriter.Write([("usage.txt", utf8BomHelp)], CabWriter.Method.None);

            var exePath = Path.Combine(dir, "setup.exe");
            File.WriteAllBytes(exePath, BuildSimpleResourcePe(versionInfo, []).Concat(cab).ToArray());

            var analysis = InstallerAnalyzer.Analyze(exePath);
            Assert.Equal("8.0.11", analysis.ProductVersion);

            var finding = InstallerContents.FindOptions(exePath, analysis);
            Assert.Contains("/silent", finding.Switches);
            Assert.Contains(finding.Options, o => o.Name == "CHANNEL" && o.Kind == OptionKind.Value);
            Assert.Single(finding.FilesRead, f => f.Equals("usage.txt", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            SafeDeleteDir(dir);
        }
    }

    [Fact]
    public async Task WingetCatalogOrdersReleasesAbovePreReleasesPreservesZeroMinorSeriesAndMatchesExplicitX86Files()
    {
        // Final release 2.4.0 sorts newer than 2.4.0-rc.1 and 2.4.0-beta.2.
        Assert.Equal("2.4.0", WingetCatalog.PickVersion(["2.4.0-beta.2", "2.4.0", "2.4.0-rc.1"], string.Empty));

        // Series matching keeps Major.Minor when Minor is 0 (2.0.0 stays in 2.0.*, and 26.0.1 matches 26.0.0).
        Assert.Equal("2.0.1", WingetCatalog.PickVersion(["1.9.0", "2.0.1", "2.1.0"], "2.0.0"));
        Assert.Equal("26.0.0", WingetCatalog.PickVersion(["25.9.0", "26.0.0", "27.1.0"], "26.0.1"));

        // Invalid dotted package IDs with empty segments are rejected.
        Assert.Null(WingetCatalog.PathOf(".Contoso.App"));
        Assert.Null(WingetCatalog.PathOf("Contoso.App."));
        Assert.Null(WingetCatalog.PathOf("Contoso..App"));

        // A 32-bit installer with "64" in its version number (1.64.2-x86.exe) and uppercase YAML Architecture picks x86, not x64.
        var repo = new SimpleWingetRepo();
        repo.Files["manifests/c/Contoso/Editor/1.64.2/Contoso.Editor.installer.yaml"] = """
            PackageIdentifier: Contoso.Editor
            PackageVersion: 1.64.2
            InstallerType: exe
            Installers:
            - Architecture: X64
              InstallerSwitches:
                Silent: /S /x64
            - Architecture: X86
              InstallerSwitches:
                Silent: /S /x86
            """;
        repo.Folders["manifests/c/Contoso/Editor"] = ["1.64.2"];

        var x86Analysis = new InstallerAnalysis
        {
            Kind = InstallerKind.Exe,
            FileName = "ContosoEditor-1.64.2-x86.exe",
            ProductName = "Contoso Editor",
            ProductVersion = "1.64.2",
            Architecture = "x86",
        };
        var finding = await WingetCatalog.FindAsync(x86Analysis, null, repo, ["Contoso.Editor"]);
        Assert.True(finding.Found);
        Assert.Equal("/S /x86", finding.Silent);
    }

    [Fact]
    public void DetectionSuggestionsHandleForwardSlashInstallLocationsThreePartVersionsAndBlankUninstallTypes()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var installer = project.Files[0];
        installer.Analysis!.InstalledApp = new InstalledAppRecord
        {
            DisplayName = "Fabrikam Suite 2.4 Tools 2.4.1",
            DisplayVersion = "2.4.1.0",
            Publisher = "Fabrikam",
            InstallLocation = "C:/Program Files/Fabrikam/Tools/",
        };

        var fileRule = DetectionSuggestions.Create(project, DetectionKind.File).Rule;
        Assert.Equal(@"%ProgramFiles%\Fabrikam", fileRule.Path);
        Assert.Equal("Tools", fileRule.Item);

        // Drive-root InstallLocation falls back to a valid folder guess instead of an empty Path.
        installer.Analysis.InstalledApp.InstallLocation = "C:/";
        var rootFallback = DetectionSuggestions.Create(project, DetectionKind.File).Rule;
        Assert.False(string.IsNullOrWhiteSpace(rootFallback.Path));

        // 4-part DisplayVersion matches 3-part version in DisplayName before falling back to 2-part.
        Assert.Equal("Fabrikam Suite 2.4 Tools*", InstalledAppNames.DetectionName("Fabrikam Suite 2.4 Tools 2.4.1", "2.4.1.0"));

        // TryAdoptSuggestion updates an imported uninstall-app step whose ApplicationType was left blank.
        var (exeProj, exeFile) = CreateGenericExeProject();
        var uninstallStep = InstallerSwitches.UninstallStep(exeProj)!;
        uninstallStep.Set("ApplicationType", string.Empty);
        var previous = exeFile.Analysis!.SwitchCandidates[0];
        WingetCatalog.Apply(exeFile.Analysis, new WingetFinding
        {
            Found = true,
            ExactFile = true,
            InstallerType = "inno",
            Silent = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-",
        });

        Assert.True(InstallerSwitches.TryAdoptSuggestion(exeProj, exeFile, previous));
        Assert.Equal("/VERYSILENT /SUPPRESSMSGBOXES /NORESTART", uninstallStep.Get("ArgumentList"));
    }

    [Fact]
    public void InstallerUpdateMigratesMsiUninstallRegistryRulesTransformStepsAndExplicitX86Architecture()
    {
        const string oldCode = "{C70F1731-61FE-41E2-8A78-B237E4A4CD52}";
        var oldAnalysis = InstallerAnalyzer.Analyze(TestPaths.Msi);
        oldAnalysis.FileName = "Agent-x86.msi";
        oldAnalysis.ProductCode = oldCode;
        oldAnalysis.ProductVersion = "2.3.0";
        oldAnalysis.Architecture = "x86";

        var project = ProjectFactory.CreateEmpty();
        ProjectFactory.AddInstaller(project, oldAnalysis.FileName, oldAnalysis, populateMetadata: true);
        project.App.Architecture = "x86";
        project.Detection.Rules[0] = DetectionSuggestions.Create(project, DetectionKind.Registry).Rule;
        Assert.Contains(@"\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\" + oldCode, project.Detection.Rules[0].Path, StringComparison.OrdinalIgnoreCase);

        project.Install.Pre.Add(StepCatalog.Create("new-mst", new Dictionary<string, string>
        {
            ["MsiPath"] = "Agent-x86.msi",
            ["NewTransformPath"] = @"$($adtSession.DirFiles)\custom.mst",
            ["TransformProperties"] = "ALLUSERS=1",
        }));

        var fresh = InstallerAnalyzer.Analyze(TestPaths.Msi); // x64, 2.4.1
        var update = InstallerUpdate.Preview(project, TestPaths.Msi, fresh);
        var updated = update.Updated;

        Assert.Equal("x64", updated.App.Architecture);
        Assert.Equal("ContosoAgent-2.4.1-x64.msi", updated.Install.Pre[0].Get("MsiPath"));

        var updatedRule = updated.Detection.Rules[0];
        Assert.Equal(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + fresh.ProductCode, updatedRule.Path);
        Assert.DoesNotContain("WOW6432Node", updatedRule.Path, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("2.4.1", updatedRule.Value);
        Assert.Equal(1, update.RulesChanged);
    }

    [Fact]
    public void Psd1ReaderAndScriptImporterRoundTripNegativeNumbersEscapedVariablesMsixStepsAndSubfolderInstallers()
    {
        // Negative numbers and backtick-escaped expandable strings in .psd1 files.
        var psd1 = Psd1Reader.Read("""
            @{
                UI = @{
                    DeferExitCode = -1
                    DefaultExitCode = +3010
                }
                Paths = @{
                    Custom = "$envProgramData\Contoso `"Suite`""
                }
            }
            """);
        Assert.Equal(-1L, Psd1Reader.Get(psd1, "UI.DeferExitCode"));
        Assert.Equal(3010L, Psd1Reader.Get(psd1, "UI.DefaultExitCode"));
        Assert.Equal("$envProgramData\\Contoso \"Suite\"", Psd1Reader.GetString(psd1, "Paths.Custom"));

        // Double-quoted arguments and multi-line prompts containing variables round-trip without double-escaping backticks.
        var project = ProjectFactory.CreateEmpty();
        project.App.Vendor = "Contoso";
        project.App.Name = "Suite";
        project.App.Version = "3.0";
        project.Install.Main.Add(StepCatalog.Create("exe", new Dictionary<string, string>
        {
            ["FilePath"] = "setup.exe",
            ["ArgumentList"] = "/DIR=\"$envProgramFiles\\Contoso Suite\"",
        }));
        project.Install.Post.Add(StepCatalog.Create("prompt", new Dictionary<string, string>
        {
            ["Message"] = "Finished installing $($adtSession.AppName)\nClick OK to continue.",
            ["ButtonRightText"] = "OK",
        }));
        project.Install.Post.Add(StepCatalog.Create("set-reg", new Dictionary<string, string>
        {
            ["LiteralPath"] = @"HKLM:\SOFTWARE\Contoso",
            ["Name"] = "Bytes",
            ["Type"] = "Binary",
            ["Value"] = "0x0A, 0x1B",
        }));

        var generated1 = ScriptGenerator.Generate(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(generated1));
        var imported1 = ScriptImporter.ImportText(generated1);
        Assert.Equal("/DIR=\"$envProgramFiles\\Contoso Suite\"", imported1.Project.Install.Main[0].Get("ArgumentList"));
        Assert.Equal("Finished installing $($adtSession.AppName)\nClick OK to continue.", imported1.Project.Install.Post[0].Get("Message"));
        var generated2 = ScriptGenerator.Generate(imported1.Project);
        Assert.Equal(
            generated1.Replace(project.App.ScriptDate.ToString("yyyy-MM-dd"), "DATE"),
            generated2.Replace(imported1.Project.App.ScriptDate.ToString("yyyy-MM-dd"), "DATE"));

        // MSIX install (with dependencies and licence) and MSIX remove round-trip as structured steps with 0 custom steps.
        var msixProject = ProjectFactory.CreateEmpty();
        msixProject.App.Vendor = "Contoso";
        msixProject.App.Name = "Portal";
        msixProject.App.Version = "1.2.0.0";
        msixProject.Install.Main.Add(StepCatalog.Create("msix-install", new Dictionary<string, string>
        {
            ["PackagePath"] = "Contoso.Portal.msix",
            ["Dependencies"] = "Microsoft.UI.Xaml.msix\nMicrosoft.VCLibs.appx",
            ["LicensePath"] = "Portal_License.xml",
        }));
        msixProject.Uninstall.Main.Add(StepCatalog.Create("msix-remove", new Dictionary<string, string>
        {
            ["PackageName"] = "Contoso.Portal",
        }));

        var msixScript = ScriptGenerator.Generate(msixProject);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(msixScript));
        var importedMsix = ScriptImporter.ImportText(msixScript);
        Assert.Equal(0, importedMsix.CustomStepCount);
        var instStep = Assert.Single(importedMsix.Project.Install.Main);
        Assert.Equal("msix-install", instStep.Type);
        Assert.Equal("Contoso.Portal.msix", instStep.Get("PackagePath"));
        Assert.Equal("Microsoft.UI.Xaml.msix\nMicrosoft.VCLibs.appx", instStep.Get("Dependencies"));
        Assert.Equal("Portal_License.xml", instStep.Get("LicensePath"));
        var remStep = Assert.Single(importedMsix.Project.Uninstall.Main);
        Assert.Equal("msix-remove", remStep.Type);
        Assert.Equal("Contoso.Portal", remStep.Get("PackageName"));

        // Subfolder installer under Files\x64\... and negative exit codes + string accent colour in config.psd1.
        var folder = TestPaths.CreateToolkit();
        try
        {
            var subDir = Directory.CreateDirectory(Path.Combine(folder, "Files", "x64")).FullName;
            File.Copy(TestPaths.Msi, Path.Combine(subDir, "ContosoAgent-2.4.1-x64.msi"));
            var cfgPath = Path.Combine(folder, "Config", "config.psd1");
            var cfgText = File.ReadAllText(cfgPath)
                .Replace("DeferExitCode = 1602", "DeferExitCode = -1")
                .Replace("FluentAccentColor = $null", "FluentAccentColor = '0xFF0078D4'");
            File.WriteAllText(cfgPath, cfgText);
            File.WriteAllText(Path.Combine(folder, "Invoke-AppDeployToolkit.ps1"), """
                $adtSession = @{ AppVendor = ''; AppName = ''; AppVersion = '' }
                function Install-ADTDeployment {
                    $adtSession.InstallPhase = $adtSession.DeploymentType
                    Start-ADTMsiProcess -Action 'Install' -FilePath "$($adtSession.DirFiles)\x64\ContosoAgent-2.4.1-x64.msi"
                }
                function Uninstall-ADTDeployment { }
                """);

            var folderImport = ScriptImporter.ImportFolder(folder);
            Assert.Equal(-1, folderImport.Project.Toolkit.DeferExitCode);
            Assert.Equal("#0078D4", folderImport.Project.Toolkit.FluentAccentColor);
            Assert.Equal("Contoso", folderImport.Project.App.Vendor);
            Assert.Equal("Agent", folderImport.Project.App.Name);
            Assert.Equal("2.4.1", folderImport.Project.App.Version);
            Assert.Equal(DetectionKind.Msi, Assert.Single(folderImport.Project.Detection.Rules).Kind);
        }
        finally
        {
            SafeDeleteDir(folder);
        }
    }

    [Fact]
    public void V3ImportTranslatesApplicationMatchSwitchesCopyFileBooleansAndBalloonTitles()
    {
        const string v3Script = """
            Try {
                [String]$appVendor = 'Contoso'
                [String]$appName = 'LegacyTool'
                [String]$appVersion = '1.0'
                If ($deploymentType -ine 'Uninstall' -and $deploymentType -ine 'Repair') {
                    [String]$installPhase = 'Pre-Installation'
                    Show-BalloonTip -BalloonTipTitle 'Contoso' -BalloonTipText 'Preparing install'
                    If (Get-InstalledApplication -Name 'Contoso Old Agent' -Exact) {
                        Remove-File -Path "$envCommonDesktop\Old.lnk" -ContinueFileRemovalOnError $true
                    }
                    [String]$installPhase = 'Installation'
                    Copy-File -Path "$dirSupportFiles\app.cfg" -Destination "$envProgramData\Contoso" -ContinueFileCopyOnError $false
                    Execute-MSP -Path 'fix.msp' -Parameters 'REINSTALL=ALL' -LogName 'fix.log'
                    ## Custom v3 logic using Get-InstalledApplication -RegEx and Copy-File -ContinueFileCopyOnError
                    $found = Get-InstalledApplication -Name '^Contoso \d+' -RegEx
                    if ($found) {
                        Copy-File -Path "$dirFiles\a.dat" -Destination 'C:\Contoso' -ContinueFileCopyOnError $true
                        Copy-File -Path "$dirFiles\b.dat" -Destination 'C:\Contoso' -ContinueFileCopyOnError $false
                        Remove-MSIApplications -Name '^Legacy \d+' -RegEx
                    }
                }
                ElseIf ($deploymentType -ieq 'Uninstall') {
                    [String]$installPhase = 'Uninstallation'
                }
            }
            Catch { }
            """;

        var result = ScriptImporter.ImportText(v3Script);
        Assert.Equal(["balloon", "remove-file"], result.Project.Install.Pre.Select(s => s.Type));
        Assert.Equal("Preparing install", result.Project.Install.Pre[0].Get("BalloonTipText"));
        Assert.Equal(ConditionKind.ApplicationInstalled, result.Project.Install.Pre[1].Condition.Kind);
        Assert.Equal("Contoso Old Agent", result.Project.Install.Pre[1].Condition.Value);
        Assert.Equal("Exact", result.Project.Install.Pre[1].Condition.Value2);

        Assert.Equal(["copy-file", "msp", "custom"], result.Project.Install.Main.Select(s => s.Type));
        Assert.False(result.Project.Install.Main[0].GetBool("ContinueFileCopyOnError"));
        Assert.Equal("REINSTALL=ALL", result.Project.Install.Main[1].Get("AdditionalArgumentList"));
        Assert.Equal("fix.log", result.Project.Install.Main[1].Get("LogFileName"));

        var rewritten = result.Project.Install.Main[2].Get("Script");
        Assert.Contains("Get-ADTApplication -Name '^Contoso \\d+' -NameMatch 'Regex'", rewritten, StringComparison.Ordinal);
        Assert.Contains("Copy-ADTFile -Path \"$($adtSession.DirFiles)\\a.dat\" -Destination 'C:\\Contoso' -ContinueFileCopyOnError", rewritten, StringComparison.Ordinal);
        Assert.Contains("Copy-ADTFile -Path \"$($adtSession.DirFiles)\\b.dat\" -Destination 'C:\\Contoso'", rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain("-ContinueFileCopyOnError $", rewritten, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Uninstall-ADTApplication -Name '^Legacy \\d+' -NameMatch 'Regex'", rewritten, StringComparison.Ordinal);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(rewritten));
    }

    [Fact]
    public void CommandCatalogPrioritisesDefaultParameterSetAndLongDialogBoxStepsSplatCleanly()
    {
        var dir = CreateTempDir("defset");
        try
        {
            var modDir = Directory.CreateDirectory(Path.Combine(dir, "PSAppDeployToolkit")).FullName;
            File.WriteAllText(Path.Combine(modDir, "PSAppDeployToolkit.psd1"), """
                @{
                    ModuleVersion = '4.2.0'
                    FunctionsToExport = @('Invoke-ADTDefaultSetFirst')
                }
                """);
            File.WriteAllText(Path.Combine(modDir, "PSAppDeployToolkit.psm1"), """
                function Invoke-ADTDefaultSetFirst {
                    [CmdletBinding(DefaultParameterSetName = 'ByPath')]
                    param(
                        [Parameter(Mandatory, ParameterSetName = 'ById')][string]$Id,
                        [Parameter(Mandatory, ParameterSetName = 'ByPath')][string]$LiteralPath,
                        [switch]$Force
                    )
                }
                """);

            var catalog = PsadtCommandCatalog.ForToolkit(dir);
            var check = catalog.Check("Invoke-ADTDefaultSetFirst", ["Force"]);
            Assert.False(check.IsValid);
            Assert.Contains("-LiteralPath", check.Message, StringComparison.Ordinal);
        }
        finally
        {
            SafeDeleteDir(dir);
        }

        // Long dialog-box step splats via $dialogParams and round-trips back to dialog-box.
        var longText = "Please confirm that all shared engineering workbooks and local database connections have been closed before continuing with this upgrade.";
        var dialogStep = StepCatalog.Create("dialog-box", new Dictionary<string, string>
        {
            ["Text"] = longText,
            ["Buttons"] = "OkCancel",
            ["Icon"] = "Question",
        });
        var emittedLines = StepEmitter.Emit(dialogStep, includeComment: false);
        Assert.True(emittedLines.Count > 1);
        Assert.Contains("$dialogParams = @{", emittedLines[0], StringComparison.Ordinal);
        Assert.Contains("$dialogResult = Show-ADTDialogBox @dialogParams", emittedLines[^1], StringComparison.Ordinal);

        var project = ProjectFactory.CreateEmpty();
        project.App.Vendor = "Contoso";
        project.App.Name = "App";
        project.App.Version = "1.0";
        project.Install.Pre.Add(dialogStep);
        var fullScript = ScriptGenerator.Generate(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(fullScript));

        var reimported = ScriptImporter.ImportText(fullScript);
        var roundTripped = Assert.Single(reimported.Project.Install.Pre);
        Assert.Equal("dialog-box", roundTripped.Type);
        Assert.Equal(longText, roundTripped.Get("Text"));
        Assert.Equal("OkCancel", roundTripped.Get("Buttons"));
    }

    // ------------------------------------------------------------------ test helpers

    private static (PackageProject Project, PackageFile Installer) CreateGenericExeProject()
    {
        var project = ProjectFactory.CreateEmpty();
        var analysis = new InstallerAnalysis { Kind = InstallerKind.Exe, ProductName = "Notes", ProductVersion = "1.0" };
        SwitchSuggestions.Add(analysis, new SwitchCandidate { Source = SwitchSource.Common, Install = "/quiet", Uninstall = "/quiet /remove" }, string.Empty);
        var file = ProjectFactory.AddInstaller(project, "NotesSetup.exe", analysis, populateMetadata: true);
        return (project, file);
    }

    private static byte[] BuildStringBlock(string key, string value)
    {
        var text = value + "\0";
        return WrapVersionBlock(key, 1, Encoding.Unicode.GetBytes(text), (ushort)text.Length);
    }

    private static byte[] WrapVersionBlock(string key, ushort type, byte[] value, ushort valueLengthField, params byte[][] children)
    {
        static void Pad4(MemoryStream ms)
        {
            while ((ms.Length & 3) != 0)
            {
                ms.WriteByte(0);
            }
        }

        using var ms = new MemoryStream();
        ms.Write(new byte[6]);
        ms.Write(Encoding.Unicode.GetBytes(key + "\0"));
        Pad4(ms);
        if (value.Length > 0)
        {
            ms.Write(value);
            Pad4(ms);
        }

        foreach (var child in children)
        {
            if (child.Length > 0)
            {
                Pad4(ms);
                ms.Write(child);
            }
        }

        var bytes = ms.ToArray();
        BitConverter.TryWriteBytes(bytes.AsSpan(0), (ushort)bytes.Length);
        BitConverter.TryWriteBytes(bytes.AsSpan(2), valueLengthField);
        BitConverter.TryWriteBytes(bytes.AsSpan(4), type);
        return bytes;
    }

    private static byte[] BuildSimpleResourcePe(byte[] versionResource, byte[] manifestResource)
    {
        const uint rsrcRva = 0x2000;
        const int rsrcFileOffset = 0x400;

        var types = new List<(uint TypeId, byte[] Data)>();
        if (versionResource.Length > 0)
        {
            types.Add((16u, versionResource));
        }

        if (manifestResource.Length > 0)
        {
            types.Add((24u, manifestResource));
        }

        using var rsrc = new MemoryStream();
        void WriteU16(ushort v) => rsrc.Write(BitConverter.GetBytes(v));
        void WriteU32(uint v) => rsrc.Write(BitConverter.GetBytes(v));
        void WriteDir(ushort count)
        {
            WriteU32(0);
            WriteU32(0);
            WriteU16(0);
            WriteU16(0);
            WriteU16(0);
            WriteU16(count);
        }

        var rootSize = 16 + (types.Count * 8);
        var nameOffsets = new int[types.Count];
        var langOffsets = new int[types.Count];
        var entryOffsets = new int[types.Count];
        var cursor = rootSize;
        for (var i = 0; i < types.Count; i++)
        {
            nameOffsets[i] = cursor; cursor += 24;
            langOffsets[i] = cursor; cursor += 24;
            entryOffsets[i] = cursor; cursor += 16;
        }

        var payloadOffsets = new int[types.Count];
        for (var i = 0; i < types.Count; i++)
        {
            cursor = (cursor + 3) & ~3;
            payloadOffsets[i] = cursor;
            cursor += types[i].Data.Length;
        }

        WriteDir((ushort)types.Count);
        for (var i = 0; i < types.Count; i++)
        {
            WriteU32(types[i].TypeId);
            WriteU32(0x80000000u | (uint)nameOffsets[i]);
        }

        for (var i = 0; i < types.Count; i++)
        {
            WriteDir(1);
            WriteU32(1u);
            WriteU32(0x80000000u | (uint)langOffsets[i]);

            WriteDir(1);
            WriteU32(0x0409u);
            WriteU32((uint)entryOffsets[i]);

            WriteU32(rsrcRva + (uint)payloadOffsets[i]);
            WriteU32((uint)types[i].Data.Length);
            WriteU32(0u);
            WriteU32(0u);
        }

        for (var i = 0; i < types.Count; i++)
        {
            while (rsrc.Length < payloadOffsets[i])
            {
                rsrc.WriteByte(0);
            }

            rsrc.Write(types[i].Data);
        }

        while ((rsrc.Length & 0x1FF) != 0)
        {
            rsrc.WriteByte(0);
        }

        var rsrcBytes = rsrc.ToArray();
        var header = new byte[rsrcFileOffset];
        header[0] = (byte)'M';
        header[1] = (byte)'Z';
        BitConverter.TryWriteBytes(header.AsSpan(0x3C), 0x80);
        header[0x80] = (byte)'P';
        header[0x81] = (byte)'E';
        BitConverter.TryWriteBytes(header.AsSpan(0x84), (ushort)0x8664);
        BitConverter.TryWriteBytes(header.AsSpan(0x86), (ushort)1);
        BitConverter.TryWriteBytes(header.AsSpan(0x94), (ushort)0xF0);
        BitConverter.TryWriteBytes(header.AsSpan(0x98), (ushort)0x020B);
        BitConverter.TryWriteBytes(header.AsSpan(0x98 + 0x6C), 16u);
        BitConverter.TryWriteBytes(header.AsSpan(0x118), rsrcRva);
        BitConverter.TryWriteBytes(header.AsSpan(0x11C), (uint)rsrcBytes.Length);
        Encoding.ASCII.GetBytes(".rsrc").CopyTo(header.AsSpan(0x188));
        BitConverter.TryWriteBytes(header.AsSpan(0x188 + 8), (uint)rsrcBytes.Length);
        BitConverter.TryWriteBytes(header.AsSpan(0x188 + 12), rsrcRva);
        BitConverter.TryWriteBytes(header.AsSpan(0x188 + 16), (uint)rsrcBytes.Length);
        BitConverter.TryWriteBytes(header.AsSpan(0x188 + 20), (uint)rsrcFileOffset);

        return [.. header, .. rsrcBytes];
    }

    private sealed class SimpleWingetRepo : IWingetRepository
    {
        public Dictionary<string, string[]> Folders { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

        public Task<IReadOnlyList<string>> ListAsync(string path, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(Folders.TryGetValue(path, out var f) ? f : []);

        public Task<string?> ReadAsync(string path, CancellationToken ct) =>
            Task.FromResult(Files.GetValueOrDefault(path));

        public string UrlOf(string path) => "https://example.test/" + path;
    }
}
