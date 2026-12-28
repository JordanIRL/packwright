using System.Text;
using Packwright.Core.Analysis;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public class PackagingAnalysisBugFixTests
{
    [Fact]
    public void PatchFileLeavesSignedFileBytesUnchangedWhenNoKeysMatch()
    {
        var dir = TestPaths.NewTempDirectory();
        var path = Path.Combine(dir, "strings.psd1");
        var originalText = "@{\n    Contoso = 'Bonjour'\n}\n# SIG # Begin signature block\n# QUJD\n# SIG # End signature block\n";
        var originalBytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(originalText);
        File.WriteAllBytes(path, originalBytes);

        var patches = new Dictionary<string, string> { ["CloseAppsPrompt.CustomMessage"] = "'Save your work'" };
        var applied = Psd1Patcher.Apply(originalText, patches, out var applyMissing);
        Assert.Equal(originalText, applied);
        Assert.Equal(["CloseAppsPrompt.CustomMessage"], applyMissing);

        var missing = Psd1Patcher.PatchFile(path, patches);
        Assert.Equal(["CloseAppsPrompt.CustomMessage"], missing);
        Assert.Equal(originalBytes, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task SigningPlanExpectedMatchesInBuildWhenCustomWordingDoesNotMatchLocalizedStrings()
    {
        var toolkit = TestPaths.CreateToolkit();
        var signed = "\n# SIG # Begin signature block\n# QUJD\n# SIG # End signature block\n";
        var frenchDir = Directory.CreateDirectory(Path.Combine(toolkit, "Strings", "fr")).FullName;
        var frenchFile = Path.Combine(frenchDir, "strings.psd1");
        var originalBytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes("@{\n    Contoso = 'Bonjour'\n}" + signed);
        File.WriteAllBytes(frenchFile, originalBytes);

        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Signing.Enabled = true;
        project.Signing.Thumbprint = FakeSigner.Contoso.Thumbprint;
        project.Signing.SettingsFiles = true;
        project.Experience.WelcomeCustomMessage = "Please save your work.";

        var expected = SigningPlan.Expected(project, toolkit)
            .Where(f => SigningPlan.Includes(project, f.Group))
            .Select(f => f.Path)
            .Order(StringComparer.Ordinal)
            .ToList();

        var signer = new FakeSigner();
        var result = await PackageBuilder.BuildAsync(project, new BuildOptions
        {
            ToolkitPath = toolkit,
            OutputPath = TestPaths.NewTempDirectory(),
            Signer = signer,
        });

        Assert.DoesNotContain(@"Package\Strings\fr\strings.psd1", expected);
        Assert.Equal(expected, result.SignedFiles.Order(StringComparer.Ordinal).ToList());
        Assert.Equal(originalBytes, File.ReadAllBytes(Path.Combine(result.PackagePath, "Strings", "fr", "strings.psd1")));
    }

    [Fact]
    public void LimitedStreamDisposesWrappedStreamUnlessLeaveOpenIsSet()
    {
        var owned = new TrackingStream([1, 2, 3, 4]);
        using (var limited = new LimitedStream(owned, 4))
        {
            var buffer = new byte[4];
            Assert.Equal(4, limited.Read(buffer, 0, buffer.Length));
        }

        Assert.True(owned.Disposed);

        var kept = new TrackingStream([1, 2, 3, 4]);
        using (var limited = new LimitedStream(kept, 4, leaveOpen: true))
        {
            var buffer = new byte[4];
            Assert.Equal(4, limited.Read(buffer, 0, buffer.Length));
        }

        Assert.False(kept.Disposed);
        kept.Dispose();
    }

    [Fact]
    public void SandboxGetAppFoldersPassesPowerShell51SyntaxAndHandlesEmptyOrMissingProductCodes()
    {
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(SandboxConfig.RunnerScript));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(UpgradeRunner.Script));
        var runnerParsed = ScriptSyntax.Parse(SandboxConfig.RunnerScript, remember: false);
        Assert.Empty(WindowsPowerShell.NewerSyntax(runnerParsed.Tree, runnerParsed.Tokens));
        var upgradeParsed = ScriptSyntax.Parse(UpgradeRunner.Script, remember: false);
        Assert.Empty(WindowsPowerShell.NewerSyntax(upgradeParsed.Tree, upgradeParsed.Tokens));

        var dir = TestPaths.NewTempDirectory();
        var scriptPath = Path.Combine(dir, "Test-AppFolders.ps1");
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            {{SandboxConfig.RunnerFunctions}}
            $empty = Get-AppFolders -ProductCodes @()
            if ($empty.Count -ne 0) { throw "Expected empty map for empty input, got $($empty.Count)" }
            $invalid = Get-AppFolders -ProductCodes @('not-a-guid')
            if ($invalid.Count -ne 0) { throw "Expected empty map for invalid guid, got $($invalid.Count)" }
            $missingCode = '{00000000-0000-0000-0000-000000000001}'
            $missing = Get-AppFolders -ProductCodes @($missingCode)
            if (-not $missing.ContainsKey($missingCode) -or $missing[$missingCode].Count -ne 0) { throw "Expected empty set for missing product code" }
            Write-Output 'OK'
            """;
        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var (exitCode, stdout, stderr) = PowerShellRunner.RunWindowsPowerShell(scriptPath);
        Assert.Equal(0, exitCode);
        Assert.Equal("OK", stdout.Trim());
        Assert.True(string.IsNullOrWhiteSpace(stderr), stderr);
    }

    [Fact]
    public void LeftoverAnalysisDecrementsParentInsideCountWhenCompanionAppSubtreeIsSplitOut()
    {
        var report = new TestReport
        {
            AppName = "Contoso Agent",
            Checks = [new TestCheck { Id = "uninstall-apps", Status = "failed" }],
            Leftovers =
            [
                @"C:\Program Files\Contoso\",
                @"C:\Program Files\Contoso\Agent\",
                @"C:\Program Files\Contoso\Updater\",
                @"C:\Program Files\Contoso\Updater\updater.exe",
            ],
            Apps =
            [
                new TestApp { Key = "Agent", Name = "Contoso Agent", Msi = false, Removed = true },
                new TestApp
                {
                    Key = "{2B3C4D5E-6F7A-4B8C-9D0E-1F2A3B4C5D6E}",
                    Name = "Contoso Agent Updater",
                    Msi = true,
                    Removed = false,
                    InstallLocation = @"C:\Program Files\Contoso\Updater",
                    Folders = [@"C:\Program Files\Contoso\Updater"],
                },
            ],
        };

        var analysis = LeftoverAnalysis.Analyze(report, "Contoso Agent", "Contoso Ltd");
        var leftBehind = analysis.Group(LeftoverGroupKind.LeftBehind)!;
        var vendorFolder = Assert.Single(leftBehind.Items, i => i.Kind == LeftoverItemKind.Folder);

        Assert.Equal(@"C:\Program Files\Contoso", vendorFolder.Text);
        Assert.Equal("Folder, 1 item inside", vendorFolder.Detail);
    }

    [Fact]
    public void LeftoverAnalysisMatchesPluginFilesWhenReportedFolderHasTrailingBackslash()
    {
        var report = new TestReport
        {
            AppName = "Contoso Agent",
            Checks = [new TestCheck { Id = "uninstall-apps", Status = "failed" }],
            Leftovers =
            [
                @"C:\Program Files\Contoso\Shared\helper.dll",
            ],
            Apps =
            [
                new TestApp { Key = "Agent", Name = "Contoso Agent", Msi = false, Removed = true },
                new TestApp
                {
                    Key = "{2B3C4D5E-6F7A-4B8C-9D0E-1F2A3B4C5D6E}",
                    Name = "Fabrikam Companion",
                    Msi = true,
                    Removed = false,
                    Folders = [@"C:\Program Files\Contoso\Shared\"],
                },
            ],
        };

        var analysis = LeftoverAnalysis.Analyze(report, "Contoso Agent", "Contoso Ltd");
        var leftBehind = analysis.Group(LeftoverGroupKind.LeftBehind)!;

        Assert.Contains(leftBehind.Items, i => i.Kind == LeftoverItemKind.App && i.Text == "Fabrikam Companion");
        Assert.Contains(leftBehind.Fix, s => s.Type == "uninstall-app" && s.Get("Name") == "Fabrikam Companion");
    }

    [Fact]
    public void InstallerOptionsPreservesFollowingSwitchesAfterEmptyAssignments()
    {
        var prop = new InstallerOption { Name = "PROP", Prefix = string.Empty, Kind = OptionKind.Value };

        Assert.Equal(string.Empty, InstallerOptions.CurrentValue("/silent PROP= /norestart", prop));
        Assert.Equal("/silent /norestart", InstallerOptions.Apply("/silent PROP= /norestart", prop, null));
        Assert.Equal("/silent /norestart PROP=1", InstallerOptions.Apply("/silent PROP= /norestart", prop, "1"));

        Assert.Equal(string.Empty, InstallerOptions.CurrentValue("/silent PROP = /norestart", prop));
        Assert.Equal("/silent /norestart", InstallerOptions.Apply("/silent PROP = /norestart", prop, null));
        Assert.Equal("/silent /norestart PROP=1", InstallerOptions.Apply("/silent PROP = /norestart", prop, "1"));

        Assert.Equal(string.Empty, InstallerOptions.CurrentValue("/silent PROP= --quiet", prop));
        Assert.Equal("/silent --quiet", InstallerOptions.Apply("/silent PROP= --quiet", prop, null));

        Assert.Equal(string.Empty, InstallerOptions.CurrentValue("/silent PROP = -s", prop));
        Assert.Equal("/silent -s", InstallerOptions.Apply("/silent PROP = -s", prop, null));

        Assert.Equal("value", InstallerOptions.CurrentValue("/silent PROP = value", prop));
        Assert.Equal("-1", InstallerOptions.CurrentValue("/silent PROP= -1", prop));
        Assert.Equal("-1", InstallerOptions.CurrentValue("/silent PROP = -1", prop));
        Assert.Equal("/foo/bar", InstallerOptions.CurrentValue("/silent PROP=/foo/bar", prop));
    }

    private sealed class TrackingStream(byte[] data) : MemoryStream(data)
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
