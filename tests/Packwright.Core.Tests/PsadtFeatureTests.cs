using Packwright.App.Services;
using Packwright.App.ViewModels;
using Packwright.Core;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

[Collection("Presentation")]
public class PsadtFeatureTests
{
    [Theory]
    [InlineData(ConditionKind.ServiceExists, "Spooler", false, "Test-ADTServiceExists -Name 'Spooler'", "Only if Spooler service exists")]
    [InlineData(ConditionKind.ServiceExists, "Spooler", true, "!(Test-ADTServiceExists -Name 'Spooler')", "Unless Spooler service exists")]
    [InlineData(ConditionKind.PendingRestart, "", false, "(Get-ADTPendingReboot).IsSystemRebootPending", "Only if a restart is pending")]
    [InlineData(ConditionKind.PendingRestart, "", true, "!((Get-ADTPendingReboot).IsSystemRebootPending)", "Unless a restart is pending")]
    [InlineData(ConditionKind.OnAcPower, "", false, "Test-ADTBattery", "Only if the device is plugged in")]
    [InlineData(ConditionKind.OnAcPower, "", true, "!(Test-ADTBattery)", "Unless the device is plugged in")]
    [InlineData(ConditionKind.NetworkConnected, "", false, "Test-ADTNetworkConnection", "Only if the device has a network connection")]
    [InlineData(ConditionKind.UserIsBusy, "", false, "Test-ADTUserIsBusy", "Only if the user is busy")]
    [InlineData(ConditionKind.UserIsBusy, "", true, "!(Test-ADTUserIsBusy)", "Unless the user is busy")]
    public void SmartConditionsEmitDescribeValidateAndRoundTrip(
        ConditionKind kind, string value, bool negate, string expectedExpr, string expectedDescription)
    {
        var project = ProjectFactory.CreateEmpty();
        project.App.Name = "Contoso Agent";
        var step = StepCatalog.Create("log", new Dictionary<string, string> { ["Message"] = "Hello" });
        step.Condition = new StepCondition { Kind = kind, Value = value, Negate = negate };
        project.Install.Main.Add(step);

        Assert.Equal(expectedExpr, StepEmitter.ConditionExpression(step.Condition));
        Assert.Equal(expectedDescription, step.Condition.Describe());

        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: false);
        Assert.DoesNotContain(issues, i => i.Severity == IssueSeverity.Error);

        var script = ScriptGenerator.Generate(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));

        var imported = ScriptImporter.ImportText(script);
        Assert.True(imported.Success);
        var importedStep = Assert.Single(imported.Project.Install.Main);
        Assert.Equal(kind, importedStep.Condition.Kind);
        Assert.Equal(value, importedStep.Condition.Value);
        Assert.Equal(negate, importedStep.Condition.Negate);
    }

    [Fact]
    public void DeferRunIntervalWorksWithAndWithoutProcessesToClose()
    {
        var project = ProjectFactory.CreateEmpty();
        var w = project.Experience.InstallWelcome;
        w.Mode = WelcomeMode.Always;
        w.Silent = false;
        w.AllowDefer = true;
        w.DeferTimes = 3;
        w.DeferRunIntervalMinutes = 15;

        var parameters = ScriptGenerator.WelcomeParameters(project, DeploymentType.Install);
        Assert.Contains(parameters, p => p.Name == "DeferRunInterval" && p.Value == "([System.TimeSpan]::FromMinutes(15))");
        Assert.True(PsadtCommandCatalog.Default.Check("Show-ADTInstallationWelcome", parameters.Select(p => p.Name)).IsValid);
    }

    [Fact]
    public void Welcome42OptionsRespectParameterSetsValidateByVersionAndRoundTrip()
    {
        var project = ProjectFactory.CreateEmpty();
        project.App.Name = "Contoso";
        project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "winword" });
        var w = project.Experience.InstallWelcome;
        w.Mode = WelcomeMode.Always;
        w.Silent = false;
        w.AllowDefer = true;
        w.DeferTimes = 3;
        w.ContinueOnProcessClosure = true;
        w.AllowMinimize = true;
        w.AllowMove = true;
        w.WindowLocation = "TopRight";

        var paramsList = ScriptGenerator.WelcomeParameters(project, DeploymentType.Install).Select(p => p.Name).ToList();
        Assert.Contains("ContinueOnProcessClosure", paramsList);
        Assert.Contains("AllowMinimize", paramsList);
        Assert.Contains("AllowMove", paramsList);
        Assert.Contains("WindowLocation", paramsList);

        // On 4.1.8 validator flags the 4.2-only options with a version hint.
        var issues41 = ProjectValidator.Validate(project, checkFilesOnDisk: false, catalog: PsadtCommandCatalog.Default);
        Assert.Contains(issues41, i => i.Severity == IssueSeverity.Error && i.Area == IssueArea.Experience && i.Message.Contains("4.2"));

        // On 4.2 validator accepts them cleanly.
        var catalog42 = CreateCatalog42(out var cleanup);
        try
        {
            var issues42 = ProjectValidator.Validate(project, checkFilesOnDisk: false, catalog: catalog42, toolkitVersion: "4.2.0-rc2");
            Assert.DoesNotContain(issues42, i => i.Severity == IssueSeverity.Error);
        }
        finally
        {
            cleanup();
        }

        // ContinueOnProcessClosure is omitted when AllowDeferCloseProcesses is active (not valid in that PSADT parameter set).
        w.AllowDeferOnlyWhenAppsOpen = true;
        var closeOnlyParams = ScriptGenerator.WelcomeParameters(project, DeploymentType.Install).Select(p => p.Name).ToList();
        Assert.Contains("AllowDeferCloseProcesses", closeOnlyParams);
        Assert.DoesNotContain("ContinueOnProcessClosure", closeOnlyParams);

        // Round-trip via ScriptImporter.
        w.AllowDeferOnlyWhenAppsOpen = false;
        var script = ScriptGenerator.Generate(project, new ScriptGeneratorOptions { ToolkitVersion = "4.2.0-rc2" });
        var imported = ScriptImporter.ImportText(script);
        Assert.True(imported.Success);
        Assert.True(imported.Project.Experience.InstallWelcome.ContinueOnProcessClosure);
        Assert.True(imported.Project.Experience.InstallWelcome.AllowMinimize);
        Assert.True(imported.Project.Experience.InstallWelcome.AllowMove);
        Assert.Equal("TopRight", imported.Project.Experience.InstallWelcome.WindowLocation);
    }

    [Fact]
    public void RestartPrompt42OptionsEmitValidateAndRoundTrip()
    {
        var project = ProjectFactory.CreateEmpty();
        project.App.Name = "Contoso";
        project.Experience.RestartPrompt = new RestartPromptOptions
        {
            Enabled = true,
            CountdownSeconds = 600,
            CountdownNoHideSeconds = 60,
            AllowCancel = true,
            NoForceCloseApps = true,
            PersistPrompt = true,
            ShutdownReasonText = "Contoso installation requires a restart",
        };

        var lines = ScriptGenerator.RestartPromptLines(project.Experience.RestartPrompt);
        var joined = string.Join("\n", lines);
        Assert.Contains("AllowCancel", joined);
        Assert.Contains("NoForceCloseApps", joined);
        Assert.Contains("PersistPrompt", joined);
        Assert.Contains("ShutdownReasonText", joined);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(joined));

        // 4.1.8 flags the 4.2-only restart options clearly.
        var issues41 = ProjectValidator.Validate(project, checkFilesOnDisk: false, catalog: PsadtCommandCatalog.Default);
        Assert.Contains(issues41, i => i.Severity == IssueSeverity.Error && i.Area == IssueArea.Experience && i.Message.Contains("4.2"));

        // 4.2 validates cleanly.
        var catalog42 = CreateCatalog42(out var cleanup);
        try
        {
            var issues42 = ProjectValidator.Validate(project, checkFilesOnDisk: false, catalog: catalog42, toolkitVersion: "4.2.0-rc2");
            Assert.DoesNotContain(issues42, i => i.Severity == IssueSeverity.Error);
        }
        finally
        {
            cleanup();
        }

        // Round-trip through ScriptImporter.
        var script = ScriptGenerator.Generate(project, new ScriptGeneratorOptions { ToolkitVersion = "4.2.0-rc2" });
        var imported = ScriptImporter.ImportText(script);
        Assert.True(imported.Success);
        var r = imported.Project.Experience.RestartPrompt;
        Assert.True(r.Enabled);
        Assert.True(r.AllowCancel);
        Assert.True(r.NoForceCloseApps);
        Assert.True(r.PersistPrompt);
        Assert.Equal("Contoso installation requires a restart", r.ShutdownReasonText);
    }

    [Fact]
    public void New41StepsEmitValidPowerShellAndRoundTrip()
    {
        var project = ProjectFactory.CreateEmpty();
        project.App.Name = "Contoso";
        project.Install.Pre.Add(StepCatalog.Create("cache-content", new Dictionary<string, string> { ["LiteralPath"] = "$envProgramData\\ContosoCache" }));
        project.Install.Pre.Add(StepCatalog.Create("mount-wim", new Dictionary<string, string> { ["ImagePath"] = "payload.wim", ["Path"] = "$($adtSession.DirFiles)\\Mounted", ["Index"] = "1" }));
        project.Install.Main.Add(StepCatalog.Create("msi-user", new Dictionary<string, string> { ["Action"] = "Install", ["FilePath"] = "user.msi" }));
        project.Install.Post.Add(StepCatalog.Create("dismount-wim", new Dictionary<string, string> { ["Path"] = "$($adtSession.DirFiles)\\Mounted" }));
        project.Uninstall.Post.Add(StepCatalog.Create("remove-cache", new Dictionary<string, string> { ["LiteralPath"] = "$envProgramData\\ContosoCache" }));

        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: false);
        Assert.DoesNotContain(issues, i => i.Severity == IssueSeverity.Error);

        var script = ScriptGenerator.Generate(project);
        Assert.Contains("Copy-ADTContentToCache -LiteralPath \"$envProgramData\\ContosoCache\"", script);
        Assert.Contains("Mount-ADTWimFile -ImagePath \"$($adtSession.DirFiles)\\payload.wim\" -Path \"$($adtSession.DirFiles)\\Mounted\" -Index 1", script);
        Assert.Contains("Start-ADTMsiProcessAsUser -Action 'Install' -FilePath 'user.msi'", script);
        Assert.Contains("Dismount-ADTWimFile -Path \"$($adtSession.DirFiles)\\Mounted\"", script);
        Assert.Contains("Remove-ADTContentFromCache -LiteralPath \"$envProgramData\\ContosoCache\"", script);

        var imported = ScriptImporter.ImportText(script);
        Assert.True(imported.Success);
        Assert.Contains(imported.Project.Install.Pre, s => s.Type == "cache-content");
        Assert.Contains(imported.Project.Install.Pre, s => s.Type == "mount-wim");
        Assert.Contains(imported.Project.Install.Main, s => s.Type == "msi-user");
        Assert.Contains(imported.Project.Install.Post, s => s.Type == "dismount-wim");
        Assert.Contains(imported.Project.Uninstall.Post, s => s.Type == "remove-cache");
    }

    [Fact]
    public void New42StepsAndParametersValidateAgainst42AndWarnOn41()
    {
        var project = ProjectFactory.CreateEmpty();
        project.App.Name = "Contoso";
        project.Install.Main.Add(StepCatalog.Create("add-font", new Dictionary<string, string> { ["Path"] = "$($adtSession.DirFiles)\\Fonts", ["Recurse"] = "true" }));
        project.Install.Post.Add(StepCatalog.Create("remove-desktop-shortcut", new Dictionary<string, string> { ["Mode"] = "Since install started", ["Scope"] = "AllUsersDesktop" }));
        project.Install.Post.Add(StepCatalog.Create("copy-file", new Dictionary<string, string> { ["Path"] = "$($adtSession.DirSupportFiles)\\cfg.ini", ["Destination"] = "$envProgramData\\Contoso", ["NoClobber"] = "true" }));
        project.Install.Post.Add(StepCatalog.Create("set-env", new Dictionary<string, string> { ["Variable"] = "PATH", ["Value"] = "C:\\Tools", ["Target"] = "Machine", ["Append"] = "true" }));
        project.Install.Post.Add(StepCatalog.Create("update-group-policy", new Dictionary<string, string> { ["Target"] = "Computer", ["Force"] = "true" }));
        project.Uninstall.Main.Add(StepCatalog.Create("uninstall-app", new Dictionary<string, string> { ["Name"] = "Contoso", ["Force"] = "true" }));
        project.Uninstall.Post.Add(StepCatalog.Create("remove-font", new Dictionary<string, string> { ["Name"] = "ContosoSans.ttf" }));
        project.Uninstall.Post.Add(StepCatalog.Create("remove-folder", new Dictionary<string, string> { ["Path"] = "$envProgramData\\Contoso", ["OnlyIfEmpty"] = "true" }));

        var script = ScriptGenerator.Generate(project, new ScriptGeneratorOptions { ToolkitVersion = "4.2.0-rc2" });
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        Assert.Contains("Add-ADTFont -Path \"$($adtSession.DirFiles)\\Fonts\" -Recurse", script);
        Assert.Contains("Remove-ADTDesktopShortcut -Scope 'AllUsersDesktop' -SinceSessionStart", script);
        Assert.Contains("Copy-ADTFile -Path \"$($adtSession.DirSupportFiles)\\cfg.ini\" -Destination \"$envProgramData\\Contoso\" -NoClobber", script);
        Assert.Contains("Set-ADTEnvironmentVariable -Variable 'PATH' -Value 'C:\\Tools' -Target 'Machine' -Append", script);
        Assert.Contains("Update-ADTGroupPolicy -Target 'Computer' -Force", script);
        Assert.Contains("Uninstall-ADTApplication -Name 'Contoso' -Force", script);
        Assert.Contains("Remove-ADTFont -Name 'ContosoSans.ttf'", script);
        Assert.Contains("Remove-ADTFolder -Path \"$envProgramData\\Contoso\" -OnlyIfEmpty", script);

        // On 4.1.8 every 4.2 step and field produces a clear version error.
        var issues41 = ProjectValidator.Validate(project, checkFilesOnDisk: false, catalog: PsadtCommandCatalog.Default);
        Assert.True(issues41.Count(i => i.Severity == IssueSeverity.Error && i.Message.Contains("4.2")) >= 8);

        // On 4.2 every step and parameter validates with zero errors.
        var catalog42 = CreateCatalog42(out var cleanup);
        try
        {
            var issues42 = ProjectValidator.Validate(project, checkFilesOnDisk: false, catalog: catalog42, toolkitVersion: "4.2.0-rc2");
            Assert.DoesNotContain(issues42, i => i.Severity == IssueSeverity.Error);
        }
        finally
        {
            cleanup();
        }

        // Round-trip Remove-ADTDesktopShortcut (and Add-ADTFont / Remove-ADTFont) via ScriptImporter.
        var imported = ScriptImporter.ImportText(script);
        Assert.True(imported.Success);
        Assert.Contains(imported.Project.Install.Main, s => s.Type == "add-font" && s.GetBool("Recurse"));
        Assert.Contains(imported.Project.Install.Post, s => s.Type == "remove-desktop-shortcut" && s.Get("Mode") == "Since install started" && s.Get("Scope") == "AllUsersDesktop");
        Assert.Contains(imported.Project.Uninstall.Post, s => s.Type == "remove-font" && s.Get("Name") == "ContosoSans.ttf");
    }

    [Fact]
    public void ConfigPatchesAndImportSupportNewToolkitOptionsAndDarkAccent()
    {
        var t = new ToolkitOptions
        {
            LogToHierarchy = true,
            LogToSubfolder = true,
            FileCopyMode = "Robocopy",
            LogDebugMessage = true,
            FluentAccentColor = "#0F6CBD",
            FluentAccentColorDark = "#4CC2FF",
            PathsBasedOnSystemContext = true,
        };

        var patches = Psd1Patcher.ConfigPatches(t);
        Assert.Equal("$true", patches["Toolkit.LogToHierarchy"]);
        Assert.False(patches.ContainsKey("Toolkit.LogToSubfolder"));
        Assert.Equal("'Robocopy'", patches["Toolkit.FileCopyMode"]);
        Assert.Equal("$true", patches["Toolkit.LogDebugMessage"]);
        Assert.Equal("0xFF0F6CBD", patches["UI.FluentAccentColor"]);

        var optional = Psd1Patcher.OptionalConfigPatches(t);
        Assert.Equal("0xFF4CC2FF", optional["UI.FluentAccentColorDark"]);
        Assert.Equal("$true", optional["Toolkit.PathsBasedOnSystemContext"]);

        // Empty dark accent still falls back to light accent for 4.2 dark mode.
        t.FluentAccentColorDark = string.Empty;
        var fallbackOptional = Psd1Patcher.OptionalConfigPatches(t);
        Assert.Equal("0xFF0F6CBD", fallbackOptional["UI.FluentAccentColorDark"]);

        // Round-trip config.psd1 import.
        var dir = Path.Combine(Path.GetTempPath(), "packwright-cfg-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "Config"));
            var configContent = File.ReadAllText(Path.Combine(TestPaths.ToolkitTemplate, "Config", "config.psd1"))
                .Replace("FluentAccentColor = $null", "FluentAccentColor = $null\r\n        FluentAccentColorDark = $null")
                .Replace("LogToHierarchy = $false", "LogToHierarchy = $false\r\n        PathsBasedOnSystemContext = $false");
            var all = new Dictionary<string, string>(patches, StringComparer.OrdinalIgnoreCase);
            all["UI.FluentAccentColorDark"] = "0xFF4CC2FF";
            all["Toolkit.PathsBasedOnSystemContext"] = "$true";
            var patched = Psd1Patcher.Apply(configContent, all, out var missing);
            Assert.Empty(missing);
            File.WriteAllText(Path.Combine(dir, "Config", "config.psd1"), patched);
            File.WriteAllText(Path.Combine(dir, "Invoke-AppDeployToolkit.ps1"), ScriptGenerator.Generate(ProjectFactory.CreateEmpty()));

            var imported = ScriptImporter.ImportFolder(dir);
            Assert.True(imported.Success);
            Assert.True(imported.Project.Toolkit.LogToHierarchy);
            Assert.False(imported.Project.Toolkit.LogToSubfolder);
            Assert.Equal("Robocopy", imported.Project.Toolkit.FileCopyMode);
            Assert.True(imported.Project.Toolkit.LogDebugMessage);
            Assert.True(imported.Project.Toolkit.PathsBasedOnSystemContext);
            Assert.Equal("#0F6CBD", imported.Project.Toolkit.FluentAccentColor);
            Assert.Equal("#4CC2FF", imported.Project.Toolkit.FluentAccentColorDark);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void PresentationViewModelsAdaptTidilyToToolkitVersionAndDarkPreview()
    {
        UiPlatform.Current = new StubUiPlatform();
        var toolkit41 = new ToolkitInfo("4.1.8", TestPaths.ToolkitTemplate, IsPrerelease: false);
        var toolkit42 = new ToolkitInfo("4.2.0-rc2", TestPaths.ToolkitTemplate, IsPrerelease: true);
        ToolkitInfo? active = toolkit41;

        var tkDir = Path.Combine(Path.GetTempPath(), "pw-tk-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var main = new MainWindowViewModel(new StubDialogs(), new AppSettings(), new ToolkitLibrary(tkDir));
            var project = ProjectFactory.CreateEmpty();
            var session = new ProjectSession(project, null, () => active);
            var appIcon = new AppIconViewModel(main, session);
            using var appVm = new ApplicationPageViewModel(session, appIcon);

            // Log layout combo maps cleanly to LogToSubfolder / LogToHierarchy.
            Assert.Equal("Flat", appVm.SelectedLogLayout.Value);
            appVm.SelectedLogLayout = appVm.LogLayouts[1];
            Assert.True(project.Toolkit.LogToSubfolder);
            Assert.False(project.Toolkit.LogToHierarchy);
            appVm.SelectedLogLayout = appVm.LogLayouts[2];
            Assert.False(project.Toolkit.LogToSubfolder);
            Assert.True(project.Toolkit.LogToHierarchy);

            // File copy engine combo.
            appVm.SelectedFileCopyMode = appVm.FileCopyModes[1];
            Assert.Equal("Robocopy", project.Toolkit.FileCopyMode);

            // 4.2-only options stay hidden on 4.1.8 and appear on 4.2+.
            Assert.False(appVm.ShowSystemContextOption);
            var gpStep = StepCatalog.Create("update-group-policy");
            var gpVm = new StepViewModel(session, gpStep, Phase.Post) { ShowAdvanced = true };
            Assert.False(gpVm.HasAdvancedFields);
            Assert.All(gpVm.Fields, f => Assert.False(f.IsVisible));

            // Switch active toolkit to 4.2.0-rc2.
            active = toolkit42;
            appVm.OnProjectChanged();
            Assert.True(appVm.ShowSystemContextOption);

            gpVm.OnValuesChanged();
            Assert.True(gpVm.HasAdvancedFields);
            Assert.All(gpVm.Fields, f => Assert.True(f.IsVisible));

            // Experience dark accent colour switches preview live with PreviewDarkMode.
            using var expVm = new ExperiencePageViewModel(main, session, appIcon);
            Assert.True(expVm.ShowToolkit42WelcomeOptions);
            Assert.True(expVm.ShowToolkit42RestartOptions);
            Assert.True(expVm.ShowDarkAccentColor);

            expVm.AccentColor = "#0F6CBD";
            expVm.DarkAccentColor = "#4CC2FF";
            Assert.Equal("#0F6CBD", expVm.Preview.Accent);
            expVm.PreviewDarkMode = true;
            Assert.Equal("#4CC2FF", expVm.Preview.Accent);
            expVm.ClearDarkAccentCommand.Execute(null);
            Assert.Equal("#0F6CBD", expVm.Preview.Accent);

            expVm.SelectedWelcomeLocation = expVm.ProgressLocations.First(l => l.Value == "BottomRight");
            Assert.Equal("BottomRight", project.Experience.InstallWelcome.WindowLocation);
        }
        finally
        {
            if (Directory.Exists(tkDir))
            {
                Directory.Delete(tkDir, recursive: true);
            }
        }
    }

    [Fact]
    public void OlderProjectJsonWithoutNewFieldsOpensWithSafeDefaults()
    {
        const string legacyJson = """
        {
          "schemaVersion": 1,
          "app": { "vendor": "Contoso", "name": "Agent", "version": "1.0" },
          "toolkit": { "dialogStyle": "Fluent", "logToSubfolder": true }
        }
        """;
        var project = ProjectSerializer.Deserialize(legacyJson);
        Assert.True(project.Toolkit.LogToSubfolder);
        Assert.False(project.Toolkit.LogToHierarchy);
        Assert.Equal(string.Empty, project.Toolkit.FileCopyMode);
        Assert.Equal(string.Empty, project.Toolkit.FluentAccentColorDark);
        Assert.False(project.Experience.InstallWelcome.ContinueOnProcessClosure);
        Assert.False(project.Experience.RestartPrompt.AllowCancel);
    }

    [Fact]
    public async Task CentralDefaultLogoAppliesAsFallbackAcrossUiPreviewAndBuilds()
    {
        UiPlatform.Current = new StubUiPlatform();
        var work = Path.Combine(Path.GetTempPath(), "pw-deflogo-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(work);
            var defaultLogo = Path.Combine(work, "company-logo.png");
            var appLogo = Path.Combine(work, "app-specific.png");
            File.Copy(Path.Combine(TestPaths.ToolkitTemplate, "Assets", "AppIcon.png"), defaultLogo);
            File.Copy(Path.Combine(TestPaths.ToolkitTemplate, "Assets", "AppIcon.png"), appLogo);

            var settings = new AppSettings { PersistChanges = false, DefaultLogoPath = defaultLogo };
            using var main = new MainWindowViewModel(new StubDialogs(), settings, new ToolkitLibrary(Path.Combine(work, "tk")));
            var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
            var session = new ProjectSession(project, null, () => null, () => settings.DefaultLogoPath);
            using var iconVm = new AppIconViewModel(main, session);

            // Fallback active when app has no own icon.
            Assert.False(iconVm.HasIcon);
            Assert.True(iconVm.HasEffectiveIcon);
            Assert.True(iconVm.IsUsingDefaultLogo);
            Assert.True(iconVm.HasPreview);
            Assert.Equal(defaultLogo, iconVm.PreviewPath);
            Assert.Contains("default", iconVm.StatusText, StringComparison.OrdinalIgnoreCase);

            // PackageSources tracks the fallback logo when App.IconPath is empty.
            var sources = PackageSources.Capture(project, defaultLogo);
            Assert.Contains(sources, s => string.Equals(s.Path, defaultLogo, StringComparison.OrdinalIgnoreCase));

            // Building with DefaultLogoPath stages Logo.png and Intune\Icon.png.
            var tk = TestPaths.CreateToolkit();
            var outDir = Path.Combine(work, "out");
            try
            {
                var build = await PackageBuilder.BuildAsync(project, new BuildOptions
                {
                    ToolkitPath = tk,
                    OutputPath = outDir,
                    DefaultLogoPath = defaultLogo,
                });
                Assert.True(File.Exists(Path.Combine(build.PackagePath, "Assets", "Logo.png")));
                Assert.True(File.Exists(Path.Combine(build.IntunePath, "Icon.png")));
                var config = Psd1Reader.Read(File.ReadAllText(Path.Combine(build.PackagePath, "Config", "config.psd1")));
                Assert.Equal(@"..\Assets\Logo.png", Psd1Reader.GetString(config, "Assets.Logo"));
            }
            finally
            {
                if (Directory.Exists(tk))
                {
                    Directory.Delete(tk, recursive: true);
                }
            }

            // Per-app icon overrides central default; clearing falls right back to central default.
            project.App.IconPath = appLogo;
            Assert.True(iconVm.HasIcon);
            Assert.False(iconVm.IsUsingDefaultLogo);
            Assert.Equal(appLogo, iconVm.PreviewPath);

            project.App.IconPath = string.Empty;
            Assert.False(iconVm.HasIcon);
            Assert.True(iconVm.IsUsingDefaultLogo);
            Assert.Equal(defaultLogo, iconVm.PreviewPath);
        }
        finally
        {
            if (Directory.Exists(work))
            {
                Directory.Delete(work, recursive: true);
            }
        }
    }

    [Fact]
    public void SettingsDefaultsPersistAndApplyToNewPackages()
    {
        UiPlatform.Current = new StubUiPlatform();
        var work = Path.Combine(Path.GetTempPath(), "pw-settings-" + Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new AppSettings { StorageFolder = work, PersistChanges = true };
            using var main = new MainWindowViewModel(new StubDialogs(), settings, new ToolkitLibrary(Path.Combine(work, "tk")));
            var sp = main.SettingsPage;

            sp.Author = "Packaging Team";
            sp.Company = "Contoso Ltd";
            sp.SelectedDefaultPreset = sp.DefaultPresets.First(p => p.Value == nameof(ExperiencePreset.AllowDefer));
            sp.DefaultAccentColor = "#1E6B5A";
            sp.DefaultDarkAccentColor = "#4CC2FF";
            sp.SelectedDefaultLanguage = sp.DefaultLanguages.First(l => l.Value == "en");
            sp.DefaultLogPath = @"C:\Logs\Apps";
            sp.SelectedDefaultLogLayout = sp.DefaultLogLayouts[2];
            sp.SelectedDefaultFileCopyMode = sp.DefaultFileCopyModes[1];
            sp.DefaultCompressLogs = true;
            sp.DefaultLogDebugMessage = true;
            sp.DefaultBalloonNotifications = true;

            var reloaded = AppSettings.Load(work);
            var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
            reloaded.ApplyToNewPackage(project);

            Assert.Equal("Packaging Team", project.App.ScriptAuthor);
            Assert.Equal("Contoso Ltd", project.Toolkit.CompanyName);
            Assert.Equal("Fluent", project.Toolkit.DialogStyle);
            Assert.Equal(ExperiencePreset.AllowDefer, ExperiencePresets.Match(project.Experience.InstallWelcome));
            Assert.Equal("0xFF1E6B5A", project.Toolkit.FluentAccentColor);
            Assert.Equal("0xFF4CC2FF", project.Toolkit.FluentAccentColorDark);
            Assert.Equal("en", project.Toolkit.LanguageOverride);
            Assert.Equal(@"C:\Logs\Apps", project.Toolkit.LogPath);
            Assert.True(project.Toolkit.LogToHierarchy);
            Assert.False(project.Toolkit.LogToSubfolder);
            Assert.Equal("Robocopy", project.Toolkit.FileCopyMode);
            Assert.True(project.Toolkit.CompressLogs);
            Assert.True(project.Toolkit.LogDebugMessage);
            Assert.True(project.Toolkit.BalloonNotifications);
        }
        finally
        {
            if (Directory.Exists(work))
            {
                Directory.Delete(work, recursive: true);
            }
        }
    }

    [Fact]
    public void DiscoverabilityHelpersSummarizeStepOptionsConditionsPaletteAndFinishPreviews()
    {
        UiPlatform.Current = new StubUiPlatform();
        var work = Path.Combine(Path.GetTempPath(), "pw-disc-" + Guid.NewGuid().ToString("N"));
        try
        {
            var toolkit42 = new ToolkitInfo("4.2.0-rc2", TestPaths.ToolkitTemplate, IsPrerelease: true);
            using var main = new MainWindowViewModel(new StubDialogs(), new AppSettings { PersistChanges = false }, new ToolkitLibrary(work));
            var project = ProjectFactory.CreateEmpty();
            var session = new ProjectSession(project, null, () => toolkit42);
            var appIcon = new AppIconViewModel(main, session);

            // Step MoreOptionsLabel previews hidden fields; condition & failure headers summarize cleanly.
            var uninstall = StepCatalog.Create("uninstall-app", new Dictionary<string, string> { ["Name"] = "Contoso" });
            var stepVm = new StepViewModel(session, uninstall, Phase.Main) { ShowAdvanced = false };
            Assert.StartsWith("More options (", stepVm.MoreOptionsLabel);
            Assert.Equal("Always runs", stepVm.ConditionHeaderSummary);
            Assert.Equal("Stops deployment if this step fails", stepVm.FailureHeaderSummary);

            stepVm.ContinueOnError = true;
            Assert.Equal("Logs a warning and carries on", stepVm.FailureHeaderSummary);

            uninstall.Condition = new StepCondition { Kind = ConditionKind.NetworkConnected };
            Assert.Equal("Only if the device has a network connection", stepVm.ConditionHeaderSummary);

            // Step palette category chips filter groups cleanly.
            using var flowVm = new FlowPageViewModel(main, session, DeploymentType.Install);
            Assert.True(flowVm.Palette.Categories.Count > 1);
            var sysChip = flowVm.Palette.Categories.First(c => c.Key == StepCategories.System);
            flowVm.Palette.SelectCategoryCommand.Execute(sysChip);
            Assert.Single(flowVm.Palette.Groups);
            Assert.Equal(StepCategories.System, flowVm.Palette.Groups[0].Name);

            // Experience completion & restart live previews + welcome summary.
            using var expVm = new ExperiencePageViewModel(main, session, appIcon);
            Assert.NotEmpty(expVm.WelcomeDetailsSummary);
            project.Experience.CompletionPrompt.Enabled = true;
            project.Experience.CompletionPrompt.ButtonText = "Done";
            project.Experience.RestartPrompt.Enabled = true;
            project.Experience.RestartPrompt.AllowCancel = true;
            Assert.True(expVm.Preview.ShowCompletion);
            Assert.Equal("Done", expVm.Preview.CompletionButton);
            Assert.True(expVm.Preview.ShowRestart);
            Assert.True(expVm.Preview.RestartAllowCancel);
        }
        finally
        {
            if (Directory.Exists(work))
            {
                Directory.Delete(work, recursive: true);
            }
        }
    }

    [Fact]
    public void StepRetriesEmitValidPowerShellLoopAndSummarizeClearly()
    {
        UiPlatform.Current = new StubUiPlatform();
        var step = StepCatalog.Create("exe", new Dictionary<string, string>
        {
            ["FilePath"] = "setup.exe",
            ["ArgumentList"] = "/S",
        });
        step.RetryCount = 3;
        step.RetryDelaySeconds = 10;
        step.ContinueOnError = true;
        step.Condition = new StepCondition { Kind = ConditionKind.NetworkConnected };

        var script = string.Join("\n", StepEmitter.Emit(step));
        Assert.Contains("$retryAttempt = 0", script);
        Assert.Contains("if ($retryAttempt -gt 3)", script);
        Assert.Contains("Start-Sleep -Seconds 10", script);
        Assert.Contains("Test-ADTNetworkConnection", script);
        Assert.Contains("failed and was skipped", script);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));

        var project = ProjectFactory.CreateEmpty();
        var session = new ProjectSession(project, null);
        var vm = new StepViewModel(session, step, Phase.Main);
        Assert.True(vm.RetryEnabled);
        Assert.Equal("Retries up to 3 times (10s apart), then carries on", vm.FailureHeaderSummary);

        vm.ContinueOnError = false;
        Assert.Equal("Retries up to 3 times (10s apart), then stops", vm.FailureHeaderSummary);

        vm.RetryEnabled = false;
        Assert.Equal(0, step.RetryCount);
        Assert.Equal("Stops deployment if this step fails", vm.FailureHeaderSummary);
    }

    [Fact]
    public void NewConditionsGenerateRoundTripAndGateFocusModeToToolkit42()
    {
        UiPlatform.Current = new StubUiPlatform();
        var project = ProjectFactory.CreateEmpty();
        project.App.Name = "CondApp";
        project.App.Vendor = "Contoso";

        ConditionKind[] newKinds =
        [
            ConditionKind.AutopilotEspActive,
            ConditionKind.OobeCompleted,
            ConditionKind.PowerPointRunning,
            ConditionKind.MicrophoneInUse,
            ConditionKind.UserInFocusMode,
            ConditionKind.CallerIsAdmin,
        ];

        foreach (var kind in newKinds)
        {
            var step = StepCatalog.Create("log", new Dictionary<string, string> { ["Message"] = $"Check {kind}" });
            step.Condition = new StepCondition { Kind = kind };
            project.Install.Main.Add(step);
        }

        var script = ScriptGenerator.Generate(project, new ScriptGeneratorOptions { ToolkitVersion = "4.2.0-rc2" });
        Assert.Contains("Test-ADTEspActive", script);
        Assert.Contains("Test-ADTOobeCompleted", script);
        Assert.Contains("Test-ADTPowerPoint", script);
        Assert.Contains("Test-ADTMicrophoneInUse", script);
        Assert.Contains("Test-ADTUserInFocusMode", script);
        Assert.Contains("Test-ADTCallerIsAdmin", script);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));

        // Round-trip import recognises all 6 conditions.
        var imported = ScriptImporter.ImportText(script);
        Assert.True(imported.Success);
        foreach (var kind in newKinds)
        {
            Assert.Contains(imported.Project.Install.Main, s => s.Condition.Kind == kind);
        }

        // Validation on 4.1.8 flags UserInFocusMode as requiring 4.2+.
        var issues41 = ProjectValidator.Validate(project, checkFilesOnDisk: false, checkGeneratedScript: false, catalog: PsadtCommandCatalog.Default);
        Assert.Contains(issues41, i => i.Severity == IssueSeverity.Error && i.Message.Contains("4.2", StringComparison.Ordinal));

        // UI hides Focus mode condition on 4.1.x unless already configured on the step.
        var session41 = new ProjectSession(project, null, () => new ToolkitInfo("4.1.8", TestPaths.ToolkitTemplate, IsPrerelease: false));
        var cleanStep = StepCatalog.Create("log", new Dictionary<string, string> { ["Message"] = "Hi" });
        var vm41 = new StepViewModel(session41, cleanStep, Phase.Main);
        Assert.DoesNotContain(vm41.ConditionOptions, c => c.Kind == ConditionKind.UserInFocusMode);
        Assert.Contains(vm41.ConditionOptions, c => c.Kind == ConditionKind.AutopilotEspActive);

        var session42 = new ProjectSession(project, null, () => new ToolkitInfo("4.2.0-rc2", TestPaths.ToolkitTemplate, IsPrerelease: true));
        var vm42 = new StepViewModel(session42, cleanStep, Phase.Main);
        Assert.Contains(vm42.ConditionOptions, c => c.Kind == ConditionKind.UserInFocusMode);
    }

    [Fact]
    public void NewCuratedStepsGenerateValidPowerShellAndValidatePromptButtons()
    {
        var project = ProjectFactory.CreateEmpty();
        project.App.Name = "StepPack";
        project.App.Vendor = "Contoso";

        project.Install.Main.Add(StepCatalog.Create("zip-files", new Dictionary<string, string>
        {
            ["Path"] = "$envProgramData\\Contoso\\Logs",
            ["DestinationPath"] = "$envProgramData\\Contoso\\logs.zip",
            ["CompressionLevel"] = "Optimal",
        }));
        project.Install.Main.Add(StepCatalog.Create("prompt-input", new Dictionary<string, string>
        {
            ["Message"] = "Enter server address:",
            ["DefaultValue"] = "app.contoso.com",
            ["ButtonRightText"] = "OK",
            ["ButtonLeftText"] = "Cancel",
        }));
        project.Install.Main.Add(StepCatalog.Create("prompt-input", new Dictionary<string, string>
        {
            ["Message"] = "Enter API secret:",
            ["SecureInput"] = "true",
            ["ButtonRightText"] = "OK",
        }));
        project.Install.Main.Add(StepCatalog.Create("prompt-list", new Dictionary<string, string>
        {
            ["Message"] = "Choose profile:",
            ["ListItems"] = "Standard\nDeveloper",
            ["DefaultIndex"] = "0",
            ["ButtonRightText"] = "OK",
        }));
        project.Install.Main.Add(StepCatalog.Create("show-notify-icon", new Dictionary<string, string> { ["ToolTipText"] = "Installing..." }));
        project.Install.Main.Add(StepCatalog.Create("close-notify-icon"));
        project.Install.Main.Add(StepCatalog.Create("msp-user", new Dictionary<string, string> { ["FilePath"] = "patch.msp" }));
        project.Install.Main.Add(StepCatalog.Create("new-mst", new Dictionary<string, string>
        {
            ["MsiPath"] = "app.msi",
            ["NewTransformPath"] = "$($adtSession.DirFiles)\\custom.mst",
            ["TransformProperties"] = "ALLUSERS=1\nREBOOT=ReallySuppress",
        }));
        project.Install.Main.Add(StepCatalog.Create("ini-set-section", new Dictionary<string, string>
        {
            ["FilePath"] = "$envProgramData\\Contoso\\app.ini",
            ["Section"] = "Server",
            ["Content"] = "Host=app.contoso.com\nPort=443",
        }));
        project.Install.Main.Add(StepCatalog.Create("ini-remove-section", new Dictionary<string, string>
        {
            ["FilePath"] = "$envProgramData\\Contoso\\app.ini",
            ["Section"] = "Legacy",
        }));
        project.Install.Main.Add(StepCatalog.Create("reset-defer"));
        project.Install.Main.Add(StepCatalog.Create("ts-install-on"));
        project.Install.Main.Add(StepCatalog.Create("ts-install-off"));

        var script = ScriptGenerator.Generate(project, new ScriptGeneratorOptions { ToolkitVersion = "4.2.0-rc2" });
        Assert.Contains("New-ADTZipFile", script);
        Assert.Contains("$promptResult = Show-ADTInstallationPrompt", script);
        Assert.Contains("-RequestInput", script);
        Assert.Contains("-SecureInput", script);
        Assert.Contains("ListItems = @('Standard', 'Developer')", script);
        Assert.Contains("Show-ADTNotifyIcon", script);
        Assert.Contains("Close-ADTNotifyIcon", script);
        Assert.Contains("Start-ADTMspProcessAsUser", script);
        Assert.Contains("New-ADTMsiTransform", script);
        Assert.Contains("'ALLUSERS' = '1'", script);
        Assert.Contains("Set-ADTIniSection", script);
        Assert.Contains("Remove-ADTIniSection", script);
        Assert.Contains("Reset-ADTDeferHistory", script);
        Assert.Contains("Enable-ADTTerminalServerInstallMode", script);
        Assert.Contains("Disable-ADTTerminalServerInstallMode", script);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));

        // Prompt DefaultButton without a matching button label is flagged by validation.
        var badPrompt = StepCatalog.Create("prompt", new Dictionary<string, string>
        {
            ["Message"] = "Hello",
            ["ButtonRightText"] = "OK",
            ["DefaultButton"] = "Left",
        });
        var checkProject = ProjectFactory.CreateEmpty();
        checkProject.App.Name = "Check";
        checkProject.Install.Main.Add(badPrompt);
        var issues = ProjectValidator.Validate(checkProject, checkFilesOnDisk: false, checkGeneratedScript: false);
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Error && i.Message.Contains("left button has no label", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ConfigSessionOverridesAndWordingRoundTripCleanly()
    {
        var project = ProjectFactory.CreateEmpty();
        project.App.Name = "ConfigApp";
        project.App.Vendor = "Contoso";
        project.App.Version = "1.0.0";

        var t = project.Toolkit;
        t.MsiInstallParams = "ALLUSERS=1 /QN";
        t.MsiSilentParams = "ALLUSERS=1 /QN";
        t.MsiUninstallParams = "/QN";
        t.MsiLoggingOptions = "/L*VX";
        t.MsiLogPath = @"C:\Logs\MSI";
        t.MsiLogPathNoAdminRights = @"C:\Temp\MSI";
        t.MsiMutexWaitTimeSeconds = 900;
        t.LogPathNoAdminRights = @"C:\Temp\Logs";
        t.LogStyle = "Legacy";
        t.LogAppend = false;
        t.LogMaxHistory = 20;
        t.LogMaxSizeMB = 25;
        t.LogMaxHierarchy = 5;
        t.CachePath = @"C:\Cache";
        t.CachePathNoAdminRights = @"C:\Temp\Cache";
        t.TempPath = @"C:\Temp\ADT";
        t.TempPathNoAdminRights = @"C:\Temp\ADTUser";
        t.RegPath = @"HKLM:\SOFTWARE\Contoso";
        t.RegPathNoAdminRights = @"HKCU:\SOFTWARE\Contoso";
        t.DefaultExitCode = 1619;
        t.DeferExitCode = 1603;
        t.PromptToSaveTimeoutSeconds = 180;
        t.PromptPersistIntervalSeconds = 90;
        t.RestartPromptPersistIntervalSeconds = 300;
        t.NoSessionDetection = true;
        t.NoOobeDetection = true;
        t.NoProcessDetection = true;
        t.TerminalServerMode = true;
        t.CustomLogName = "Contoso_Custom.log";

        project.Experience.Wording.WelcomeCloseMessage = "Close apps for Contoso upgrade.";
        project.Experience.Wording.WelcomeNoProcessesMessage = "Click Install for Contoso.";
        project.Experience.Wording.RestartMessage = "Please reboot for Contoso.";
        project.Experience.Wording.BlockExecutionMessage = "Temporarily blocked by IT.";

        var patches = Psd1Patcher.ConfigPatches(t);
        Assert.Equal("'ALLUSERS=1 /QN'", patches["MSI.InstallParams"]);
        Assert.Equal("'/L*VX'", patches["MSI.LoggingOptions"]);
        Assert.Equal("900", patches["MSI.MutexWaitTime"]);
        Assert.Equal("'Legacy'", patches["Toolkit.LogStyle"]);
        Assert.Equal("$false", patches["Toolkit.LogAppend"]);
        Assert.Equal("20", patches["Toolkit.LogMaxHistory"]);
        Assert.Equal("25", patches["Toolkit.LogMaxSize"]);
        Assert.Equal("'C:\\Cache'", patches["Toolkit.CachePath"]);
        Assert.Equal("1619", patches["UI.DefaultExitCode"]);
        Assert.Equal("1603", patches["UI.DeferExitCode"]);
        Assert.Equal("180", patches["UI.PromptToSaveTimeout"]);
        Assert.Equal("90", patches["UI.DefaultPromptPersistInterval"]);
        Assert.Equal("300", patches["UI.RestartPromptPersistInterval"]);

        var optPatches = Psd1Patcher.OptionalConfigPatches(t, new Dictionary<string, string> { ["TaskbarIcon"] = "TaskbarIcon.ico" });
        Assert.Equal("5", optPatches["Toolkit.LogMaxHierarchy"]);
        Assert.Equal("'C:\\Temp\\Cache'", optPatches["Toolkit.CachePathNoAdminRights"]);
        Assert.Equal("'..\\Assets\\TaskbarIcon.ico'", optPatches["Assets.TaskbarIcon"]);

        var stringPatches = Psd1Patcher.StringsPatches(project);
        Assert.Equal("'Close apps for Contoso upgrade.'", stringPatches["CloseAppsPrompt.Fluent.DialogMessage.Install"]);
        Assert.Equal("'Click Install for Contoso.'", stringPatches["CloseAppsPrompt.Fluent.DialogMessageNoProcesses.Install"]);
        Assert.Equal("'Please reboot for Contoso.'", stringPatches["RestartPrompt.Message.Install"]);
        Assert.Equal("'Temporarily blocked by IT.'", stringPatches["BlockExecutionText.Message.Install"]);

        var script = ScriptGenerator.Generate(project, new ScriptGeneratorOptions { ToolkitVersion = "4.1.8" });
        Assert.Contains("[System.Management.Automation.SwitchParameter]$TerminalServerMode = $true,", script);
        Assert.Contains("NoSessionDetection = $true", script);
        Assert.Contains("NoOobeDetection = $true", script);
        Assert.Contains("NoProcessDetection = $true", script);
        Assert.Contains("LogName = 'Contoso_Custom.log'", script);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));

        var imported = ScriptImporter.ImportText(script);
        Assert.True(imported.Success);
        Assert.True(imported.Project.Toolkit.NoSessionDetection);
        Assert.True(imported.Project.Toolkit.NoOobeDetection);
        Assert.True(imported.Project.Toolkit.NoProcessDetection);
        Assert.True(imported.Project.Toolkit.TerminalServerMode);
        Assert.Equal("Contoso_Custom.log", imported.Project.Toolkit.CustomLogName);
    }

    [Fact]
    public async Task ExtensionsAndSeparateDarkLogoBundleIntoPackageAndApplySettingsDefaultsWorks()
    {
        UiPlatform.Current = new StubUiPlatform();
        var work = Path.Combine(Path.GetTempPath(), "pw-ext-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(work);
            var extSource = Path.Combine(work, "PSAppDeployToolkit.Company");
            Directory.CreateDirectory(extSource);
            File.WriteAllText(Path.Combine(extSource, "PSAppDeployToolkit.Company.psm1"), "function Write-CompanyNote { Write-ADTLogEntry -Message 'Hi' }\n");
            File.WriteAllText(Path.Combine(extSource, "PSAppDeployToolkit.Company.psd1"), "@{ ModuleVersion = '1.0.0'; RootModule = 'PSAppDeployToolkit.Company.psm1'; Description = 'Company helpers' }\n");

            var extLib = new ExtensionLibrary(Path.Combine(work, "Extensions"));
            var importedExt = extLib.ImportFolder(extSource);
            Assert.Equal("PSAppDeployToolkit.Company", importedExt.Name);
            Assert.Equal("Company helpers", importedExt.Description);

            var lightLogo = Path.Combine(work, "light.png");
            var darkLogo = Path.Combine(work, "dark.png");
            File.WriteAllBytes(lightLogo, [0x89, 0x50, 0x4E, 0x47, 0x01]);
            File.WriteAllBytes(darkLogo, [0x89, 0x50, 0x4E, 0x47, 0x02]);

            var settings = new AppSettings
            {
                StorageFolder = work,
                PersistChanges = false,
                Company = "Fabrikam",
                DefaultLogoPath = lightLogo,
                DefaultDarkLogoPath = darkLogo,
                DefaultLogStyle = "Legacy",
                DefaultExtensions = ["PSAppDeployToolkit.Company"],
            };

            using var main = new MainWindowViewModel(new StubDialogs(), settings, new ToolkitLibrary(Path.Combine(work, "tk")), extLib);
            var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
            main.OpenSession(project, null);

            // One-click Apply Settings defaults pulls Company, LogStyle, and DefaultExtensions into the open package.
            main.ApplySettingsDefaultsCommand.Execute(null);
            Assert.Equal("Fabrikam", project.Toolkit.CompanyName);
            Assert.Equal("Legacy", project.Toolkit.LogStyle);
            Assert.Contains("PSAppDeployToolkit.Company", project.Toolkit.Extensions);

            // ExperiencePage dark preview switches to central dark logo when toggled.
            main.GoToSection("experience");
            var exp = Assert.IsType<ExperiencePageViewModel>(main.CurrentPage);
            Assert.Equal(lightLogo, exp.PreviewIconPath);
            exp.PreviewDarkMode = true;
            Assert.Equal(darkLogo, exp.PreviewIconPath);

            // PackageBuilder bundles separate LogoDark and copies PSAppDeployToolkit.Company into package root.
            var tk = TestPaths.CreateToolkit();
            var buildOutput = Path.Combine(work, "Out");
            try
            {
                var result = await PackageBuilder.BuildAsync(project, new BuildOptions
                {
                    ToolkitPath = tk,
                    OutputPath = buildOutput,
                    DefaultLogoPath = lightLogo,
                    DefaultDarkLogoPath = darkLogo,
                    ExtensionLibraryRoot = extLib.Root,
                });

                Assert.True(File.Exists(Path.Combine(result.PackagePath, "Assets", "Logo.png")));
                Assert.True(File.Exists(Path.Combine(result.PackagePath, "Assets", "LogoDark.png")));
                Assert.True(File.Exists(Path.Combine(result.PackagePath, "PSAppDeployToolkit.Company", "PSAppDeployToolkit.Company.psm1")));
                var cfg = File.ReadAllText(Path.Combine(result.PackagePath, "Config", "config.psd1"));
                Assert.Contains(@"LogoDark = '..\Assets\LogoDark.png'", cfg);
                Assert.Contains("LogStyle = 'Legacy'", cfg);
                Assert.Empty(result.Warnings);
            }
            finally
            {
                if (Directory.Exists(tk))
                {
                    Directory.Delete(tk, recursive: true);
                }
            }
        }
        finally
        {
            if (Directory.Exists(work))
            {
                Directory.Delete(work, recursive: true);
            }
        }
    }

    private static PsadtCommandCatalog CreateCatalog42(out Action cleanup)
    {
        var dir = Path.Combine(Path.GetTempPath(), "packwright-cat42-" + Guid.NewGuid().ToString("N"));
        var modDir = Path.Combine(dir, "PSAppDeployToolkit");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "PSAppDeployToolkit.psd1"), """
        @{
            ModuleVersion = '4.2.0'
            PrivateData = @{ PSData = @{ Prerelease = 'rc2' } }
            FunctionsToExport = @(
                'Show-ADTInstallationWelcome',
                'Show-ADTInstallationRestartPrompt',
                'Add-ADTFont',
                'Remove-ADTFont',
                'Remove-ADTDesktopShortcut',
                'Copy-ADTFile',
                'Copy-ADTFileToUserProfiles',
                'Remove-ADTFolder',
                'Set-ADTEnvironmentVariable',
                'Update-ADTGroupPolicy',
                'Uninstall-ADTApplication',
                'Start-ADTProcessAsUser',
                'Start-ADTMsiProcessAsUser',
                'Copy-ADTContentToCache'
            )
        }
        """);
        File.WriteAllText(Path.Combine(modDir, "PSAppDeployToolkit.psm1"), """
        function Show-ADTInstallationWelcome {
            [CmdletBinding()]
            param(
                [object]$CloseProcesses,
                [switch]$Silent,
                [switch]$AllowDefer,
                [switch]$AllowDeferCloseProcesses,
                [int]$DeferTimes,
                [switch]$ContinueOnProcessClosure,
                [switch]$AllowMinimize,
                [switch]$AllowMove,
                [switch]$PersistPrompt,
                [switch]$CheckDiskSpace,
                [string]$WindowLocation
            )
        }
        function Show-ADTInstallationRestartPrompt {
            [CmdletBinding()]
            param(
                [Alias('CountdownSeconds')][timespan]$InteractiveCountdown,
                [Alias('CountdownNoHideSeconds')][timespan]$InteractiveCountdownNoHide,
                [Alias('NoCountdown')][switch]$NoInteractiveCountdown,
                [Alias('SilentRestart')][switch]$AllowSilentRestart,
                [Alias('SilentCountdownSeconds')][timespan]$SilentCountdown,
                [switch]$AllowCancel,
                [switch]$NoForceCloseApps,
                [switch]$PersistPrompt,
                [string]$ShutdownReasonText
            )
        }
        function Add-ADTFont { [CmdletBinding()] param([Parameter(Mandatory)][string[]]$Path, [switch]$Recurse) }
        function Remove-ADTFont { [CmdletBinding()] param([Parameter(Mandatory)][string[]]$Name) }
        function Remove-ADTDesktopShortcut {
            [CmdletBinding()]
            param(
                [string[]]$Scope,
                [Parameter(Mandatory, ParameterSetName='Since')][switch]$SinceSessionStart,
                [Parameter(Mandatory, ParameterSetName='All')][switch]$RemoveAllShortcuts,
                [Parameter(Mandatory, ParameterSetName='Filter')][scriptblock]$FilterScript
            )
        }
        function Copy-ADTFile { [CmdletBinding()] param([Parameter(Mandatory)][string[]]$Path, [Parameter(Mandatory)][string]$Destination, [switch]$NoClobber) }
        function Copy-ADTFileToUserProfiles { [CmdletBinding()] param([Parameter(Mandatory)][string[]]$Path, [string]$Destination, [string]$BasePath, [switch]$NoClobber) }
        function Remove-ADTFolder { [CmdletBinding()] param([Parameter(Mandatory)][string[]]$Path, [switch]$OnlyIfEmpty) }
        function Set-ADTEnvironmentVariable {
            [CmdletBinding()]
            param(
                [Parameter(Mandatory)][string]$Variable,
                [Parameter(Mandatory)][string]$Value,
                [string]$Target,
                [Parameter(ParameterSetName='Append')][switch]$Append,
                [Parameter(ParameterSetName='Remove')][switch]$Remove,
                [switch]$Expandable
            )
        }
        function Update-ADTGroupPolicy { [CmdletBinding()] param([string[]]$Target, [switch]$Force, [switch]$NoWait) }
        function Uninstall-ADTApplication { [CmdletBinding()] param([string[]]$Name, [switch]$Force, [switch]$ForceUninstallString) }
        function Start-ADTProcessAsUser { [CmdletBinding()] param([Parameter(Mandatory)][string]$FilePath, [switch]$ContinueWhenNoUserLoggedOn) }
        function Start-ADTMsiProcessAsUser { [CmdletBinding()] param([string]$Action, [string]$FilePath, [switch]$ContinueWhenNoUserLoggedOn) }
        function Copy-ADTContentToCache { [CmdletBinding()] param([string]$LiteralPath, [string[]]$Content) }
        """);
        cleanup = () =>
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        };
        return PsadtCommandCatalog.ForToolkit(dir);
    }

    [Fact]
    public void FocusedTabsAndFluentOnlyUiWorkAcrossOverviewExperienceAndSettings()
    {
        UiPlatform.Current = new StubUiPlatform();
        var work = Path.Combine(Path.GetTempPath(), "pw-tabs-" + Guid.NewGuid().ToString("N"));
        try
        {
            var settings = new AppSettings { StorageFolder = work, PersistChanges = false };
            using var main = new MainWindowViewModel(new StubDialogs(), settings, new ToolkitLibrary(Path.Combine(work, "tk")));
            main.OpenSession(ProjectFactory.CreateEmpty(), null);
            main.GoToSection("overview");

            var overview = Assert.IsType<OverviewPageViewModel>(main.CurrentPage);
            Assert.Equal(OverviewTab.Summary, overview.SelectedTab);
            Assert.True(overview.IsSummaryTab);
            Assert.False(overview.IsDetailsTab);

            main.GoToSection("toolkit-settings");
            Assert.Equal(OverviewTab.Toolkit, overview.SelectedTab);
            Assert.True(overview.IsDetailsTab);
            Assert.True(overview.Application.IsToolkitSection);
            Assert.False(overview.Application.IsDetailsSection);

            main.GoToSection("extensions");
            Assert.Equal(OverviewTab.Extensions, overview.SelectedTab);
            Assert.True(overview.Application.IsExtensionsSection);

            overview.Application.OpenSettingsExtensionsCommand.Execute(null);
            Assert.Same(main.SettingsPage, main.CurrentPage);
            Assert.Equal(SettingsTab.Extensions, main.SettingsPage.SelectedTab);
            Assert.True(main.SettingsPage.IsExtensionsTab);

            main.SettingsPage.SelectBranding();
            Assert.True(main.SettingsPage.IsBrandingTab);
            main.SettingsPage.SelectDefaults();
            Assert.True(main.SettingsPage.IsDefaultsTab);
            main.SettingsPage.SelectToolkits();
            Assert.True(main.SettingsPage.IsToolkitsTab);

            main.GoToSection("experience");
            var exp = Assert.IsType<ExperiencePageViewModel>(main.CurrentPage);
            Assert.Equal(ExperienceTab.Welcome, exp.SelectedTab);
            Assert.True(exp.IsWelcomeTab);
            Assert.Contains("preview", exp.PreviewStyleSubtitle, StringComparison.OrdinalIgnoreCase);

            exp.SelectProgress();
            Assert.True(exp.IsProgressTab);
            exp.SelectBranding();
            Assert.True(exp.IsBrandingTab);
            exp.SelectMessages();
            Assert.True(exp.IsMessagesTab);

            // Classic-only prompt icon option is removed from the step catalog.
            var promptStep = StepCatalog.Find("prompt")!;
            Assert.DoesNotContain(promptStep.Fields, f => string.Equals(f.Name, "Icon", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(work))
            {
                Directory.Delete(work, recursive: true);
            }
        }
    }

    [Fact]
    public async Task PackagesDefaultToIntuneDiagnosticsLogFolderAcrossBuildSandboxImportAndValidation()
    {
        UiPlatform.Current = new StubUiPlatform();
        var work = Path.Combine(Path.GetTempPath(), "pw-intunelog-" + Guid.NewGuid().ToString("N"));
        var tk = TestPaths.CreateToolkit();
        try
        {
            var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Packaging team", "Contoso IT");
            Assert.Equal(string.Empty, project.Toolkit.LogPath);
            Assert.Equal(ToolkitOptions.DefaultLogPath, project.Toolkit.EffectiveLogPath);
            Assert.DoesNotContain("effectiveLogPath", ProjectSerializer.Serialize(project), StringComparison.OrdinalIgnoreCase);

            var build = await PackageBuilder.BuildAsync(project, new BuildOptions
            {
                ToolkitPath = tk,
                OutputPath = Path.Combine(work, "DefaultOut"),
            });
            Assert.Empty(build.Warnings);

            var configText = File.ReadAllText(Path.Combine(build.PackagePath, "Config", "config.psd1"));
            Assert.Empty(ScriptAnalyzer.SyntaxErrors(configText));
            var config = Psd1Reader.Read(configText);
            Assert.Equal(ToolkitOptions.DefaultLogPath, Psd1Reader.GetString(config, "Toolkit.LogPath"));
            Assert.Equal(@"$envProgramData\Logs\Software", Psd1Reader.GetString(config, "Toolkit.LogPathNoAdminRights"));
            Assert.Null(Psd1Reader.Get(config, "MSI.LogPath"));

            var readme = File.ReadAllText(Path.Combine(build.IntunePath, "README.txt"));
            Assert.Contains($"Log folder:        {ToolkitOptions.DefaultLogPath}", readme);

            var testConfig = File.ReadAllText(Path.Combine(build.SandboxPath, "test-config.json"));
            Assert.Contains(@"Microsoft\\IntuneManagementExtension\\Logs", testConfig);
            var runner = File.ReadAllText(Path.Combine(build.SandboxPath, "Run-Test.ps1"));
            Assert.Empty(ScriptAnalyzer.SyntaxErrors(runner));
            Assert.Contains(@"$env:ProgramData\Microsoft\IntuneManagementExtension\Logs", runner);

            // Re-importing a Packwright-built package recognises the Intune diagnostics folder as the default.
            var reimported = ScriptImporter.ImportFolder(build.PackagePath);
            Assert.True(reimported.Success);
            Assert.Equal(string.Empty, reimported.Project.Toolkit.LogPath);

            // A custom log folder overrides the Intune default and survives round-trip import.
            project.Toolkit.LogPath = @"C:\Logs\Custom";
            var customBuild = await PackageBuilder.BuildAsync(project, new BuildOptions
            {
                ToolkitPath = tk,
                OutputPath = Path.Combine(work, "CustomOut"),
            });
            var customConfig = Psd1Reader.Read(File.ReadAllText(Path.Combine(customBuild.PackagePath, "Config", "config.psd1")));
            Assert.Equal(@"C:\Logs\Custom", Psd1Reader.GetString(customConfig, "Toolkit.LogPath"));
            Assert.Equal(@"C:\Logs\Custom", ScriptImporter.ImportFolder(customBuild.PackagePath).Project.Toolkit.LogPath);

            // Validation warns when subfolders are enabled inside Intune's diagnostics folder, and not for custom folders.
            project.Toolkit.LogToSubfolder = true;
            Assert.DoesNotContain(
                ProjectValidator.Validate(project, checkFilesOnDisk: false, checkGeneratedScript: false),
                i => i.Message.Contains("Intune diagnostics", StringComparison.OrdinalIgnoreCase));

            project.Toolkit.LogPath = string.Empty;
            var subfolderWarning = Assert.Single(
                ProjectValidator.Validate(project, checkFilesOnDisk: false, checkGeneratedScript: false),
                i => i.Severity == IssueSeverity.Warning && i.Message.Contains("Intune diagnostics", StringComparison.OrdinalIgnoreCase));
            Assert.Same(project.Toolkit, subfolderWarning.Target);

            project.Toolkit.LogPath = @"C:\ProgramData\Microsoft\IntuneManagementExtension\Logs\";
            project.Toolkit.LogToSubfolder = false;
            project.Toolkit.LogToHierarchy = true;
            Assert.Contains(
                ProjectValidator.Validate(project, checkFilesOnDisk: false, checkGeneratedScript: false),
                i => i.Severity == IssueSeverity.Warning && i.Message.Contains("Intune diagnostics", StringComparison.OrdinalIgnoreCase));

            // View model summaries and issue navigation point cleanly to Logging & toolkit.
            var settings = new AppSettings { StorageFolder = work, PersistChanges = false };
            using var main = new MainWindowViewModel(new StubDialogs(), settings, new ToolkitLibrary(Path.Combine(work, "tk")));
            project.Toolkit.LogPath = string.Empty;
            project.Toolkit.LogToHierarchy = false;
            main.OpenSession(project, null);

            main.GoTo(subfolderWarning);
            var overview = Assert.IsType<OverviewPageViewModel>(main.CurrentPage);
            Assert.Equal(OverviewTab.Toolkit, overview.SelectedTab);
            Assert.False(overview.Application.HasCustomLogging);
            Assert.Equal("Intune diagnostics folder", overview.Application.LoggingSummary);

            project.Toolkit.LogPath = ToolkitOptions.DefaultLogPath;
            Assert.False(overview.Application.HasCustomLogging);
            project.Toolkit.LogPath = @"C:\Logs\Custom";
            Assert.True(overview.Application.HasCustomLogging);
            Assert.Contains("Custom folder", overview.Application.LoggingSummary);
        }
        finally
        {
            if (Directory.Exists(work))
            {
                Directory.Delete(work, recursive: true);
            }

            if (Directory.Exists(tk))
            {
                Directory.Delete(tk, recursive: true);
            }
        }
    }

    private sealed class StubUiPlatform : UiPlatform
    {
        public override IUiTimer CreateTimer(TimeSpan interval, Action tick) => new StubTimer();
        public override void Post(Action action) => action();
        public override void ApplyTheme(string theme) { }

        private sealed class StubTimer : IUiTimer
        {
            public void Start() { }
            public void Stop() { }
            public void Dispose() { }
        }
    }

    private sealed class StubDialogs : IDialogs
    {
        public Task<string?> OpenFileAsync(string title, params FileType[] types) => Task.FromResult<string?>(null);
        public Task<string?> SaveFileAsync(string title, string suggestedName, string extension, params FileType[] types) => Task.FromResult<string?>(null);
        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);
        public Task<int> AskAsync(string title, string message, params string[] buttons) => Task.FromResult(-1);
        public Task<bool> ConfirmInstallerUpdateAsync(InstallerUpdate update) => Task.FromResult(false);
        public Task<bool> ShowAsync(DialogViewModel dialog) => Task.FromResult(false);

        public Task CopyTextAsync(string text) => Task.CompletedTask;
    }
}
