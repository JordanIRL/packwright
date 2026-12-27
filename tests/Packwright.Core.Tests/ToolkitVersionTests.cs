using System.IO.Compression;
using Packwright.App.Services;
using Packwright.App.ViewModels;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

[Collection("Presentation")]
public sealed class ToolkitVersionTests
{
    // Minimal real .7z containing Invoke-AppDeployToolkit.exe (MZ) and PSAppDeployToolkit/PSAppDeployToolkit.psd1 (4.2.0-rc2).
    private const string MinimalSevenZipTemplateBase64 =
        "N3q8ryccAAMAA9v4BAEAAAAAAAAiAAAAAAAAAKLMDOYAJpaZ/Fh3gnz+/lCGXPrefugB7fZuM3XDew0XPCwS8UyiP+unm2I48u8QISdPtqSuCS2TpdVBytLk2Q2PfearxGj0i3mXu/p0eoarBm/0PFB3Z+Of//RQZgAAAIEzB64P00J4fUDAkNNDxOH56Kr0zhDuU6SSZynBP77B7Yqw5GtbjvAe38GTTN51htD4nz5vywLiXQ9B+pyMhZSCqC7tZKfgVfLiAz2F8dd9BIzi2k1ZAOtnSenWnH9MXuyQ95wc8FsjgnB3Gp/HDU8mDZY23lxldkwUWapqgvFUH7a40+gBGB4kRduevXaz68YH6DCO929QskST4swxLmBqfNf/63G4ABcGWgEJgKoABwsBAAEjAwEBBV0AAIAADIFOCgEPKyfKAAA=";

    [Fact]
    public void ReleaseParsingRecognisesSevenZipReleaseCandidatesAndExcludesZeroConfig()
    {
        const string json = """
            [
              {
                "tag_name": "4.2.0-rc2",
                "name": "PSAppDeployToolkit 4.2.0 RC2",
                "prerelease": true,
                "draft": false,
                "published_at": "2026-10-01T23:19:34Z",
                "assets": [
                  { "name": "PSAppDeployToolkit_Template_v4_ZeroConfig_4.2.0-RC2.7z", "browser_download_url": "https://example.invalid/zc.7z", "size": 100 },
                  { "name": "PSAppDeployToolkit_Template_v4_4.2.0-RC2.7z", "browser_download_url": "https://example.invalid/v4-rc2.7z", "size": 2880622 },
                  { "name": "PSAppDeployToolkit_ModuleOnly_4.2.0-RC2.7z", "browser_download_url": "https://example.invalid/mod.7z", "size": 200 }
                ]
              },
              {
                "tag_name": "4.2.0-rc1",
                "name": "PSAppDeployToolkit 4.2.0 RC1",
                "prerelease": true,
                "draft": false,
                "published_at": "2026-08-20T09:50:18Z",
                "assets": [
                  { "name": "PSAppDeployToolkit_Template_v4.7z", "browser_download_url": "https://example.invalid/v4-rc1.7z", "size": 2700000 }
                ]
              },
              {
                "tag_name": "4.2.0-draft",
                "name": "Draft",
                "prerelease": true,
                "draft": true,
                "published_at": "2026-10-02T00:00:00Z",
                "assets": [
                  { "name": "PSAppDeployToolkit_Template_v4.7z", "browser_download_url": "https://example.invalid/draft.7z", "size": 100 }
                ]
              },
              {
                "tag_name": "4.1.8",
                "name": "PSAppDeployToolkit 4.1.8",
                "prerelease": false,
                "draft": false,
                "published_at": "2026-01-14T20:30:01Z",
                "assets": [
                  { "name": "PSAppDeployToolkit_Template_v3.zip", "browser_download_url": "https://example.invalid/v3.zip", "size": 100 },
                  { "name": "PSAppDeployToolkit_Template_v4.zip", "browser_download_url": "https://example.invalid/v4.zip", "size": 3000000 }
                ]
              },
              {
                "tag_name": "4.1.2",
                "name": "PSAppDeployToolkit 4.1.2",
                "prerelease": false,
                "draft": false,
                "published_at": "2025-08-20T15:20:30Z",
                "assets": []
              },
              {
                "tag_name": "3.10.2",
                "name": "PSAppDeployToolkit 3.10.2",
                "prerelease": false,
                "draft": false,
                "published_at": "2024-08-13T19:12:36Z",
                "assets": [
                  { "name": "PSAppDeployToolkit_3.10.2.zip", "browser_download_url": "https://example.invalid/3102.zip", "size": 100 }
                ]
              }
            ]
            """;

        var releases = ToolkitLibrary.ParseReleasesJson(json);

        Assert.Equal(3, releases.Count);
        Assert.Equal("4.2.0-rc2", releases[0].Tag);
        Assert.True(releases[0].IsPrerelease);
        Assert.Equal("PSAppDeployToolkit_Template_v4_4.2.0-RC2.7z", releases[0].AssetName);
        Assert.Equal("4.2.0-rc1", releases[1].Tag);
        Assert.True(releases[1].IsPrerelease);
        Assert.Equal("PSAppDeployToolkit_Template_v4.7z", releases[1].AssetName);
        Assert.Equal("4.1.8", releases[2].Tag);
        Assert.False(releases[2].IsPrerelease);
        Assert.Equal("PSAppDeployToolkit_Template_v4.zip", releases[2].AssetName);
    }

    [Fact]
    public void ToolkitLibraryOrdersSemVerPrereleasesNaturally()
    {
        var root = TestPaths.NewTempDirectory();
        TestPaths.CreateToolkitFolder(Path.Combine(root, "4.1.8"), "4.1.8", string.Empty);
        TestPaths.CreateToolkitFolder(Path.Combine(root, "4.2.0-beta1"), "4.2.0", "beta1");
        TestPaths.CreateToolkitFolder(Path.Combine(root, "4.2.0-rc1"), "4.2.0", "rc1");
        TestPaths.CreateToolkitFolder(Path.Combine(root, "4.2.0-rc2"), "4.2.0", "rc2");
        TestPaths.CreateToolkitFolder(Path.Combine(root, "4.2.0-rc10"), "4.2.0", "rc10");
        TestPaths.CreateToolkitFolder(Path.Combine(root, "4.2.0"), "4.2.0", string.Empty);

        var library = new ToolkitLibrary(root);
        var versions = library.List().Select(t => t.Version).ToArray();

        Assert.Equal(["4.2.0", "4.2.0-rc10", "4.2.0-rc2", "4.2.0-rc1", "4.2.0-beta1", "4.1.8"], versions);

        library.Remove(library.List().Single(t => t.Version == "4.2.0"));
        Assert.Equal(["4.2.0-rc10", "4.2.0-rc2", "4.2.0-rc1", "4.2.0-beta1", "4.1.8"], library.List().Select(t => t.Version));
    }

    [Fact]
    public void ToolkitLibraryImportsSevenZipTemplateArchive()
    {
        var work = TestPaths.NewTempDirectory();
        var archive = Path.Combine(work, "PSAppDeployToolkit_Template_v4_4.2.0-RC2.7z");
        File.WriteAllBytes(archive, Convert.FromBase64String(MinimalSevenZipTemplateBase64));

        var library = new ToolkitLibrary(Path.Combine(work, "Library"));
        var imported = library.Import(archive);

        Assert.Equal("4.2.0-rc2", imported.Version);
        Assert.True(imported.IsPrerelease);
        Assert.True(imported.IsAtLeast(4, 2));
        Assert.Equal("4.2.0-rc2", Assert.Single(library.List()).Version);
    }

    [Fact]
    public void ToolkitLibraryRejectsZipPathTraversal()
    {
        var work = TestPaths.NewTempDirectory();
        var zipPath = Path.Combine(work, "evil.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("../outside.txt");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("bad");
        }

        var library = new ToolkitLibrary(Path.Combine(work, "Library"));
        Assert.Throws<InvalidDataException>(() => library.Import(zipPath));
    }

    [Fact]
    public void CommandCatalogReadsExportedFunctionsAliasesAndDynamicParametersFromToolkitModule()
    {
        var toolkit = TestPaths.NewTempDirectory();
        var mod = Directory.CreateDirectory(Path.Combine(toolkit, "PSAppDeployToolkit")).FullName;
        File.WriteAllBytes(Path.Combine(toolkit, "Invoke-AppDeployToolkit.exe"), [0x4D, 0x5A]);
        File.WriteAllText(Path.Combine(mod, "PSAppDeployToolkit.psd1"), """
            @{
                ModuleVersion = '4.3.0'
                FunctionsToExport = @(
                    'Show-ADTInstallationWelcome'
                    'Show-ADTInstallationRestartPrompt'
                    'Add-ADTFont'
                )
                PrivateData = @{
                    PSData = @{
                        Prerelease = 'rc1'
                    }
                }
            }
            """);
        File.WriteAllText(Path.Combine(mod, "PSAppDeployToolkit.psm1"), """
            function Private-Helper
            {
                param([string]$Secret)
            }

            function Add-ADTFont
            {
                [CmdletBinding()]
                param
                (
                    [Parameter(Mandatory = $true)]
                    [string]$Path
                )
            }

            function Show-ADTInstallationWelcome
            {
                [CmdletBinding(DefaultParameterSetName = 'Default')]
                param
                (
                    [Parameter(Mandatory = $false)]
                    [switch]$CheckDiskSpace,

                    [Parameter(Mandatory = $false)]
                    [Alias('CustomText')]
                    [switch]$CustomMessage
                )
                dynamicparam
                {
                    $paramDictionary = [System.Management.Automation.RuntimeDefinedParameterDictionary]::new()
                    $paramDictionary.Add('RequiredDiskSpace', [System.Management.Automation.RuntimeDefinedParameter]::new(
                        'RequiredDiskSpace', [System.UInt32], $(
                            [System.Management.Automation.ParameterAttribute]@{ Mandatory = !$adtSession }
                        )
                    ))
                    return $paramDictionary
                }
            }

            function Show-ADTInstallationRestartPrompt
            {
                [CmdletBinding(DefaultParameterSetName = 'Interactive')]
                param
                (
                    [Parameter(Mandatory = $false, ParameterSetName = 'Interactive')]
                    [Alias('Countdown', 'CountdownSeconds')]
                    [uint32]$InteractiveCountdown,

                    [Parameter(Mandatory = $true, ParameterSetName = 'NoCountdown')]
                    [Alias('NoCountdown')]
                    [switch]$NoInteractiveCountdown
                )
            }
            """);

        var catalog = PsadtCommandCatalog.ForToolkit(toolkit);

        Assert.True(catalog.IsFromToolkit);
        Assert.Equal("4.3.0-rc1", catalog.ToolkitVersion);
        Assert.True(catalog.Contains("Add-ADTFont"));
        Assert.False(catalog.Contains("Private-Helper"));
        Assert.True(catalog.Check("Add-ADTFont", ["Path"]).IsValid);
        Assert.False(catalog.Check("Add-ADTFont", []).IsValid);
        Assert.True(catalog.Check("Show-ADTInstallationWelcome", ["CheckDiskSpace", "RequiredDiskSpace", "CustomText"]).IsValid);
        Assert.False(catalog.Check("Show-ADTInstallationWelcome", ["NoMinimizeWindows"]).IsValid);
        Assert.True(catalog.Check("Show-ADTInstallationRestartPrompt", ["CountdownSeconds"]).IsValid);
        Assert.True(catalog.Check("Show-ADTInstallationRestartPrompt", ["NoCountdown"]).IsValid);
        Assert.False(catalog.Check("Show-ADTInstallationRestartPrompt", ["CountdownSeconds", "NoCountdown"]).IsValid);

        // Minimal fixtures without PSAppDeployToolkit.psm1 fall back to the bundled catalog.
        var fallback = PsadtCommandCatalog.ForToolkit(TestPaths.CreateToolkit());
        Assert.False(fallback.IsFromToolkit);
        Assert.Same(PsadtCommandCatalog.Default, fallback);
    }

    [Fact]
    public void ScriptGeneratorUsesCoreModuleVersionAndNoProcessDetectionFor42AndLater()
    {
        var defaultProject = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Jordan", "Contoso IT").WithProgressWindow();

        var v41 = ScriptGenerator.Generate(defaultProject, new ScriptGeneratorOptions { ToolkitVersion = "4.1.8" });
        Assert.Contains("DeployAppScriptVersion = '4.1.8'", v41);
        Assert.Contains("ModuleVersion = '4.1.8'", v41);
        Assert.DoesNotContain("NoProcessDetection", v41);

        var v42 = ScriptGenerator.Generate(defaultProject, new ScriptGeneratorOptions { ToolkitVersion = "4.2.0-rc2" });
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(v42));
        Assert.Contains("DeployAppScriptVersion = '4.2.0'", v42);
        Assert.Contains("ModuleVersion = '4.2.0'", v42);
        Assert.DoesNotContain("4.2.0-rc2", v42);
        Assert.Contains("NoProcessDetection = $true", v42);

        // When processes are listed with WhenAppsToClose, 4.2 stays silent if none of them are running.
        defaultProject.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "winword" });
        ExperiencePresets.Apply(defaultProject.Experience.InstallWelcome, ExperiencePreset.AskToClose);
        var v42WithProcesses = ScriptGenerator.Generate(defaultProject, new ScriptGeneratorOptions { ToolkitVersion = "4.2.0-rc2" });
        Assert.DoesNotContain("NoProcessDetection", v42WithProcesses);

        // "Always ask first" still needs NoProcessDetection so the prompt appears even when apps aren't open.
        ExperiencePresets.Apply(defaultProject.Experience.InstallWelcome, ExperiencePreset.AlwaysAsk);
        var v42AlwaysAsk = ScriptGenerator.Generate(defaultProject, new ScriptGeneratorOptions { ToolkitVersion = "4.2.0-rc2" });
        Assert.Contains("NoProcessDetection = $true", v42AlwaysAsk);
    }

    private static bool StaysInteractiveOn42(PackageProject project) =>
        ScriptGenerator.Generate(project, new ScriptGeneratorOptions { ToolkitVersion = "4.2.0" }).Contains("NoProcessDetection = $true", StringComparison.Ordinal);

    [Fact]
    public void APackageThatShowsNothingRunsSilentlyOn42()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        Assert.False(StaysInteractiveOn42(project));

        project.Install.Pre.Add(StepCatalog.Create("block-apps", new Dictionary<string, string> { ["Processes"] = "agent" }));
        project.Install.Post.Add(StepCatalog.Create("close-progress"));
        Assert.False(StaysInteractiveOn42(project));
    }

    [Theory]
    [InlineData("prompt")]
    [InlineData("prompt-input")]
    [InlineData("prompt-list")]
    [InlineData("progress")]
    [InlineData("balloon")]
    [InlineData("show-notify-icon")]
    [InlineData("dialog-box")]
    [InlineData("restart-prompt")]
    public void AStepThatShowsSomethingStillAppearsOn42WithoutAppsToClose(string type)
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var step = StepCatalog.Create(type);
        project.Uninstall.Post.Add(step);
        Assert.True(StaysInteractiveOn42(project));

        step.Enabled = false;
        Assert.False(StaysInteractiveOn42(project));
    }

    [Theory]
    [InlineData("if ($isPilot) { Show-ADTInstallationPrompt -Message 'Ready' -ButtonRightText 'OK' }", true)]
    [InlineData("PSAppDeployToolkit\\show-adtballoontip -BalloonTipText 'Ready'", true)]
    [InlineData("# Show-ADTInstallationPrompt -Message 'Ready'", false)]
    [InlineData("Write-ADTLogEntry -Message 'Show-ADTInstallationPrompt is off'", false)]
    [InlineData("Show-ADTHelpConsole", false)]
    public void CustomPowerShellCountsOnlyWhenItCallsAToolkitDialog(string script, bool shows)
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Install.Post.Add(new Step("custom", new Dictionary<string, string> { ["Script"] = script }));
        Assert.Equal(shows, StaysInteractiveOn42(project));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARestartPromptAsksWhoeverIsSignedInOn42EvenIfASilentDeploymentMayRestart(bool silentRestart)
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Experience.RestartPrompt.Enabled = true;
        project.Experience.RestartPrompt.SilentRestart = silentRestart;
        Assert.True(StaysInteractiveOn42(project));
    }

    [Fact]
    public void ADeviceIsNeverRestartedWithoutAskingBecauseNoneOfTheAppsToCloseIsOpenOn42()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "winword" });
        project.Experience.RestartPrompt.Enabled = true;
        Assert.False(StaysInteractiveOn42(project));
        project.Experience.RestartPrompt.SilentRestart = true;
        Assert.True(StaysInteractiveOn42(project));

        project.Experience.RestartPrompt.Enabled = false;
        Assert.False(StaysInteractiveOn42(project));
        project.Install.Post.Add(StepCatalog.Create("restart-prompt", new Dictionary<string, string> { ["SilentRestart"] = "true" }));
        Assert.True(StaysInteractiveOn42(project));
    }

    [Theory]
    [InlineData("$false", "@()", true)]
    [InlineData("$false", "@('winword')", false)]
    [InlineData("$true", "@()", false)]
    public void ImportSaysWhenAScriptNeverShowsItsDialogs(string value, string appsToClose, bool warns)
    {
        var result = ScriptImporter.ImportText($$"""
            $adtSession = @{
                AppName = 'Agent'
                NoProcessDetection = {{value}}
                AppProcessesToClose = {{appsToClose}}
                DeployAppScriptVersion = '4.2.0'
            }

            function Install-ADTDeployment
            {
                Show-ADTInstallationPrompt -Message 'Ready' -ButtonRightText 'OK'
            }
            """);
        Assert.Equal(warns, result.Messages.Any(m => m.Message.Contains("NoProcessDetection", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task BuildWith42ToolkitPatchesDarkAccentWithoutWarningsOn41Or42()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Jordan", "Contoso IT").WithProgressWindow();
        project.Toolkit.FluentAccentColor = "#0F6CBD";

        // 4.1.8 has no UI.FluentAccentColorDark and must not emit a warning.
        var out41 = TestPaths.NewTempDirectory();
        var result41 = await PackageBuilder.BuildAsync(project, new BuildOptions { ToolkitPath = TestPaths.CreateToolkit(), OutputPath = out41 });
        Assert.Empty(result41.Warnings);

        // 4.2.0-rc2 has UI.FluentAccentColorDark and both light and dark accents are patched.
        var toolkit42 = TestPaths.CreateToolkit();
        var psd1 = Path.Combine(toolkit42, "PSAppDeployToolkit", "PSAppDeployToolkit.psd1");
        File.WriteAllText(psd1, """
            @{
                ModuleVersion = '4.2.0'
                PrivateData = @{ PSData = @{ Prerelease = 'rc2' } }
            }
            """);
        var configPath = Path.Combine(toolkit42, "Config", "config.psd1");
        File.WriteAllText(configPath, File.ReadAllText(configPath).Replace(
            "FluentAccentColor = $null",
            "FluentAccentColor = $null\r\n        FluentAccentColorDark = $null"));

        var out42 = TestPaths.NewTempDirectory();
        var result42 = await PackageBuilder.BuildAsync(project, new BuildOptions { ToolkitPath = toolkit42, OutputPath = out42 });
        Assert.Empty(result42.Warnings);

        var configData = Psd1Reader.Read(File.ReadAllText(Path.Combine(result42.PackagePath, "Config", "config.psd1")));
        Assert.Equal(unchecked((long)0xFF0F6CBD), unchecked((uint)(long)Psd1Reader.Get(configData, "UI.FluentAccentColor")!));
        Assert.Equal(unchecked((long)0xFF0F6CBD), unchecked((uint)(long)Psd1Reader.Get(configData, "UI.FluentAccentColorDark")!));
        var script42 = File.ReadAllText(Path.Combine(result42.PackagePath, "Invoke-AppDeployToolkit.ps1"));
        Assert.Contains("ModuleVersion = '4.2.0'", script42);
        Assert.Contains("NoProcessDetection = $true", script42);
    }

    [Fact]
    public void ImporterImportsPSADT42ScriptBlockTemplateAndNewParameters()
    {
        const string script = """
            $adtSession = @{
                AppVendor = 'Contoso'
                AppName = 'Agent'
                AppVersion = '3.0.0'
                AppProcessesToClose = @(@{ Name = 'agent'; Description = 'Contoso Agent' })
                NoProcessDetection = $true
                DeployAppScriptVersion = '4.2.0'
            }

            New-Variable -Name Pre-Install -Force -Value {
                Show-ADTInstallationWelcome -CloseProcesses $adtSession.AppProcessesToClose -AllowDefer -DeferTimes 3 -CustomMessage
                Show-ADTInstallationProgress
            }

            New-Variable -Name Install -Force -Value {
                Start-ADTMsiProcess -Action 'Install' -FilePath 'Agent.msi'
            }

            New-Variable -Name Post-Install -Force -Value {
                Show-ADTInstallationPrompt -Message 'Done.' -ButtonRightText 'OK' -NoWait
                Show-ADTInstallationRestartPrompt -InteractiveCountdown 120 -InteractiveCountdownNoHide 30 -AllowSilentRestart -SilentCountdown 15
            }

            New-Variable -Name Pre-Uninstall -Force -Value {
                if ($adtSession.AppProcessesToClose.Count -gt 0)
                {
                    Show-ADTInstallationWelcome -CloseProcesses $adtSession.AppProcessesToClose -CloseProcessesCountdown 60
                }
                Show-ADTInstallationProgress
            }

            New-Variable -Name Uninstall -Force -Value {
                Uninstall-ADTApplication -Name 'Contoso Agent'
            }

            New-Variable -Name Post-Uninstall -Force -Value {
            }
            """;

        var result = ScriptImporter.ImportText(script);
        var p = result.Project;

        Assert.Equal(ScriptFormat.V4, result.Format);
        Assert.True(result.Success);
        Assert.DoesNotContain(result.Messages, m => m.Message.Contains("wasn't found", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Messages, m => m.Message.Contains("NoProcessDetection", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Contoso", p.App.Vendor);
        Assert.Equal("Agent", p.App.Name);
        Assert.Equal("3.0.0", p.App.Version);
        Assert.Equal(WelcomeMode.Always, p.Experience.InstallWelcome.Mode);
        Assert.Equal(3, p.Experience.InstallWelcome.DeferTimes);
        Assert.Equal(WelcomeMode.WhenAppsToClose, p.Experience.UninstallWelcome.Mode);
        Assert.Equal(60, p.Experience.UninstallWelcome.CloseProcessesCountdown);
        Assert.True(p.Experience.InstallProgress.Enabled);
        Assert.True(p.Experience.CompletionPrompt.Enabled);
        Assert.True(p.Experience.RestartPrompt.Enabled);
        Assert.Equal(120, p.Experience.RestartPrompt.CountdownSeconds);
        Assert.Equal(30, p.Experience.RestartPrompt.CountdownNoHideSeconds);
        Assert.True(p.Experience.RestartPrompt.SilentRestart);
        Assert.Equal(15, p.Experience.RestartPrompt.SilentCountdownSeconds);
        Assert.Equal("msi", Assert.Single(p.Install.Main).Type);
        Assert.Equal("uninstall-app", Assert.Single(p.Uninstall.Main).Type);
    }

    [Fact]
    public void SettingsPageFiltersPrereleasesAndSwitchingToolkitUpdatesScriptAndValidation()
    {
        UiPlatform.Current = new QuietPlatform();
        var work = TestPaths.NewTempDirectory();
        var library = new ToolkitLibrary(Path.Combine(work, "toolkits"));
        TestPaths.CreateToolkitFolder(Path.Combine(work, "src-418"), "4.1.8", string.Empty);
        TestPaths.CreateToolkitFolder(Path.Combine(work, "src-420rc2"), "4.2.0", "rc2");
        library.Import(Path.Combine(work, "src-418"));
        library.Import(Path.Combine(work, "src-420rc2"));

        var settings = new AppSettings { PersistChanges = false };
        var vm = new MainWindowViewModel(new FakeDialogs { Answer = -1 }, settings, library);
        try
        {
            // Default stays on the stable release until the user explicitly switches.
            Assert.Equal("4.1.8", vm.SettingsPage.DefaultToolkit?.Version);
            Assert.False(vm.SettingsPage.IncludePrereleases);

            vm.SettingsPage.SetAvailableReleases([
                new ToolkitRelease("4.2.0-rc2", "PSAppDeployToolkit 4.2.0 RC2", true, "PSAppDeployToolkit_Template_v4_4.2.0-RC2.7z", "https://example.invalid/rc2.7z", 2880622),
                new ToolkitRelease("4.1.8", "PSAppDeployToolkit 4.1.8", false, "PSAppDeployToolkit_Template_v4.zip", "https://example.invalid/418.zip", 3000000),
            ]);

            Assert.Single(vm.SettingsPage.Releases);
            Assert.Equal("4.1.8", vm.SettingsPage.Releases[0].Tag);
            Assert.Contains("1 available", vm.SettingsPage.IncludePrereleasesLabel);

            vm.SettingsPage.IncludePrereleases = true;
            Assert.Equal(2, vm.SettingsPage.Releases.Count);
            Assert.Equal("4.2.0-rc2", vm.SettingsPage.Releases[0].Tag);
            Assert.True(settings.IncludePrereleaseToolkits);

            var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Jordan", "Contoso IT").WithProgressWindow();
            vm.OpenSession(project, null);
            vm.GoToSection("script");
            var hub = Assert.IsType<DeploymentHubViewModel>(vm.CurrentPage);
            Assert.Contains("ModuleVersion = '4.1.8'", hub.Script.Text);
            Assert.DoesNotContain("NoProcessDetection", hub.Script.Text);

            // Switch default toolkit to 4.2.0-rc2 and confirm script preview updates immediately.
            var rcRow = vm.SettingsPage.Toolkits.Single(t => t.Toolkit.Version == "4.2.0-rc2");
            Assert.True(rcRow.IsPrerelease);
            rcRow.MakeDefaultCommand.Execute(null);

            Assert.Equal("4.2.0-rc2", vm.SettingsPage.DefaultToolkit?.Version);
            Assert.Contains("ModuleVersion = '4.2.0'", hub.Script.Text);
            Assert.Contains("NoProcessDetection = $true", hub.Script.Text);
            Assert.Contains("4.2.0-rc2", hub.Script.Summary);
        }
        finally
        {
            vm.Dispose();
        }
    }
}
