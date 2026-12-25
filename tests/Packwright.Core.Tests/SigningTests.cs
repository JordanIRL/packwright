using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Library;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public class SigningTests
{
    private const string Timestamps = "http://timestamp.contoso.example";

    private readonly FakeSigner _signer = new();

    private BuildOptions Options(string? toolkit = null, string? output = null) => new()
    {
        ToolkitPath = toolkit ?? TestPaths.CreateToolkit(),
        OutputPath = output ?? TestPaths.NewTempDirectory(),
        Signer = _signer,
    };

    private static PackageProject Project(bool everything = false)
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Signing.Enabled = true;
        project.Signing.Thumbprint = FakeSigner.Contoso.Thumbprint;
        if (everything)
        {
            project.Signing.SettingsFiles = project.Signing.Remediation = project.Signing.PublishScripts = true;
            UseDetectionScript(project);
        }

        return project;
    }

    private static DetectionRule UseDetectionScript(PackageProject project, string script = "if (Test-Path 'C:\\Contoso é') { Write-Output 'Installed' }\r\n")
    {
        var rule = new DetectionRule { Kind = DetectionKind.Script, Script = script };
        project.Detection.Rules.Clear();
        project.Detection.Rules.Add(rule);
        return rule;
    }

    private static string AddExtension(string toolkit, string name, string text = "function Get-Contoso { 'é' }\r\n")
    {
        var folder = Directory.CreateDirectory(Path.Combine(toolkit, name)).FullName;
        File.WriteAllText(Path.Combine(folder, name + ".psd1"), $"@{{ RootModule = '{name}.psm1'; ModuleVersion = '1.0' }}\r\n");
        File.WriteAllText(Path.Combine(folder, name + ".psm1"), text, new UTF8Encoding(true));
        return folder;
    }

    private static string[] Snapshot(string output) =>
        Directory.GetFileSystemEntries(output, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(path => Path.GetRelativePath(output, path) + (Directory.Exists(path) ? "/" : " " + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))))
            .ToArray();

    private static bool HasBom(string file) => File.ReadAllBytes(file).AsSpan().StartsWith(Encoding.UTF8.Preamble);

    // ------------------------------------------------------------------ what a build signs

    [Fact]
    public async Task ABuildSignsNothingUnlessItWasAskedTo()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Signing.Thumbprint = FakeSigner.Contoso.Thumbprint;
        project.Signing.PublishScripts = true;

        var result = await PackageBuilder.BuildAsync(project, Options());

        Assert.False(new PackageProject().Signing.Enabled);
        Assert.Empty(result.SignedFiles);
        Assert.Empty(_signer.Signed);
        Assert.DoesNotContain("SIG #", File.ReadAllText(Path.Combine(result.PackagePath, "Invoke-AppDeployToolkit.ps1")));
        Assert.DoesNotContain(result.Log, line => line.Contains("Sign", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheSignedScriptIsTheGeneratedOneWithASignatureAndGoesIntoTheArchive()
    {
        var project = Project();
        var unsigned = await PackageBuilder.BuildAsync(ProjectFactory.CreateFromInstaller(TestPaths.Msi), Options());

        var result = await PackageBuilder.BuildAsync(project, Options());

        Assert.Equal([@"Package\Invoke-AppDeployToolkit.ps1"], result.SignedFiles);
        var script = Path.Combine(result.PackagePath, "Invoke-AppDeployToolkit.ps1");
        var before = File.ReadAllBytes(Path.Combine(unsigned.PackagePath, "Invoke-AppDeployToolkit.ps1"));
        Assert.True(File.ReadAllBytes(script).AsSpan().StartsWith(before));
        Assert.Contains("# SIG # Begin signature block", File.ReadAllText(script));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(File.ReadAllText(script)));

        var extracted = TestPaths.NewTempDirectory();
        await IntuneWinPacker.ExtractAsync(result.IntuneWinFile, extracted);
        Assert.Equal(File.ReadAllBytes(script), File.ReadAllBytes(Path.Combine(extracted, "Invoke-AppDeployToolkit.ps1")));
        Assert.Contains(result.Log, line => line.Contains(FakeSigner.Contoso.Thumbprint, StringComparison.Ordinal));
        Assert.True(result.Log.IndexOf(@"Signed Package\Invoke-AppDeployToolkit.ps1") < result.Log.IndexOf("Creating .intunewin package..."));
    }

    [Fact]
    public async Task EachOutputKeepsTheEncodingItsReaderNeeds()
    {
        var result = await PackageBuilder.BuildAsync(Project(everything: true), Options());

        Assert.Contains(@"Intune\Detection.ps1", result.SignedFiles);
        Assert.Contains(@"Intune\Publish-IntuneApp.ps1", result.SignedFiles);
        foreach (var file in new[] { "Detect.ps1", "Remediate.ps1", "Publish-Remediation.ps1" })
        {
            // Intune can't check the signature of a remediation script that starts with a byte order mark.
            Assert.Contains($@"Remediation\{file}", result.SignedFiles);
            Assert.False(HasBom(Path.Combine(result.RemediationPath, file)), file);
        }

        Assert.True(HasBom(Path.Combine(result.PackagePath, "Invoke-AppDeployToolkit.ps1")));
        Assert.True(HasBom(Path.Combine(result.PackagePath, "Config", "config.psd1")));
        Assert.True(HasBom(Path.Combine(result.IntunePath, "Detection.ps1")));
        Assert.True(HasBom(Path.Combine(result.IntunePath, "Publish-IntuneApp.ps1")));
        Assert.Equal(File.ReadAllBytes(Path.Combine(result.IntunePath, "Detection.ps1")), File.ReadAllBytes(Path.Combine(result.SandboxPath, "Detection.ps1")));
        Assert.Equal(result.SignedFiles.Count, _signer.Signed.Count);
        foreach (var file in result.SignedFiles)
        {
            Assert.True(ScriptSigning.HasSignature(File.ReadAllText(Path.Combine(Path.GetDirectoryName(result.PackagePath)!, file))), file);
        }
    }

    [Fact]
    public async Task VendorFilesAndExtensionsThatAreSignedAlreadyAreLeftAlone()
    {
        var work = TestPaths.NewTempDirectory();
        var support = Path.Combine(work, "Vendor.ps1");
        File.WriteAllText(support, "Write-Output 'vendor'\n");
        var toolkit = TestPaths.CreateToolkit();
        AddExtension(toolkit, "PSAppDeployToolkit.Extensions");
        var theirs = AddExtension(toolkit, "PSAppDeployToolkit.Fabrikam", "function Get-Fabrikam { }\r\n# SIG # Begin signature block\r\n# QUJD\r\n# SIG # End signature block\r\n");
        var project = Project(everything: true);
        project.Files.Add(new PackageFile { SourcePath = support, Folder = PackageFolder.SupportFiles });

        var result = await PackageBuilder.BuildAsync(project, Options(toolkit));

        Assert.Equal(File.ReadAllBytes(support), File.ReadAllBytes(Path.Combine(result.PackagePath, "SupportFiles", "Vendor.ps1")));
        Assert.Equal(File.ReadAllBytes(TestPaths.Msi), File.ReadAllBytes(Path.Combine(result.PackagePath, "Files", Path.GetFileName(TestPaths.Msi))));
        Assert.Equal(File.ReadAllBytes(Path.Combine(theirs, "PSAppDeployToolkit.Fabrikam.psm1")),
            File.ReadAllBytes(Path.Combine(result.PackagePath, "PSAppDeployToolkit.Fabrikam", "PSAppDeployToolkit.Fabrikam.psm1")));
        Assert.Equal(File.ReadAllBytes(Path.Combine(toolkit, "PSAppDeployToolkit", "PSAppDeployToolkit.psd1")),
            File.ReadAllBytes(Path.Combine(result.PackagePath, "PSAppDeployToolkit", "PSAppDeployToolkit.psd1")));
        Assert.Contains(@"Package\PSAppDeployToolkit.Extensions\PSAppDeployToolkit.Extensions.psm1", result.SignedFiles);
        Assert.Contains(@"Package\PSAppDeployToolkit.Fabrikam\PSAppDeployToolkit.Fabrikam.psd1", result.SignedFiles);
        Assert.DoesNotContain(@"Package\PSAppDeployToolkit.Fabrikam\PSAppDeployToolkit.Fabrikam.psm1", result.SignedFiles);
        Assert.DoesNotContain(result.SignedFiles, f => f.StartsWith(@"Package\PSAppDeployToolkit\", StringComparison.OrdinalIgnoreCase) || f.Contains("Files", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheListBeforeABuildIsExactlyWhatTheBuildSigns()
    {
        var toolkit = TestPaths.CreateToolkit();
        AddExtension(toolkit, "PSAppDeployToolkit.Extensions");
        var signed = "\r\n# SIG # Begin signature block\r\n# QUJD\r\n# SIG # End signature block\r\n";
        var strings = File.ReadAllText(Path.Combine(toolkit, "Strings", "strings.psd1"));

        // Packwright edits the German subtitles, which drops the signature. It has nothing to change in the French file.
        Directory.CreateDirectory(Path.Combine(toolkit, "Strings", "de"));
        Directory.CreateDirectory(Path.Combine(toolkit, "Strings", "fr"));
        File.WriteAllText(Path.Combine(toolkit, "Strings", "de", "strings.psd1"), strings + signed);
        File.WriteAllText(Path.Combine(toolkit, "Strings", "fr", "strings.psd1"), "@{ Contoso = 'Bonjour' }" + signed);
        File.AppendAllText(Path.Combine(toolkit, "Config", "config.psd1"), signed);
        var project = Project(everything: true);

        var expected = SigningPlan.Expected(project, toolkit).Where(f => SigningPlan.Includes(project, f.Group)).Select(f => f.Path).ToList();
        var result = await PackageBuilder.BuildAsync(project, Options(toolkit));

        Assert.Equal(expected.Order(StringComparer.Ordinal), result.SignedFiles.Order(StringComparer.Ordinal));
        Assert.Contains(@"Package\Config\config.psd1", expected);
        Assert.Contains(@"Package\Strings\de\strings.psd1", expected);
        Assert.DoesNotContain(@"Package\Strings\fr\strings.psd1", expected);

        project.Signing.SettingsFiles = project.Signing.Extensions = project.Signing.DetectionScript = project.Signing.Remediation = project.Signing.PublishScripts = false;
        result = await PackageBuilder.BuildAsync(project, Options(toolkit));
        Assert.Equal([@"Package\Invoke-AppDeployToolkit.ps1"], result.SignedFiles);
    }

    [Fact]
    public async Task ADetectionScriptThatWasSignedBeforeGetsTheChosenSignatureInstead()
    {
        var project = Project();
        UseDetectionScript(project, "Write-Output 'Installed'\r\n\r\n# SIG # Begin signature block\r\n# T0xE\r\n# SIG # End signature block\r\n");

        var result = await PackageBuilder.BuildAsync(project, Options());

        var text = File.ReadAllText(Path.Combine(result.IntunePath, "Detection.ps1"));
        Assert.DoesNotContain("T0xE", text);
        Assert.StartsWith("Write-Output 'Installed'\r\n\r\n# SIG # Begin signature block", text);
        Assert.Equal(2, text.Split("signature block").Length - 1);
    }

    [Fact]
    public async Task TheTimestampServiceIsUsedForEveryFile()
    {
        var project = Project();
        project.Signing.TimestampServer = Timestamps;

        var result = await PackageBuilder.BuildAsync(project, Options());

        Assert.Equal(Timestamps, _signer.TimestampServer);
        Assert.Contains(result.Log, line => line.Contains(Timestamps, StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ failures keep the build before

    public static TheoryData<string, string> Failures => new()
    {
        { "missing", "isn't on this PC" },
        { "expired", "expired on" },
        { "not yet valid", "isn't valid until" },
        { "no private key", "has no private key" },
        { "no certificate chosen", "Choose the certificate" },
        { "https timestamp service", "http://" },
        { "timestamp service unreachable", "Couldn't get a timestamp from " + Timestamps },
        { "signing refused", "Access to the key was denied" },
        { "nothing signed", "wasn't signed" },
        { "untrusted", "root certificate which is not trusted" },
        { "another certificate", "signed with another certificate" },
        { "signature doesn't match", "changed after it was signed" },
        { "script changed while signing", "changed while it was being signed" },
        { "code added after the signature", "something other than a signature" },
        { "script changed while its signature was read", "changed after it was signed" },
        { "script changed after its check", "changed after it was signed" },
        { "script deleted after its check", "changed after it was signed" },
        { "stopped while signing", "" },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task ASigningProblemStopsTheBuildAndKeepsThePreviousOne(string problem, string message)
    {
        var options = Options();
        var first = await PackageBuilder.BuildAsync(ProjectFactory.CreateFromInstaller(TestPaths.Msi), options);
        File.WriteAllText(Path.Combine(first.SandboxPath, "Results", "report.json"), "previous report");
        var before = Snapshot(options.OutputPath);
        var project = Project(everything: true);
        project.App.Version = "9.9.9";
        using var cancel = new CancellationTokenSource();
        var progress = new Watcher(_ => { });
        void Replace(SigningCertificate certificate)
        {
            _signer.Certificates.Clear();
            _signer.Certificates.Add(certificate);
        }

        void ForScript(Action<string> change) => _signer.AfterSigning = file =>
        {
            if (Path.GetFileName(file) == "Invoke-AppDeployToolkit.ps1")
            {
                change(file);
            }
        };

        switch (problem)
        {
            case "missing": _signer.Certificates.Clear(); break;
            case "expired": Replace(FakeSigner.Certificate("Contoso Code Signing", 'A', -400, -1)); break;
            case "not yet valid": Replace(FakeSigner.Certificate("Contoso Code Signing", 'A', 5)); break;
            case "no private key": Replace(FakeSigner.Certificate("Contoso Code Signing", 'A', hasKey: false)); break;
            case "no certificate chosen": project.Signing.Thumbprint = string.Empty; break;
            case "https timestamp service": project.Signing.TimestampServer = "https://timestamp.contoso.example"; break;
            case "timestamp service unreachable":
                project.Signing.TimestampServer = Timestamps;
                _signer.TimestampsWork = false;
                break;
            case "signing refused": _signer.BeforeSigning = () => throw new SigningException("Access to the key was denied."); break;
            case "nothing signed": ForScript(f => File.WriteAllText(f, ScriptSigning.WithoutSignature(File.ReadAllText(f)), new UTF8Encoding(true))); break;
            case "untrusted":
                _signer.Reading = (_, s) => s with { Status = "UnknownError", Message = "A certificate chain processed, but terminated in a root certificate which is not trusted by the trust provider" };
                break;
            case "another certificate": _signer.Reading = (_, s) => s with { Thumbprint = new string('B', 40) }; break;
            case "signature doesn't match": _signer.Reading = (f, s) => Path.GetFileName(f) == "Remediate.ps1" ? s with { Status = ScriptSignature.HashMismatch } : s; break;
            case "script changed while signing": ForScript(f => File.WriteAllText(f, File.ReadAllText(f).Replace("Contoso", "Fabrikam"), new UTF8Encoding(true))); break;
            case "code added after the signature": ForScript(f => File.AppendAllText(f, "Remove-Item C:\\Contoso\r\n")); break;
            case "script changed while its signature was read":
                _signer.Reading = (f, s) =>
                {
                    File.AppendAllText(f, "# more\r\n");
                    return s;
                };
                break;
            case "script changed after its check": progress = new(line => OnArchive(line, f => File.AppendAllText(f, "Write-Output 'more'\r\n"))); break;
            case "script deleted after its check": progress = new(line => OnArchive(line, File.Delete)); break;
            case "stopped while signing": _signer.BeforeSigning = cancel.Cancel; break;
        }

        // Just before the finished build replaces the one before it.
        void OnArchive(string line, Action<string> change)
        {
            if (line == "Wrote Windows Sandbox test files")
            {
                change(Directory.GetFiles(options.OutputPath, "Invoke-AppDeployToolkit.ps1", SearchOption.AllDirectories).Single(f => f.Contains(".packwright-", StringComparison.Ordinal)));
            }
        }

        var error = await Record.ExceptionAsync(() => PackageBuilder.BuildAsync(project, options, progress, cancel.Token));

        if (problem == "stopped while signing")
        {
            Assert.IsAssignableFrom<OperationCanceledException>(error);
        }
        else
        {
            Assert.Contains(message, Assert.IsType<SigningException>(error).Message, StringComparison.Ordinal);
        }

        Assert.Equal(before, Snapshot(options.OutputPath));
        Assert.True(PackageBuilder.HasPublishFiles(first.IntunePath, first.BuildId));
    }

    private sealed class Watcher(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    [Fact]
    public async Task ACertificateProblemIsReportedBeforeAnythingIsCopied()
    {
        _signer.Certificates.Clear();
        var log = new List<string>();
        var options = Options();

        await Assert.ThrowsAsync<SigningException>(() => PackageBuilder.BuildAsync(Project(), options, new Watcher(log.Add)));

        Assert.Empty(log);
        Assert.Empty(Directory.GetFileSystemEntries(options.OutputPath));
    }

    [Fact]
    public async Task ASignatureBlockInsideAStepStopsTheBuildAsTheScriptCouldNotRun()
    {
        const string block = "# SIG # Begin signature block\n# QUJD\n# SIG # End signature block\n";
        PackageProject With(string script)
        {
            var project = Project();
            project.Install.Post.Add(new Step("custom", new Dictionary<string, string> { ["Script"] = script }));
            return project;
        }

        // The script indents the first one. Windows would still sign it, but PowerShell wouldn't run it.
        foreach (var script in new[] { $"Write-Output 'a'\n{block}Write-Output 'b'", $"$text = @'\n{block}'@\nWrite-Output $text" })
        {
            var error = await Assert.ThrowsAsync<SigningException>(() => PackageBuilder.BuildAsync(With(script), Options()));
            Assert.Contains("signature block", error.Message);
        }

        // The checks before a build find the first one too. Mentioning a block inside a line is fine.
        Assert.Contains(ProjectValidator.Validate(With($"Write-Output 'a'\n{block}Write-Output 'b'"), signer: _signer), i => i.Area == IssueArea.Script && i.Severity == IssueSeverity.Error);
        await PackageBuilder.BuildAsync(With("$found = $text.IndexOf('# SIG # Begin signature block')"), Options());
    }

    [Fact]
    public async Task AScriptThatOutgrowsIntunesLimitWithItsSignatureStopsTheBuild()
    {
        var project = Project();
        var script = "Write-Output 'Installed'\r\n#" + new string('x', RemovalRemediation.MaxScriptBytes - 100);
        UseDetectionScript(project, script);

        var error = await Assert.ThrowsAsync<SigningException>(() => PackageBuilder.BuildAsync(project, Options()));

        Assert.Contains("200 KB", error.Message);
    }

    // ------------------------------------------------------------------ remediation exports

    [Fact]
    public void AnExportSignsTheRemediationOnlyWhenChosen()
    {
        var project = Project();
        var folder = TestPaths.NewTempDirectory();

        RemovalRemediation.Export(folder, project, signer: _signer);
        Assert.Empty(_signer.Signed);

        project.Signing.Remediation = true;
        RemovalRemediation.Export(folder, project, signer: _signer);
        Assert.Equal(["Detect.ps1", "Remediate.ps1"], _signer.Signed);
        Assert.False(ScriptSigning.HasSignature(File.ReadAllText(Path.Combine(folder, "Publish-Remediation.ps1"))));

        // A remediation without a package has nothing else to sign, so turning signing on is enough.
        project.Signing.Remediation = false;
        project.Signing.PublishScripts = true;
        project.RemediationOnly = true;
        _signer.Signed.Clear();
        RemovalRemediation.Export(folder, project, signer: _signer);
        Assert.Equal(["Detect.ps1", "Remediate.ps1", "Publish-Remediation.ps1"], _signer.Signed);
        Assert.Equal(_signer.Signed, SigningPlan.Expected(project, toolkitPath: null).Select(f => f.Path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFailedExportKeepsTheFilesThatWereThere(bool certificateIsMissing)
    {
        var project = Project();
        project.Signing.Remediation = true;
        var folder = TestPaths.NewTempDirectory();
        RemovalRemediation.Export(folder, project, signer: _signer);
        var before = Snapshot(folder);
        if (certificateIsMissing)
        {
            _signer.Certificates.Clear();
        }
        else
        {
            _signer.Reading = (_, s) => s with { Status = ScriptSignature.HashMismatch };
        }

        Assert.Throws<SigningException>(() => RemovalRemediation.Export(folder, project, signer: _signer));

        Assert.Equal(before, Snapshot(folder));
    }

    // ------------------------------------------------------------------ project, fingerprint and template

    [Fact]
    public void SigningThatIsOffLeavesEarlierBuildsCurrentAndEveryChoiceCountsOnceItIsOn()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        string Now() => ProjectFingerprint.Compute(project, "SOURCES");
        var before = Now();
        var older = JsonNode.Parse(ProjectSerializer.Serialize(project))!.AsObject();
        Assert.True(older.Remove("signing"));
        Assert.Equal(before, ProjectFingerprint.Compute(ProjectSerializer.Deserialize(older.ToJsonString()), "SOURCES"));

        project.Signing.Thumbprint = FakeSigner.Contoso.Thumbprint;
        project.Signing.Remediation = true;
        Assert.Equal(before, Now());

        var seen = new HashSet<string> { before };
        foreach (var change in new Action<SigningSettings>[]
        {
            s => s.Enabled = true,
            s => s.Thumbprint = new string('B', 40),
            s => s.TimestampServer = Timestamps,
            s => s.Extensions = false,
            s => s.SettingsFiles = true,
            s => s.DetectionScript = false,
            s => s.Remediation = false,
            s => s.PublishScripts = true,
        })
        {
            change(project.Signing);
            Assert.True(seen.Add(Now()));
        }

        project.Signing.Enabled = false;
        Assert.Equal(before, Now());
    }

    [Fact]
    public async Task ABuildStaysCurrentUntilASigningChoiceChanges()
    {
        var project = Project();
        var result = await PackageBuilder.BuildAsync(project, Options());

        Assert.True(ProjectFingerprint.Matches(project, result.Fingerprint));
        project.Signing.Thumbprint = new string('B', 40);
        Assert.False(ProjectFingerprint.Matches(project, result.Fingerprint));
    }

    [Theory]
    [InlineData("http://user:secret@timestamp.contoso.example/ts", "http://timestamp.contoso.example/ts")]
    [InlineData("  http://timestamp.contoso.example  ", "http://timestamp.contoso.example")]
    public void AProjectNeverKeepsAPasswordFromATimestampAddress(string typed, string kept)
    {
        var project = Project();
        project.Signing.TimestampServer = typed;

        Assert.Equal(kept, project.Signing.TimestampServer);
        var json = ProjectSerializer.Serialize(project);
        Assert.DoesNotContain("secret", json);
        Assert.DoesNotContain("secret", ProjectSerializer.Serialize(ProjectSerializer.Deserialize(json.Replace(kept, typed))));
    }

    [Fact]
    public void ACopiedThumbprintLosesItsSpacesAndHiddenMarks()
    {
        var settings = new SigningSettings { Thumbprint = "\u200Ea1 b2 c3 d4 e5 f6 a1 b2 c3 d4 e5 f6 a1 b2 c3 d4 e5 f6 a1 b2" };

        Assert.Equal("A1B2C3D4E5F6A1B2C3D4E5F6A1B2C3D4E5F6A1B2", settings.Thumbprint);
        Assert.True(SigningSettings.IsThumbprint(settings.Thumbprint));
    }

    [Fact]
    public void ATemplateCarriesTheChoicesButOnlyTheThumbprintOfTheCertificate()
    {
        var source = Project();
        source.Signing.TimestampServer = Timestamps;
        source.Signing.Remediation = true;
        source.Signing.Extensions = false;
        var format = new TemplateFormat();
        var template = PackageTemplate.Capture(source, [TemplateSection.Signing]);
        template.Name = "Signed packages";

        var json = format.Serialize(template);
        var target = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        Assert.Empty(format.Deserialize(json).ApplyTo(target, "4.1.8"));

        Assert.True(target.Signing.Enabled);
        Assert.Equal(source.Signing.Thumbprint, target.Signing.Thumbprint);
        Assert.Equal(Timestamps, target.Signing.TimestampServer);
        Assert.True(target.Signing.Remediation);
        Assert.False(target.Signing.Extensions);
        Assert.DoesNotContain("Contoso Code Signing", json);
        Assert.DoesNotContain("password", json, StringComparison.OrdinalIgnoreCase);
        foreach (var damaged in new[] { json.Replace(source.Signing.Thumbprint, "not a thumbprint"), json.Replace(Timestamps, "http://user:secret@contoso.example"), json.Replace(Timestamps, "file:///C:/ts") })
        {
            Assert.NotEqual(json, damaged);
            Assert.ThrowsAny<Exception>(() => format.Deserialize(damaged));
        }
    }

    // ------------------------------------------------------------------ checks before a build

    [Fact]
    public void TheChecksNameACertificateProblemOnlyWhenSigningIsOn()
    {
        List<ValidationIssue> Issues(PackageProject p) => ProjectValidator.Validate(p, checkGeneratedScript: false, signer: _signer).Where(i => i.Area == IssueArea.Signing).ToList();
        var project = Project();
        Assert.Empty(Issues(project));

        _signer.Certificates.Clear();
        Assert.Contains(FakeSigner.Contoso.Thumbprint, Assert.Single(Issues(project)).Message);
        Assert.Equal(IssueSeverity.Error, Issues(project)[0].Severity);

        project.Signing.Enabled = false;
        Assert.Empty(Issues(project));

        var remediation = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        remediation.RemediationOnly = true;
        remediation.Signing.Enabled = true;
        Assert.Single(Issues(remediation));
    }

    [Fact]
    public void ADetectionRuleThatNeedsASignatureWarnsWhenTheScriptWillNotHaveOne()
    {
        var project = Project();
        var rule = UseDetectionScript(project);
        bool Warns() => ProjectValidator.Validate(project, checkGeneratedScript: false, signer: _signer).Any(i => i.Target == rule && i.Message.Contains("signed", StringComparison.Ordinal));

        Assert.False(Warns());
        rule.EnforceSignatureCheck = true;
        Assert.False(Warns());
        project.Signing.DetectionScript = false;
        Assert.True(Warns());
        project.Signing.DetectionScript = true;
        project.Signing.Enabled = false;
        Assert.True(Warns());
        rule.Script += "# SIG # Begin signature block\r\n# QUJD\r\n# SIG # End signature block\r\n";
        Assert.False(Warns());
    }

    [Fact]
    public async Task ImportingASignedPackageLeavesTheSignatureBehindAndSaysSo()
    {
        var plain = await PackageBuilder.BuildAsync(ProjectFactory.CreateFromInstaller(TestPaths.Msi), Options());
        var signed = await PackageBuilder.BuildAsync(Project(), Options());

        var before = ScriptImporter.ImportFolder(plain.PackagePath);
        var after = ScriptImporter.ImportFolder(signed.PackagePath);

        Assert.True(after.Success);
        Assert.False(after.Project.Signing.Enabled);
        Assert.DoesNotContain("SIG #", ProjectSerializer.Serialize(after.Project));
        Assert.Equal(before.Project.AllSteps().Select(s => s.Step.Type), after.Project.AllSteps().Select(s => s.Step.Type));
        Assert.DoesNotContain(before.Messages, i => i.Message.Contains("was signed", StringComparison.Ordinal));
        Assert.Contains(after.Messages, i => i.Message.Contains("was signed", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ signatures made by Windows

    /// <summary>A sample signed in Windows Sandbox. Git may have changed its line endings.</summary>
    private static string Sample(string name) =>
        File.ReadAllText(Path.Combine(TestPaths.Fixtures, "Signed", name + ".ps1")).ReplaceLineEndings("\r\n");

    [Fact]
    public void SigningAnUnchangedRemediationAgainDoesNotCountAsAChange()
    {
        string Hash(string detect, string remediate)
        {
            var folder = TestPaths.NewTempDirectory();
            File.WriteAllText(Path.Combine(folder, "Detect.ps1"), detect);
            File.WriteAllText(Path.Combine(folder, "Remediate.ps1"), remediate);
            return RemediationLibrary.ScriptsHash(folder);
        }

        var first = Sample("signed-1");
        var again = Sample("signed-2");
        var timestamped = Sample("signed-timestamped");
        Assert.NotEqual(first, timestamped);
        Assert.Equal(Hash(first, first), Hash(again, timestamped));

        // Another certificate, no signature and other code all have to reach Intune.
        var plain = ScriptSigning.WithoutSignature(first);
        Assert.Equal("Write-Output 'Contoso'\r\n", plain);
        Assert.Equal(4, new[] { Hash(first, first), Hash(first, Sample("signed-other")), Hash(plain, plain), Hash(first, first.Replace("Contoso", "Fabrikam")) }.Distinct().Count());

        // The hash of scripts without a signature is the one earlier versions recorded.
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plain + "\0" + plain + "\0"))), Hash(plain, plain));
    }

    [Fact]
    public void WindowsDoesNotAcceptACertificateThisPcDoesNotTrust()
    {
        var folder = TestPaths.NewTempDirectory();
        var file = Path.Combine(folder, "signed.ps1");
        var changed = Path.Combine(folder, "changed.ps1");
        File.WriteAllText(file, Sample("signed-timestamped"));
        File.WriteAllText(changed, Sample("signed-1").Replace("Contoso", "Fabrikam"));

        var signatures = new WindowsScriptSigner().Read([file, changed], CancellationToken.None);

        Assert.Equal("UnknownError", signatures[0].Status);
        Assert.True(signatures[0].HasTimestamp);
        Assert.Equal(40, signatures[0].Thumbprint.Length);
        Assert.Equal(ScriptSignature.HashMismatch, signatures[1].Status);
    }

    // ------------------------------------------------------------------ Windows

    [Fact]
    public void WindowsReadsTheSignaturesOfFilesWithAnyName()
    {
        var folder = Directory.CreateDirectory(Path.Combine(TestPaths.NewTempDirectory(), "Contoso's [é] $x")).FullName;
        var plain = Path.Combine(folder, "plain.ps1");
        var made = Path.Combine(folder, "made up.ps1");
        File.WriteAllText(plain, "Write-Output 'a'\r\n");
        File.WriteAllText(made, "Write-Output 'a'\r\n# SIG # Begin signature block\r\n# QUJD\r\n# SIG # End signature block\r\n");

        var signatures = new WindowsScriptSigner().Read([plain, made], CancellationToken.None);

        Assert.Equal(2, signatures.Count);
        Assert.Equal(ScriptSignature.NotSigned, signatures[0].Status);
        Assert.NotEqual(ScriptSignature.Valid, signatures[1].Status);
        Assert.All(signatures, s => Assert.False(s.HasTimestamp));
    }

    [Fact]
    public void WindowsLeavesAFileAloneWhenTheCertificateIsMissing()
    {
        var file = Path.Combine(TestPaths.NewTempDirectory(), "script.ps1");
        File.WriteAllText(file, "Write-Output 'a'\r\n");

        var error = Assert.Throws<SigningException>(() => new WindowsScriptSigner().Sign([file], FakeSigner.Contoso, null, CancellationToken.None));

        Assert.Contains(FakeSigner.Contoso.Thumbprint, error.Message);
        Assert.Equal("Write-Output 'a'\r\n", File.ReadAllText(file));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(WindowsScriptSigner.Script));
    }

    [Fact]
    public void OnlyCertificatesMadeForSigningCodeAreOffered()
    {
        // These exist in memory only. Nothing is added to a certificate store.
        using var key = RSA.Create(2048);
        X509Certificate2 Make(string? usage)
        {
            var request = new CertificateRequest("CN=Contoso Test, O=Contoso", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            if (usage is not null)
            {
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(usage)], false));
            }

            return request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
        }

        using var code = Make("1.3.6.1.5.5.7.3.3");
        using var mail = Make("1.3.6.1.5.5.7.3.4");
        using var any = Make(null);
        Assert.True(WindowsScriptSigner.SignsCode(code));
        Assert.False(WindowsScriptSigner.SignsCode(mail));
        Assert.False(WindowsScriptSigner.SignsCode(any));

        var described = WindowsScriptSigner.Describe(code);
        Assert.Equal("Contoso Test", described.Name);
        Assert.Equal(code.Thumbprint, described.Thumbprint);
        Assert.Null(described.Problem(DateTimeOffset.Now));
        Assert.NotNull(described.Problem(DateTimeOffset.Now.AddDays(2)));
        _ = new WindowsScriptSigner().FindCertificates();
    }
}