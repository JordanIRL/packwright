using System.Diagnostics;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Text;
using OpenMcdf;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public class AnalysisImportAuditTests
{
    private const string Marker = "## <Perform Installation tasks here>";

    private static ImportResult ImportTemplate(string templatePath, string steps, string? atTheTop = null)
    {
        var text = File.ReadAllText(templatePath);
        Assert.Contains(Marker, text, StringComparison.Ordinal);
        text = text.Replace(Marker, steps, StringComparison.Ordinal);
        if (atTheTop is not null)
        {
            var at = templatePath == TestPaths.V3Template
                ? text.IndexOf("##* Do not modify section below", StringComparison.Ordinal)
                : text.IndexOf("function Install-ADTDeployment", StringComparison.Ordinal);
            Assert.True(at > 0);
            text = text.Insert(at, atTheTop + "\r\n");
        }

        var result = ScriptImporter.ImportText(text);
        Assert.True(result.Success, string.Join("\n", result.Messages));
        return result;
    }

    [Fact]
    public void PeInfoReturnsNullForTruncatedOrNonPeStreams()
    {
        using var empty = new MemoryStream();
        Assert.Null(PeInfo.Read(empty));

        using var nonPe = new MemoryStream("Not a Windows executable"u8.ToArray());
        Assert.Null(PeInfo.Read(nonPe));

        var truncatedMz = new byte[64];
        truncatedMz[0] = (byte)'M';
        truncatedMz[1] = (byte)'Z';
        BitConverter.TryWriteBytes(truncatedMz.AsSpan(0x3C), 200);
        using var truncatedStream = new MemoryStream(truncatedMz);
        Assert.Null(PeInfo.Read(truncatedStream));
    }

    [Fact]
    public void CabinetRejectsUnterminatedHeaderAndFileNamesAndMismatchedStoredBlockSizes()
    {
        // Unterminated previous-cabinet string (flags = 1) over 256 bytes must be rejected rather than misaligning CFFOLDER.
        var validCab = CabWriter.Write([("a.txt", "hello"u8.ToArray())], CabWriter.Method.None);
        var unterminatedPrev = new byte[36 + 600];
        Array.Copy(validCab, 0, unterminatedPrev, 0, 36);
        BitConverter.TryWriteBytes(unterminatedPrev.AsSpan(8), (uint)unterminatedPrev.Length);
        BitConverter.TryWriteBytes(unterminatedPrev.AsSpan(16), 550u); // filesAt
        BitConverter.TryWriteBytes(unterminatedPrev.AsSpan(30), (ushort)1); // cfhdrPREV_CABINET
        Array.Fill(unterminatedPrev, (byte)'A', 36, 560);
        using (var s = new MemoryStream(unterminatedPrev))
        {
            Assert.Null(Cabinet.TryOpen(s, 0));
        }

        // Unterminated CFFILE name over 1024 bytes within cabEnd must be rejected.
        var unterminatedFile = new byte[36 + 8 + 16 + 1100];
        Array.Copy(validCab, 0, unterminatedFile, 0, 44);
        BitConverter.TryWriteBytes(unterminatedFile.AsSpan(8), (uint)unterminatedFile.Length);
        BitConverter.TryWriteBytes(unterminatedFile.AsSpan(36), (uint)(unterminatedFile.Length - 8)); // dataStart
        BitConverter.TryWriteBytes(unterminatedFile.AsSpan(44), 5u); // fileSize
        Array.Fill(unterminatedFile, (byte)'x', 60, 1080);
        using (var s = new MemoryStream(unterminatedFile))
        {
            Assert.Null(Cabinet.TryOpen(s, 0));
        }

        // Stored (uncompressed) CFDATA block whose cbData != cbUncomp must throw CompressedDataException.
        var mismatchedStored = (byte[])validCab.Clone();
        var dataStart = BitConverter.ToInt32(mismatchedStored, 36);
        BitConverter.TryWriteBytes(mismatchedStored.AsSpan(dataStart + 6), (ushort)99); // cbUncomp != cbData (5)
        using (var s = new MemoryStream(mismatchedStored))
        {
            var cab = Cabinet.TryOpen(s, 0)!;
            Assert.NotNull(cab);
            Assert.Throws<CompressedDataException>(() =>
                cab.Extract(_ => true, _ => new MemoryStream(), (_, _) => { }));
        }
    }

    [Fact]
    public void MsiReaderTrimsNullPaddedSummaryStringsAndSurvivesDuplicateOrNonReferenceShortcutTables()
    {
        // OLE SummaryInformation strings pad to 4-byte boundaries with arbitrary bytes after the first NUL.
        using var summaryMs = new MemoryStream();
        using (var w = new BinaryWriter(summaryMs, Encoding.ASCII, leaveOpen: true))
        {
            w.Write((ushort)0xFFFE);
            w.Write((ushort)0);
            w.Write(0u);
            w.Write(new byte[16]);
            w.Write(1u);
            w.Write(new byte[16]);
            w.Write(48u); // sectionOffset

            // Section: cbSection = 64, cProperties = 2 (PID 7 Template VT_LPSTR, PID 3 Subject VT_LPWSTR)
            w.Write(64u);
            w.Write(2u);
            w.Write(7u); w.Write(24u);
            w.Write(3u); w.Write(40u);

            // Rel 24: VT_LPSTR (30), len = 8: "x64;0\0\xCC\xDD"
            w.Write(30u);
            w.Write(8u);
            w.Write(new byte[] { (byte)'x', (byte)'6', (byte)'4', (byte)';', (byte)'0', 0, 0xCC, 0xDD });

            // Rel 40: VT_LPWSTR (31), chars = 6 (12 bytes): "App\0" + non-zero wide char 'Z'
            w.Write(31u);
            w.Write(6u);
            w.Write(Encoding.Unicode.GetBytes("App\0Z\0"));
        }

        var summary = new Dictionary<int, object>();
        MsiReader.ParseSummaryInformation(summaryMs.ToArray(), summary);
        Assert.Equal("x64;0", summary[7]);
        Assert.Equal("App", summary[3]);

        // Compound MSI with duplicate File primary keys and forward-slash direct shortcut target still extracts shortcuts.
        using var msiStream = new MemoryStream();
        using (var root = RootStorage.Create(msiStream, OpenMcdf.Version.V3, StorageModeFlags.LeaveOpen))
        {
            var strings = new[]
            {
                "File", "Component", "Shortcut",
                "f1", "SHORT~1.EXE|Old.exe", "SHORT~1.EXE|DuplicateKeyWinner.exe",
                "c1",
                "s1", "s2", "MainFeature", "[INSTALLDIR]bin/DirectLauncher.exe",
            };

            using var poolMs = new MemoryStream();
            using var dataMs = new MemoryStream();
            using (var pw = new BinaryWriter(poolMs))
            {
                pw.Write((ushort)65001);
                pw.Write((ushort)0);
                foreach (var s in strings)
                {
                    var utf8 = Encoding.UTF8.GetBytes(s);
                    pw.Write((ushort)utf8.Length);
                    pw.Write((ushort)1);
                    dataMs.Write(utf8);
                }
            }

            WriteStream(root, "䡀_StringPool", poolMs.ToArray());
            WriteStream(root, "䡀_StringData", dataMs.ToArray());

            int IdOf(string s) => Array.IndexOf(strings, s) + 1;

            // _Columns: Table (ref 2B), Number (i2 2B ^ 0x8000), Name (ref 2B), Type (i2 2B ^ 0x8000)
            var cols = new (string Table, int Num, int Type)[]
            {
                ("File", 1, 0x0800), ("File", 2, 0x0800), ("File", 3, 0x0800),
                ("Component", 1, 0x0800), ("Component", 2, 0x0800), ("Component", 3, 0x0800),
                ("Component", 4, 2), ("Component", 5, 0x0800), ("Component", 6, 0x0800),
                ("Shortcut", 1, 0x0800), ("Shortcut", 2, 0x0800), ("Shortcut", 3, 0x0800),
                ("Shortcut", 4, 0x0800), ("Shortcut", 5, 0x0800),
            };
            WriteStream(root, "䡀_Columns", BuildColumns(
                cols.Select(c => (ushort)IdOf(c.Table)).ToArray(),
                cols.Select(c => (ushort)(c.Num ^ 0x8000)).ToArray(),
                cols.Select(_ => (ushort)1).ToArray(),
                cols.Select(c => (ushort)(c.Type ^ 0x8000)).ToArray()));

            // File table with duplicate key "f1" + empty key 0: must not throw in ToDictionary.
            WriteStream(root, "䡀File", BuildColumns(
                [(ushort)IdOf("f1"), (ushort)IdOf("f1"), 0],
                [(ushort)IdOf("c1"), (ushort)IdOf("c1"), 0],
                [(ushort)IdOf("SHORT~1.EXE|Old.exe"), (ushort)IdOf("SHORT~1.EXE|DuplicateKeyWinner.exe"), 0]));

            WriteStream(root, "䡀Component", BuildColumns(
                [(ushort)IdOf("c1")], [0], [0], [0x8000], [0], [(ushort)IdOf("f1")]));

            WriteStream(root, "䡀Shortcut", BuildColumns(
                [(ushort)IdOf("s1"), (ushort)IdOf("s2")],
                [0, 0],
                [0, 0],
                [(ushort)IdOf("c1"), (ushort)IdOf("c1")],
                [(ushort)IdOf("MainFeature"), (ushort)IdOf("[INSTALLDIR]bin/DirectLauncher.exe")]));
        }

        msiStream.Position = 0;
        var parsedMsi = MsiReader.Open(msiStream);
        Assert.Equal(["DirectLauncher.exe", "DuplicateKeyWinner.exe"], parsedMsi.ShortcutPrograms.Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void BinaryStringsIgnoresInvalidOptionalHeaderMagicAndMasksOddUserStringLengths()
    {
        // Unknown optional header magic (0x107 ROM image) must not read bogus PE32 data directories.
        var romPe = new byte[512];
        romPe[0] = (byte)'M';
        romPe[1] = (byte)'Z';
        BitConverter.TryWriteBytes(romPe.AsSpan(0x3C), 0x80);
        BitConverter.TryWriteBytes(romPe.AsSpan(0x80), 0x00004550u);
        BitConverter.TryWriteBytes(romPe.AsSpan(0x80 + 20), (ushort)224);
        BitConverter.TryWriteBytes(romPe.AsSpan(0x80 + 24), (ushort)0x0107);
        var notManaged = BinaryStrings.Read(romPe);
        Assert.Empty(notManaged.Literals);
        Assert.Empty(notManaged.Identifiers);

        // Even-length #US entry (length = 6 -> 5 payload bytes instead of 4 + 1 flag) decodes UTF-16 without U+FFFD.
        var dllBytes = File.ReadAllBytes(Path.Combine(TestPaths.Fixtures, "Options", "ContosoSetupHelper.dll"));
        var rootIdx = dllBytes.AsSpan().IndexOf(BitConverter.GetBytes(0x424A5342u));
        var usHeaderIdx = dllBytes.AsSpan(rootIdx).IndexOf("#US\0"u8);
        var usOffset = BitConverter.ToInt32(dllBytes, rootIdx + usHeaderIdx - 8);
        var usStart = rootIdx + usOffset;
        dllBytes[usStart + 1] = 6; // even length -> length - 1 == 5 (odd)
        Encoding.Unicode.GetBytes("Hi").CopyTo(dllBytes.AsSpan(usStart + 2));
        dllBytes[usStart + 6] = 0xFF;
        dllBytes[usStart + 7] = 0;

        var strings = BinaryStrings.Read(dllBytes);
        Assert.Equal("Hi", strings.Literals[0]);
        Assert.DoesNotContain('\uFFFD', strings.Literals[0]);
    }

    [Fact]
    public void InstallerContentsReportsDamagedTopLevelMsiAndDecodesOddLengthUtf16TextWithoutReplacementChars()
    {
        using var temp = TestPaths.Temp();
        var brokenMsi = Path.Combine(temp, "truncated.msi");
        File.WriteAllBytes(brokenMsi, [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0x01, 0x02]);

        var msiFinding = InstallerContents.FindOptions(brokenMsi);
        Assert.Equal("The MSI package is truncated or damaged.", msiFinding.Problem);
        Assert.Empty(msiFinding.Options);

        // Odd-length UTF-16LE help text inside a cabinet must not end with U+FFFD.
        const string helpText = """
            /silent            Install silently
            /noreboot          Suppress restart
            /SERVER=<host>     Configure backend server
            """;
        var oddUtf16 = Encoding.Unicode.GetPreamble()
            .Concat(Encoding.Unicode.GetBytes(helpText))
            .Append((byte)0xFF)
            .ToArray();
        var exeWithCab = Path.Combine(temp, "setup.exe");
        File.WriteAllBytes(exeWithCab, new byte[64].Concat(CabWriter.Write([("help.txt", oddUtf16)], CabWriter.Method.None)).ToArray());

        var exeFinding = InstallerContents.FindOptions(exeWithCab);
        var serverOption = Assert.Single(exeFinding.Options, o => o.Name == "SERVER");
        Assert.DoesNotContain('\uFFFD', serverOption.Description);
    }

    [Fact]
    public void InstalledAppNamesWildcardPrefixedAndPreReleaseVersions()
    {
        Assert.Equal("Contoso Agent*", InstalledAppNames.DetectionName("Contoso Agent 2.4.1", "v2.4.1"));
        Assert.Equal("Contoso Agent*", InstalledAppNames.DetectionName("Contoso Agent 2.4.1 (x64)", "2.4.1-beta.2"));
        Assert.Equal("Contoso Agent*", InstalledAppNames.DetectionName("Contoso Agent v2.4", "v2.4.0+build99"));
    }

    [Fact]
    public void WingetManifestSkipsPrerequisiteEntriesAndMergesPerInstallerAppsAndFeaturesOverrides()
    {
        const string yaml = """
            PackageIdentifier: Contoso.Studio
            PackageVersion: 4.1.0
            InstallerType: burn
            AppsAndFeaturesEntries:
            - DisplayName: Microsoft Edge WebView2 Runtime
              Publisher: Microsoft Corporation
            - DisplayName: Contoso Studio
              Publisher: Contoso Ltd
              DisplayVersion: 4.1.0
            Installers:
            - Architecture: x64
              InstallerUrl: https://example.test/ContosoStudio-x64.exe
              AppsAndFeaturesEntries:
              - DisplayName: Microsoft Visual C++ 2015-2022 Redistributable (x64)
              - ProductCode: '{11111111-2222-3333-4444-555555555555}'
            """;

        var manifest = WingetManifest.Parse(yaml);
        var installer = Assert.Single(manifest.Installers);
        Assert.NotNull(installer.Entry);
        Assert.Equal("Contoso Studio", installer.Entry!.DisplayName);
        Assert.Equal("Contoso Ltd", installer.Entry.Publisher);
        Assert.Equal("4.1.0", installer.Entry.DisplayVersion);
        Assert.Equal("{11111111-2222-3333-4444-555555555555}", installer.Entry.ProductCode);
    }

    [Fact]
    public void InstallerUpdateFollowsVersionedUninstallKeysWithTrailingSlashesOrShortenedVersions()
    {
        var oldAnalysis = InstallerAnalyzer.Analyze(TestPaths.NsisExe);
        oldAnalysis.FileName = "FabrikamNotes-5.2.0.0.exe";
        oldAnalysis.ProductVersion = "5.2.0.0";
        oldAnalysis.FileVersion = "5.2.0.0";

        var project = ProjectFactory.CreateEmpty();
        ProjectFactory.AddInstaller(project, oldAnalysis.FileName, oldAnalysis, populateMetadata: true);
        project.Detection.Rules.Clear();
        project.Detection.Rules.Add(new DetectionRule
        {
            Kind = DetectionKind.Registry,
            Path = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Fabrikam Notes 5.2\",
            Item = RegistryTarget.DisplayVersion,
            RegistryType = RegistryDetectionType.Version,
            Operator = ComparisonOperator.GreaterThanOrEqual,
            Value = "5.2",
        });

        var fresh = InstallerAnalyzer.Analyze(TestPaths.NsisExe);
        fresh.FileName = "FabrikamNotes-5.3.0.0.exe";
        fresh.ProductVersion = "5.3.0.0";
        fresh.FileVersion = "5.3.0.0";

        var update = InstallerUpdate.Preview(project, TestPaths.NsisExe, fresh);
        var updatedRule = Assert.Single(update.Updated.Detection.Rules);
        Assert.Equal(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Fabrikam Notes 5.3", updatedRule.Path);
        Assert.Equal("5.3", updatedRule.Value);
        Assert.Equal(1, update.RulesChanged);
    }

    [Fact]
    public void CommandCatalogParsesModulesOfflineWithScriptSyntaxAndIncludesDefaultSetInRemainingParameters()
    {
        using var temp = TestPaths.Temp();
        var modDir = Directory.CreateDirectory(Path.Combine(temp, "PSAppDeployToolkit")).FullName;
        File.WriteAllText(Path.Combine(modDir, "PSAppDeployToolkit.psd1"), """
            @{
                ModuleVersion = '4.2.0'
                FunctionsToExport = @('Invoke-ADTConfiguration')
            }
            """);
        File.WriteAllText(Path.Combine(modDir, "PSAppDeployToolkit.psm1"), """
            using module \\192.0.2.1\share\Unreachable.psd1
            function Invoke-ADTConfiguration {
                [CmdletBinding(DefaultParameterSetName = 'Configuration')]
                param(
                    [Parameter(Mandatory)][string]$Configuration,
                    [Parameter(Mandatory, ParameterSetName = 'UsingFilter')][string]$UsingFilter,
                    [ValidateSet('configuration', 'using')][string]$Mode
                )
            }
            """);

        var watch = Stopwatch.StartNew();
        var catalog = PsadtCommandCatalog.ForToolkit(temp);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"Catalogue parse took {watch.Elapsed}.");
        Assert.True(catalog.IsFromToolkit);

        var cmd = catalog.Get("Invoke-ADTConfiguration");
        Assert.NotNull(cmd);
        Assert.Equal("Configuration", cmd!.DefaultParameterSet);

        var modeParam = cmd.Find("Mode")!;
        Assert.Equal(["configuration", "using"], modeParam.ValidValues);

        var configParam = cmd.Find("Configuration")!;
        var remainingAfterRequired = cmd.Remaining([configParam]);
        // Because DefaultParameterSet ('Configuration') has all its mandatory parameters satisfied, UsingFilter is optional, not OneOfSeveral.
        var usingFilterNeed = Assert.Single(remainingAfterRequired, r => r.Parameter.Name == "UsingFilter").Need;
        Assert.Equal(ParameterNeed.Optional, usingFilterNeed);

        // Bundled Start-ADTMspProcess has DefaultParameterSet = 'None' with no set-specific parameters.
        var mspCmd = PsadtCommandCatalog.Default.Get("Start-ADTMspProcess")!;
        var mspFilePath = mspCmd.Find("FilePath")!;
        var mspRemaining = mspCmd.Remaining([mspFilePath]);
        Assert.All(mspRemaining, r => Assert.Equal(ParameterNeed.Optional, r.Need));
    }

    [Fact]
    public void PackageFilePathsWithLiteralDollarSignsExpandAgainstDirFilesAndRoundTrip()
    {
        var msixStep = StepCatalog.Create("msix-install", new Dictionary<string, string>
        {
            ["PackagePath"] = "Sub/Portal`$Prod.msix",
            ["Dependencies"] = "Dep$1.msix",
        });
        var emittedMsix = string.Join('\n', StepEmitter.Emit(msixStep, includeComment: false));
        Assert.Contains("\"$($adtSession.DirFiles)\\Sub\\Portal`$Prod.msix\"", emittedMsix, StringComparison.Ordinal);
        Assert.Contains("\"$($adtSession.DirFiles)\\Dep`$1.msix\"", emittedMsix, StringComparison.Ordinal);

        var exeStep = StepCatalog.Create("exe", new Dictionary<string, string>
        {
            ["FilePath"] = @"Sub\Setup`$Prod.exe",
            ["ArgumentList"] = "/S",
        });
        var emittedExe = string.Join('\n', StepEmitter.Emit(exeStep, includeComment: false));
        Assert.Contains("\"$($adtSession.DirFiles)\\Sub\\Setup`$Prod.exe\"", emittedExe, StringComparison.Ordinal);

        var project = ProjectFactory.CreateEmpty();
        project.App.Name = "Portal";
        project.Install.Main.Add(msixStep);
        project.Install.Main.Add(exeStep);
        var script = ScriptGenerator.Generate(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));

        var imported = ScriptImporter.ImportText(script);
        Assert.Equal("Sub\\Portal`$Prod.msix", imported.Project.Install.Main[0].Get("PackagePath"));
        Assert.Equal("Dep$1.msix", imported.Project.Install.Main[0].Get("Dependencies"));
        Assert.Equal("Sub\\Setup`$Prod.exe", imported.Project.Install.Main[1].Get("FilePath"));
    }

    [Fact]
    public void RegistryImportHandlesValuesMatchingTheirOwnNameAndAllUsersMultiStringRoundTrips()
    {
        const string reg = "Windows Registry Editor Version 5.00\r\n\r\n"
            + "[HKEY_CURRENT_USER\\Software\\Contoso]\r\n"
            + "\"Same\"=\"Same\"\r\n"
            + "\"PrefixName\"=\"Prefix \r\nNext\"\r\n"
            + "\"EmptyList\"=hex(7):00,00\r\n"
            + "\"SemiList\"=hex(7):61,00,3b,00,62,00,00,00,63,00,00,00,00,00\r\n";

        var entries = RegistryImport.Parse(reg);
        Assert.Equal(
            [("Same", "String", "Same"), ("PrefixName", "String", "Prefix \nNext"), ("EmptyList", "MultiString", ""), ("SemiList", "MultiString", "a;b\nc")],
            entries.Select(e => (e.Name, e.Type, e.Value)));

        var project = ProjectFactory.CreateEmpty();
        project.App.Name = "Agent";
        foreach (var entry in entries)
        {
            project.Install.Main.Add(entry.ToStep(allUsers: true));
        }

        var script = ScriptGenerator.Generate(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));

        var reimported = ScriptImporter.ImportText(script);
        Assert.Equal(0, reimported.CustomStepCount);
        Assert.All(reimported.Project.Install.Main, s => Assert.Equal("set-reg-allusers", s.Type));
        var regenerated = ScriptGenerator.Generate(reimported.Project);
        Assert.Contains("-Name 'EmptyList' -Value ([string[]]@()) -Type MultiString", regenerated, StringComparison.Ordinal);
        Assert.Contains("-Name 'SemiList' -Value ([string[]]@('a;b', 'c')) -Type MultiString", regenerated, StringComparison.Ordinal);
    }

    [Fact]
    public void ExpandableStringsCollapseDoubledQuotesAlongsideBackticksAndPreserveUnrepresentableExpressionsAsScript()
    {
        const string doubledWithTick = "Start-ADTProcess -FilePath 'setup.exe' -ArgumentList \"/s /v\"\"/qn KEY=`$1\"\" /dir=\"\"$name\"\"\"";
        var imported = ImportTemplate(TestPaths.V4Template, doubledWithTick, "$name = 'Agent'");
        var exeStep = Assert.Single(imported.Project.Install.Main);
        Assert.Equal("exe", exeStep.Type);

        var emittedArg = StepEmitter.GetInvocation(exeStep)!.Value.Parameters.Single(p => p.Name == "ArgumentList").Value;
        using (var ps = PowerShell.Create(InitialSessionState.CreateDefault2()))
        {
            var originalEval = Assert.Single(ps.AddScript("$name = 'Agent'\n\"/s /v\"\"/qn KEY=`$1\"\" /dir=\"\"$name\"\"\"").Invoke<string>());
            ps.Commands.Clear();
            var emittedEval = Assert.Single(ps.AddScript($"$name = 'Agent'\n{emittedArg}").Invoke<string>());
            Assert.Equal(originalEval, emittedEval);
        }

        // Here-strings keep "" as two quotes even when backticks and variables are present.
        var psd1 = Psd1Reader.Read("@{\nText = @\"\nhello \"\"world\"\" `$1\n\"@\n}");
        Assert.Equal("hello \"\"world\"\" $1", Psd1Reader.GetString(psd1, "Text"));

        // Multi-line subexpressions and automatic variables like $? cannot be re-emitted by Ps.Quote, so they stay PowerShell.
        const string multiLineSubExpr = "Write-ADTLogEntry -Message \"Count: $(\r\n    1 + 2\r\n)\"\r\n## Next\r\nWrite-ADTLogEntry -Message \"Ok: $?\"";
        var keptAsScript = ImportTemplate(TestPaths.V4Template, multiLineSubExpr).Project.Install.Main;
        Assert.All(keptAsScript, s => Assert.Equal("custom", s.Type));
    }

    [Fact]
    public void V3VariableRenamingHandlesEvenBackticksAndColonsAfterBracedVariables()
    {
        Assert.Equal(
            "a`$dirFiles b``$($adtSession.DirFiles) $($adtSession.AppName): ready $dirFiles:other",
            V3CommandMap.RenameVariablesInText("a`$dirFiles b``$dirFiles ${appName}: ready $dirFiles:other"));

        // Top-of-script variable preceded by an escaped literal backtick is still detected and carried over.
        var result = ImportTemplate(
            TestPaths.V4Template,
            "Start-ADTProcess -FilePath 'setup.exe' -ArgumentList \"``$licenceKey\"",
            "$licenceKey = 'XYZ-999'");
        var carried = Assert.Single(result.Project.Install.Pre);
        Assert.Equal("custom", carried.Type);
        Assert.Equal("$licenceKey = 'XYZ-999'", carried.Get("Script"));
    }

    [Fact]
    public void EmptyOrWhitespaceArgumentsAndPaddedRegistryNamesStayInScriptStepsInsteadOfDroppingParameters()
    {
        const string commands = """
            ## Delete only the default value of the registry key
            Remove-ADTRegistryKey -LiteralPath 'HKLM:\SOFTWARE\Contoso' -Name ''
            ## Delete a value whose name has outer spaces
            Remove-ADTRegistryKey -LiteralPath 'HKLM:\SOFTWARE\Contoso' -Name ' Padded '
            ## Delete the default value for all users
            Invoke-ADTAllUsersRegistryAction -ScriptBlock {
                Remove-ADTRegistryKey -LiteralPath 'HKCU\Software\Contoso' -Name '' -SID $_.SID
            }
            ## Override msiexec default parameters with an empty argument list
            Start-ADTMsiProcess -Action 'Install' -FilePath 'agent.msi' -ArgumentList ''
            """;

        var imported = Assert.Single(ImportTemplate(TestPaths.V4Template, commands).Project.Install.Main);
        Assert.Equal("custom", imported.Type);
        var preserved = imported.Get("Script");
        Assert.Contains("Remove-ADTRegistryKey -LiteralPath 'HKLM:\\SOFTWARE\\Contoso' -Name ''", preserved, StringComparison.Ordinal);
        Assert.Contains("Remove-ADTRegistryKey -LiteralPath 'HKLM:\\SOFTWARE\\Contoso' -Name ' Padded '", preserved, StringComparison.Ordinal);
        Assert.Contains("Remove-ADTRegistryKey -LiteralPath 'HKCU\\Software\\Contoso' -Name '' -SID $_.SID", preserved, StringComparison.Ordinal);
        Assert.Contains("Start-ADTMsiProcess -Action 'Install' -FilePath 'agent.msi' -ArgumentList ''", preserved, StringComparison.Ordinal);
    }

    [Fact]
    public void ReusedSplatHashtablesStayAsScriptWhileOverwrittenSplatKeysUseLatestValue()
    {
        // Reused splat variable must not be absorbed into a structured step that leaves the second call without $msiParams.
        const string reusedSplat = """
            $msiParams = @{ Action = 'Install'; FilePath = 'core.msi' }
            Start-ADTMsiProcess @msiParams
            $msiParams.FilePath = 'plugin.msi'
            Start-ADTMsiProcess @msiParams
            """;
        var reusedMain = ImportTemplate(TestPaths.V4Template, reusedSplat).Project.Install.Main;
        var customStep = Assert.Single(reusedMain);
        Assert.Equal("custom", customStep.Type);
        Assert.Contains("$msiParams = @{", customStep.Get("Script"), StringComparison.Ordinal);

        // Single-use splat whose key is overwritten before invocation imports cleanly with the latest value and bare flag.
        const string overwrittenKey = """
            $copyParams = @{ Path = $files; Destination = 'C:\Contoso' }
            $copyParams.Path = 'C:\Contoso\single.cfg'
            Copy-ADTFile @copyParams
            """;
        var singleUse = ImportTemplate(TestPaths.V4Template, overwrittenKey, "$files = 'a.cfg', 'b.cfg'").Project.Install.Main;
        var copyStep = Assert.Single(singleUse);
        Assert.Equal("copy-file", copyStep.Type);
        Assert.Equal(@"C:\Contoso\single.cfg", copyStep.Get("Path"));
        Assert.Equal(string.Empty, copyStep.Get(StepCatalog.BareVariables));
    }

    [Fact]
    public void StepConditionsPreserveSplatsDynamicArgumentsAndThrowingGetProcessCalls()
    {
        const string script = """
            if (Test-ADTBattery @batteryArgs) {
                Write-ADTLogEntry -Message 'Splat condition'
            }
            if (Get-ADTApplication -Name 'Contoso' -NameMatch (Get-MatchKind)) {
                Write-ADTLogEntry -Message 'Dynamic match'
            }
            if (Get-Process -Name 'contoso' -ErrorAction Stop) {
                Write-ADTLogEntry -Message 'Throwing check'
            }
            if (Get-Process -Name 'contoso' -ErrorAction SilentlyContinue) {
                Write-ADTLogEntry -Message 'Silent check'
            }
            """;

        var steps = ImportTemplate(TestPaths.V4Template, script).Project.Install.Main;
        Assert.Equal(4, steps.Count);
        Assert.Equal(ConditionKind.Expression, steps[0].Condition.Kind);
        Assert.Contains("@batteryArgs", steps[0].Condition.Value, StringComparison.Ordinal);
        Assert.Equal(ConditionKind.Expression, steps[1].Condition.Kind);
        Assert.Contains("(Get-MatchKind)", steps[1].Condition.Value, StringComparison.Ordinal);
        Assert.Equal(ConditionKind.Expression, steps[2].Condition.Kind);
        Assert.Contains("-ErrorAction Stop", steps[2].Condition.Value, StringComparison.Ordinal);
        Assert.Equal(ConditionKind.ProcessRunning, steps[3].Condition.Kind);
        Assert.Equal("contoso", steps[3].Condition.Value);
    }

    [Fact]
    public void V3ImportTranslatesServiceWaitSecondsMsiProductCodePathsAndCloseAppsInScriptBlocks()
    {
        const string v3Steps = """
            Stop-ServiceAndDependencies -Name 'ContosoSvc' -PendingStatusWait 45
            Start-ServiceAndDependencies -Name 'ContosoSvc' -PendingStatusWait 30
            ## Custom block exercising RewriteV3
            if ($customFlag) {
                Execute-MSI -Action 'Uninstall' -Path '{11111111-2222-3333-4444-555555555555}'
                Execute-Process -Path 'setup.exe' -WaitForMsiExec -MsiExecWaitTime 120
                Stop-ServiceAndDependencies -Name 'ContosoSvc' -PendingStatusWait 45
                Show-InstallationWelcome -CloseApps 'excel,winword=Microsoft Word'
            }
            """;

        var result = ImportTemplate(TestPaths.V3Template, v3Steps, "$customFlag = $true");
        var main = result.Project.Install.Main;
        Assert.Equal(["stop-service", "start-service", "custom"], main.Select(s => s.Type));
        Assert.Equal("45", main[0].Get("PendingStatusWait"));
        Assert.Equal("30", main[1].Get("PendingStatusWait"));

        var rewritten = main[2].Get("Script");
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(rewritten));
        Assert.Contains("Start-ADTMsiProcess -Action 'Uninstall' -ProductCode '{11111111-2222-3333-4444-555555555555}'", rewritten, StringComparison.Ordinal);
        Assert.Contains("-MsiExecWaitTime ([System.TimeSpan]::FromSeconds(120))", rewritten, StringComparison.Ordinal);
        Assert.Contains("-PendingStatusWait ([System.TimeSpan]::FromSeconds(45))", rewritten, StringComparison.Ordinal);
        Assert.Contains("Show-ADTInstallationWelcome -CloseProcesses 'excel', @{ Name = 'winword'; Description = 'Microsoft Word' }", rewritten, StringComparison.Ordinal);
    }

    [Fact]
    public void ImportingConfigPsd1PreservesTranslucentUnquotedHexAccentColours()
    {
        var folder = TestPaths.CreateToolkit();
        try
        {
            var cfgPath = Path.Combine(folder, "Config", "config.psd1");
            var cfgText = File.ReadAllText(cfgPath)
                .Replace("FluentAccentColor = $null", "FluentAccentColor = 0x800078D4");
            File.WriteAllText(cfgPath, cfgText);

            var imported = ScriptImporter.ImportFolder(folder);
            Assert.Equal("#800078D4", imported.Project.Toolkit.FluentAccentColor);
        }
        finally
        {
            TestPaths.TryDeleteDirectory(folder);
        }
    }

    private static void WriteStream(RootStorage root, string name, byte[] bytes)
    {
        using var stream = root.CreateStream(name);
        stream.Write(bytes);
    }

    private static byte[] BuildColumns(params ushort[][] columns)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        foreach (var col in columns)
        {
            foreach (var cell in col)
            {
                w.Write(cell);
            }
        }

        return ms.ToArray();
    }
}
