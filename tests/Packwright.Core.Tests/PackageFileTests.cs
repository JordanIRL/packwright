using System.Diagnostics;
using System.Text;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Workflow;

namespace Packwright.Core.Tests;

/// <summary>Files as they come from discs, shares and older tools.</summary>
public class PackageFileTests
{
    /// <summary>
    /// Signs with the cmdlet that Windows has, and a certificate that only exists in its memory. No PC trusts that one, so
    /// only what the cmdlet does to the files is real here.
    /// </summary>
    private sealed class InMemorySigner : IScriptSigner
    {
        public IReadOnlyList<SigningCertificate> FindCertificates() => [FakeSigner.Contoso];

        public void Sign(IReadOnlyList<string> files, SigningCertificate certificate, string? timestampServer, CancellationToken ct)
        {
            var list = Path.Combine(TestPaths.NewTempDirectory(), "files.txt");
            File.WriteAllLines(list, files);
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", """
                $ErrorActionPreference = 'Stop'
                $rsa = [System.Security.Cryptography.RSA]::Create(2048)
                $request = [System.Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=Contoso Test', $rsa, 'SHA256', [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
                $usages = [System.Security.Cryptography.OidCollection]::new()
                $null = $usages.Add([System.Security.Cryptography.Oid]::new('1.3.6.1.5.5.7.3.3'))
                $request.CertificateExtensions.Add([System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]::new($usages, $false))
                $certificate = $request.CreateSelfSigned([System.DateTimeOffset]::Now.AddDays(-1), [System.DateTimeOffset]::Now.AddDays(1))
                foreach ($file in [System.IO.File]::ReadAllLines($env:PACKWRIGHT_TEST_FILES)) { $null = Set-AuthenticodeSignature -LiteralPath $file -Certificate $certificate -HashAlgorithm SHA256 }
                """ })
            {
                start.ArgumentList.Add(argument);
            }

            start.Environment["PACKWRIGHT_TEST_FILES"] = list;
            start.Environment.Remove("PSModulePath");
            using var process = Process.Start(start)!;
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, error);
        }

        public IReadOnlyList<ScriptSignature> Read(IReadOnlyList<string> files, CancellationToken ct) =>
            [.. files.Select(_ => new ScriptSignature(ScriptSignature.Valid, string.Empty, FakeSigner.Contoso.Thumbprint, false))];
    }

    [Fact]
    public async Task ExtensionsAreSignedWhateverWroteThem()
    {
        const string name = "PSAppDeployToolkit.Contoso";
        const string manifest = "@{ RootModule = 'PSAppDeployToolkit.Contoso.psm1'; ModuleVersion = '1.0'; Author = 'Zoë' }\r\n";
        const string format = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<Configuration>\r\n  <ViewDefinitions />\r\n</Configuration>\r\n";
        var toolkit = TestPaths.CreateToolkit();
        var folder = Directory.CreateDirectory(Path.Combine(toolkit, name)).FullName;

        // New-ModuleManifest in Windows PowerShell writes UTF-16.
        File.WriteAllText(Path.Combine(folder, name + ".psd1"), manifest, Encoding.Unicode);
        File.WriteAllText(Path.Combine(folder, "Other.psd1"), manifest, Encoding.BigEndianUnicode);
        File.WriteAllText(Path.Combine(folder, name + ".Format.ps1xml"), format, new UTF8Encoding(true));
        File.WriteAllText(Path.Combine(folder, name + ".psm1"), string.Empty);
        File.WriteAllText(Path.Combine(folder, "ReadOnly.ps1"), "'x'\n");
        File.SetAttributes(Path.Combine(folder, "ReadOnly.ps1"), FileAttributes.ReadOnly);
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Signing.Enabled = true;
        project.Signing.Thumbprint = FakeSigner.Contoso.Thumbprint;

        var result = await PackageBuilder.BuildAsync(project, new BuildOptions { ToolkitPath = toolkit, OutputPath = TestPaths.NewTempDirectory(), Signer = new InMemorySigner() });

        var built = Path.Combine(result.PackagePath, name);
        Assert.Equal(5, Directory.GetFiles(built).Length);
        Assert.All(Directory.GetFiles(built), f => Assert.True(ScriptSigning.HasSignature(File.ReadAllText(f)), f));
        Assert.Equal(manifest, ScriptSigning.WithoutSignature(File.ReadAllText(Path.Combine(built, name + ".psd1"))));
        Assert.Equal([0xFF, 0xFE], File.ReadAllBytes(Path.Combine(built, name + ".psd1"))[..2]);
        Assert.Equal(manifest, ScriptSigning.WithoutSignature(File.ReadAllText(Path.Combine(built, "Other.psd1"))));
        Assert.Equal(format, ScriptSigning.WithoutSignature(File.ReadAllText(Path.Combine(built, name + ".Format.ps1xml"))));
        Assert.True(string.IsNullOrWhiteSpace(ScriptSigning.WithoutSignature(File.ReadAllText(Path.Combine(built, name + ".psm1")))));

        // The next build finds them signed and leaves them alone.
        var again = Path.Combine(toolkit, "PSAppDeployToolkit.Signed");
        ToolkitLibrary.CopyDirectory(built, again);
        Assert.DoesNotContain(SigningPlan.Expected(project, toolkit), f => f.Path.Contains("PSAppDeployToolkit.Signed"));
        File.SetAttributes(Path.Combine(folder, "ReadOnly.ps1"), FileAttributes.Normal);
    }

    [Fact]
    public async Task ReadOnlyFilesLeaveNoCopiesBehind()
    {
        var work = TestPaths.NewTempDirectory();
        var msi = Path.Combine(work, "setup.msi");
        File.Copy(TestPaths.Msi, msi);
        var data = Directory.CreateDirectory(Path.Combine(work, "Data")).FullName;
        File.WriteAllText(Path.Combine(data, "a.txt"), "a");
        foreach (var file in new[] { msi, Path.Combine(data, "a.txt") })
        {
            File.SetAttributes(file, FileAttributes.ReadOnly);
        }

        var output = TestPaths.NewTempDirectory();
        var project = ProjectFactory.CreateFromInstaller(msi);
        project.Files.Add(new PackageFile { SourcePath = data, IsDirectory = true });
        var options = new BuildOptions { ToolkitPath = TestPaths.CreateToolkit(), OutputPath = output };

        await PackageBuilder.BuildAsync(project, options);

        // Packages from before this hold read-only files, which have to go too.
        File.SetAttributes(Path.Combine(output, "Package", "Files", "setup.msi"), FileAttributes.ReadOnly);
        await PackageBuilder.BuildAsync(project, options);
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PackageBuilder.BuildAsync(project, options, new Reports(l =>
        {
            if (l.StartsWith("Creating .intunewin", StringComparison.Ordinal))
            {
                stop.Cancel();
            }
        }), stop.Token));

        Assert.Equal(["Intune", "Package", "Remediation", "Sandbox"], Directory.GetFileSystemEntries(output).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.False(File.GetAttributes(Path.Combine(output, "Package", "Files", "setup.msi")).HasFlag(FileAttributes.ReadOnly));
        Assert.True(File.GetAttributes(msi).HasFlag(FileAttributes.ReadOnly));
        foreach (var file in new[] { msi, Path.Combine(data, "a.txt") })
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }
    }

    private sealed class Reports(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    [Fact]
    public async Task AFolderAddedToOneThatHasItAlreadyLeavesTheBuildCurrent()
    {
        var work = TestPaths.NewTempDirectory();
        var app = Path.Combine(work, "App");
        var ours = Path.Combine(work, "Ours", "Config");
        Directory.CreateDirectory(Path.Combine(app, "Config"));
        Directory.CreateDirectory(ours);
        File.WriteAllText(Path.Combine(app, "Config", "vendor.ini"), "vendor");
        File.WriteAllText(Path.Combine(ours, "site.ini"), "ours");
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Files.Add(new PackageFile { SourcePath = app, IsDirectory = true });
        project.Files.Add(new PackageFile { SourcePath = ours, IsDirectory = true, SubFolder = "App" });

        var result = await PackageBuilder.BuildAsync(project, new BuildOptions { ToolkitPath = TestPaths.CreateToolkit(), OutputPath = TestPaths.NewTempDirectory() });

        Assert.Equal(["site.ini", "vendor.ini"], Directory.GetFiles(Path.Combine(result.PackagePath, "Files", "App", "Config")).Select(Path.GetFileName).Order());
        project.Status.LastBuilt = DateTimeOffset.Now;
        project.Status.LastBuildId = result.BuildId;
        project.Status.LastBuildFingerprint = result.Fingerprint;
        Assert.False(PackageWorkflow.Evaluate(project, []).ChangedSinceBuild);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFileAddedToAFolderReplacesTheOneInItAndTheBuildIsCurrent(bool folderFirst)
    {
        var work = TestPaths.NewTempDirectory();
        var data = Directory.CreateDirectory(Path.Combine(work, "Data")).FullName;
        File.WriteAllText(Path.Combine(data, "settings.ini"), "vendor");
        File.WriteAllText(Path.Combine(data, "a.txt"), "a");
        var ours = Path.Combine(work, "settings.ini");
        File.WriteAllText(ours, "ours");
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        PackageFile[] files = [new() { SourcePath = data, IsDirectory = true }, new() { SourcePath = ours, SubFolder = "Data" }];
        foreach (var file in folderFirst ? files : files.Reverse())
        {
            project.Files.Add(file);
        }

        var result = await PackageBuilder.BuildAsync(project, new BuildOptions { ToolkitPath = TestPaths.CreateToolkit(), OutputPath = TestPaths.NewTempDirectory() });

        Assert.Equal("ours", File.ReadAllText(Path.Combine(result.PackagePath, "Files", "Data", "settings.ini")));
        Assert.Equal("a", File.ReadAllText(Path.Combine(result.PackagePath, "Files", "Data", "a.txt")));
        project.Status.LastBuilt = DateTimeOffset.Now;
        project.Status.LastBuildId = result.BuildId;
        project.Status.LastBuildFingerprint = result.Fingerprint;
        Assert.False(PackageWorkflow.Evaluate(project, []).ChangedSinceBuild);

        // Each source still counts on its own.
        File.WriteAllText(Path.Combine(data, "a.txt"), "changed");
        Assert.True(PackageWorkflow.Evaluate(project, []).ChangedSinceBuild);
    }
}
