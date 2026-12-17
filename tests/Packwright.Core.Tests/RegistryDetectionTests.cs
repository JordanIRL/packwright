using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Packwright.Core.Analysis;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public class RegistryDetectionTests
{
    private static PackageProject App()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Detection.Rules.Clear();
        project.Detection.Rules.Add(new DetectionRule
        {
            Kind = DetectionKind.Registry,
            Path = @"HKLM:\Software\Contoso\Agent",
            Item = "InstalledVersion",
            RegistryType = RegistryDetectionType.Version,
            Value = "2.4.1",
        });
        return project;
    }

    [Theory]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\", false, false)]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\", true, false)]
    [InlineData(@"HKEY_CURRENT_USER\Software\", false, true)]
    public void FullSandboxPathsRetainTheObservedHiveViewAndVersion(string prefix, bool redirected, bool user)
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        const string suffix = @"Microsoft\Windows\CurrentVersion\Uninstall\Example";
        var path = prefix + suffix;
        project.Files[0].Analysis!.InstalledApp = new InstalledAppRecord { Key = path, DisplayName = "Example", DisplayVersion = "1.2.0" };
        var rule = DetectionSuggestions.Create(project, DetectionKind.Registry).Rule;
        Assert.Equal(path, rule.Path);
        Assert.False(rule.Check32BitOn64System);
        Assert.Equal(redirected, RegistryTarget.For(rule).Is32Bit);
        Assert.Equal((user ? @"HKEY_CURRENT_USER\Software\" : @"HKEY_LOCAL_MACHINE\SOFTWARE\") + suffix, RegistryTarget.For(rule).Path);
        Assert.Equal("1.2.0", rule.Value);
        Assert.Null(rule.RegistryMarkerId);

        rule.Path = DetectionSuggestions.UninstallKey + path;
        rule.Check32BitOn64System = !redirected;
        project.Detection.Rules = [rule];
        var repaired = ProjectSerializer.Snapshot(project).Detection.Rules.Single();
        Assert.Equal(path, RegistryTarget.For(repaired).EditorPath);
        Assert.Equal("DisplayVersion", repaired.Item);
        Assert.Equal(redirected, RegistryTarget.For(repaired).Is32Bit);
        Assert.False(repaired.Check32BitOn64System);
    }

    [Theory]
    [InlineData("", RegistryDetectionType.Exists, "")]
    [InlineData("2026 R2", RegistryDetectionType.String, "DisplayVersion")]
    public void MissingOrNonnumericDisplayVersionsDoNotProduceInvalidVersionRules(string version, RegistryDetectionType type, string item)
    {
        var project = App();
        project.Files[0].Analysis!.InstalledApp = new InstalledAppRecord { Key = "Example", DisplayVersion = version };
        var rule = DetectionSuggestions.Create(project, DetectionKind.Registry).Rule;
        Assert.Equal(type, rule.RegistryType);
        Assert.Equal(item, rule.Item);
        Assert.Equal(version, rule.Value);
    }

    [Fact]
    public void DetectionIsReadOnlyUntilExplicitlyEnabledAndFollowsTheVersion()
    {
        var project = App();
        var rule = project.Detection.Rules.Single();
        var before = ProjectFingerprint.Compute(project);
        Assert.DoesNotContain("registryMarkerId", ProjectSerializer.Serialize(project));
        Assert.DoesNotContain("Update-PackwrightRegistryEntry", ScriptGenerator.Generate(project));
        rule.RegistryMarkerId = Guid.NewGuid();
        Assert.NotEqual(before, ProjectFingerprint.Compute(project));
        project.App.Version = "2.5.0";
        ProjectLinks.Follow(project, nameof(AppInfo.Version), "2.4.1", "2.5.0");
        var reopened = ProjectSerializer.Snapshot(project);
        Assert.Equal(rule.RegistryMarkerId, reopened.Detection.Rules.Single().RegistryMarkerId);
        var script = ScriptGenerator.Generate(reopened);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        var add = RegistryMarker.Command(rule, DeploymentType.Install);
        var remove = RegistryMarker.Command(rule, DeploymentType.Uninstall);
        Assert.Contains("-Data '2.5.0'", add);
        Assert.Contains(add, script);
        Assert.Contains(remove, script);
        Assert.True(script.IndexOf(add, StringComparison.Ordinal) > script.IndexOf("MARK: Post-Install", StringComparison.Ordinal));
        Assert.True(script.IndexOf(remove, StringComparison.Ordinal) > script.IndexOf("MARK: Post-Uninstallation", StringComparison.Ordinal));
        Assert.Single(RegistryTarget.Markers(reopened, DeploymentType.Install));
        Assert.Empty(RegistryTarget.Markers(reopened, DeploymentType.Repair));
        rule.RegistryMarkerId = null;
        Assert.DoesNotContain("Update-PackwrightRegistryEntry", ScriptGenerator.Generate(project));
    }

    [Fact]
    public async Task BuiltPackageAndIntuneUseTheSame32BitRegistryTarget()
    {
        var project = App();
        var rule = project.Detection.Rules.Single();
        rule.Path = @"Computer\HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Contoso\Agent";
        rule.RegistryMarkerId = Guid.NewGuid();
        var built = await PackageBuilder.BuildAsync(project, new BuildOptions
        {
            ToolkitPath = TestPaths.CreateToolkit(), OutputPath = TestPaths.NewTempDirectory(),
        });
        var deployment = File.ReadAllText(Path.Combine(built.PackagePath, "Invoke-AppDeployToolkit.ps1"));
        var sandbox = File.ReadAllText(Path.Combine(built.SandboxPath, "Test-Detection.ps1"));
        var publish = File.ReadAllText(Path.Combine(built.IntunePath, "Publish-IntuneApp.ps1"));
        using var definition = JsonDocument.Parse(File.ReadAllText(Path.Combine(built.IntunePath, "IntuneApp.json")));
        var exported = definition.RootElement.GetProperty("detectionRules")[0];
        const string path = @"HKEY_LOCAL_MACHINE\SOFTWARE\Contoso\Agent";
        Assert.Equal(path, exported.GetProperty("keyPath").GetString());
        Assert.True(exported.GetProperty("check32BitOn64System").GetBoolean());
        Assert.Contains(@"-Hive LocalMachine -View Registry32 -Path 'SOFTWARE\Contoso\Agent'", deployment);
        Assert.Contains($"Get-PwRegistryKey -Path '{path}' -Use32Bit:$true", sandbox);
        Assert.Contains($"keyPath = '{path}'", publish);
        Assert.Contains("valueName = 'InstalledVersion'", publish);
        Assert.Contains("check32BitOn64System = $true", publish);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(deployment));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(sandbox));
    }

    [Theory]
    [InlineData(@"HKLM\SOFTWARE", RegistryDetectionType.Exists, ComparisonOperator.Equal)]
    [InlineData(@"HKCU\SOFTWARE\Custom", RegistryDetectionType.Exists, ComparisonOperator.Equal)]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\App", RegistryDetectionType.Exists, ComparisonOperator.Equal)]
    [InlineData(@"HKLM\SOFTWARE\Custom", RegistryDetectionType.DoesNotExist, ComparisonOperator.Equal)]
    [InlineData(@"HKLM\SOFTWARE\Custom", RegistryDetectionType.Version, ComparisonOperator.GreaterThan)]
    public void InvalidOrConflictingWritesAreBlocked(string path, RegistryDetectionType type, ComparisonOperator op)
    {
        var project = App();
        var rule = project.Detection.Rules.Single();
        rule.Path = path;
        rule.RegistryType = type;
        rule.Operator = op;
        rule.RegistryMarkerId = Guid.NewGuid();
        Assert.Contains(ProjectValidator.Validate(project), i => i.Target == rule && i.Severity == IssueSeverity.Error);
        Assert.DoesNotContain("Update-PackwrightRegistryEntry -Hive", ScriptGenerator.Generate(project));
    }

    [Fact]
    public void SharedRegistryTargetsRejectConflictingOwnershipEvenWhenPastedFromRegedit()
    {
        var project = App();
        var first = project.Detection.Rules.Single();
        first.RegistryMarkerId = Guid.NewGuid();
        first.Check32BitOn64System = true;
        var other = new DetectionRule
        {
            Kind = DetectionKind.Registry,
            Path = @"Computer\HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Contoso\Agent",
            Item = "installedversion",
            RegistryMarkerId = Guid.NewGuid(),
        };
        project.Detection.Rules.Add(other);
        Assert.Contains(ProjectValidator.Validate(project), i => i.Target == other && i.Message.Contains("same registry entry"));
        other.Item = "Enabled";
        Assert.DoesNotContain(ProjectValidator.Validate(project), i => i.Area == IssueArea.Detection);
    }

    [Fact]
    public async Task WindowsPowerShellCreatesDetectsUpdatesAndRemovesOnlyOwnedEntries()
    {
        // Run only the generated registry helper and detector, never the installer.
        var project = App();
        project.Intune.InstallExperience = "user";
        using var folder = TestPaths.Temp();
        var root = @"Software\PackwrightTest_" + Guid.NewGuid().ToString("N");
        var rule = project.Detection.Rules.Single();
        rule.Path = @"HKCU\" + root + @"\App";
        rule.RegistryMarkerId = Guid.NewGuid();
        var add = RegistryMarker.Command(rule, DeploymentType.Install);
        var remove = RegistryMarker.Command(rule, DeploymentType.Uninstall);
        rule.Value = "2.5.0";
        var newAdd = RegistryMarker.Command(rule, DeploymentType.Install);
        var newRemove = RegistryMarker.Command(rule, DeploymentType.Uninstall);

        var key = new DetectionRule { Kind = DetectionKind.Registry, Path = @"HKCU\" + root + @"\KeyOnly", RegistryMarkerId = Guid.NewGuid() };
        var integer = new DetectionRule
        {
            Kind = DetectionKind.Registry, Path = @"HKCU\" + root + @"\Flags", RegistryMarkerId = Guid.NewGuid(),
            Item = "Enabled", RegistryType = RegistryDetectionType.Integer, Value = "1", Check32BitOn64System = true,
        };
        project.Detection.Rules.Add(key);
        project.Detection.Rules.Add(integer);
        var text = new DetectionRule
        {
            Kind = DetectionKind.Registry, Path = @"HKCU\" + root + @"\Text", RegistryMarkerId = Guid.NewGuid(),
            RegistryType = RegistryDetectionType.String, Operator = ComparisonOperator.Equal, Value = "User's $literal",
        };
        project.Detection.Rules.Add(text);
        File.WriteAllText(Path.Combine(folder, "Detect.ps1"), DetectionTestGenerator.Script(project), new UTF8Encoding(true));
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            . (Join-Path $PSScriptRoot 'Detect.ps1')
            {{RegistryMarker.Function}}
            $test = 'HKCU:\{{root}}'
            if (Test-Path -LiteralPath $test) { throw 'Test path already exists' }
            try {
                New-Item -Path "$test\Text" -Force | Out-Null
                {{add}}
                {{add}}
                {{RegistryMarker.Command(key, DeploymentType.Install)}}
                {{RegistryMarker.Command(integer, DeploymentType.Install)}}
                if ((Test-PackwrightDetection).detected) { throw 'Older version matched' }
                {{newAdd}}
                {{remove}}
                if ((Test-PackwrightDetection).detected) { throw 'Missing default registry value matched' }
                {{RegistryMarker.Command(text, DeploymentType.Install)}}
                $result = Test-PackwrightDetection
                if (!$result.detected) { throw ($result | ConvertTo-Json -Depth 4) }
                {{RegistryMarker.Command(text, DeploymentType.Uninstall)}}
                if (!(Test-Path "$test\Text") -or (Get-Item "$test\Text").ValueCount -ne 0) { throw 'Lost existing key or retained default value' }
                Set-ItemProperty -LiteralPath "$test\App" -Name 'Unrelated' -Value 'keep'
                {{newRemove}}
                {{newRemove}}
                {{RegistryMarker.Command(key, DeploymentType.Uninstall)}}
                {{RegistryMarker.Command(integer, DeploymentType.Uninstall)}}
                if ((Test-PackwrightDetection).detected) { throw 'Detection still matched after cleanup' }
                if ((Test-Path "$test\KeyOnly") -or (Test-Path "$test\Flags")) { throw 'Empty keys left behind' }
                $values = Get-ItemProperty -LiteralPath "$test\App"
                if ($values.InstalledVersion -or $values.Unrelated -ne 'keep') { throw 'Wrong value removed' }
                {{add}}
                Set-ItemProperty -LiteralPath "$test\App" -Name 'InstalledVersion' -Value 'changed elsewhere'
                $rejected = $false
                try { {{newAdd}} } catch { $rejected = $true }
                {{remove}}
                if (!$rejected -or (Get-ItemProperty "$test\App").InstalledVersion -ne 'changed elsewhere') { throw 'Overwrote an external change' }
                if ((Get-Item "$test\App").ValueCount -ne 2) { throw 'Ownership value left behind' }
                Set-ItemProperty -LiteralPath "$test\App" -Name 'InstalledVersion' -Value 'pre-existing'
                $rejected = $false
                try { {{add}} } catch { $rejected = $true }
                {{remove}}
                if (!$rejected -or (Get-ItemProperty "$test\App").InstalledVersion -ne 'pre-existing') { throw 'Overwrote pre-existing data' }
            }
            finally {
                [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKeyTree('{{root}}', $false)
            }
            """;
        var file = Path.Combine(folder, "Marker.ps1");
        File.WriteAllText(file, script, new UTF8Encoding(true));
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            ArgumentList = { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", file },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(start)!;
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            Assert.Fail("Windows PowerShell registry detection test timed out after 30 seconds.");
        }

        var stdout = await stdoutTask;
        var error = await stderrTask;
        Assert.True(process.ExitCode == 0, $"PowerShell exited with {process.ExitCode}: {error}\n{stdout}");
    }
}
