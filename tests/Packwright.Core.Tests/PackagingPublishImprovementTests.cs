using System.Diagnostics;
using System.IO.Compression;
using System.Management.Automation;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public sealed class PackagingPublishImprovementTests
{
    [Theory]
    [InlineData(".", "")]
    [InlineData("..", "")]
    [InlineData("...", "")]
    [InlineData(" . . ", "")]
    [InlineData("Contoso Inc.", "Contoso Inc")]
    [InlineData(".NET Desktop Runtime", ".NET Desktop Runtime")]
    [InlineData("CON", "_CON")]
    [InlineData("aux", "_aux")]
    [InlineData("NUL", "_NUL")]
    [InlineData("COM1", "_COM1")]
    [InlineData("LPT9", "_LPT9")]
    [InlineData("con.1.0", "_con.1.0")]
    public void SafeFileNameRejectsDotSegmentsTrailingDotsAndReservedWindowsDeviceNames(string input, string expected)
    {
        Assert.Equal(expected, PackageBuilder.SafeFileName(input));
    }

    [Fact]
    public void RemediationLibraryBlocksTraversalAndHandlesReservedDeviceAppNamesSafely()
    {
        var parent = TestPaths.NewTempDirectory();
        var root = Directory.CreateDirectory(Path.Combine(parent, "Remediations")).FullName;
        var sentinel = Path.Combine(parent, RemovalRemediation.DetectionFile);
        File.WriteAllText(sentinel, "outside-sentinel");

        foreach (var trickyName in new[] { ".", "..", "...", "CON", "AUX", "NUL", "COM1", "Contoso." })
        {
            var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
            project.App.Vendor = string.Empty;
            project.App.Name = trickyName;
            var plan = RemovalPlan.For(project);
            var built = TestPaths.NewTempDirectory();
            RemovalRemediation.WriteTo(built, project, plan);

            var savedFolder = RemediationLibrary.Save(root, built, plan);
            Assert.NotNull(savedFolder);
            Assert.Equal(root, Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(savedFolder!)));
            Assert.True(File.Exists(Path.Combine(savedFolder!, RemovalRemediation.DetectionFile)));
            Assert.True(File.Exists(Path.Combine(savedFolder!, RemediationLibrary.RecordFile)));
        }

        Assert.Equal("outside-sentinel", File.ReadAllText(sentinel));
        Assert.False(File.Exists(Path.Combine(root, RemovalRemediation.DetectionFile)));
    }

    [Fact]
    public void RemediationLibrarySeparatesCollidingSanitizedAppNamesAndKeepsTheirScriptIdsDistinct()
    {
        var root = TestPaths.NewTempDirectory();

        var cppProject = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        cppProject.App.Vendor = string.Empty;
        cppProject.App.Name = "C++ Runtime";
        var cppPlan = RemovalPlan.For(cppProject);
        var cppBuilt = TestPaths.NewTempDirectory();
        RemovalRemediation.WriteTo(cppBuilt, cppProject, cppPlan);
        var cppPub = new PublishedRemediation
        {
            TenantId = "tenant-1",
            ScriptId = "11111111-1111-1111-1111-111111111111",
            DisplayName = cppPlan.DisplayName,
            Scope = nameof(RemovalScope.Everywhere),
            PublishedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
        };
        var cppFolder = RemediationLibrary.Save(root, cppBuilt, cppPlan, @"C:\Projects\Cpp.pwproj", [cppPub])!;

        var csharpProject = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        csharpProject.App.Vendor = string.Empty;
        csharpProject.App.Name = "C# Runtime";
        var csharpPlan = RemovalPlan.For(csharpProject);
        var csharpBuilt = TestPaths.NewTempDirectory();
        RemovalRemediation.WriteTo(csharpBuilt, csharpProject, csharpPlan);
        var csharpPub = new PublishedRemediation
        {
            TenantId = "tenant-1",
            ScriptId = "22222222-2222-2222-2222-222222222222",
            DisplayName = csharpPlan.DisplayName,
            Scope = nameof(RemovalScope.Everywhere),
            PublishedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
        };
        var csharpFolder = RemediationLibrary.Save(root, csharpBuilt, csharpPlan, @"C:\Projects\CSharp.pwproj", [csharpPub])!;

        Assert.NotEqual(cppFolder, csharpFolder);
        Assert.Equal(Path.Combine(root, "C Runtime"), cppFolder);
        Assert.Equal(Path.Combine(root, "C Runtime (2)"), csharpFolder);

        // Subsequent lookups resolve each app deterministically to its own folder and keep ScriptIds isolated.
        Assert.Equal(cppFolder, RemediationLibrary.FolderFor(root, cppPlan));
        Assert.Equal(csharpFolder, RemediationLibrary.FolderFor(root, csharpPlan));
        Assert.Equal(["11111111-1111-1111-1111-111111111111"], RemediationLibrary.ReadRecord(cppFolder).Published.Select(p => p.ScriptId));
        Assert.Equal(["22222222-2222-2222-2222-222222222222"], RemediationLibrary.ReadRecord(csharpFolder).Published.Select(p => p.ScriptId));
    }

    [Fact]
    public void RemediationLibraryIngestsManualPublishResultsProtectsAtomicSavesAndSurvivesNullJsonFields()
    {
        var root = TestPaths.NewTempDirectory();
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        project.Intune.RemovalScope = RemovalScope.InstalledByUsers;
        var plan = RemovalPlan.For(project);
        var built = TestPaths.NewTempDirectory();
        RemovalRemediation.WriteTo(built, project, plan);

        var folder = RemediationLibrary.Save(root, built, plan)!;
        var originalHash = RemediationLibrary.ScriptsHash(folder);

        // Simulate a manual PowerShell run in the library folder leaving Publish-Result.json without a "published" field.
        const string manualScriptId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        File.WriteAllText(Path.Combine(folder, IntunePublisher.ResultName), JsonSerializer.Serialize(new
        {
            tenantId = "tenant-manual",
            scriptId = manualScriptId,
            displayName = "Custom Intune Remediation Name",
            updated = false,
        }));

        var firstRead = RemediationLibrary.ReadRecord(folder);
        var secondRead = RemediationLibrary.ReadRecord(folder);
        var manualRecord = Assert.Single(firstRead.Published);
        Assert.Equal(manualScriptId, manualRecord.ScriptId);
        Assert.Equal(originalHash, manualRecord.ScriptsHash);
        Assert.Equal(nameof(RemovalScope.InstalledByUsers), manualRecord.Scope);
        Assert.Equal(manualRecord.PublishedAt, Assert.Single(secondRead.Published).PublishedAt);

        // Rebuilding new scripts captures the manual publish into Remediation.json before deleting Publish-Result.json.
        project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "FabrikamNotes" });
        var updatedPlan = RemovalPlan.For(project);
        RemovalRemediation.WriteTo(built, project, updatedPlan);
        RemediationLibrary.Save(root, built, updatedPlan);

        Assert.False(File.Exists(Path.Combine(folder, IntunePublisher.ResultName)));
        var afterRebuild = RemediationLibrary.ReadRecord(folder);
        var preserved = Assert.Single(afterRebuild.Published);
        Assert.Equal(manualScriptId, preserved.ScriptId);
        Assert.Equal(originalHash, preserved.ScriptsHash);

        // Missing source file throws before corrupting the existing copy in the library.
        var incompleteSource = TestPaths.NewTempDirectory();
        File.WriteAllText(Path.Combine(incompleteSource, RemovalRemediation.DetectionFile), "broken");
        var expectedScriptsHash = RemediationLibrary.ScriptsHash(folder);
        Assert.Throws<FileNotFoundException>(() => RemediationLibrary.Save(root, incompleteSource, updatedPlan));
        Assert.Equal(expectedScriptsHash, RemediationLibrary.ScriptsHash(folder));

        // Null fields and null array items in Remediation.json never cause NullReferenceException.
        File.WriteAllText(Path.Combine(folder, RemediationLibrary.RecordFile), """
            {
                "appName": null,
                "displayName": null,
                "scope": null,
                "projectPath": null,
                "published": [
                    null,
                    { "scriptId": "   " },
                    { "tenantId": null, "scriptId": "valid-id", "displayName": null, "scriptsHash": null, "scope": null }
                ]
            }
            """);
        var recovered = RemediationLibrary.ReadRecord(folder);
        Assert.NotEmpty(recovered.AppName);
        Assert.NotNull(recovered.DisplayName);
        Assert.NotNull(recovered.Scope);
        Assert.NotNull(recovered.ProjectPath);
        Assert.Equal("valid-id", Assert.Single(recovered.Published).ScriptId);
    }

    [Fact]
    public void RemediationLibraryDeleteUnlinksDirectoryJunctionWithoutDeletingTargetContents()
    {
        var work = TestPaths.NewTempDirectory();
        var root = Directory.CreateDirectory(Path.Combine(work, "Library")).FullName;
        var external = Directory.CreateDirectory(Path.Combine(work, "ExternalImportant")).FullName;
        var externalFile = Path.Combine(external, "keep.txt");
        File.WriteAllText(externalFile, "must-survive");

        var junction = Path.Combine(root, "LinkedApp");
        CreateJunction(junction, external);
        try
        {
            RemediationLibrary.Delete(root, junction);
            Assert.False(Directory.Exists(junction));
            Assert.True(File.Exists(externalFile));
        }
        finally
        {
            if (Directory.Exists(junction))
            {
                Directory.Delete(junction, recursive: false);
            }
        }
    }

    [Fact]
    public async Task IntunePublisherWrapperPropagatesExitCodesCleansTempResultFilesAndDeduplicatesIds()
    {
        var folder = TestPaths.NewTempDirectory();
        var scriptPath = Path.Combine(folder, IntunePublisher.ScriptName);
        File.WriteAllText(scriptPath, """
            param([string]$ResultPath)
            exit 7
            """);

        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var buildA = Guid.NewGuid();
        var buildB = Guid.NewGuid();
        project.Status.LastBuildId = buildB;
        project.Publishing.History.Add(new PublishedApp { TenantId = " tenant-1 ", AppId = " app-old ", BuildId = buildA, PublishedAt = DateTimeOffset.UtcNow.AddDays(-2) });
        project.Publishing.History.Add(new PublishedApp { TenantId = "tenant-1", AppId = "app-latest", BuildId = buildA, PublishedAt = DateTimeOffset.UtcNow.AddDays(-1) });
        project.Publishing.History.Add(new PublishedApp { TenantId = "tenant-2", AppId = "APP-LATEST", BuildId = buildA, PublishedAt = DateTimeOffset.UtcNow });
        project.Publishing.History.Add(new PublishedApp { TenantId = "tenant-3", AppId = "   ", BuildId = buildA, PublishedAt = DateTimeOffset.UtcNow });

        Assert.Equal([("SupersedeAppId", (string?)"APP-LATEST")], IntunePublisher.Parameters(project));

        var remediations = new[]
        {
            new PublishedRemediation { TenantId = " t1 ", ScriptId = " rem-1 ", PublishedAt = DateTimeOffset.UtcNow.AddHours(-1) },
            new PublishedRemediation { TenantId = "t2", ScriptId = "REM-1", PublishedAt = DateTimeOffset.UtcNow },
            new PublishedRemediation { TenantId = "t3", ScriptId = "  ", PublishedAt = DateTimeOffset.UtcNow },
        };
        Assert.Equal([("UpdateScriptId", (string?)"REM-1")], IntunePublisher.RemediationParameters(remediations));

        var nestedResult = Path.Combine(folder, " missing-dir ", "nested", "result.json");
        var launch = IntunePublisher.CreateLaunch(folder, new PackageProject(), nestedResult);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(launch.Command));

        // Verify WrapperScript propagates child exit code 7 in real Windows PowerShell.
        using (var proc = Process.Start(new ProcessStartInfo
        {
            FileName = launch.Start.FileName,
            Arguments = string.Join(' ', launch.Start.ArgumentList.Select(a => $"\"{a}\"")),
            UseShellExecute = false,
            CreateNoWindow = true,
        })!)
        {
            await proc.WaitForExitAsync();
            Assert.Equal(7, proc.ExitCode);
        }

        // Lock folder\Publish-Result.json so RunAsync uses a temp file, and verify the temp file is cleaned up.
        var lockedResultPath = Path.Combine(folder, IntunePublisher.ResultName);
        File.WriteAllText(lockedResultPath, "locked");
        string? observedTempPath = null;
        using (var hold = new FileStream(lockedResultPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var publishResult = await IntunePublisher.RunAsync(folder, new PackageProject(), (l, _) =>
            {
                observedTempPath = l.ResultPath;
                File.WriteAllText(l.ResultPath, """{"tenantId":"t1","appId":"app-created"}""");
                return Task.FromResult(0);
            });

            Assert.True(publishResult.Succeeded);
            Assert.Equal("app-created", publishResult.AppId);
            Assert.NotNull(publishResult.Published);
        }

        Assert.NotNull(observedTempPath);
        Assert.NotEqual(lockedResultPath, observedTempPath);
        Assert.False(File.Exists(observedTempPath!));
    }

    [Fact]
    public async Task PsadtDialogPreviewRendererHandlesTrailingBackslashesAndConcurrentDisposalSafely()
    {
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(PsadtDialogPreviewWorker.Script));

        var work = TestPaths.NewTempDirectory();
        var fakeV41 = Path.Combine(work, "tk41");
        var v41Lib = Directory.CreateDirectory(Path.Combine(fakeV41, "PSAppDeployToolkit", "lib")).FullName;
        File.WriteAllBytes(Path.Combine(v41Lib, "PSADT.UserInterface.dll"), [0]);
        File.WriteAllBytes(Path.Combine(v41Lib, "iNKORE.UI.WPF.Modern.dll"), [0]);

        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Packaging team", "Contoso IT");
        var trailingSlashPath = fakeV41 + Path.DirectorySeparatorChar;
        var req = DialogPreviewRequest.FromProject(project, DeploymentType.Install, darkMode: false, trailingSlashPath);

        // Concurrent RenderAsync + Dispose must never deadlock, hang on trailing backslash quoting, or throw from _gate.Release().
        var renderer = new PsadtDialogPreviewRenderer();
        var renderTask1 = renderer.RenderAsync(req);
        var renderTask2 = renderer.RenderAsync(req);
        await Task.Delay(50);
        renderer.Dispose();
        renderer.Dispose();

        var ex1 = await Record.ExceptionAsync(() => renderTask1);
        var ex2 = await Record.ExceptionAsync(() => renderTask2);
        Assert.True(ex1 is null or ObjectDisposedException, $"Unexpected exception from renderTask1: {ex1}");
        Assert.True(ex2 is null or ObjectDisposedException, $"Unexpected exception from renderTask2: {ex2}");
        await Assert.ThrowsAsync<ObjectDisposedException>(() => renderer.RenderAsync(req));
    }

    [Fact]
    public async Task IntuneWinPackerAndToolkitLibraryRejectDtdBombsInvalidKeyLengthsColonStreamsAndZipSymlinks()
    {
        var work = TestPaths.NewTempDirectory();
        var src = Directory.CreateDirectory(Path.Combine(work, "Src")).FullName;
        File.WriteAllText(Path.Combine(src, "Invoke-AppDeployToolkit.exe"), "MZ");
        var outDir = Directory.CreateDirectory(Path.Combine(work, "Out")).FullName;
        var archive = await IntuneWinPacker.CreateAsync(src, "Invoke-AppDeployToolkit.exe", outDir, "App");

        // 1. DTD declaration in Detection.xml is prohibited.
        var dtdArchive = Path.Combine(work, "dtd.intunewin");
        File.Copy(archive, dtdArchive);
        ReplaceZipEntryText(dtdArchive, IntuneWinPacker.MetadataEntry, "<?xml version=\"1.0\" encoding=\"utf-8\"?><!DOCTYPE lol [<!ENTITY a \"x\">]><ApplicationInfo />");
        Assert.Throws<XmlException>(() => IntuneWinPacker.ReadMetadata(dtdArchive));

        // 2. Wrong EncryptionKey length or negative UnencryptedContentSize throws InvalidDataException.
        var badKeyArchive = Path.Combine(work, "badkey.intunewin");
        File.Copy(archive, badKeyArchive);
        MutateDetectionXml(badKeyArchive, doc => doc.Descendants("EncryptionKey").Single().Value = Convert.ToBase64String(new byte[16]));
        Assert.Throws<InvalidDataException>(() => IntuneWinPacker.ReadMetadata(badKeyArchive));

        var negSizeArchive = Path.Combine(work, "negsize.intunewin");
        File.Copy(archive, negSizeArchive);
        MutateDetectionXml(negSizeArchive, doc => doc.Descendants("UnencryptedContentSize").Single().Value = "-10");
        Assert.Throws<InvalidDataException>(() => IntuneWinPacker.ReadMetadata(negSizeArchive));

        // 3. Zip archive containing NTFS ADS colon entry throws InvalidDataException.
        var adsZip = Path.Combine(work, "ads.zip");
        using (var zip = ZipFile.Open(adsZip, ZipArchiveMode.Create))
        {
            using var s = zip.CreateEntry("Files/payload.txt:evil").Open();
            s.Write("bad"u8);
        }

        Assert.Throws<InvalidDataException>(() => ToolkitLibrary.ExtractArchive(adsZip, Path.Combine(work, "AdsDest")));

        // 4. Zip archive containing POSIX symlink entry skips the symlink and extracts regular files.
        var symlinkZip = Path.Combine(work, "symlink.zip");
        using (var zip = ZipFile.Open(symlinkZip, ZipArchiveMode.Create))
        {
            var good = zip.CreateEntry("good.txt");
            using (var s = good.Open())
            {
                s.Write("safe"u8);
            }

            var link = zip.CreateEntry("bad-link");
            link.ExternalAttributes = unchecked((int)0xA1FF0000u);
            using (var s = link.Open())
            {
                s.Write("../outside"u8);
            }
        }

        var symlinkDest = Path.Combine(work, "SymlinkDest");
        Directory.CreateDirectory(symlinkDest);
        ToolkitLibrary.ExtractArchive(symlinkZip, symlinkDest);
        Assert.Equal("safe", File.ReadAllText(Path.Combine(symlinkDest, "good.txt")));
        Assert.False(File.Exists(Path.Combine(symlinkDest, "bad-link")));

        // 5. ToolkitLibrary.List handles deleted Root directory; ExtensionLibrary rejects trailing dot names.
        var deletedRoot = Path.Combine(work, "TransientToolkits");
        var lib = new ToolkitLibrary(deletedRoot);
        Directory.Delete(deletedRoot);
        Assert.Empty(lib.List());
        Assert.Null(ToolkitLibrary.Inspect(""));
        Assert.False(ExtensionLibrary.IsValidExtensionFolderName("PSAppDeployToolkit.Contoso."));
    }

    [Fact]
    public void Psd1PatcherPatchesAllmanStyleHashtablesAndDoubledDoubleQuotesCleanly()
    {
        const string allmanPsd1 = """
            @{
                Toolkit =
                # Allman brace after comment
                @{
                    CompanyName = "Old ""Quoted""
            } Name"
                    CompressLogs = $false
                }
                UI =

                @{
                    DialogStyle = 'Fluent'
                }
            }
            """;

        var patched = Psd1Patcher.Apply(allmanPsd1, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Toolkit.CompanyName"] = "'Contoso IT'",
            ["Toolkit.CompressLogs"] = "$true",
            ["UI.DialogStyle"] = "'Classic'",
        }, out var missing);

        Assert.Empty(missing);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(patched));
        var parsed = Psd1Reader.Read(patched);
        Assert.Equal("Contoso IT", Psd1Reader.GetString(parsed, "Toolkit.CompanyName"));
        Assert.Equal(true, Psd1Reader.GetBool(parsed, "Toolkit.CompressLogs"));
        Assert.Equal("Classic", Psd1Reader.GetString(parsed, "UI.DialogStyle"));
    }

    [Fact]
    public void PackageSourcesSkipsCircularDirectoryJunctionsWithoutStackOverflow()
    {
        var work = TestPaths.NewTempDirectory();
        var src = Directory.CreateDirectory(Path.Combine(work, "FolderWithCycle")).FullName;
        File.WriteAllText(Path.Combine(src, "payload.txt"), "hello");
        var loopJunction = Path.Combine(src, "SelfLoop");
        CreateJunction(loopJunction, src);

        try
        {
            var staged = Path.Combine(work, "Staged");
            ToolkitLibrary.CopyDirectory(src, staged);

            var originalHash = PackageSources.Compute([new PackageSource(src, IsDirectory: true)]);
            var stagedHash = PackageSources.Compute([new PackageSource(staged, IsDirectory: true)]);
            Assert.NotEmpty(originalHash);
            Assert.Equal(stagedHash, originalHash);
        }
        finally
        {
            if (Directory.Exists(loopJunction))
            {
                Directory.Delete(loopJunction, recursive: false);
            }
        }
    }

    [Fact]
    public void SandboxRunnerExpandsToolkitLogVariablesWithoutExecutingSubexpressions()
    {
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(SandboxConfig.RunnerScript));

        var ast = Parser.ParseInput(SandboxConfig.RunnerScript, out _, out var parseErrors);
        Assert.Empty(parseErrors);
        var getLogFoldersFn = ast.EndBlock.Statements
            .OfType<FunctionDefinitionAst>()
            .Single(f => string.Equals(f.Name, "Get-ToolkitLogFolders", StringComparison.OrdinalIgnoreCase))
            .Extent.Text;

        var canaryFile = Path.Combine(TestPaths.NewTempDirectory(), "canary.txt");
        using var ps = PowerShell.Create(InitialSessionState.CreateDefault2());
        ps.Runspace.SessionStateProxy.SetVariable("canaryFile", canaryFile);
        ps.AddScript(getLogFoldersFn + "\n" + """
            $config = [pscustomobject]@{ logPath = '$envProgramData\Contoso\Logs' }
            $res1 = @(Get-ToolkitLogFolders)[-1]

            $config = [pscustomobject]@{ logPath = '${env:ProgramFiles(x86)}\Contoso\Logs\' }
            $res2 = @(Get-ToolkitLogFolders)[-1]

            $config = [pscustomobject]@{ logPath = "C:\Logs\`$([System.IO.File]::WriteAllText('$canaryFile', 'pwned'))" }
            $res3 = @(Get-ToolkitLogFolders)[-1]

            $res1
            $res2
            $res3
            """);

        var results = ps.Invoke<string>();
        Assert.Empty(ps.Streams.Error);
        Assert.Equal(Path.Combine(Environment.GetEnvironmentVariable("ProgramData")!, "Contoso", "Logs"), results[0]);
        Assert.Equal(Path.Combine(Environment.GetEnvironmentVariable("ProgramFiles(x86)")!, "Contoso", "Logs"), results[1]);
        Assert.False(File.Exists(canaryFile));
    }

    [Fact]
    public async Task ProjectValidatorAndPackageBuilderCatchTargetCollisionsRestartCountdownsRegexConditionsAndIntuneBounds()
    {
        var work = TestPaths.NewTempDirectory();
        var fileA = Path.Combine(work, "Data");
        var fileB = Path.Combine(work, "config.json");
        File.WriteAllText(fileA, "blob");
        File.WriteAllText(fileB, "{}");

        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Packaging team", "Contoso IT");
        project.Files.Add(new PackageFile { SourcePath = fileA, Folder = PackageFolder.SupportFiles });
        project.Files.Add(new PackageFile { SourcePath = fileB, Folder = PackageFolder.SupportFiles, SubFolder = "Data" });

        // File-as-parent-directory conflict is caught by both ProjectValidator and PackageBuilder.
        var fileConflictIssues = ProjectValidator.Validate(project, checkFilesOnDisk: true, checkGeneratedScript: false);
        Assert.Contains(fileConflictIssues, i => i.Area == IssueArea.Files && i.Severity == IssueSeverity.Error && i.Message.Contains("file, not a folder", StringComparison.Ordinal));
        await Assert.ThrowsAsync<InvalidOperationException>(() => PackageBuilder.BuildAsync(project, new BuildOptions
        {
            ToolkitPath = TestPaths.CreateToolkit(),
            OutputPath = Path.Combine(work, "Out"),
        }));

        // Invalid package targets: reserved device names, "." segment, trailing dot.
        Assert.False(PackageBuilder.IsValidTarget(new PackageFile { SourcePath = fileB, SubFolder = "CON" }));
        Assert.False(PackageBuilder.IsValidTarget(new PackageFile { SourcePath = fileB, SubFolder = "." }));
        Assert.False(PackageBuilder.IsValidTarget(new PackageFile { SourcePath = fileB, SubFolder = "sub." }));

        // Restart prompt CountdownNoHideSeconds > CountdownSeconds, ApplicationInstalled Regex condition, Detection & Intune settings.
        project.Files.RemoveAt(project.Files.Count - 1);
        project.Files.RemoveAt(project.Files.Count - 1);

        project.Experience.RestartPrompt.Enabled = true;
        project.Experience.RestartPrompt.NoCountdown = false;
        project.Experience.RestartPrompt.CountdownSeconds = 30;
        project.Experience.RestartPrompt.CountdownNoHideSeconds = 60;

        var regexCondStep = StepCatalog.Create("log", new Dictionary<string, string> { ["Message"] = "check" });
        regexCondStep.Condition = new StepCondition { Kind = ConditionKind.ApplicationInstalled, Value = "Contoso [bad", Value2 = "Regex" };
        project.Install.Post.Add(regexCondStep);

        project.Detection.Rules.Clear();
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.File, Path = @"%ProgramFiles%\Contoso", Item = "$appExe" });
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.File, Path = @"%ProgramFiles%\Contoso", Item = "app.exe", FileType = FileDetectionType.Size, Value = "9999999999999" });
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.Registry, Path = @"HKLM\SOFTWARE\Contoso", Item = "Count", RegistryType = RegistryDetectionType.Integer, Value = "99999999999999999999999999" });
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.Msi, ProductCode = "{11111111-2222-3333-4444-555555555555}", CheckProductVersion = true, ProductVersion = "1.99999999999999" });

        project.Intune.InstallExperience = "invalidAccount";
        project.Intune.RestartBehavior = "invalidRestart";
        project.Intune.DeployMode = "invalidMode";
        project.Detection.Requirements.MinimumFreeDiskSpaceMB = -50;

        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: false, checkGeneratedScript: false);
        Assert.Contains(issues, i => i.Area == IssueArea.Experience && i.Severity == IssueSeverity.Error && i.Message.Contains("keep visible", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Step == regexCondStep && i.Severity == IssueSeverity.Error && i.Message.Contains("regular expression", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Area == IssueArea.Detection && i.Message.Contains("$appExe", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Area == IssueArea.Detection && i.Message.Contains("9999999999999", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Area == IssueArea.Detection && i.Message.Contains("99999999999999999999999999", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Area == IssueArea.Detection && i.Message.Contains("1.99999999999999", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Area == IssueArea.Intune && i.Message.Contains("Install behaviour", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Area == IssueArea.Intune && i.Message.Contains("Restart behaviour", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Area == IssueArea.Intune && i.Message.Contains("Deploy mode", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Area == IssueArea.Detection && i.Message.Contains("Minimum free disk space", StringComparison.Ordinal));

        // Oversized custom detection script (> 200 KB) produces an Error.
        project.Detection.Rules.Clear();
        project.Detection.Rules.Add(new DetectionRule
        {
            Kind = DetectionKind.Script,
            Script = "# " + new string('a', RemovalRemediation.MaxScriptBytes + 32) + "\r\nWrite-Output 'ok'",
        });
        var scriptSizeIssues = ProjectValidator.Validate(project, checkFilesOnDisk: false, checkGeneratedScript: false);
        Assert.Contains(scriptSizeIssues, i => i.Area == IssueArea.Detection && i.Severity == IssueSeverity.Error && i.Message.Contains("200 KB", StringComparison.Ordinal));
    }

    [Fact]
    public void ProjectSerializerAndModelsHandleNullJsonSectionsNormalizedPathsVersionBoundariesAndBareRegistryHives()
    {
        // 1. ProjectSerializer survives explicit null sections, collections, and list items in .pwproj JSON.
        const string sparseJson = """
            {
                "schemaVersion": 1,
                "app": null,
                "files": [null],
                "experience": null,
                "install": { "pre": null, "main": [null], "post": null },
                "uninstall": null,
                "repair": null,
                "detection": { "rules": [null], "requirements": null },
                "intune": { "returnCodes": null },
                "toolkit": { "extensions": [null] },
                "notes": null,
                "status": null,
                "publishing": {
                    "history": [null, { "tenantId": null, "appId": null, "displayName": null, "version": null }],
                    "remediations": [null, { "tenantId": null, "scriptId": null, "displayName": null, "scriptsHash": null, "scope": null }]
                }
            }
            """;
        var loaded = ProjectSerializer.Deserialize(sparseJson);
        Assert.NotNull(loaded.App);
        Assert.Empty(loaded.Files);
        Assert.NotNull(loaded.Experience.Wording);
        Assert.Empty(loaded.Install.Main);
        Assert.Empty(loaded.Detection.Rules);
        Assert.NotEmpty(loaded.Intune.ReturnCodes);
        Assert.Empty(loaded.Toolkit.Extensions);
        Assert.Empty(loaded.Publishing.PreviousVersions(null));
        Assert.Empty(loaded.Publishing.PreviousRemediations());

        // 2. ResolvePath normalizes ".." in rooted paths so SettingsHash is stable across Save.
        var root = TestPaths.NewTempDirectory();
        var sub = Directory.CreateDirectory(Path.Combine(root, "ProjectDir")).FullName;
        var msi = Path.Combine(root, "Setup.msi");
        File.Copy(TestPaths.Msi, msi);
        var proj = ProjectFactory.CreateFromInstaller(Path.Combine(sub, "..", "Setup.msi"));
        var fpBefore = ProjectFingerprint.Compute(proj);
        ProjectSerializer.Save(proj, Path.Combine(sub, "App.pwproj"));
        Assert.Equal(fpBefore, ProjectFingerprint.Compute(proj));

        // 3. TestReport.Read sanitizes null strings and ScenarioValue rejects numeric values.
        var resultsFile = Path.Combine(root, "results.json");
        File.WriteAllText(resultsFile, """
            {
                "scenario": "0",
                "appName": null,
                "computer": null,
                "windows": null,
                "checks": [{ "id": null, "title": null, "status": "passed", "detail": null, "run": null }],
                "runs": [{ "run": null, "deploymentType": null, "deployMode": null, "result": null }],
                "apps": [{ "key": null, "name": null, "version": null, "publisher": null, "installLocation": null }],
                "leftovers": [],
                "logs": []
            }
            """);
        var report = TestReport.Read(resultsFile)!;
        Assert.NotNull(report);
        Assert.Null(report.ScenarioValue);
        Assert.Equal(string.Empty, report.AppName);
        report.Scenario = "lifecycle";
        Assert.Equal(TestScenario.Lifecycle, report.ScenarioValue);

        // 4. RegistryTarget default struct & bare hive safety.
        Assert.False(default(RegistryTarget).IsValid);
        Assert.Equal(string.Empty, default(RegistryTarget).ItemPath);
        var bareHive = RegistryTarget.Parse(@"HKLM\");
        Assert.False(bareHive.IsValid);
        Assert.Equal(string.Empty, bareHive.ItemPath);

        // 5. CleanProductName version boundary safety & ProjectLinks.RequirementFor case-insensitivity.
        Assert.Equal("Windows 11 Agent", ProjectFactory.CleanProductName("Windows 11 Agent", "Microsoft", "1"));
        Assert.Equal("7-Zip", ProjectFactory.CleanProductName("7-Zip 7", "Igor Pavlov", "7"));
        Assert.Equal("Agent 12.40", ProjectFactory.CleanProductName("Agent 12.40", "Contoso", "2.4"));
        Assert.Equal("Agent", ProjectFactory.CleanProductName("Contoso Agent v2.4.1 (x64)", "Contoso", "2.4.1"));
        Assert.Equal("arm64", ProjectLinks.RequirementFor("ARM64"));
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

    private static void ReplaceZipEntryText(string archivePath, string entryName, string content)
    {
        using var zip = ZipFile.Open(archivePath, ZipArchiveMode.Update);
        zip.GetEntry(entryName)?.Delete();
        var replacement = zip.CreateEntry(entryName, CompressionLevel.NoCompression);
        using var writer = new StreamWriter(replacement.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static void MutateDetectionXml(string archivePath, Action<XDocument> mutate)
    {
        using var zip = ZipFile.Open(archivePath, ZipArchiveMode.Update);
        var entry = zip.GetEntry(IntuneWinPacker.MetadataEntry)!;
        XDocument doc;
        using (var s = entry.Open())
        {
            doc = XDocument.Load(s);
        }

        mutate(doc);
        entry.Delete();
        var replacement = zip.CreateEntry(IntuneWinPacker.MetadataEntry, CompressionLevel.NoCompression);
        using var ws = replacement.Open();
        doc.Save(ws);
    }
}
