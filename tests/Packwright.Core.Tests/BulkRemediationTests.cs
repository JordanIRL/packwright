using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Packwright.Core.Analysis;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public class BulkRemediationTests
{
    private sealed class ContentHashSigner : IScriptSigner
    {
        private readonly Dictionary<string, (string Thumbprint, bool Timestamp)> _byContentHash = new(StringComparer.Ordinal);

        public static SigningCertificate Contoso { get; } = FakeSigner.Contoso;
        public static SigningCertificate Fabrikam { get; } = FakeSigner.Certificate("Fabrikam Code Signing", 'B');

        public List<SigningCertificate> Certificates { get; } = [Contoso, Fabrikam];
        public int SignCalls { get; private set; }
        public int ReadCalls { get; private set; }
        public Func<IReadOnlyList<string>, bool>? FailWhen { get; set; }

        public IReadOnlyList<SigningCertificate> FindCertificates() => Certificates;

        public void Sign(IReadOnlyList<string> files, SigningCertificate certificate, string? timestampServer, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            SignCalls++;
            if (FailWhen?.Invoke(files) == true)
            {
                throw new SigningException("Simulated signing failure for this app.");
            }

            foreach (var file in files)
            {
                File.AppendAllText(
                    file,
                    $"\r\n# SIG # Begin signature block\r\n# {Convert.ToBase64String(RandomNumberGenerator.GetBytes(48))}\r\n# SIG # End signature block\r\n",
                    new UTF8Encoding(false));
                _byContentHash[Hash(file)] = (certificate.Thumbprint, timestampServer is not null);
            }
        }

        public IReadOnlyList<ScriptSignature> Read(IReadOnlyList<string> files, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            ReadCalls++;
            return files.Select(file =>
            {
                if (!ScriptSigning.HasSignature(File.ReadAllText(file)))
                {
                    return new ScriptSignature(ScriptSignature.NotSigned, "Not signed.", string.Empty, false);
                }

                return _byContentHash.TryGetValue(Hash(file), out var info)
                    ? new ScriptSignature(ScriptSignature.Valid, "Signature verified.", info.Thumbprint, info.Timestamp)
                    : new ScriptSignature(ScriptSignature.HashMismatch, "Hash mismatch.", string.Empty, false);
            }).ToList();
        }

        private static string Hash(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
    }

    private sealed class FakeWingetRepo : IWingetRepository
    {
        public Dictionary<string, IReadOnlyList<string>> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Func<string, Exception?>? ThrowOnList { get; set; }
        public int ListCalls { get; private set; }

        public Task<IReadOnlyList<string>> ListAsync(string path, CancellationToken ct)
        {
            ListCalls++;
            if (ThrowOnList?.Invoke(path) is { } ex)
            {
                throw ex;
            }

            return Task.FromResult(Folders.TryGetValue(path, out var list) ? list : (IReadOnlyList<string>)[]);
        }

        public Task<string?> ReadAsync(string path, CancellationToken ct) =>
            Task.FromResult(Files.TryGetValue(path, out var text) ? text : null);

        public string UrlOf(string path) => "https://example.invalid/" + path;
    }

    private static string WriteMsix(string folder, string fileName, string identityName, string displayName, string publisher = "Contoso", string version = "1.0.0.0", string? executable = null)
    {
        var path = Path.Combine(folder, fileName);
        var apps = string.IsNullOrWhiteSpace(executable)
            ? string.Empty
            : $"<Applications><Application Id=\"App\" Executable=\"{executable}\" EntryPoint=\"Windows.FullTrustApplication\" /></Applications>";
        var manifest = $"""
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
              <Identity Name="{identityName}" Publisher="CN={publisher}" Version="{version}" ProcessorArchitecture="x64" />
              <Properties>
                <DisplayName>{displayName}</DisplayName>
                <PublisherDisplayName>{publisher}</PublisherDisplayName>
              </Properties>
              {apps}
            </Package>
            """;
        File.WriteAllBytes(path, InstallerWriter.Zip([("AppxManifest.xml", Encoding.UTF8.GetBytes(manifest))]));
        return path;
    }

    private static string WriteInnoExe(string folder, string fileName, string appName, string publisher, string version, string appId = "ContosoApp")
    {
        var path = Path.Combine(folder, fileName);
        var texts = InstallerWriter.InnoTexts(appName, $"{appName} {version}", appId, publisher, version, $@"{{autopf}}\{appName}");
        File.WriteAllBytes(path, InstallerWriter.Inno("6.3.0", texts, compressed: false));
        return path;
    }

    // ------------------------------------------------------------------ core folder & file generation

    [Fact]
    public async Task BulkGenerationCreatesValidPowerShellRemediationsForFolderOfInstallersAndIgnoresOtherFiles()
    {
        using var work = TestPaths.Temp();
        var inputDir = Directory.CreateDirectory(Path.Combine(work, "Installers")).FullName;
        var outputRoot = Path.Combine(work, "Remediations");

        File.Copy(TestPaths.Msi, Path.Combine(inputDir, "ContosoAgent-2.4.1-x64.msi"));
        File.Copy(TestPaths.NsisExe, Path.Combine(inputDir, "FabrikamNotes-5.2.0-setup.exe"));
        WriteMsix(inputDir, "NorthwindViewer-1.2.msix", "Northwind.Viewer", "Northwind Viewer", "Northwind", "1.2.0.0", "NorthwindViewer.exe");

        // Non-installer files in a scanned folder should be silently ignored and counted.
        File.WriteAllText(Path.Combine(inputDir, "notes.txt"), "readme");
        File.WriteAllText(Path.Combine(inputDir, "patch.msp"), "not an msi");
        File.WriteAllText(Path.Combine(inputDir, "app.pwproj"), "{}");

        var reported = new List<BulkRemediationProgress>();
        var progress = new SyncProgress<BulkRemediationProgress>(reported.Add);

        var result = await BulkRemediation.GenerateAsync(
            [inputDir],
            outputRoot,
            new BulkRemediationOptions { Company = "Contoso IT", ScopeTags = "Workstations" },
            progress);

        Assert.False(result.Cancelled);
        Assert.Equal(3, result.CreatedCount);
        Assert.Equal(0, result.UpdatedCount);
        Assert.Equal(0, result.UnchangedCount);
        Assert.Equal(0, result.SkippedCount);
        Assert.Equal(0, result.FailedCount);
        Assert.Equal(3, result.IgnoredFileCount);
        Assert.Contains(reported, p => p.Stage == BulkRemediationStage.Discovering);
        Assert.Contains(reported, p => p.Stage == BulkRemediationStage.Analysing);
        Assert.Contains(reported, p => p.Stage == BulkRemediationStage.Generating && p.LatestResult is not null);

        var listed = RemediationLibrary.List(outputRoot);
        Assert.Equal(3, listed.Count);

        foreach (var item in result.Items)
        {
            Assert.Equal(BulkRemediationOutcome.Created, item.Outcome);
            Assert.NotNull(item.OutputFolder);
            foreach (var file in RemovalRemediation.OutputFiles)
            {
                var full = Path.Combine(item.OutputFolder!, file);
                Assert.True(File.Exists(full), $"Expected {file} in {item.OutputFolder}");
                if (file.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase))
                {
                    Assert.Empty(ScriptAnalyzer.SyntaxErrors(File.ReadAllText(full)));
                }
            }

            Assert.Contains("Contoso IT", File.ReadAllText(Path.Combine(item.OutputFolder!, RemovalRemediation.PublishFile)));
            Assert.Contains("Workstations", File.ReadAllText(Path.Combine(item.OutputFolder!, RemovalRemediation.PublishFile)));
        }

        // No leftover staging folders.
        Assert.DoesNotContain(Directory.GetDirectories(outputRoot), d => Path.GetFileName(d).StartsWith(".packwright-", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SubfolderScanningRespectsIncludeSubfoldersAndSkipsReparsePointLoops()
    {
        using var work = TestPaths.Temp();
        var root = Directory.CreateDirectory(Path.Combine(work, "Drop")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(root, "Sub", "Deep")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(work, "Outside")).FullName;

        File.Copy(TestPaths.Msi, Path.Combine(root, "ContosoAgent-2.4.1-x64.msi"));
        File.Copy(TestPaths.NsisExe, Path.Combine(nested, "FabrikamNotes-5.2.0-setup.exe"));
        WriteMsix(outside, "OutsideApp.msix", "Outside.App", "Outside App");

        // Junction pointing outside and a junction loop pointing back to root.
        TestPaths.CreateJunction(Path.Combine(root, "LinkedOutside"), outside);
        TestPaths.CreateJunction(Path.Combine(nested, "LoopBack"), root);

        var shallow = BulkRemediation.DiscoverInstallers([root], includeSubfolders: false);
        Assert.Single(shallow.Installers);

        var deep = BulkRemediation.DiscoverInstallers([root], includeSubfolders: true);
        Assert.Equal(2, deep.Installers.Count);
        Assert.DoesNotContain(deep.Installers, p => p.Contains("OutsideApp.msix", StringComparison.OrdinalIgnoreCase));

        var outDir = Path.Combine(work, "Remediations");
        var result = await BulkRemediation.GenerateAsync([root], outDir, new BulkRemediationOptions { IncludeSubfolders = true });
        Assert.Equal(2, result.CreatedCount);
    }

    // ------------------------------------------------------------------ Unchanged vs Updated & metadata preservation

    [Fact]
    public async Task RerunningUnchangedInstallerReportsUnchangedAndLeavesExistingFilesUntouched()
    {
        using var work = TestPaths.Temp();
        var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
        File.Copy(TestPaths.Msi, msi);
        var outputRoot = Path.Combine(work, "Remediations");

        var first = await BulkRemediation.GenerateAsync([msi], outputRoot);
        var item1 = Assert.Single(first.Items);
        Assert.Equal(BulkRemediationOutcome.Created, item1.Outcome);

        var folder = item1.OutputFolder!;
        var savedBefore = RemediationLibrary.ReadRecord(folder).Saved;
        var manualResult = Path.Combine(folder, IntunePublisher.ResultName);
        File.WriteAllText(manualResult, """{"succeeded":true,"scriptId":"11111111-1111-1111-1111-111111111111","tenantId":"tenant-a","displayName":"Remove Contoso Agent"}""");

        var second = await BulkRemediation.GenerateAsync([msi], outputRoot);
        var item2 = Assert.Single(second.Items);
        Assert.Equal(BulkRemediationOutcome.Unchanged, item2.Outcome);
        Assert.Equal(folder, item2.OutputFolder);
        Assert.Equal(savedBefore, RemediationLibrary.ReadSavedRecord(folder)!.Saved);
        Assert.True(File.Exists(manualResult));
    }

    [Fact]
    public async Task ReplacingAProjectsRemediationKeepsItsPublishHistoryAndClearsAStaleManualResult()
    {
        using var work = TestPaths.Temp();
        var inputDir = Directory.CreateDirectory(Path.Combine(work, "Installers")).FullName;
        var outputRoot = Path.Combine(work, "Remediations");

        var v1 = WriteMsix(inputDir, "NorthwindViewer-1.0.msix", "Northwind.Viewer", "Northwind Viewer", "Northwind", "1.0.0.0");
        var v2 = WriteMsix(inputDir, "NorthwindViewer-2.0.msix", "Northwind.Viewer", "Northwind Viewer", "Northwind", "2.0.0.0", "NorthwindViewer.exe");

        // Seed library entry as if created from a saved project and published once to Intune.
        var project = ProjectFactory.CreateForRemovalFromInstaller(v1);
        var planV1 = RemovalPlan.For(project);
        var built = Directory.CreateDirectory(Path.Combine(work, "Built")).FullName;
        RemovalRemediation.WriteTo(built, project, planV1);
        var originalHash = RemediationLibrary.ScriptsHash(built);
        var existingProjectPath = Path.Combine(work, "Projects", "NorthwindViewer.pwproj");
        var savedFolder = RemediationLibrary.Save(
            outputRoot,
            built,
            planV1,
            projectPath: existingProjectPath,
            published:
            [
                new PublishedRemediation
                {
                    TenantId = "tenant-1",
                    ScriptId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
                    DisplayName = planV1.DisplayName,
                    PublishedAt = new DateTimeOffset(2026, 1, 10, 12, 0, 0, TimeSpan.Zero),
                    ScriptsHash = originalHash,
                    Scope = nameof(RemovalScope.Everywhere),
                },
            ])!;

        // Also drop a manual Publish-Result.json and make existing files read-only to verify preservation & overwrite.
        var manualResult = Path.Combine(savedFolder, IntunePublisher.ResultName);
        File.WriteAllText(
            manualResult,
            JsonSerializer.Serialize(new
            {
                succeeded = true,
                scriptId = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb",
                tenantId = "tenant-2",
                displayName = planV1.DisplayName,
                publishedAt = new DateTimeOffset(2026, 2, 1, 9, 0, 0, TimeSpan.Zero),
            }));
        foreach (var file in Directory.GetFiles(savedFolder))
        {
            File.SetAttributes(file, FileAttributes.ReadOnly);
        }

        // Update with v2 via bulk generation.
        var result = await BulkRemediation.GenerateAsync([v2], outputRoot, new BulkRemediationOptions { ReplaceProjectRemediations = true });
        var updated = Assert.Single(result.Items);

        Assert.Equal(BulkRemediationOutcome.Updated, updated.Outcome);
        Assert.Equal(savedFolder, updated.OutputFolder);
        Assert.False(File.Exists(manualResult));

        var record = RemediationLibrary.ReadRecord(savedFolder);
        Assert.Contains(updated.Warnings, w => w.Contains("project's own cleanup", StringComparison.Ordinal));
        Assert.Empty(record.ProjectPath);
        Assert.Equal(2, record.Published.Count);
        Assert.Contains(record.Published, p => p.ScriptId == "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        Assert.Contains(record.Published, p => p.ScriptId == "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        Assert.NotEqual(originalHash, RemediationLibrary.ScriptsHash(savedFolder));
        Assert.Contains("NorthwindViewer", File.ReadAllText(Path.Combine(savedFolder, RemovalRemediation.RemediationFile)));
    }

    [Fact]
    public async Task DifferentScopesGoToSeparateLibraryFoldersAndImeRestartWithEverywhereEmitsWarning()
    {
        using var work = TestPaths.Temp();
        var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
        File.Copy(TestPaths.Msi, msi);
        var outputRoot = Path.Combine(work, "Remediations");

        var everywhere = await BulkRemediation.GenerateAsync(
            [msi],
            outputRoot,
            new BulkRemediationOptions { Scope = RemovalScope.Everywhere, RestartIntuneAfterRemoval = true });
        Assert.Equal(1, everywhere.CreatedCount);
        Assert.Contains(everywhere.Warnings, w => w.Contains("User profiles only", StringComparison.OrdinalIgnoreCase));

        var userOnly = await BulkRemediation.GenerateAsync(
            [msi],
            outputRoot,
            new BulkRemediationOptions { Scope = RemovalScope.InstalledByUsers, RestartIntuneAfterRemoval = true });
        Assert.Equal(1, userOnly.CreatedCount);
        Assert.Empty(userOnly.Warnings);

        Assert.NotEqual(everywhere.Items[0].OutputFolder, userOnly.Items[0].OutputFolder);
        Assert.EndsWith("(User profiles)", userOnly.Items[0].OutputFolder!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, RemediationLibrary.List(outputRoot).Count);
    }

    // ------------------------------------------------------------------ batch collisions & folder disambiguation

    [Fact]
    public async Task TwoInstallersForTheSameAppInOneBatchMergeIntoOneDeterministicRemediation()
    {
        using var work = TestPaths.Temp();
        var inputDir = Directory.CreateDirectory(Path.Combine(work, "Installers")).FullName;
        var outA = Path.Combine(work, "OutA");
        var outB = Path.Combine(work, "OutB");

        var msi = Path.Combine(inputDir, "ContosoAgent-2.4.1-x64.msi");
        File.Copy(TestPaths.Msi, msi);
        var msiPlan = RemovalPlan.For(ProjectFactory.CreateForRemovalFromInstaller(msi));
        var msix = WriteMsix(inputDir, "ContosoAgent-2.5.0.msix", "Contoso.Agent", msiPlan.AppName, "Contoso", "2.5.0.0", "ContosoAgent.exe");

        var runA = await BulkRemediation.GenerateAsync([msi, msix], outA);
        var runB = await BulkRemediation.GenerateAsync([msix, msi], outB);

        var itemA = Assert.Single(runA.Items);
        var itemB = Assert.Single(runB.Items);
        Assert.Equal(BulkRemediationOutcome.Created, itemA.Outcome);
        Assert.Equal(2, itemA.SourcePaths.Count);
        Assert.Contains("2 installers", itemA.Message);

        var remediateA = File.ReadAllText(Path.Combine(itemA.OutputFolder!, RemovalRemediation.RemediationFile));
        var remediateB = File.ReadAllText(Path.Combine(itemB.OutputFolder!, RemovalRemediation.RemediationFile));

        // Merged plan keeps the MSI product/upgrade code AND the MSIX package identity + process.
        Assert.Contains(msiPlan.ProductCodes[0], remediateA, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Contoso.Agent", remediateA);
        Assert.Contains("ContosoAgent", remediateA);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(remediateA));
        Assert.Equal(remediateA, remediateB);
    }

    [Fact]
    public async Task TwoDistinctAppsWithIdenticalSanitisedFolderNamesGetDistinctFoldersInTheSameBatch()
    {
        using var work = TestPaths.Temp();
        var inputDir = Directory.CreateDirectory(Path.Combine(work, "Installers")).FullName;
        var outputRoot = Path.Combine(work, "Remediations");

        var app1 = WriteMsix(inputDir, "App1.msix", "Contoso.One", "Contoso:One");
        var app2 = WriteMsix(inputDir, "App2.msix", "Contoso.Two", "Contoso/One");

        var result = await BulkRemediation.GenerateAsync([app1, app2], outputRoot);

        Assert.Equal(2, result.CreatedCount);
        Assert.Equal(2, result.Items.Select(i => i.OutputFolder).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(2, RemediationLibrary.List(outputRoot).Count);
    }

    // ------------------------------------------------------------------ unsupported, corrupt & unidentifiable handling

    [Fact]
    public async Task UnsupportedCorruptAndUnidentifiableInputsAreReportedWithoutAbortingValidInstallers()
    {
        using var work = TestPaths.Temp();
        var inputDir = Directory.CreateDirectory(Path.Combine(work, "Inputs")).FullName;
        var outputRoot = Path.Combine(work, "Remediations");

        var validMsi = Path.Combine(inputDir, "ContosoAgent-2.4.1-x64.msi");
        File.Copy(TestPaths.Msi, validMsi);

        var msp = Path.Combine(inputDir, "update.msp");
        File.WriteAllText(msp, "patch");

        var archive = Path.Combine(inputDir, "bundle.zip");
        File.WriteAllText(archive, "zip");

        var emptyExe = Path.Combine(inputDir, "empty.exe");
        File.WriteAllBytes(emptyExe, []);

        var corruptMsi = Path.Combine(inputDir, "broken.msi");
        File.WriteAllText(corruptMsi, "not a compound file");

        var fakeExe = Path.Combine(inputDir, "notape.exe");
        File.WriteAllText(fakeExe, "plain text pretending to be an exe");

        // Valid MSIX with a 2-character display name and blank identity -> !plan.CanFind -> Skipped.
        var unidentifiableMsix = WriteMsix(inputDir, "tiny.msix", "", "Go");

        var missing = Path.Combine(inputDir, "does-not-exist.msi");

        var result = await BulkRemediation.GenerateAsync(
            [validMsi, msp, archive, emptyExe, corruptMsi, fakeExe, unidentifiableMsix, missing],
            outputRoot);

        Assert.Equal(1, result.CreatedCount);
        Assert.Equal(3, result.SkippedCount);
        Assert.Equal(4, result.FailedCount);

        Assert.Contains(result.Items, i => i.SourcePath == msp && i.Outcome == BulkRemediationOutcome.Skipped && i.Message.Contains(".msp"));
        Assert.Contains(result.Items, i => i.SourcePath == archive && i.Outcome == BulkRemediationOutcome.Skipped);
        Assert.Contains(result.Items, i => i.SourcePath == unidentifiableMsix && i.Outcome == BulkRemediationOutcome.Skipped);
        Assert.Contains(result.Items, i => i.SourcePath == emptyExe && i.Outcome == BulkRemediationOutcome.Failed && i.Message.Contains("empty"));
        Assert.Contains(result.Items, i => i.SourcePath == corruptMsi && i.Outcome == BulkRemediationOutcome.Failed);
        Assert.Contains(result.Items, i => i.SourcePath == fakeExe && i.Outcome == BulkRemediationOutcome.Failed);
        Assert.Contains(result.Items, i => i.SourcePath == missing && i.Outcome == BulkRemediationOutcome.Failed);
    }

    // ------------------------------------------------------------------ signing

    [Fact]
    public async Task BulkSigningValidatesUpfrontSupportsUnchangedDetectionHandlesCertChangeAndIsolatesPerItemFailures()
    {
        using var work = TestPaths.Temp();
        var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
        var exe = Path.Combine(work, "FabrikamNotes-5.2.0-setup.exe");
        File.Copy(TestPaths.Msi, msi);
        File.Copy(TestPaths.NsisExe, exe);
        var outputRoot = Path.Combine(work, "Remediations");

        var signer = new ContentHashSigner();

        // Missing certificate fails fast before creating output directory.
        await Assert.ThrowsAsync<SigningException>(() => BulkRemediation.GenerateAsync(
            [msi],
            outputRoot,
            new BulkRemediationOptions
            {
                Signing = new SigningSettings { Enabled = true, Thumbprint = new string('F', 40) },
                Signer = signer,
            }));
        Assert.False(Directory.Exists(outputRoot));

        // Sign both apps with Contoso certificate (including Publish-Remediation.ps1).
        var contosoOptions = new BulkRemediationOptions
        {
            Signing = new SigningSettings { Enabled = true, Thumbprint = ContentHashSigner.Contoso.Thumbprint, PublishScripts = true },
            Signer = signer,
        };
        var first = await BulkRemediation.GenerateAsync([msi, exe], outputRoot, contosoOptions);
        Assert.Equal(2, first.CreatedCount);
        Assert.Equal(2, signer.SignCalls);
        foreach (var item in first.Items)
        {
            Assert.True(ScriptSigning.HasSignature(File.ReadAllText(Path.Combine(item.OutputFolder!, RemovalRemediation.DetectionFile))));
            Assert.True(ScriptSigning.HasSignature(File.ReadAllText(Path.Combine(item.OutputFolder!, RemovalRemediation.RemediationFile))));
            Assert.True(ScriptSigning.HasSignature(File.ReadAllText(Path.Combine(item.OutputFolder!, RemovalRemediation.PublishFile))));
        }

        // Re-running with the same certificate reports Unchanged without re-signing.
        var signCallsBefore = signer.SignCalls;
        var second = await BulkRemediation.GenerateAsync([msi, exe], outputRoot, contosoOptions);
        Assert.Equal(2, second.UnchangedCount);
        Assert.Equal(signCallsBefore, signer.SignCalls);

        // Switching to a different certificate reports Updated and re-signs.
        var fabrikamOptions = new BulkRemediationOptions
        {
            Signing = new SigningSettings { Enabled = true, Thumbprint = ContentHashSigner.Fabrikam.Thumbprint, PublishScripts = true },
            Signer = signer,
        };
        var switched = await BulkRemediation.GenerateAsync([msi], outputRoot, fabrikamOptions);
        Assert.Equal(1, switched.UpdatedCount);
        Assert.Equal(signCallsBefore + 1, signer.SignCalls);

        // Turning signing off reports Updated and writes unsigned scripts.
        var unsigned = await BulkRemediation.GenerateAsync([msi], outputRoot, new BulkRemediationOptions { Signer = signer });
        Assert.Equal(1, unsigned.UpdatedCount);
        Assert.False(ScriptSigning.HasSignature(File.ReadAllText(Path.Combine(unsigned.Items[0].OutputFolder!, RemovalRemediation.DetectionFile))));

        // Per-item signing failure leaves existing files untouched and lets the other app succeed.
        var existingDetect = File.ReadAllText(Path.Combine(second.Items[0].OutputFolder!, RemovalRemediation.DetectionFile));
        var failOnce = true;
        signer.FailWhen = _ =>
        {
            if (failOnce)
            {
                failOnce = false;
                return true;
            }

            return false;
        };
        var partial = await BulkRemediation.GenerateAsync([msi, exe], outputRoot, contosoOptions);
        Assert.Equal(1, partial.FailedCount);
        Assert.Equal(1, partial.UnchangedCount);
        Assert.Equal(existingDetect, File.ReadAllText(Path.Combine(second.Items[0].OutputFolder!, RemovalRemediation.DetectionFile)));
        Assert.DoesNotContain(Directory.GetDirectories(outputRoot), d => Path.GetFileName(d).StartsWith(".packwright-", StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------ winget lookup toggle & rate limit

    [Fact]
    public async Task WingetLookupIsOffByDefaultAndStopsGracefullyOnRateLimitWhenEnabled()
    {
        using var work = TestPaths.Temp();
        var inputDir = Directory.CreateDirectory(Path.Combine(work, "Installers")).FullName;
        var outOff = Path.Combine(work, "OutOff");
        var outOn = Path.Combine(work, "OutOn");

        var exe1 = Path.Combine(inputDir, "AlphaApp-1.0.exe");
        var exe2 = Path.Combine(inputDir, "BetaApp-1.0.exe");
        File.WriteAllBytes(exe1, IconWriter.Program());
        File.WriteAllBytes(exe2, IconWriter.Program());

        var repo = new FakeWingetRepo
        {
            ThrowOnList = _ => new WingetUnavailableException("GitHub allows about 60 lookups an hour from one network, and that limit was reached."),
        };
        var winget = new WingetLookup(repo, (_, _) => Task.FromResult(new List<string>()));

        // Default UseWingetLookup == false never queries winget.
        var offResult = await BulkRemediation.GenerateAsync([exe1, exe2], outOff, new BulkRemediationOptions { Winget = winget });
        Assert.Equal(2, offResult.CreatedCount);
        Assert.Equal(0, repo.ListCalls);

        // When enabled and rate-limited, still generates both remediations locally and stops querying after the first rate-limit error.
        var onResult = await BulkRemediation.GenerateAsync(
            [exe1, exe2],
            outOn,
            new BulkRemediationOptions { UseWingetLookup = true, Winget = winget });
        Assert.Equal(2, onResult.CreatedCount);
        Assert.Equal(1, repo.ListCalls);
        Assert.Contains(onResult.Warnings, w => w.Contains("limit", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ARecognisedInstallerIsNeverLookedUpInWinget()
    {
        using var work = TestPaths.Temp();
        var nsis = Path.Combine(work, "FabrikamNotes-5.2.0-setup.exe");
        File.Copy(TestPaths.NsisExe, nsis);
        var inno = WriteInnoExe(work, "AlphaApp-1.0.exe", "Alpha App", "Contoso", "1.0");
        var unknown = Path.Combine(work, "BetaApp-1.0.exe");
        File.WriteAllBytes(unknown, IconWriter.Program());
        var repo = new FakeWingetRepo();
        var searched = new List<string>();
        var options = new BulkRemediationOptions
        {
            UseWingetLookup = true,
            Winget = new WingetLookup(repo, (analysis, _) =>
            {
                searched.Add(analysis.FileName);
                return Task.FromResult(new List<string>());
            }),
        };

        var known = await BulkRemediation.GenerateAsync([nsis, inno], Path.Combine(work, "Known"), options);
        Assert.Equal(2, known.CreatedCount);
        Assert.Empty(searched);
        Assert.Equal(0, repo.ListCalls);

        await BulkRemediation.GenerateAsync([unknown], Path.Combine(work, "Unknown"), options);
        Assert.Equal("BetaApp-1.0.exe", Assert.Single(searched));
    }

    // ------------------------------------------------------------------ reparse-point safety & cancellation

    [Fact]
    public async Task ReparsePointOutputRootThrowsAndDanglingTargetJunctionFailsOnlyThatItem()
    {
        using var work = TestPaths.Temp();
        var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
        var exe = Path.Combine(work, "FabrikamNotes-5.2.0-setup.exe");
        File.Copy(TestPaths.Msi, msi);
        File.Copy(TestPaths.NsisExe, exe);

        // Reparse-point outputRoot throws upfront.
        var realRoot = Directory.CreateDirectory(Path.Combine(work, "RealRoot")).FullName;
        var linkedRoot = Path.Combine(work, "LinkedRoot");
        TestPaths.CreateJunction(linkedRoot, realRoot);
        await Assert.ThrowsAsync<IOException>(() => BulkRemediation.GenerateAsync([msi], linkedRoot));

        // Dangling junction at one app's target folder fails only that app and never recreates the deleted external target.
        var outputRoot = Directory.CreateDirectory(Path.Combine(work, "Remediations")).FullName;
        var msiPlan = RemovalPlan.For(ProjectFactory.CreateForRemovalFromInstaller(msi));
        var msiTarget = RemediationLibrary.FolderFor(outputRoot, msiPlan);
        var outside = Directory.CreateDirectory(Path.Combine(work, "Outside")).FullName;
        TestPaths.CreateJunction(msiTarget, outside);
        Directory.Delete(outside);

        var result = await BulkRemediation.GenerateAsync([msi, exe], outputRoot);
        Assert.Equal(1, result.FailedCount);
        Assert.Equal(1, result.CreatedCount);
        Assert.False(Directory.Exists(outside));
        Assert.Contains(result.Items, i => i.SourcePath == msi && i.Outcome == BulkRemediationOutcome.Failed && i.Message.Contains("is a link"));
    }

    [Fact]
    public async Task CancellationReturnsCompletedItemsCleanlyWithoutPartialStagingFolders()
    {
        using var work = TestPaths.Temp();
        var inputDir = Directory.CreateDirectory(Path.Combine(work, "Installers")).FullName;
        var outputRoot = Path.Combine(work, "Remediations");

        var app1 = WriteMsix(inputDir, "App1.msix", "Contoso.App1", "Contoso App One");
        var app2 = WriteMsix(inputDir, "App2.msix", "Contoso.App2", "Contoso App Two");
        var app3 = WriteMsix(inputDir, "App3.msix", "Contoso.App3", "Contoso App Three");

        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress<BulkRemediationProgress>(p =>
        {
            if (p.Stage == BulkRemediationStage.Generating && p.LatestResult is not null)
            {
                cts.Cancel();
            }
        });

        var result = await BulkRemediation.GenerateAsync([app1, app2, app3], outputRoot, progress: progress, cancellationToken: cts.Token);

        Assert.True(result.Cancelled);
        Assert.Single(result.Items);
        Assert.Equal(BulkRemediationOutcome.Created, result.Items[0].Outcome);
        Assert.DoesNotContain(Directory.GetDirectories(outputRoot), d => Path.GetFileName(d).StartsWith(".packwright-", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DiscoverInstallersDeduplicatesMixedInputsAndSeparatesExplicitUnsupportedFiles()
    {
        using var work = TestPaths.Temp();
        var folder = Directory.CreateDirectory(Path.Combine(work, "Folder")).FullName;
        var msi = Path.Combine(folder, "ContosoAgent-2.4.1-x64.msi");
        File.Copy(TestPaths.Msi, msi);
        File.WriteAllText(Path.Combine(folder, "readme.txt"), "hi");
        var explicitMsp = Path.Combine(work, "fix.msp");
        File.WriteAllText(explicitMsp, "patch");

        var discovery = BulkRemediation.DiscoverInstallers([folder, msi, explicitMsp]);

        Assert.Single(discovery.Installers);
        Assert.Equal(msi, discovery.Installers[0]);
        Assert.Equal(1, discovery.IgnoredFileCount);
        var skipped = Assert.Single(discovery.Skipped);
        Assert.Equal(explicitMsp, skipped.SourcePath);
        Assert.Equal(BulkRemediationOutcome.Skipped, skipped.Outcome);
    }

    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
