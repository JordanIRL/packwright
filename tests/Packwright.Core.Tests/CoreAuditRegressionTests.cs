using System.IO.Compression;
using System.Management.Automation.Language;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;
using Packwright.Core.Workflow;

namespace Packwright.Core.Tests;

/// <summary>Regression tests for bugs found and fixed during the Core audit.</summary>
public class CoreAuditRegressionTests
{
    // ------------------------------------------------------------------ Models / Workflow / Validation

    [Fact]
    public void DeserializingNullStepConditionFallsBackToDefaultCondition()
    {
        var json = """
            {
              "app": { "name": "Contoso" },
              "install": {
                "main": [
                  { "type": "log", "values": { "Message": "hi" }, "condition": null }
                ]
              }
            }
            """;

        var project = ProjectSerializer.Deserialize(json);

        var step = Assert.Single(project.Install.Main);
        Assert.NotNull(step.Condition);
        Assert.Equal(ConditionKind.Always, step.Condition.Kind);
    }

    [Fact]
    public void RegistryTargetRejectsDoubleBackslashImmediatelyAfterHive()
    {
        Assert.False(RegistryTarget.Parse(@"HKLM\\SOFTWARE\Contoso").IsValid);
        Assert.True(RegistryTarget.Parse(@"HKLM\SOFTWARE\Contoso").IsValid);
    }

    [Fact]
    public void PackageWorkflowFormatsFutureDatesAsDayAndMonthInsteadOfWeekday()
    {
        var future = DateTimeOffset.Now.AddDays(3);
        var expected = $"on {future.ToLocalTime():d MMM}";

        Assert.Equal(expected, PackageWorkflow.When(future));
    }

    [Fact]
    public void ValidatorCatchesDuplicatePackageFileTargetsWithoutCheckingDisk()
    {
        var project = new PackageProject();
        project.App.Name = "Contoso";
        project.Files.Add(new PackageFile { SourcePath = @"C:\nonexistent\a.exe", Folder = PackageFolder.Files, SubFolder = "sub" });
        project.Files.Add(new PackageFile { SourcePath = @"C:\other\a.exe", Folder = PackageFolder.Files, SubFolder = "sub" });

        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: false);

        Assert.Contains(issues, i => i.Area == IssueArea.Files && i.Severity == IssueSeverity.Error && i.Message.Contains("more than once", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ValidatorFlagsInvalidNumericAndExitCodeStepFields()
    {
        var project = new PackageProject();
        project.App.Name = "Contoso";

        var exe = StepCatalog.Create("exe");
        exe.Set("FilePath", "setup.exe");
        exe.Set("SuccessExitCodes", "0, bad");
        exe.Set("MsiExecWaitTime", "abc");
        project.Install.Main.Add(exe);

        var progress = StepCatalog.Create("progress");
        progress.Set("StatusBarPercentage", "not-a-number");
        project.Install.Main.Add(progress);

        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: false);

        Assert.Contains(issues, i => i.Message.Contains("Success exit codes", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(issues, i => i.Message.Contains("Max wait for msiexec", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(issues, i => i.Message.Contains("Percent complete", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ValidatorRejectsNonHttpIntuneUrls()
    {
        var project = new PackageProject();
        project.App.Name = "Contoso";
        project.Intune.InformationUrl = @"C:\local\info.html";
        project.Intune.PrivacyUrl = "javascript:alert(1)";

        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: false);

        Assert.Contains(issues, i => i.Area == IssueArea.Intune && i.Message.Contains("Information URL", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(issues, i => i.Area == IssueArea.Intune && i.Message.Contains("Privacy URL", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ScriptAnalyzerAcceptsUniqueParameterPrefixesAndFlagsAmbiguousOnes()
    {
        var unique = ScriptAnalyzer.Analyze("Start-ADTProcess -File 'setup.exe' -Arg '/S'");
        Assert.DoesNotContain(unique, i => i.Message.Contains("has no -File", StringComparison.OrdinalIgnoreCase)
            || i.Message.Contains("ambiguous", StringComparison.OrdinalIgnoreCase));

        var ambiguous = ScriptAnalyzer.Analyze("Start-ADTProcess -FilePath 'setup.exe' -W 'Normal'");
        Assert.Contains(ambiguous, i => i.Message.Contains("ambiguous", StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------ Catalog / Generation

    [Fact]
    public void DoubleQuoteEscapesBackticksWhenExpandingVariables()
    {
        var quoted = Ps.Quote(@"$envProgramFiles\Contoso`tail`");
        Assert.Equal("\"$envProgramFiles\\Contoso``tail``\"", quoted);

        var script = $"$x = {quoted}";
        Parser.ParseInput(script, out _, out var errors);
        Assert.Empty(errors);
    }

    [Fact]
    public void FormatCallDoesNotWrapSingleQuotedStringContainingCommaSpaceInArray()
    {
        var longMessage = new string('a', 140) + ", and more text";
        var lines = StepEmitter.FormatCall("Write-ADTLogEntry", [("Message", Ps.SingleQuote(longMessage))]);
        var text = string.Join('\n', lines);

        Assert.DoesNotContain("@(", text);
        Parser.ParseInput(text, out _, out var errors);
        Assert.Empty(errors);
    }

    [Fact]
    public void FormatCallWrapsMultiItemListsInArrayWhenSplatting()
    {
        var longArg = new string('x', 130);
        var lines = StepEmitter.FormatCall("Start-ADTProcess", [
            ("FilePath", Ps.SingleQuote(longArg)),
            ("SuccessExitCodes", "0, 3010"),
            ("ArgumentList", "'one', 'two'"),
        ]);
        var text = string.Join('\n', lines);

        Assert.Contains("SuccessExitCodes = @(0, 3010)", text);
        Assert.Contains("ArgumentList = @('one', 'two')", text);
        Parser.ParseInput(text, out _, out var errors);
        Assert.Empty(errors);
    }

    [Fact]
    public void MsixRemoveQuotesPackageNameSafelyInLogMessage()
    {
        var step = StepCatalog.Create("msix-remove");
        step.Set("PackageName", "Contoso.$app`1");

        var lines = StepEmitter.Emit(step);
        var script = string.Join('\n', lines);

        Assert.Contains("'Removing package [Contoso.$app`1] for all users.'", script);
        Parser.ParseInput(script, out _, out var errors);
        Assert.Empty(errors);
    }

    [Fact]
    public void SetRegistryKeyQuotesMalformedHexDWordInsteadOfEmittingUnquotedExpression()
    {
        var step = StepCatalog.Create("set-reg");
        step.Set("Key", @"HKLM:\SOFTWARE\Contoso");
        step.Set("Name", "Flags");
        step.Set("Type", "DWord");
        step.Set("Value", "0x1; Write-Host pwned");

        var script = string.Join('\n', StepEmitter.Emit(step));

        Assert.Contains("-Value '0x1; Write-Host pwned'", script);
        Parser.ParseInput(script, out _, out var errors);
        Assert.Empty(errors);
    }

    [Fact]
    public void PackageFilePathsContainingBackticksGenerateValidPowerShell()
    {
        var step = StepCatalog.Create("exe");
        step.Set("FilePath", @"sub`dir\app`1.exe");

        var script = string.Join('\n', StepEmitter.Emit(step));

        Assert.Contains("``dir\\app``1.exe", script);
        Parser.ParseInput(script, out _, out var errors);
        Assert.Empty(errors);
    }

    [Fact]
    public void RemoveLeftoversHandlesEmptyOnlySummaryAndTrailingBackslashInTaskPath()
    {
        var step = StepCatalog.Create("remove-leftovers");
        step.Set("EmptyFolders", @"$envProgramFiles\Contoso");
        step.Set("EmptyKeys", @"HKLM:\SOFTWARE\Contoso");

        var summary = StepCatalog.Get("remove-leftovers").GetSummary(step);
        Assert.Contains("1 empty folder", summary);
        Assert.Contains("1 empty registry key", summary);

        step.Set("Tasks", @"\Contoso\Updater\");
        var script = string.Join('\n', StepEmitter.Emit(step));

        Assert.Contains("-TaskPath '\\Contoso\\' -TaskName 'Updater'", script);
        Parser.ParseInput(script, out _, out var errors);
        Assert.Empty(errors);
    }

    [Fact]
    public void DetectionTestScriptDisposesRegistryKeysAndParsesFileDatesAsUtc()
    {
        var project = new PackageProject();
        project.App.Name = "Contoso";
        project.Detection.Rules.Add(new DetectionRule
        {
            Kind = DetectionKind.Msi,
            ProductCode = "{11111111-2222-3333-4444-555555555555}",
        });
        project.Detection.Rules.Add(new DetectionRule
        {
            Kind = DetectionKind.Registry,
            Path = @"HKLM\SOFTWARE\Contoso",
            Item = "Version",
            RegistryType = RegistryDetectionType.String,
            Value = "1.0",
        });
        project.Detection.Rules.Add(new DetectionRule
        {
            Kind = DetectionKind.File,
            Path = @"%ProgramFiles%\Contoso",
            Item = "app.exe",
            FileType = FileDetectionType.DateModified,
            Value = "2026-01-31 00:00",
        });

        var script = DetectionTestGenerator.Script(project);

        Assert.Contains("$base.Dispose()", script);
        Assert.Contains("$key.Dispose()", script);
        Assert.Contains("AssumeUniversal", script);
        Assert.Contains(@"\SysWOW64", script);
        Parser.ParseInput(script, out _, out var errors);
        Assert.Empty(errors);
    }

    [Fact]
    public void RemovalRemediationInitializesRemainingGuardsNullRuleAndHandlesCorruptShortcuts()
    {
        var project = new PackageProject();
        project.App.Name = "Contoso";
        project.App.Vendor = "Contoso Ltd";
        var uninstall = StepCatalog.Create("uninstall-app");
        uninstall.Set("Name", "Contoso");
        project.Uninstall.Main.Add(uninstall);

        var cleanup = StepCatalog.Create("remove-leftovers");
        cleanup.Set("Tasks", @"\Contoso\Updater\");
        project.Uninstall.Post.Add(cleanup);

        var plan = RemovalPlan.For(project);
        Assert.Contains(@"\Contoso\Updater", plan.Cleanup.Tasks);
        Assert.DoesNotContain(@"\Contoso\Updater\", plan.Cleanup.Tasks);

        var script = RemovalRemediation.RemediationScript(project, plan);

        Assert.Contains("$remaining = @()", script);
        Assert.Contains("if ($Copy.Rule -and $Copy.Rule.Arguments)", script);
        Assert.Contains("try { $target = [System.String]$shell.CreateShortcut($link.FullName).TargetPath } catch { continue }", script);
        Assert.Contains("finally { $runKey.Close() }", script);
        Parser.ParseInput(script, out _, out var errors);
        Assert.Empty(errors);
    }

    // ------------------------------------------------------------------ Analysis

    [Fact]
    public void MsiReaderReadsPropertiesFollowingAStringOver64KbFromARealMsi()
    {
        var dir = TestPaths.NewTempDirectory();
        try
        {
            var msiPath = Path.Combine(dir, "long-string.msi");
            var longValue = new string('L', 70_000);
            CreateMinimalMsi(msiPath, [
                ("AAA_Long", longValue),
                ("ProductName", "Contoso Long Test"),
                ("ProductVersion", "3.4.5"),
                ("ZZZ_After", "valAfter"),
            ]);

            var msi = MsiReader.Open(msiPath);

            Assert.Equal(longValue, msi.Get("AAA_Long"));
            Assert.Equal("Contoso Long Test", msi.Get("ProductName"));
            Assert.Equal("3.4.5", msi.Get("ProductVersion"));
            Assert.Equal("valAfter", msi.Get("ZZZ_After"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MsiReaderLoadStringTableHandlesTruncatedAndOverflowingLongStringsWithoutThrowing()
    {
        // Header: codepage 1252, longRefs = false.
        // Entry 1: len = 0, refs = 1 (long string marker) -> next 2 words hold huge length 0x7FFF_FFFF.
        ushort[] words = [1252, 0, 0, 1, 0xFFFF, 0x7FFF];
        var pool = new byte[words.Length * 2];
        Buffer.BlockCopy(words, 0, pool, 0, pool.Length);

        var (strings, _, _) = MsiReader.LoadStringTable(pool, []);
        Assert.Single(strings); // Only index 0 (null)
    }

    [Fact]
    public void CabinetExtractDisposesOpenStreamsAndWrapsCorruptDeflateData()
    {
        var cabBytes = CabWriter.Write([("a.txt", Encoding.ASCII.GetBytes("hello world"))], CabWriter.Method.MsZip);
        // Set invalid deflate block type (bits 1..2 = 11 -> 0x06) right after the MSZIP "CK" signature.
        var ckIndex = cabBytes.AsSpan().IndexOf("CK"u8);
        Assert.True(ckIndex >= 0);
        cabBytes[ckIndex + 2] = 0x06;

        var dir = TestPaths.NewTempDirectory();
        try
        {
            using var ms = new MemoryStream(cabBytes);
            var cab = Assert.Single(Cabinet.FindAll(ms));

            Assert.Throws<CompressedDataException>(() => cab.Extract(
                _ => true,
                e => File.Create(Path.Combine(dir, e.Name)),
                (_, s) => s.Dispose()));

            // If a FileStream handle leaked, deleting the partially written file would throw IOException.
            var extracted = Path.Combine(dir, "a.txt");
            if (File.Exists(extracted))
            {
                File.Delete(extracted);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PeInfoSurvivesTruncatedResourceSection()
    {
        var dir = TestPaths.NewTempDirectory();
        try
        {
            var exe = Path.Combine(dir, "truncated.exe");
            // Minimal PE with a .rsrc section whose SizeOfRawData exceeds file length.
            var bytes = new byte[0x200];
            bytes[0] = (byte)'M';
            bytes[1] = (byte)'Z';
            BitConverter.TryWriteBytes(bytes.AsSpan(0x3C), 0x80);
            bytes[0x80] = (byte)'P';
            bytes[0x81] = (byte)'E';
            // Machine = x64 (0x8664), NumberOfSections = 1, SizeOfOptionalHeader = 0x70
            BitConverter.TryWriteBytes(bytes.AsSpan(0x84), (ushort)0x8664);
            BitConverter.TryWriteBytes(bytes.AsSpan(0x86), (ushort)1);
            BitConverter.TryWriteBytes(bytes.AsSpan(0x94), (ushort)0x70);
            // Optional header magic PE32+ (0x20B)
            BitConverter.TryWriteBytes(bytes.AsSpan(0x98), (ushort)0x020B);
            // Section header at 0x98 + 0x70 = 0x108: ".rsrc"
            Encoding.ASCII.GetBytes(".rsrc").CopyTo(bytes.AsSpan(0x108));
            BitConverter.TryWriteBytes(bytes.AsSpan(0x108 + 16), 0x100000u); // SizeOfRawData beyond EOF
            BitConverter.TryWriteBytes(bytes.AsSpan(0x108 + 20), 0x180u);    // PointerToRawData
            File.WriteAllBytes(exe, bytes);

            using var stream = File.OpenRead(exe);
            var info = PeInfo.Read(stream);

            Assert.NotNull(info);
            Assert.Equal("x64", info.Architecture);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void InstallerAnalyzerHandlesZeroByteExecutableWithoutThrowing()
    {
        var dir = TestPaths.NewTempDirectory();
        try
        {
            var exe = Path.Combine(dir, "empty.exe");
            File.WriteAllBytes(exe, []);

            var analysis = InstallerAnalyzer.Analyze(exe);

            Assert.Equal(InstallerKind.Exe, analysis.Kind);
            Assert.Equal(InstallerFramework.Generic, analysis.Framework);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void InstallerAnalyzerNormalizesMsixBundleArchitectures()
    {
        var dir = TestPaths.NewTempDirectory();
        try
        {
            var bundle = Path.Combine(dir, "Contoso.msixbundle");
            using (var zip = ZipFile.Open(bundle, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("AppxMetadata/AppxBundleManifest.xml");
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write("""
                    <?xml version="1.0" encoding="utf-8"?>
                    <Bundle xmlns="http://schemas.microsoft.com/appx/2013/bundle">
                      <Identity Name="Contoso.App" Publisher="CN=Contoso Ltd" Version="2.0.0.0" />
                      <Packages>
                        <Package Type="application" Architecture="Neutral" Version="2.0.0.0" FileName="app.msix" />
                      </Packages>
                    </Bundle>
                    """);
            }

            var analysis = InstallerAnalyzer.Analyze(bundle);

            Assert.Equal(InstallerKind.Msix, analysis.Kind);
            Assert.Equal("x64", analysis.Architecture);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SwitchSuggestionsPreservesKnownAppUninstallSwitchesWhenPromotedToTested()
    {
        var analysis = new InstallerAnalysis();
        analysis.SwitchCandidates.Add(new SwitchCandidate
        {
            Install = "/S",
            Uninstall = "/UNINSTALL /SILENT",
            Source = SwitchSource.KnownApp,
            Confidence = Confidence.High,
            Reason = "Known app.",
        });

        SwitchSuggestions.Add(analysis, new SwitchCandidate
        {
            Install = "/S",
            Uninstall = "/WRONG",
            Source = SwitchSource.Tested,
            Confidence = Confidence.High,
            Reason = "Passed in Sandbox.",
        }, "Tested.");

        var candidate = Assert.Single(analysis.SwitchCandidates);
        Assert.Equal(SwitchSource.Tested, candidate.Source);
        Assert.Equal("/UNINSTALL /SILENT", candidate.Uninstall);
    }

    [Fact]
    public async Task WingetCatalogParsesTabSeparatedHeadersAndSkipsBlankQueries()
    {
        var output = "Name\tId\tVersion\nContoso\tContoso.App\t1.2.3\n";
        var ids = WingetCatalog.ParseSearchOutput(output);
        Assert.Equal(["Contoso.App"], ids);

        var digitsOnly = new InstallerAnalysis { ProductName = "2026 1234" };
        var result = await WingetCatalog.SearchWithWingetAsync(digitsOnly, CancellationToken.None);
        Assert.Empty(result);
    }

    // ------------------------------------------------------------------ Import

    [Fact]
    public void ScriptImporterImportsDialogBoxAssignmentAsDialogBoxStep()
    {
        var script = """
            $adtSession = @{ AppName = 'Contoso' }
            function Install-ADTDeployment
            {
                $adtSession.InstallPhase = 'Install'
                $dialogResult = Show-ADTDialogBox -Text 'Continue?' -Buttons 'OkCancel'
            }
            """;

        var result = ScriptImporter.ImportText(script);

        var step = Assert.Single(result.Project.Install.Main);
        Assert.Equal("dialog-box", step.Type);
        Assert.Equal("Continue?", step.Get("Text"));
        Assert.Equal("OkCancel", step.Get("Buttons"));
    }

    [Fact]
    public void ScriptImporterRespectsExplicitFalseOnCompletionNoWaitAndRestartNoCountdown()
    {
        var script = """
            $adtSession = @{ AppName = 'Contoso' }
            function Install-ADTDeployment
            {
                $adtSession.InstallPhase = 'Post-Install'
                Show-ADTInstallationPrompt -Message 'All done' -NoWait:$false
                Show-ADTInstallationRestartPrompt -NoCountdown:$false
            }
            """;

        var result = ScriptImporter.ImportText(script);

        Assert.True(result.Project.Experience.CompletionPrompt.Enabled);
        Assert.False(result.Project.Experience.CompletionPrompt.NoWait);
        Assert.True(result.Project.Experience.RestartPrompt.Enabled);
        Assert.False(result.Project.Experience.RestartPrompt.NoCountdown);
    }

    [Fact]
    public void ScriptImporterTreatsMixedCaseBooleanAndNullVariablesAsNonStringScalars()
    {
        var script = """
            $adtSession = @{
                AppName = 'Contoso'
                AppVendor = $Null
                RequireAdmin = $True
            }
            """;

        var result = ScriptImporter.ImportText(script);

        Assert.Equal("Contoso", result.Project.App.Name);
        Assert.Equal(string.Empty, result.Project.App.Vendor);
        Assert.True(result.Project.App.RequireAdmin);
    }

    [Fact]
    public void ScriptImporterWarnsOnUnknownSessionTableKeys()
    {
        var script = """
            $adtSession = @{
                AppName = 'Contoso'
                CustomSetting = 'abc'
                DeployAppScriptVersion = '4.1.8'
            }
            """;

        var result = ScriptImporter.ImportText(script);

        Assert.Contains(result.Messages, i => i.Severity == IssueSeverity.Warning && i.Message.Contains("CustomSetting", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Messages, i => i.Message.Contains("DeployAppScriptVersion", StringComparison.Ordinal));
    }

    [Fact]
    public void ScriptImporterRewritesV3ConfigureEdgeExtensionAndNestedRemovedParametersSafely()
    {
        var script = """
            Try {
                [String]$appName = 'Contoso'
                If ($deploymentType -ine 'Uninstall' -and $deploymentType -ine 'Repair') {
                    [String]$installPhase = 'Installation'
                    if ($true) {
                        Configure-EdgeExtension -Remove -ExtensionId 'abc'
                        Write-Log -Text 'Hi' -LogFileDirectory (Get-RegistryKey -Key 'HKLM\Software\Contoso')
                    }
                }
                ElseIf ($deploymentType -ieq 'Uninstall') {
                }
            }
            Catch { }
            """;

        var result = ScriptImporter.ImportText(script);

        var custom = Assert.Single(result.Project.Install.Main);
        Assert.Equal("custom", custom.Type);
        var body = custom.Get("Script");
        Assert.Contains("Remove-ADTEdgeExtension -ExtensionId 'abc'", body);
        Assert.DoesNotContain("-Remove", body);
        Assert.Contains("Write-ADTLogEntry -Message 'Hi'", body);
        Assert.DoesNotContain("LogFileDirectory", body);
        Parser.ParseInput(body, out _, out var errors);
        Assert.Empty(errors);
    }

    [Fact]
    public void Psd1ReaderFlattensArrayExpressions()
    {
        var data = Psd1Reader.Read("@{ Items = @('one', 'two', 'three') }");

        var items = Assert.IsType<object?[]>(data["Items"]);
        Assert.Equal(["one", "two", "three"], items);
    }

    // ------------------------------------------------------------------ Packaging

    [Fact]
    public void ToolkitLibraryOrdersReleaseBeforePrereleaseOfSameVersion()
    {
        var dir = TestPaths.NewTempDirectory();
        try
        {
            CreateFakeToolkit(Path.Combine(dir, "4.1.8-rc1"), "4.1.8", "rc1");
            CreateFakeToolkit(Path.Combine(dir, "4.1.8"), "4.1.8", string.Empty);

            var lib = new ToolkitLibrary(dir);
            var list = lib.List();

            Assert.Equal(["4.1.8", "4.1.8-rc1"], list.Select(t => t.Version).ToArray());
            Assert.Equal("4.1.8", lib.Latest(includePrerelease: true)?.Version);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ToolkitLibraryRemoveIgnoresRootAndSiblingDirectories()
    {
        var baseDir = TestPaths.NewTempDirectory();
        try
        {
            var root = Path.Combine(baseDir, "Toolkits");
            var sibling = Path.Combine(baseDir, "ToolkitsBackup");
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(sibling);
            File.WriteAllText(Path.Combine(sibling, "keep.txt"), "safe");

            var lib = new ToolkitLibrary(root);
            lib.Remove(new ToolkitInfo("root", root, false));
            lib.Remove(new ToolkitInfo("sibling", sibling, false));

            Assert.True(Directory.Exists(root));
            Assert.True(File.Exists(Path.Combine(sibling, "keep.txt")));
        }
        finally
        {
            Directory.Delete(baseDir, recursive: true);
        }
    }

    [Fact]
    public void ToolkitLibraryImportDoesNotDeleteInPlaceAndRejectsVersionTraversal()
    {
        var baseDir = TestPaths.NewTempDirectory();
        try
        {
            var root = Path.Combine(baseDir, "Toolkits");
            var existing = Path.Combine(root, "4.1.8");
            CreateFakeToolkit(existing, "4.1.8", string.Empty);

            var lib = new ToolkitLibrary(root);
            var reimported = lib.Import(existing);
            Assert.Equal("4.1.8", reimported.Version);
            Assert.True(File.Exists(Path.Combine(existing, "Invoke-AppDeployToolkit.exe")));

            var evil = Path.Combine(baseDir, "Evil");
            CreateFakeToolkit(evil, "..\\escaped", string.Empty);
            Assert.Throws<InvalidDataException>(() => lib.Import(evil));
        }
        finally
        {
            Directory.Delete(baseDir, recursive: true);
        }
    }

    [Fact]
    public async Task IntuneWinPackerRejectsTruncatedContentAndMismatchedIv()
    {
        var dir = TestPaths.NewTempDirectory();
        try
        {
            var src = Path.Combine(dir, "src");
            var outDir = Path.Combine(dir, "out");
            Directory.CreateDirectory(src);
            File.WriteAllText(Path.Combine(src, "setup.exe"), "payload");

            var archivePath = await IntuneWinPacker.CreateAsync(src, "setup.exe", outDir);

            // 1) Truncated content entry -> InvalidDataException (not ArgumentOutOfRangeException).
            var truncatedPath = Path.Combine(dir, "truncated.intunewin");
            File.Copy(archivePath, truncatedPath);
            using (var zip = ZipFile.Open(truncatedPath, ZipArchiveMode.Update))
            {
                zip.GetEntry(IntuneWinPacker.ContentEntry)!.Delete();
                var entry = zip.CreateEntry(IntuneWinPacker.ContentEntry, CompressionLevel.NoCompression);
                using var s = entry.Open();
                s.Write([1, 2, 3, 4]);
            }

            await Assert.ThrowsAsync<InvalidDataException>(() => IntuneWinPacker.ExtractAsync(truncatedPath, Path.Combine(dir, "ext1")));

            // 2) Metadata IV changed while MAC still matches content -> CryptographicException.
            var badIvPath = Path.Combine(dir, "bad-iv.intunewin");
            File.Copy(archivePath, badIvPath);
            using (var zip = ZipFile.Open(badIvPath, ZipArchiveMode.Update))
            {
                var metaEntry = zip.GetEntry(IntuneWinPacker.MetadataEntry)!;
                XDocument doc;
                using (var s = metaEntry.Open())
                {
                    doc = XDocument.Load(s);
                }

                var ivEl = doc.Descendants("InitializationVector").Single();
                var iv = Convert.FromBase64String(ivEl.Value);
                iv[0] ^= 0xFF;
                ivEl.Value = Convert.ToBase64String(iv);

                metaEntry.Delete();
                var replaced = zip.CreateEntry(IntuneWinPacker.MetadataEntry, CompressionLevel.NoCompression);
                using var s2 = replaced.Open();
                doc.Save(s2);
            }

            await Assert.ThrowsAsync<CryptographicException>(() => IntuneWinPacker.ExtractAsync(badIvPath, Path.Combine(dir, "ext2")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task IntuneWinPackerPreservesExistingArchiveWhenCreateIsCancelled()
    {
        var dir = TestPaths.NewTempDirectory();
        try
        {
            var src = Path.Combine(dir, "src");
            var outDir = Path.Combine(dir, "out");
            Directory.CreateDirectory(src);
            Directory.CreateDirectory(outDir);
            File.WriteAllText(Path.Combine(src, "setup.exe"), "payload");

            var existing = Path.Combine(outDir, "setup.intunewin");
            File.WriteAllText(existing, "previous-good-archive");

            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => IntuneWinPacker.CreateAsync(src, "setup.exe", outDir, ct: cts.Token));
            Assert.Equal("previous-good-archive", File.ReadAllText(existing));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PackageBuilderRejectsLeadingSpaceParentDirectoryTraversal()
    {
        var file = new PackageFile
        {
            SourcePath = @"C:\src\app.exe",
            Folder = PackageFolder.Files,
            SubFolder = @" ..\outside",
        };

        Assert.False(PackageBuilder.IsValidTarget(file));
    }

    [Fact]
    public void Psd1PatcherIgnoresTrailingCommentAfterInlineEmptyHashtable()
    {
        var psd1 = """
            @{
                Empty = @{} # nothing here
                UI = @{
                    DialogStyle = 'Fluent'
                }
            }
            """;

        var patched = Psd1Patcher.Apply(psd1, new Dictionary<string, string> { ["UI.DialogStyle"] = "'Classic'" }, out var notFound);

        Assert.Empty(notFound);
        Assert.Contains("DialogStyle = 'Classic'", patched);
    }

    [Fact]
    public void WindowsBuildParseReturnsNullWhenNumbersOverflowInt32()
    {
        Assert.Null(WindowsBuild.Parse("24H2, build 99999999999999.1"));
        Assert.Null(WindowsBuild.Parse("24H2, build 26100.99999999999999"));
    }

    [Fact]
    public void TestReportReadReturnsNullWhenAppsOrLogsAreNull()
    {
        var dir = TestPaths.NewTempDirectory();
        try
        {
            var nullApps = Path.Combine(dir, "null-apps.json");
            File.WriteAllText(nullApps, """{"checks":[],"runs":[],"leftovers":[],"apps":null,"logs":[]}""");
            Assert.Null(TestReport.Read(nullApps));

            var nullLogItem = Path.Combine(dir, "null-log-item.json");
            File.WriteAllText(nullLogItem, """{"checks":[],"runs":[],"leftovers":[],"apps":[],"logs":[null]}""");
            Assert.Null(TestReport.Read(nullLogItem));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void LeftoverAnalysisHandlesDuplicateEntriesWithoutThrowingAndStripsPublicDesktop()
    {
        var report = new TestReport
        {
            AppName = "Contoso",
            Leftovers =
            [
                @"C:\Program Files\Contoso\app.exe",
                @"C:\Program Files\Contoso\app.exe",
                @"C:\Users\Public\Desktop\Contoso.lnk",
                @"C:\Users\Public\Desktop\Contoso.lnk",
                "Service: ContosoSvc",
                "Service: ContosoSvc",
            ],
        };

        var analysis = LeftoverAnalysis.Analyze(report);

        Assert.Equal(3, analysis.LeftBehindCount);
        Assert.Contains(analysis.Groups.SelectMany(g => g.Items), i => i.Text.Contains(@"Public\Desktop\Contoso.lnk", StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------ helpers

    private static void CreateFakeToolkit(string dir, string moduleVersion, string prerelease)
    {
        var modDir = Path.Combine(dir, "PSAppDeployToolkit");
        Directory.CreateDirectory(modDir);
        File.WriteAllBytes(Path.Combine(dir, "Invoke-AppDeployToolkit.exe"), [0x4D, 0x5A]);
        var pre = prerelease.Length > 0 ? $"\n    Prerelease = '{prerelease}'" : string.Empty;
        File.WriteAllText(Path.Combine(modDir, "PSAppDeployToolkit.psd1"), $"@{{\n    ModuleVersion = '{moduleVersion}'{pre}\n}}\n");
    }

    private static void CreateMinimalMsi(string path, IReadOnlyList<(string Key, string Value)> properties)
    {
        const uint MsiDbOpenCreate = 3;
        const uint MsiModifyInsert = 1;

        ThrowOnMsiError(MsiOpenDatabase(path, new IntPtr(MsiDbOpenCreate), out var db));
        try
        {
            ThrowOnMsiError(MsiDatabaseOpenView(db, "CREATE TABLE `Property` (`Property` CHAR(72) NOT NULL, `Value` LONGCHAR NOT NULL PRIMARY KEY `Property`)", out var createView));
            try
            {
                ThrowOnMsiError(MsiViewExecute(createView, 0));
            }
            finally
            {
                MsiCloseHandle(createView);
            }

            ThrowOnMsiError(MsiDatabaseOpenView(db, "SELECT `Property`, `Value` FROM `Property`", out var insertView));
            try
            {
                ThrowOnMsiError(MsiViewExecute(insertView, 0));
                foreach (var (key, value) in properties)
                {
                    var rec = MsiCreateRecord(2);
                    try
                    {
                        ThrowOnMsiError(MsiRecordSetString(rec, 1, key));
                        ThrowOnMsiError(MsiRecordSetString(rec, 2, value));
                        ThrowOnMsiError(MsiViewModify(insertView, MsiModifyInsert, rec));
                    }
                    finally
                    {
                        MsiCloseHandle(rec);
                    }
                }
            }
            finally
            {
                MsiCloseHandle(insertView);
            }

            ThrowOnMsiError(MsiDatabaseCommit(db));
        }
        finally
        {
            MsiCloseHandle(db);
        }
    }

    [Fact]
    public void LzxDecoderRejectsZeroLengthBlocksAndNegativeRepeatOffsetsWithoutHanging()
    {
        // Zero-length uncompressed block (header=0, blockType=3, blockLength=0).
        byte[] zeroBlock = [0x00, 0x30, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        var i = 0;
        var zeroDecoder = new LzxDecoder(15, () => i < zeroBlock.Length ? zeroBlock[i++] : -1);
        Assert.Throws<CompressedDataException>(() => zeroDecoder.DecodeFrame(new byte[32]));

        // Uncompressed block sets _r0 = -100000, followed by verbatim block referencing repeat offset 0.
        var bytes = new List<byte>();
        var bitBuf = 0u;
        var bitCount = 0;
        void WriteBits(int value, int count)
        {
            for (var b = count - 1; b >= 0; b--)
            {
                bitBuf = (bitBuf << 1) | (uint)((value >> b) & 1);
                bitCount++;
                if (bitCount == 16)
                {
                    bytes.Add((byte)(bitBuf & 0xFF));
                    bytes.Add((byte)((bitBuf >> 8) & 0xFF));
                    bitBuf = 0;
                    bitCount = 0;
                }
            }
        }

        void FlushWord()
        {
            if (bitCount > 0)
            {
                WriteBits(0, 16 - bitCount);
            }
        }

        WriteBits(0, 1); // no intel E8
        WriteBits(3, 3); // uncompressed block
        WriteBits(2, 24); // block length = 2 (even)
        FlushWord();
        bytes.AddRange(BitConverter.GetBytes(-100000)); // _r0
        bytes.AddRange(BitConverter.GetBytes(1)); // _r1
        bytes.AddRange(BitConverter.GetBytes(1)); // _r2
        bytes.Add(0x41);
        bytes.Add(0x42);

        WriteBits(1, 3); // verbatim block
        WriteBits(4, 24); // block length = 4

        // Main literals [0..255]: all length 0 using pretree symbols 0 (code 0) and 18 (code 1).
        for (var s = 0; s < 20; s++)
        {
            WriteBits(s is 0 or 18 ? 1 : 0, 4);
        }

        for (var r = 0; r < 8; r++)
        {
            WriteBits(1, 1);
            WriteBits(12, 5); // 20 + 12 = 32 zeros
        }

        // Main matches [256..495]: symbols 256 & 257 get length 1 via pretree symbol 16 (code 0); rest 0 via 18 (code 1).
        for (var s = 0; s < 20; s++)
        {
            WriteBits(s is 16 or 18 ? 1 : 0, 4);
        }

        WriteBits(0, 1); // lens[256] = 1
        WriteBits(0, 1); // lens[257] = 1
        for (var r = 0; r < 7; r++)
        {
            WriteBits(1, 1);
            WriteBits(12, 5); // 7 * 32 = 224 zeros
        }

        WriteBits(1, 1);
        WriteBits(0, 5); // remaining 14 zeros

        // Secondary length tree [0..248]: all 0.
        for (var s = 0; s < 20; s++)
        {
            WriteBits(s is 0 or 18 ? 1 : 0, 4);
        }

        for (var r = 0; r < 8; r++)
        {
            WriteBits(1, 1);
            WriteBits(12, 5);
        }

        WriteBits(0, 1); // mainElement 256 => repeat offset _r0 = -100000
        FlushWord();

        var p = 0;
        var badOffsetDecoder = new LzxDecoder(15, () => p < bytes.Count ? bytes[p++] : -1);
        Assert.Throws<CompressedDataException>(() => badOffsetDecoder.DecodeFrame(new byte[32]));
    }

    [Fact]
    public void ScriptAnalyzerTreatsCommonSwitchParametersAsSwitchesForPositionalCalls()
    {
        Assert.Empty(ScriptAnalyzer.Analyze("Start-ADTProcess 'setup.exe' -Verbose"));
        Assert.Empty(ScriptAnalyzer.Analyze("Start-ADTProcess 'setup.exe' -Debug -WhatIf"));
    }

    [Fact]
    public void ToolkitLibraryInspectIgnoresCommentedModuleVersionAndSkipsStagingFolders()
    {
        var libraryRoot = TestPaths.NewTempDirectory();
        var template = TestPaths.CreateToolkit();
        var psd1 = Path.Combine(template, "PSAppDeployToolkit", "PSAppDeployToolkit.psd1");
        File.WriteAllText(psd1, "# ModuleVersion = '1.0.0'\r\n" + File.ReadAllText(psd1));

        var inspected = ToolkitLibrary.Inspect(template);
        Assert.NotNull(inspected);
        Assert.Equal("4.1.8", inspected!.Version);

        var lib = new ToolkitLibrary(libraryRoot);
        var imported = lib.Import(template);
        Assert.Equal("4.1.8", imported.Version);

        // A leftover staging directory is ignored by List().
        ToolkitLibrary.CopyDirectory(template, Path.Combine(libraryRoot, ".packwright-backup-stale"));
        var listed = lib.List();
        Assert.Single(listed);
        Assert.Equal("4.1.8", listed[0].Version);
    }

    [Fact]
    public void PackageWorkflowDescribesPackedHelpAndFlagsMissingMainUninstallStep()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        project.Files[0].Analysis!.SwitchCandidates.Insert(0, new SwitchCandidate
        {
            Label = "/silent",
            Install = "/silent",
            Uninstall = "/silent /uninstall",
            Confidence = Confidence.Medium,
            Source = SwitchSource.PackedHelp,
        });
        InstallerSwitches.SetInstallArguments(project, project.Files[0], "/silent");
        project.Uninstall.Main.Clear();
        project.Uninstall.Post.Add(StepCatalog.Create("log", new Dictionary<string, string> { ["Message"] = "Cleanup" }));

        var state = PackageWorkflow.Evaluate(project, ProjectValidator.Validate(project, checkFilesOnDisk: false, checkGeneratedScript: false));
        Assert.Contains("packed help", state.Steps.Single(s => s.Key == "installer").Summary);
        Assert.Equal(GuideState.Attention, state.Steps.Single(s => s.Key == "uninstall").State);
    }

    [Fact]
    public void ProjectValidatorWarnsWhenBannerImageIsMissingOnDisk()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Toolkit.BannerPath = Path.Combine(TestPaths.NewTempDirectory(), "missing-banner.png");

        var warning = Assert.Single(ProjectValidator.Validate(project), i => i.Area == IssueArea.Experience && i.Message.Contains("missing-banner.png"));
        Assert.Equal(IssueSeverity.Warning, warning.Severity);
        Assert.DoesNotContain(ProjectValidator.Validate(project, checkFilesOnDisk: false), i => i.Message.Contains("missing-banner.png"));
    }

    [Fact]
    public void SandboxPrepScriptHasNoSyntaxErrors()
    {
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(SandboxPrep.Script));
    }

    private static void ThrowOnMsiError(uint code)
    {
        if (code != 0)
        {
            throw new InvalidOperationException($"msi.dll returned error code {code}.");
        }
    }

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiOpenDatabase(string szDatabasePath, IntPtr szPersist, out uint phDatabase);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiDatabaseOpenView(uint hDatabase, string szQuery, out uint phView);

    [DllImport("msi.dll")]
    private static extern uint MsiViewExecute(uint hView, uint hRecord);

    [DllImport("msi.dll")]
    private static extern uint MsiViewModify(uint hView, uint eModifyMode, uint hRecord);

    [DllImport("msi.dll")]
    private static extern uint MsiCreateRecord(uint cParams);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiRecordSetString(uint hRecord, uint iField, string szValue);

    [DllImport("msi.dll")]
    private static extern uint MsiDatabaseCommit(uint hDatabase);

    [DllImport("msi.dll")]
    private static extern uint MsiCloseHandle(uint hAny);
}
