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
            sp.SelectedDefaultDialogStyle = sp.DefaultDialogStyles[0];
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
        public Task CopyTextAsync(string text) => Task.CompletedTask;
    }
}
