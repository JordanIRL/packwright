using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Library;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;
using Packwright.Core.Workflow;

namespace Packwright.Core.Tests;

public sealed class PackagingLibraryAuditTests
{
    [Fact]
    public async Task TrailingSlashOnAnExtensionPathDoesNotDeleteTheStagedPackage()
    {
        var work = TestPaths.NewTempDirectory();
        var projectDir = Directory.CreateDirectory(Path.Combine(work, "Project")).FullName;
        var extDir = Directory.CreateDirectory(Path.Combine(projectDir, "PSAppDeployToolkit.Contoso")).FullName;
        File.WriteAllText(
            Path.Combine(extDir, "PSAppDeployToolkit.Contoso.psd1"),
            "@{ RootModule = 'PSAppDeployToolkit.Contoso.psm1'; ModuleVersion = '1.0.0' }\r\n");
        File.WriteAllText(
            Path.Combine(extDir, "PSAppDeployToolkit.Contoso.psm1"),
            "function Invoke-ContosoHelper { 'ok' }\r\n",
            new UTF8Encoding(true));

        var msiCopy = Path.Combine(projectDir, Path.GetFileName(TestPaths.Msi));
        File.Copy(TestPaths.Msi, msiCopy);

        var project = ProjectFactory.CreateFromInstaller(msiCopy, "Packaging team", "Contoso IT");
        project.Toolkit.Extensions.Add(extDir + Path.DirectorySeparatorChar);
        project.Signing.Enabled = true;
        project.Signing.Thumbprint = FakeSigner.Contoso.Thumbprint;

        var pwproj = Path.Combine(projectDir, "Contoso.pwproj");
        ProjectSerializer.Save(project, pwproj);
        Assert.Equal(@".\PSAppDeployToolkit.Contoso", project.Toolkit.Extensions.Single());

        // Also test building when a loaded or in-memory extension entry still carries a trailing slash.
        project.Toolkit.Extensions[0] = @".\PSAppDeployToolkit.Contoso\";
        var toolkit = TestPaths.CreateToolkit();
        var expectedSigned = SigningPlan.Expected(project, toolkit)
            .Where(f => SigningPlan.Includes(project, f.Group))
            .Select(f => f.Path)
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.Contains(@"Package\PSAppDeployToolkit.Contoso\PSAppDeployToolkit.Contoso.psm1", expectedSigned);

        var signer = new FakeSigner();
        var result = await PackageBuilder.BuildAsync(project, new BuildOptions
        {
            ToolkitPath = toolkit,
            OutputPath = Path.Combine(work, "Output"),
            Signer = signer,
        });

        Assert.True(File.Exists(Path.Combine(result.PackagePath, "Invoke-AppDeployToolkit.exe")));
        Assert.True(File.Exists(Path.Combine(result.PackagePath, "Invoke-AppDeployToolkit.ps1")));
        Assert.True(File.Exists(Path.Combine(result.PackagePath, "Files", Path.GetFileName(msiCopy))));
        Assert.True(File.Exists(Path.Combine(result.PackagePath, "PSAppDeployToolkit.Contoso", "PSAppDeployToolkit.Contoso.psm1")));
        Assert.True(File.Exists(result.IntuneWinFile));
        Assert.Equal(expectedSigned, result.SignedFiles.Order(StringComparer.Ordinal).ToList());
        Assert.True(ProjectFingerprint.Matches(project, result.Fingerprint));
    }

    [Fact]
    public void ReadingAPreviousPackageParsesItsScriptSafelyWithoutResolvingModulesOrManglingKeywords()
    {
        var work = TestPaths.NewTempDirectory();
        var prevRoot = Directory.CreateDirectory(Path.Combine(work, "ContosoSuite_1.9.0")).FullName;
        var prevPkg = Directory.CreateDirectory(Path.Combine(prevRoot, "Package")).FullName;
        File.WriteAllBytes(Path.Combine(prevPkg, IntuneArtifacts.SetupFile), [0x4D, 0x5A]);

        // External script includes 'using module' pointing to an unreachable path, 'configuration',
        // and keywords inside $adtSession string literals that ScriptSyntax.Restore must unmangle.
        File.WriteAllText(Path.Combine(prevPkg, "Invoke-AppDeployToolkit.ps1"), """
            using module \\127.0.0.1\unreachable-share\CustomModule.psm1
            configuration EndpointState
            {
            }
            $adtSession = @{
                AppVendor = 'Contoso Configuration Group'
                AppName = 'Endpoint Tool using TLS'
                AppVersion = '1.9.0'
            }
            """, new UTF8Encoding(true));

        var filesDir = Directory.CreateDirectory(Path.Combine(prevPkg, "Files")).FullName;
        File.Copy(TestPaths.Msi, Path.Combine(filesDir, "valid.msi"));
        var lockedMsiPath = Path.Combine(filesDir, "locked.msi");
        File.Copy(TestPaths.Msi, lockedMsiPath);
        var cycleJunction = Path.Combine(filesDir, "Loop");
        CreateJunction(cycleJunction, filesDir);

        try
        {
            using (var locked = new FileStream(lockedMsiPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var readWithTrailingSlash = PreviousPackage.Read(prevRoot + Path.DirectorySeparatorChar);
                Assert.Equal("Contoso Configuration Group", readWithTrailingSlash.Vendor);
                Assert.Equal("Endpoint Tool using TLS", readWithTrailingSlash.Name);
                Assert.Equal("1.9.0", readWithTrailingSlash.Version);
                Assert.Contains(readWithTrailingSlash.Msis, m => m.ProductCode.Length > 0);
            }

            // Fallback name when $adtSession omits AppName uses the build folder name rather than "" or "Package".
            File.WriteAllText(Path.Combine(prevPkg, "Invoke-AppDeployToolkit.ps1"), "$adtSession = @{ AppVersion = '1.9.0' }\r\n");
            Assert.Equal("ContosoSuite_1.9.0", PreviousPackage.Read(prevRoot + Path.DirectorySeparatorChar).Name);
            Assert.Equal("ContosoSuite_1.9.0", PreviousPackage.Read(prevPkg + Path.DirectorySeparatorChar).Name);

            // Re-preparing an upgrade test overwrites or deletes read-only files in Sandbox\Previous cleanly.
            var targetProject = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
            targetProject.Status.LastBuildId = Guid.NewGuid();
            var targetOut = Directory.CreateDirectory(Path.Combine(work, "TargetOut")).FullName;
            var targetPkg = Directory.CreateDirectory(Path.Combine(targetOut, "Package")).FullName;
            var targetSandbox = Directory.CreateDirectory(Path.Combine(targetOut, "Sandbox")).FullName;
            File.WriteAllBytes(Path.Combine(targetPkg, IntuneArtifacts.SetupFile), [0x4D, 0x5A]);
            File.WriteAllText(Path.Combine(targetPkg, "Invoke-AppDeployToolkit.ps1"), ScriptGenerator.Generate(targetProject));

            var prevStaging = Directory.CreateDirectory(Path.Combine(targetSandbox, UpgradeTest.PreviousFolderName)).FullName;
            var staleDetection = Path.Combine(prevStaging, DetectionTestGenerator.DetectionScriptFileName);
            File.WriteAllText(staleDetection, "stale");
            File.SetAttributes(staleDetection, FileAttributes.ReadOnly);
            var staleConfig = Path.Combine(prevStaging, "test-config.json");
            File.WriteAllText(staleConfig, "{}");
            File.SetAttributes(staleConfig, FileAttributes.ReadOnly);

            var launcher = UpgradeTest.Prepare(targetProject, prevRoot, targetPkg, targetSandbox);
            Assert.True(File.Exists(launcher));
            Assert.False(File.Exists(staleDetection));
            Assert.True((File.GetAttributes(staleConfig) & FileAttributes.ReadOnly) == 0);
        }
        finally
        {
            if (Directory.Exists(cycleJunction))
            {
                Directory.Delete(cycleJunction, recursive: false);
            }
        }
    }

    [Fact]
    public async Task ReadOnlyTargetsAreReplacedCleanlyAcrossStagingArchivesCleanupAndRemediations()
    {
        var work = TestPaths.NewTempDirectory();

        // 1. FileTree.Copy overwrites an existing read-only destination and leaves it writable.
        var srcFile = Path.Combine(work, "src.txt");
        var dstFile = Path.Combine(work, "dst.txt");
        File.WriteAllText(srcFile, "fresh");
        File.WriteAllText(dstFile, "old-readonly");
        File.SetAttributes(dstFile, FileAttributes.ReadOnly);
        FileTree.Copy(srcFile, dstFile);
        Assert.Equal("fresh", File.ReadAllText(dstFile));
        Assert.Equal(0, (int)(File.GetAttributes(dstFile) & FileAttributes.ReadOnly));

        // 2. FileTree.Delete is idempotent for missing folders and unlinks read-only junctions without deleting targets.
        FileTree.Delete(Path.Combine(work, "does-not-exist"));
        var protectedDir = Directory.CreateDirectory(Path.Combine(work, "ProtectedTarget")).FullName;
        var protectedFile = Path.Combine(protectedDir, "keep.txt");
        File.WriteAllText(protectedFile, "keep");
        var junction = Path.Combine(work, "ReadOnlyJunction");
        CreateJunction(junction, protectedDir);
        var junctionInfo = new DirectoryInfo(junction);
        junctionInfo.Attributes |= FileAttributes.ReadOnly;
        FileTree.Delete(junction);
        Assert.False(Directory.Exists(junction));
        Assert.True(File.Exists(protectedFile));

        // 3. IntuneWinPacker.CreateAsync replaces an existing read-only .intunewin archive.
        var pkgSrc = Directory.CreateDirectory(Path.Combine(work, "PkgSrc")).FullName;
        File.WriteAllText(Path.Combine(pkgSrc, "setup.exe"), "MZ");
        var packOut = Directory.CreateDirectory(Path.Combine(work, "PackOut")).FullName;
        var existingArchive = Path.Combine(packOut, "setup.intunewin");
        File.WriteAllText(existingArchive, "readonly-placeholder");
        File.SetAttributes(existingArchive, FileAttributes.ReadOnly);
        var createdArchive = await IntuneWinPacker.CreateAsync(pkgSrc, "setup.exe", packOut, "Contoso");
        Assert.Equal(existingArchive, createdArchive);
        Assert.Equal("setup.exe", IntuneWinPacker.ReadMetadata(createdArchive).SetupFile);

        // 4. OutputCleanup.Clean removes read-only retired archives.
        var cleanupProject = ProjectFactory.CreateEmpty();
        cleanupProject.App.Vendor = "Contoso";
        cleanupProject.App.Name = "Agent";
        cleanupProject.App.Version = "2.0";
        var intuneDir = Directory.CreateDirectory(Path.Combine(work, "IntuneClean")).FullName;
        var oldReadOnlyArchive = Path.Combine(intuneDir, "Contoso_Agent_1.0.intunewin");
        var currentArchive = Path.Combine(intuneDir, "Contoso_Agent_2.0.intunewin");
        File.WriteAllText(oldReadOnlyArchive, "old");
        File.SetAttributes(oldReadOnlyArchive, FileAttributes.ReadOnly);
        File.WriteAllText(currentArchive, "current");
        Assert.Equal(1, OutputCleanup.Clean(cleanupProject, intuneDir, Path.Combine(work, "NoSandbox"), "Contoso_Agent_2.0.intunewin", Guid.NewGuid()));
        Assert.False(File.Exists(oldReadOnlyArchive));
        Assert.True(File.Exists(currentArchive));

        // 5. RemediationLibrary.Save replaces read-only scripts, Remediation.json, and stale Publish-Result.json.
        var remRoot = Directory.CreateDirectory(Path.Combine(work, "RemLibrary")).FullName;
        var remProject = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var plan = RemovalPlan.For(remProject);
        var builtRem = Directory.CreateDirectory(Path.Combine(work, "BuiltRem")).FullName;
        RemovalRemediation.WriteTo(builtRem, remProject, plan);
        var savedFolder = RemediationLibrary.Save(remRoot, builtRem, plan)!;

        var staleManualResult = Path.Combine(savedFolder, IntunePublisher.ResultName);
        File.WriteAllText(staleManualResult, """{"error":"cancelled"}""");
        foreach (var file in Directory.GetFiles(savedFolder))
        {
            File.SetAttributes(file, FileAttributes.ReadOnly);
        }

        remProject.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "notes" });
        var updatedPlan = RemovalPlan.For(remProject);
        RemovalRemediation.WriteTo(builtRem, remProject, updatedPlan);
        var resavedFolder = RemediationLibrary.Save(remRoot, builtRem, updatedPlan);
        Assert.Equal(savedFolder, resavedFolder);
        Assert.False(File.Exists(staleManualResult));
    }

    [Fact]
    public async Task ALockedFileInsideThePreviousPackageRaisesPackageInUseAndRollsBackCleanly()
    {
        using var output = TestPaths.Temp();
        var package = Directory.CreateDirectory(Path.Combine(output, "Package")).FullName;
        var lockedChild = Path.Combine(package, "in-use.txt");
        File.WriteAllText(lockedChild, "keep-me");

        FileStream? openFile = null;
        var progress = new ProgressCallback(line =>
        {
            if (openFile is null && line.StartsWith("Wrote Windows Sandbox", StringComparison.Ordinal))
            {
                openFile = new FileStream(lockedChild, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
        });

        try
        {
            await Assert.ThrowsAsync<PackageInUseException>(() => PackageBuilder.BuildAsync(
                ProjectFactory.CreateFromInstaller(TestPaths.Msi),
                new BuildOptions { ToolkitPath = TestPaths.CreateToolkit(), OutputPath = output },
                progress));
            Assert.NotNull(openFile);
        }
        finally
        {
            openFile?.Dispose();
        }

        Assert.Equal("keep-me", File.ReadAllText(lockedChild));
        Assert.Equal([package], Directory.GetFileSystemEntries(output));
    }

    [Fact]
    public void SavingAnUnnamedRemovalRemediationReusesItsLibraryFolderAcrossBuilds()
    {
        var root = TestPaths.NewTempDirectory();
        var built = TestPaths.NewTempDirectory();

        var templateProject = ProjectFactory.CreateForRemoval();
        templateProject.Uninstall.Main.Add(StepCatalog.Create("msi", new Dictionary<string, string>
        {
            ["Action"] = "Uninstall",
            ["ProductCode"] = "{11111111-2222-3333-4444-555555555555}",
        }));
        RemovalRemediation.WriteTo(built, templateProject, RemovalPlan.For(templateProject));

        // A default RemovalPlan has an empty AppName; saving it repeatedly must reuse the same folder.
        var emptyNamePlan = new RemovalPlan();
        Assert.Empty(emptyNamePlan.AppName);
        var firstEmpty = RemediationLibrary.Save(root, built, emptyNamePlan)!;
        var secondEmpty = RemediationLibrary.Save(root, built, emptyNamePlan)!;
        Assert.Equal(firstEmpty, secondEmpty);
        Assert.Equal(firstEmpty, RemediationLibrary.FolderFor(root, emptyNamePlan));

        // Distinct punctuation-only app names whose SafeFileName is empty still get separate folders and keep them.
        var plusProject = ProjectFactory.CreateForRemoval();
        plusProject.App.Name = "+++";
        plusProject.Uninstall.Main.Add(StepCatalog.Create("uninstall-app", new Dictionary<string, string> { ["Name"] = "+++" }));
        var plusPlan = RemovalPlan.For(plusProject);
        RemovalRemediation.WriteTo(built, plusProject, plusPlan);
        var plusFolder = RemediationLibrary.Save(root, built, plusPlan)!;
        Assert.Equal(plusFolder, RemediationLibrary.Save(root, built, plusPlan));

        var queryProject = ProjectFactory.CreateForRemoval();
        queryProject.App.Name = "???";
        queryProject.Uninstall.Main.Add(StepCatalog.Create("uninstall-app", new Dictionary<string, string> { ["Name"] = "???" }));
        var queryPlan = RemovalPlan.For(queryProject);
        RemovalRemediation.WriteTo(built, queryProject, queryPlan);
        var queryFolder = RemediationLibrary.Save(root, built, queryPlan)!;
        Assert.NotEqual(plusFolder, queryFolder);
        Assert.Equal(queryFolder, RemediationLibrary.Save(root, built, queryPlan));

        Assert.Equal(3, RemediationLibrary.List(root).Count);
    }

    [Fact]
    public void RemediationScriptsHashNormalizesSignaturesInUtf16AndXmlFiles()
    {
        var signed1 = File.ReadAllText(Path.Combine(TestPaths.Fixtures, "Signed", "signed-1.ps1")).ReplaceLineEndings("\r\n");
        var signed2 = File.ReadAllText(Path.Combine(TestPaths.Fixtures, "Signed", "signed-2.ps1")).ReplaceLineEndings("\r\n");

        string WriteUtf16Folder(string detect, string remediate)
        {
            var dir = TestPaths.NewTempDirectory();
            var utf16Bom = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
            File.WriteAllText(Path.Combine(dir, RemovalRemediation.DetectionFile), detect, utf16Bom);
            File.WriteAllText(Path.Combine(dir, RemovalRemediation.RemediationFile), remediate, utf16Bom);
            return RemediationLibrary.ScriptsHash(dir);
        }

        Assert.Equal(WriteUtf16Folder(signed1, signed1), WriteUtf16Folder(signed2, signed2));

        // Convert a real Authenticode signature block to .ps1xml comment syntax and check SignerId matches.
        var bare = ScriptSigning.WithoutSignature(signed1);
        var sigLines = signed1[bare.Length..].Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var xmlSig = string.Join("\r\n", sigLines.Select(l =>
            l == "# SIG # Begin signature block" ? "<!-- SIG # Begin signature block -->"
            : l == "# SIG # End signature block" ? "<!-- SIG # End signature block -->"
            : $"<!-- {l[2..]} -->"));
        var xmlText = "<Types />\r\n" + xmlSig + "\r\n";

        Assert.Equal("<Types />", ScriptSigning.WithoutSignature(xmlText));
        Assert.Equal(ScriptSigning.SignerId(signed1), ScriptSigning.SignerId(xmlText));
    }

    [Fact]
    public void Psd1PatcherHandlesInlineBlockCommentsNextLineValuesAndTrailingCommaArrays()
    {
        const string psd1 = """
            @{ <# Header block comment opening on root brace line
                UI = @{
                    DialogStyle = 'FakeInsideComment'
                }
            #>
                Toolkit = <# inline comment before brace #> @{
                    <# comment before key #> CompanyName =
                        'Old Company'
                    <# multi-line block comment opening on an earlier line
                    and closing right before a patched key #> CompressLogs = $false
                    Items = 'alpha',
                        # comment between items
                        'beta'
                }
                <# first closed #> <# second stays open across lines
                UI = @{
                    DialogStyle = 'AlsoInsideComment'
                }
                #>
                UI =
                @{ <# multi-line comment starting on Allman brace line
                    DialogStyle = 'FakeInsideBraceComment'
                #>
                    DialogStyle =
                        'Fluent'
                }
                CloseAppsPrompt = @{
                    CustomMessage =
            @'
            Old multiline here-string
            } with brace
            '@
                }
            }
            """;

        var patched = Psd1Patcher.Apply(psd1, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Toolkit.CompanyName"] = "'Contoso IT'",
            ["Toolkit.CompressLogs"] = "$true",
            ["Toolkit.Items"] = "@('one', 'two')",
            ["UI.DialogStyle"] = "'Classic'",
            ["CloseAppsPrompt.CustomMessage"] = Ps.DataString("Updated welcome note"),
        }, out var notFound);

        Assert.Empty(notFound);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(patched));

        var parsed = Psd1Reader.Read(patched);
        Assert.Equal("Contoso IT", Psd1Reader.GetString(parsed, "Toolkit.CompanyName"));
        Assert.Equal(true, Psd1Reader.GetBool(parsed, "Toolkit.CompressLogs"));
        Assert.Equal("Classic", Psd1Reader.GetString(parsed, "UI.DialogStyle"));
        Assert.Equal("Updated welcome note", Psd1Reader.GetString(parsed, "CloseAppsPrompt.CustomMessage"));
    }

    [Fact]
    public void ToolkitLibraryRejectsInvalidVersionFolderNamesAndReservedDeviceEntriesInArchives()
    {
        var work = TestPaths.NewTempDirectory();
        var lib = new ToolkitLibrary(Path.Combine(work, "Library"));

        foreach (var badVersion in new[] { "4.1.8*", "4.1.8.", "CON", "LPT1" })
        {
            var fakeDir = Directory.CreateDirectory(Path.Combine(work, Guid.NewGuid().ToString("N"))).FullName;
            var moduleDir = Directory.CreateDirectory(Path.Combine(fakeDir, "PSAppDeployToolkit")).FullName;
            File.WriteAllBytes(Path.Combine(fakeDir, "Invoke-AppDeployToolkit.exe"), [0x4D, 0x5A]);
            File.WriteAllText(Path.Combine(moduleDir, "PSAppDeployToolkit.psd1"), $"@{{ ModuleVersion = '{badVersion}' }}");

            Assert.Throws<InvalidDataException>(() => lib.Import(fakeDir));
        }

        foreach (var badEntry in new[] { "Files/CON.txt", "NUL/payload.bin", "SupportFiles/aux" })
        {
            var zipPath = Path.Combine(work, Guid.NewGuid().ToString("N") + ".zip");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                using var stream = zip.CreateEntry(badEntry).Open();
                stream.Write("bad"u8);
            }

            Assert.Throws<InvalidDataException>(() => ToolkitLibrary.ExtractArchive(zipPath, Path.Combine(work, "Dest")));
        }
    }

    [Fact]
    public void StepGroupCheckFindsMissingFilesInsideAnAddedFolderAndBlocksPathTraversal()
    {
        using var work = TestPaths.Temp();
        var outsideFile = Path.Combine(work, "outside.txt");
        File.WriteAllText(outsideFile, "secret");

        var driversDir = Directory.CreateDirectory(Path.Combine(work, "Drivers")).FullName;
        File.WriteAllText(Path.Combine(driversDir, "present.inf"), "inf");
        File.WriteAllText(Path.Combine(driversDir, "My Tool.exe"), "MZ");

        var project = ProjectFactory.CreateEmpty();
        project.Files.Add(new PackageFile { SourcePath = driversDir, Folder = PackageFolder.Files, IsDirectory = true });

        // Present files inside the added folder (both quoted and unquoted) report no missing files.
        Assert.Empty(StepGroupCheck.Files(project, StepGroupTests.Make("custom", ("Script", """
            pnputil.exe /add-driver "$($adtSession.DirFiles)\Drivers\present.inf" /install
            & "$($adtSession.DirFiles)\Drivers\My Tool.exe" /quiet
            """))));
        Assert.Empty(StepGroupCheck.Files(project, StepGroupTests.Make("exe",
            ("FilePath", @"Drivers\My Tool.exe"),
            ("ArgumentList", @"/inf $($adtSession.DirFiles)\Drivers\present.inf"))));

        // Referencing the added folder itself unquoted in a script also passes.
        Assert.Empty(StepGroupCheck.Files(project, StepGroupTests.Make("custom", ("Script", @"Copy-Item $($adtSession.DirFiles)\Drivers C:\Temp -Recurse"))));

        // Missing files inside the added folder (quoted in script and unquoted in arguments) are caught.
        var missingInScript = Assert.Single(StepGroupCheck.Files(project, StepGroupTests.Make("custom",
            ("Script", "Copy-Item \"$($adtSession.DirFiles)\\Drivers\\missing.inf\" $envTemp"))));
        Assert.Equal(@"Drivers\missing.inf", missingInScript.File?.Path);

        var missingInArgs = Assert.Single(StepGroupCheck.Files(project, StepGroupTests.Make("exe",
            ("FilePath", @"Drivers\My Tool.exe"),
            ("ArgumentList", @"/config $($adtSession.DirFiles)\Drivers\Sub\missing.xml /quiet"))));
        Assert.Equal(@"Drivers\Sub\missing.xml", missingInArgs.File?.Path);

        // Parent traversal out of the added folder never probes host files outside Drivers.
        var traversal = Assert.Single(StepGroupCheck.Files(project, StepGroupTests.Make("exe",
            ("FilePath", @"Drivers\..\outside.txt"))));
        Assert.Equal(@"Drivers\..\outside.txt", traversal.File?.Path);
    }

    [Fact]
    public void StepGroupsAndSnippetsValidateEmptyStepsAndTrimWhitespaceAroundPrefixes()
    {
        using var work = TestPaths.Temp();

        var stepLibrary = new SavedLibrary<StepGroup>(Path.Combine(work, "StepGroups"), new StepGroupFormat());
        var emptyErr = Assert.Throws<InvalidOperationException>(() => stepLibrary.Save(new StepGroup { Name = "Empty", Steps = [] }));
        Assert.Contains("no steps", emptyErr.Message);

        var tooManySteps = Enumerable.Range(0, StepGroup.MaxSteps + 1)
            .Select(_ => StepGroupTests.Make("log", ("Message", "x")))
            .ToList();
        var maxErr = Assert.Throws<InvalidOperationException>(() => stepLibrary.Save(new StepGroup { Name = "Huge", Steps = tooManySteps }));
        Assert.Contains($"{StepGroup.MaxSteps}", maxErr.Message);

        // Snippet prefixes with surrounding whitespace are trimmed for conflict checks, insertion and serialization.
        var existing = new Snippet { Name = "First", Prefix = "  log  ", Script = "Write-Host 1" };
        Assert.Contains("already uses the prefix log", Snippet.PrefixProblem("LOG", [existing]));

        var edit = SnippetText.Insert("    log", 7, 0, existing);
        Assert.Equal("    Write-Host 1", edit.ApplyTo("    log"));

        var snippetLibrary = new SavedLibrary<Snippet>(Path.Combine(work, "Snippets"), new SnippetFormat());
        snippetLibrary.Save(existing);
        Assert.Equal("log", snippetLibrary.Find(existing.Id)!.Prefix);
    }

    [Fact]
    public void DeserializingProjectsAndReportsWithNullFieldsAndReparsePointsNeverThrows()
    {
        const string nullHeavyJson = """
            {
                "schemaVersion": 1,
                "app": {
                    "vendor": null,
                    "name": null,
                    "version": null,
                    "language": null,
                    "revision": null,
                    "scriptVersion": null,
                    "scriptAuthor": null,
                    "installName": null,
                    "installTitle": null,
                    "successExitCodes": null,
                    "rebootExitCodes": null,
                    "description": null,
                    "iconPath": null,
                    "darkIconPath": null,
                    "taskbarIconPath": null
                },
                "files": [
                    { "sourcePath": null, "subFolder": null }
                ],
                "experience": {
                    "welcomeCustomMessage": null,
                    "processesToClose": [{ "name": null, "description": null }],
                    "installWelcome": { "windowLocation": null },
                    "installProgress": { "statusMessage": null, "statusMessageDetail": null, "windowLocation": null },
                    "completionPrompt": { "message": null, "buttonText": null },
                    "restartPrompt": { "shutdownReasonText": null },
                    "wording": {
                        "welcomeCloseMessage": null,
                        "welcomeNoProcessesMessage": null,
                        "restartMessage": null,
                        "blockExecutionMessage": null
                    }
                },
                "install": {
                    "main": [
                        {
                            "type": null,
                            "note": null,
                            "values": { "FilePath": null },
                            "condition": { "kind": "fileExists", "value": null, "value2": null }
                        }
                    ]
                },
                "detection": {
                    "rules": [
                        {
                            "kind": "registry",
                            "path": null,
                            "item": null,
                            "value": null,
                            "productCode": null,
                            "productVersion": null,
                            "displayName": null,
                            "minimumVersion": null,
                            "publisherFilter": null,
                            "script": null
                        }
                    ]
                },
                "intune": {
                    "developer": null,
                    "owner": null,
                    "notes": null,
                    "informationUrl": null,
                    "privacyUrl": null,
                    "categories": null,
                    "scopeTags": null,
                    "installExperience": null,
                    "restartBehavior": null,
                    "deployMode": null,
                    "installCommandOverride": null,
                    "uninstallCommandOverride": null,
                    "outputFolder": null,
                    "returnCodes": [{ "code": 0, "type": null, "note": null }]
                },
                "toolkit": {
                    "version": null,
                    "dialogStyle": null,
                    "fluentAccentColor": null,
                    "fluentAccentColorDark": null,
                    "companyName": null,
                    "logPath": null,
                    "logPathNoAdminRights": null,
                    "logStyle": null,
                    "fileCopyMode": null,
                    "msiLoggingOptions": null,
                    "languageOverride": null,
                    "customLogName": null,
                    "bannerPath": null
                },
                "status": {
                    "lastBuildFingerprint": null,
                    "lastBuildOutput": null,
                    "previousPackage": null,
                    "lastTest": { "scenario": null, "fingerprint": null },
                    "lastUpgradeTest": { "previous": null, "previousFingerprint": null, "target": null }
                }
            }
            """;

        var project = ProjectSerializer.Deserialize(nullHeavyJson);
        Assert.Equal(string.Empty, project.Detection.Rules[0].Path);
        Assert.Equal(string.Empty, project.Install.Main[0].Get("FilePath"));

        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: false, checkGeneratedScript: false);
        _ = PackageWorkflow.Evaluate(project, issues);
        _ = Psd1Patcher.StringsPatches(project);
        _ = Psd1Patcher.LocalizedStringsPatches("@{}", project);
        _ = SandboxConfig.TestConfigJson(project);

        var toolkit = TestPaths.CreateToolkit();
        project.Toolkit.LanguageOverride = @"..\Config";
        var previewReq = DialogPreviewRequest.FromProject(project, DeploymentType.Install, darkMode: false, toolkit);
        Assert.Equal(@"..\Config", previewReq.Language);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(PsadtDialogPreviewWorker.Script));

        // PopulateRemovalFromInstaller places the uninstaller before custom leftover cleanup steps in Uninstall.Main.
        var removal = ProjectFactory.CreateForRemoval();
        removal.Uninstall.Main.Add(StepCatalog.Create("remove-leftovers", new Dictionary<string, string> { ["Folders"] = @"$envProgramData\Contoso" }));
        ProjectFactory.PopulateRemovalFromInstaller(removal, TestPaths.Msi);
        Assert.Equal(["msi", "remove-leftovers"], removal.Uninstall.Main.Select(s => s.Type).ToArray());

        // TestReport.Read sanitizes null SandboxInfo fields and ReadAll skips circular junctions under Results.
        var sandboxDir = TestPaths.NewTempDirectory();
        var runDir = Directory.CreateDirectory(Path.Combine(sandboxDir, "Results", "run-1")).FullName;
        var reportPath = Path.Combine(runDir, "results.json");
        File.WriteAllText(reportPath, """
            {
                "scenario": "Lifecycle",
                "checks": [{ "id": "a", "status": "passed" }],
                "runs": [],
                "leftovers": [],
                "sandbox": {
                    "windows": null,
                    "host": null,
                    "user": null,
                    "smartAppControl": null,
                    "realtimeScanning": null,
                    "internet": null,
                    "webView2": null,
                    "selfTest": { "outcome": null, "detail": null }
                }
            }
            """);
        var loop = Path.Combine(runDir, "Cycle");
        CreateJunction(loop, Path.Combine(sandboxDir, "Results"));
        try
        {
            var reports = TestReport.ReadAll(sandboxDir);
            var report = Assert.Single(reports);
            Assert.NotNull(report.Sandbox);
            Assert.Equal(string.Empty, report.Sandbox!.Windows);
            Assert.Equal(string.Empty, report.Sandbox.Internet);
            Assert.Equal(string.Empty, report.Sandbox.SelfTest!.Outcome);
            Assert.Equal(string.Empty, report.WindowsText);
        }
        finally
        {
            if (Directory.Exists(loop))
            {
                Directory.Delete(loop, recursive: false);
            }
        }
    }

    private sealed class ProgressCallback(Action<string> callback) : IProgress<string>
    {
        public void Report(string value) => callback(value);
    }

    private static void CreateJunction(string junctionPath, string targetPath)
    {
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{targetPath}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var proc = Process.Start(psi)!;
        proc.WaitForExit(10_000);
        Assert.Equal(0, proc.ExitCode);
    }
}
