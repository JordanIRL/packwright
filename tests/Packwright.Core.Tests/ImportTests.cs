using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public class ImportTests
{
    [Fact]
    public void V4TemplateImportsAsTheDefaultExperience()
    {
        var result = ScriptImporter.ImportText(File.ReadAllText(TestPaths.V4Template));
        var ux = result.Project.Experience;

        Assert.Equal(ScriptFormat.V4, result.Format);
        Assert.Equal(WelcomeMode.Always, ux.InstallWelcome.Mode);
        Assert.True(ux.InstallWelcome.AllowDefer);
        Assert.Equal(3, ux.InstallWelcome.DeferTimes);
        Assert.True(ux.InstallWelcome.CheckDiskSpace);
        Assert.True(ux.InstallWelcome.PersistPrompt);
        Assert.Equal(WelcomeMode.WhenAppsToClose, ux.UninstallWelcome.Mode);
        Assert.Equal(60, ux.UninstallWelcome.CloseProcessesCountdown);
        Assert.Equal(WelcomeMode.WhenAppsToClose, ux.RepairWelcome.Mode);
        Assert.True(ux.InstallProgress.Enabled);
        Assert.True(ux.CompletionPrompt.Enabled);
        Assert.Equal(0, result.CustomStepCount);
        Assert.Empty(result.Project.Install.Main);
        Assert.Equal(string.Empty, result.Project.App.ScriptAuthor);
    }

    [Fact]
    public void V3TemplateImportsAsTheDefaultExperience()
    {
        var result = ScriptImporter.ImportText(File.ReadAllText(TestPaths.V3Template));
        var ux = result.Project.Experience;

        Assert.Equal(ScriptFormat.V3, result.Format);
        Assert.Equal("iexplore", Assert.Single(ux.ProcessesToClose).Name);
        Assert.True(ux.InstallWelcome.AllowDefer);
        Assert.Equal(3, ux.InstallWelcome.DeferTimes);
        Assert.True(ux.InstallWelcome.MinimizeWindows);
        Assert.Equal(60, ux.UninstallWelcome.CloseProcessesCountdown);
        Assert.True(ux.InstallProgress.Enabled);
        Assert.True(ux.CompletionPrompt.Enabled);
        Assert.Equal(0, result.CustomStepCount);
    }

    [Fact]
    public void GeneratedScriptsImportBackToTheSameSteps()
    {
        var original = GeneratorTests.RichProject();
        var script = ScriptGenerator.Generate(original);
        var result = ScriptImporter.ImportText(script);
        var imported = result.Project;

        Assert.Equal(ScriptFormat.V4, result.Format);
        Assert.Equal(original.App.Vendor, imported.App.Vendor);
        Assert.Equal(original.App.Name, imported.App.Name);
        Assert.Equal(original.App.Version, imported.App.Version);
        Assert.Equal(original.Experience.ProcessesToClose.Select(p => ScriptGenerator.NormalizeProcessName(p.Name)), imported.Experience.ProcessesToClose.Select(p => p.Name));
        Assert.True(imported.Experience.InstallWelcome.AllowDeferOnlyWhenAppsOpen);
        Assert.Equal(new DateTime(2027, 1, 31, 18, 0, 0), imported.Experience.InstallWelcome.DeferDeadline);
        Assert.Equal(600, imported.Experience.InstallWelcome.CloseProcessesCountdown);
        Assert.Equal(original.Experience.InstallProgress.StatusMessage, imported.Experience.InstallProgress.StatusMessage);
        Assert.Equal(original.Experience.CompletionPrompt.Message, imported.Experience.CompletionPrompt.Message);
        Assert.True(imported.Experience.RestartPrompt.Enabled);

        foreach (var type in Enum.GetValues<DeploymentType>())
        {
            foreach (var phase in Enum.GetValues<Phase>())
            {
                var expected = original.GetFlow(type).Get(phase);
                var actual = imported.GetFlow(type).Get(phase);
                Assert.Equal(expected.Select(s => s.Type), actual.Select(s => s.Type));
                for (var i = 0; i < expected.Count; i++)
                {
                    var e = expected[i];
                    var a = actual[i];
                    foreach (var (key, value) in e.Values.Where(v => v.Value.Length > 0 && v.Value != "false"))
                    {
                        Assert.True(a.Get(key) == value, $"{type}/{phase} {e.Type}.{key}: expected '{value}', got '{a.Get(key)}'");
                    }

                    Assert.Equal(e.ContinueOnError, a.ContinueOnError);
                    Assert.Equal(e.Condition.Kind, a.Condition.Kind);
                    Assert.Equal(e.Condition.Value, a.Condition.Value);
                    Assert.Equal(e.Note, a.Note);
                }
            }
        }

        // And the round trip is stable: generating again gives the same script.
        Assert.Equal(ScriptGenerator.Generate(original).Replace(original.App.ScriptDate.ToString("yyyy-MM-dd"), "DATE"), ScriptGenerator.Generate(imported).Replace(imported.App.ScriptDate.ToString("yyyy-MM-dd"), "DATE"));
    }

    [Fact]
    public void V3CommandsBecomeSteps()
    {
        const string script = """
            Try {
                [String]$appVendor = 'Contoso'
                [String]$appName = 'Agent'
                [String]$appVersion = '2.4.1'
                [String]$appScriptDate = '08/13/2024'
                If ($deploymentType -ine 'Uninstall' -and $deploymentType -ine 'Repair') {
                    [String]$installPhase = 'Pre-Installation'
                    Show-InstallationWelcome -CloseApps 'agent=Contoso Agent,winword' -AllowDeferCloseApps -DeferTimes 2 -TopMost $false
                    Show-InstallationProgress -StatusMessage 'Installing...'
                    Remove-MSIApplications -Name 'Contoso Agent Legacy' -Exact
                    [String]$installPhase = 'Installation'
                    Execute-MSI -Action 'Install' -Path "$dirFiles\Agent.msi" -Transform 'Agent.mst;Lang.mst' -AddParameters 'SERVER=prod'
                    Execute-Process -Path 'setup.exe' -Parameters '/S' -WindowStyle 'Hidden' -IgnoreExitCodes '1,2'
                    [String]$installPhase = 'Post-Installation'
                    Set-RegistryKey -Key 'HKLM\SOFTWARE\Contoso' -Name 'Installed' -Value 1 -Type 'DWord' -ContinueOnError $false
                    New-Shortcut -Path "$envCommonStartMenuPrograms\Agent.lnk" -TargetPath "$envProgramFiles\Contoso\agent.exe"
                    Write-Log -Message 'Done' -Severity 2
                    If (Test-Path -LiteralPath "$envCommonDesktop\Agent.lnk" -PathType 'Leaf') { Remove-File -Path "$envCommonDesktop\Agent.lnk" }
                    $value = Get-RegistryKey -Key 'HKLM\SOFTWARE\Contoso' -Value 'Path'
                    Copy-Item -Path "$dirSupportFiles\x.cfg" -Destination $value
                }
                ElseIf ($deploymentType -ieq 'Uninstall') {
                    [String]$installPhase = 'Pre-Uninstallation'
                    [String]$installPhase = 'Uninstallation'
                    Execute-MSI -Action 'Uninstall' -Path '{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}'
                    [String]$installPhase = 'Post-Uninstallation'
                }
            }
            Catch { }
            """;

        var result = ScriptImporter.ImportText(script);
        var p = result.Project;

        Assert.Equal(ScriptFormat.V3, result.Format);
        Assert.Equal("Contoso", p.App.Vendor);
        Assert.Equal(new DateTime(2024, 8, 13), p.App.ScriptDate);
        Assert.Equal(["agent", "winword"], p.Experience.ProcessesToClose.Select(x => x.Name));
        Assert.Equal("Contoso Agent", p.Experience.ProcessesToClose[0].Description);
        Assert.True(p.Experience.InstallWelcome.AllowDeferOnlyWhenAppsOpen);
        Assert.True(p.Experience.InstallWelcome.NotTopMost);
        Assert.Equal("Installing...", p.Experience.InstallProgress.StatusMessage);

        var uninstallOld = Assert.Single(p.Install.Pre);
        Assert.Equal("uninstall-app", uninstallOld.Type);
        Assert.Equal("Exact", uninstallOld.Get("NameMatch"));
        Assert.Equal("MSI", uninstallOld.Get("ApplicationType"));
        Assert.True(uninstallOld.ContinueOnError);

        Assert.Equal(["msi", "exe"], p.Install.Main.Select(s => s.Type));
        var msi = p.Install.Main[0];
        Assert.Equal("Agent.msi", msi.Get("FilePath"));
        Assert.Equal("Agent.mst\nLang.mst", msi.Get("Transforms"));
        Assert.Equal("SERVER=prod", msi.Get("AdditionalArgumentList"));
        var exe = p.Install.Main[1];
        Assert.Equal("/S", exe.Get("ArgumentList"));
        Assert.Equal("1,2", exe.Get("IgnoreExitCodes"));

        var post = p.Install.Post;
        Assert.Equal(["set-reg", "new-shortcut", "log", "remove-file", "custom"], post.Select(s => s.Type));
        Assert.Equal("HKLM\\SOFTWARE\\Contoso", post[0].Get("LiteralPath"));
        Assert.Equal("1", post[0].Get("Value"));
        Assert.False(post[0].ContinueOnError);
        Assert.Equal("Warning", post[2].Get("Severity"));
        Assert.Equal(ConditionKind.FileExists, post[3].Condition.Kind);
        var custom = post[4].Get("Script");
        Assert.Contains("Get-ADTRegistryKey -LiteralPath 'HKLM\\SOFTWARE\\Contoso'", custom, StringComparison.Ordinal);
        Assert.Contains("\"$($adtSession.DirSupportFiles)\\x.cfg\"", custom, StringComparison.Ordinal);
        Assert.Contains(post[4].Id, result.StepsToReview);

        var uninstall = Assert.Single(p.Uninstall.Main);
        Assert.Equal("{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}", uninstall.Get("ProductCode"));

        var generated = ScriptGenerator.Generate(p);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(generated));
        Assert.Empty(ScriptAnalyzer.Analyze(generated));
    }

    [Fact]
    public void UnknownCodeIsKeptAsScriptSteps()
    {
        const string script = """
            $adtSession = @{ AppVendor = 'Contoso'; AppName = 'Tool'; AppVersion = '1.0' }
            function Install-ADTDeployment
            {
                $adtSession.InstallPhase = "Pre-$($adtSession.DeploymentType)"
                $adtSession.InstallPhase = $adtSession.DeploymentType
                ## Work out the version
                $version = (Get-Item -LiteralPath "$($adtSession.DirFiles)\tool.exe").VersionInfo.FileVersion
                if ($version -like '1.*')
                {
                    Start-ADTProcess -FilePath 'tool.exe' -ArgumentList '/quiet'
                    Write-ADTLogEntry -Message 'Installed'
                }
                ## Configure
                Start-ADTProcess -FilePath 'tool.exe' -ArgumentList '/configure'
            }
            function Uninstall-ADTDeployment { }
            """;

        var result = ScriptImporter.ImportText(script);
        var main = result.Project.Install.Main;

        Assert.Equal(["custom", "exe"], main.Select(s => s.Type));
        Assert.StartsWith("$version = (Get-Item", main[0].Get("Script"), StringComparison.Ordinal);
        Assert.Contains("if ($version -like '1.*')", main[0].Get("Script"), StringComparison.Ordinal);
        Assert.Equal("Work out the version", main[0].Note);
        Assert.Equal("/configure", main[1].Get("ArgumentList"));
        Assert.Equal("Configure", main[1].Note);
    }

    [Fact]
    public void Psd1ReaderReadsTheToolkitConfig()
    {
        var data = Psd1Reader.Read(File.ReadAllText(Path.Combine(TestPaths.ToolkitTemplate, "Config", "config.psd1")));

        Assert.Equal("PSAppDeployToolkit", Psd1Reader.GetString(data, "Toolkit.CompanyName"));
        Assert.Equal("Fluent", Psd1Reader.GetString(data, "UI.DialogStyle"));
        Assert.Equal(false, Psd1Reader.GetBool(data, "Toolkit.CompressLogs"));
        Assert.Equal(3300L, Psd1Reader.Get(data, "UI.DefaultTimeout"));
    }

    [Fact]
    public void ImportingAFolderPicksUpFilesAndSettings()
    {
        var folder = TestPaths.CreateToolkit();
        File.Copy(TestPaths.Msi, Path.Combine(folder, "Files", Path.GetFileName(TestPaths.Msi)));
        File.WriteAllText(Path.Combine(folder, "SupportFiles", "settings.json"), "{}");
        var config = Path.Combine(folder, "Config", "config.psd1");
        File.WriteAllText(config, File.ReadAllText(config).Replace("CompanyName = 'PSAppDeployToolkit'", "CompanyName = 'Contoso IT'"));

        var result = ScriptImporter.ImportFolder(folder);
        var p = result.Project;

        Assert.Equal("Contoso IT", p.Toolkit.CompanyName);
        Assert.Equal(2, p.Files.Count);
        Assert.Contains(p.Files, f => f.Folder == PackageFolder.SupportFiles && f.FileName == "settings.json");
        Assert.Equal(["msi"], p.Install.Main.Select(s => s.Type));
        Assert.Equal("ContosoAgent-2.4.1-x64.msi", p.Install.Main[0].Get("FilePath"));
        Assert.Equal("Agent", p.App.Name);
        Assert.Equal(DetectionKind.Msi, Assert.Single(p.Detection.Rules).Kind);
        Assert.Equal(string.Empty, p.App.IconPath);
    }

    [Fact]
    public void ImportingAFolderCarriesCustomLogoIntoAppIcon()
    {
        var folder = TestPaths.CreateToolkit();
        var custom = Path.Combine(folder, "Assets", "CustomLogo.png");
        File.WriteAllBytes(custom, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 9, 9]);
        var config = Path.Combine(folder, "Config", "config.psd1");
        File.WriteAllText(config, File.ReadAllText(config).Replace(@"Logo = '..\Assets\AppIcon.png'", @"Logo = '..\Assets\CustomLogo.png'"));

        var imported = ScriptImporter.ImportFolder(folder);
        Assert.Equal(custom, imported.Project.App.IconPath);

        // When only LogoDark was customised, it still carries over into the unified app icon.
        var darkFolder = TestPaths.CreateToolkit();
        var dark = Path.Combine(darkFolder, "Assets", "DarkLogo.png");
        File.WriteAllBytes(dark, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 7, 7]);
        var darkConfig = Path.Combine(darkFolder, "Config", "config.psd1");
        File.WriteAllText(darkConfig, File.ReadAllText(darkConfig).Replace(@"LogoDark = '..\Assets\AppIcon.png'", @"LogoDark = '..\Assets\DarkLogo.png'"));

        var darkImported = ScriptImporter.ImportFolder(darkFolder);
        Assert.Equal(dark, darkImported.Project.App.IconPath);
    }

    [Fact]
    public void ImportingAFolderHandlesUnsupportedLogoFormatsAndInvalidConfigValues()
    {
        // Unsupported Logo (.ico) falls back to a supported LogoDark (.png) without failing validation.
        var fallbackFolder = TestPaths.CreateToolkit();
        var ico = Path.Combine(fallbackFolder, "Assets", "Custom.ico");
        var dark = Path.Combine(fallbackFolder, "Assets", "DarkLogo.png");
        File.WriteAllBytes(ico, [0, 0, 1, 0, 1, 0]);
        File.WriteAllBytes(dark, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 5, 5]);
        var fallbackConfig = Path.Combine(fallbackFolder, "Config", "config.psd1");
        File.WriteAllText(fallbackConfig, File.ReadAllText(fallbackConfig)
            .Replace(@"Logo = '..\Assets\AppIcon.png'", @"Logo = '..\Assets\Custom.ico'")
            .Replace(@"LogoDark = '..\Assets\AppIcon.png'", @"LogoDark = '..\Assets\DarkLogo.png'"));

        var fallbackImported = ScriptImporter.ImportFolder(fallbackFolder);
        Assert.Equal(dark, fallbackImported.Project.App.IconPath);
        Assert.DoesNotContain(fallbackImported.Messages, m => m.Message.Contains("Custom.ico", StringComparison.OrdinalIgnoreCase));

        // When only an unsupported logo exists, leave App.IconPath empty and emit a warning instead of an error.
        var icoOnlyFolder = TestPaths.CreateToolkit();
        var icoOnly = Path.Combine(icoOnlyFolder, "Assets", "Only.ico");
        File.WriteAllBytes(icoOnly, [0, 0, 1, 0, 2, 0]);
        var icoOnlyConfig = Path.Combine(icoOnlyFolder, "Config", "config.psd1");
        File.WriteAllText(icoOnlyConfig, File.ReadAllText(icoOnlyConfig)
            .Replace(@"Logo = '..\Assets\AppIcon.png'", @"Logo = '..\Assets\Only.ico'")
            .Replace("DefaultTimeout = 3300", "DefaultTimeout = 9999999999"));

        var icoOnlyImported = ScriptImporter.ImportFolder(icoOnlyFolder);
        Assert.Equal(string.Empty, icoOnlyImported.Project.App.IconPath);
        Assert.Null(icoOnlyImported.Project.Toolkit.DialogTimeoutSeconds);
        Assert.Contains(icoOnlyImported.Messages, m => m.Severity == IssueSeverity.Warning && m.Message.Contains("Only.ico"));
    }
}
