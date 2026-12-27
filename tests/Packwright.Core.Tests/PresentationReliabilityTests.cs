using Packwright.App.Services;
using Packwright.App.ViewModels;
using Packwright.Core;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

[Collection("Presentation")]
public sealed class PresentationReliabilityTests
{
    private sealed class TestUiPlatform : UiPlatform
    {
        public override IUiTimer CreateTimer(TimeSpan interval, Action tick) => new NoOpTimer();
        public override void Post(Action action) => action();
        public override void ApplyTheme(string theme) { }

        private sealed class NoOpTimer : IUiTimer
        {
            public void Start() { }
            public void Stop() { }
        }
    }

    private sealed class RecordingDialogs : IDialogs
    {
        public string? NextOpenFile { get; set; }
        public string? NextSaveFile { get; set; }
        public List<(string Title, string DefaultName, string DefaultExt, FileType[] Types)> SaveCalls { get; } = [];
        public List<(string Title, string Message)> Alerts { get; } = [];

        public Task<string?> OpenFileAsync(string title, params FileType[] types) => Task.FromResult(NextOpenFile);

        public Task<string?> SaveFileAsync(string title, string defaultName, string defaultExtension, params FileType[] types)
        {
            SaveCalls.Add((title, defaultName, defaultExtension, types));
            return Task.FromResult(NextSaveFile);
        }

        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);

        public Task<int> AskAsync(string title, string message, params string[] buttons)
        {
            Alerts.Add((title, message));
            return Task.FromResult(0);
        }

        public Task<bool> ConfirmInstallerUpdateAsync(InstallerUpdate plan) => Task.FromResult(false);

        public Task<bool> ShowAsync(DialogViewModel dialog) => Task.FromResult(false);

        public Task CopyTextAsync(string text) => Task.CompletedTask;
    }

    private static (string Work, ToolkitLibrary Library, AppSettings Settings, RecordingDialogs Dialogs, MainWindowViewModel Vm) CreateHarness(bool withToolkit = true)
    {
        UiPlatform.Current = new TestUiPlatform();
        var work = Path.Combine(Path.GetTempPath(), "pw-ui-rel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        var library = new ToolkitLibrary(Path.Combine(work, "toolkits"));
        if (withToolkit)
        {
            var src = Path.Combine(work, "tk-src");
            ToolkitLibrary.CopyDirectory(TestPaths.ToolkitTemplate, src);
            File.WriteAllBytes(Path.Combine(src, "Invoke-AppDeployToolkit.exe"), [0x4D, 0x5A]);
            library.Import(src);
        }

        var settings = new AppSettings
        {
            StorageFolder = work,
            PersistChanges = false,
            Author = "Packaging team",
            Company = "Contoso IT",
        };
        var dialogs = new RecordingDialogs();
        var vm = new MainWindowViewModel(dialogs, settings, library);
        return (work, library, settings, dialogs, vm);
    }

    [Fact]
    public void RegistryImportAddsOrderedStepsToTheChosenPhaseAndOptionalCleanupToUninstall()
    {
        var (work, _, _, _, vm) = CreateHarness();
        try
        {
            var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
            vm.OpenSession(project, null);
            var flow = new FlowPageViewModel(vm, vm.Session!, DeploymentType.Install);
            flow.OpenPalette(flow.Phases[2]);
            flow.ImportRegistry([
                new(@"HKCU\Software\Contoso", "First", "String", "One"),
                new(@"HKLM\Software\Contoso", "Second", "DWord", "2"),
            ], allUsers: true, cleanup: true);
            Assert.Equal(["set-reg-allusers", "set-reg"], project.Install.Post.Select(s => s.Type));
            Assert.Equal(["remove-reg-allusers", "remove-reg"], project.Uninstall.Post.Select(s => s.Type));
            Assert.False(flow.Palette.IsOpen);
            Assert.Same(project.Install.Post.First(), flow.SelectedStep?.Step);
            Assert.DoesNotContain(ProjectValidator.Validate(project), i => i.Severity == IssueSeverity.Error);
        }
        finally
        {
            vm.Dispose();
            TryDelete(work);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    private static void CreateToolkitFolder(string dir, string version, string prerelease)
    {
        var mod = Directory.CreateDirectory(Path.Combine(dir, "PSAppDeployToolkit")).FullName;
        File.WriteAllBytes(Path.Combine(dir, "Invoke-AppDeployToolkit.exe"), [0x4D, 0x5A]);
        var preLine = prerelease.Length > 0 ? $"Prerelease = '{prerelease}'" : "# Prerelease = ''";
        File.WriteAllText(Path.Combine(mod, "PSAppDeployToolkit.psd1"), $$"""
            @{
                ModuleVersion = '{{version}}'
                PrivateData = @{
                    PSData = @{
                        {{preLine}}
                    }
                }
            }
            """);
    }

    [Fact]
    public void ColorTextParsesHash0xBareAndNamedColorsAndViewModelsToastInvalidInput()
    {
        Assert.True(ColorText.TryParse("#0078D4", out var a, out var r, out var g, out var b));
        Assert.Equal((0xFF, 0x00, 0x78, 0xD4), (a, r, g, b));

        Assert.True(ColorText.TryParse("#801E6B5A", out a, out r, out g, out b));
        Assert.Equal((0x80, 0x1E, 0x6B, 0x5A), (a, r, g, b));

        Assert.True(ColorText.TryParse("0x0078D4", out a, out r, out g, out b));
        Assert.Equal((0xFF, 0x00, 0x78, 0xD4), (a, r, g, b));

        Assert.True(ColorText.TryParse("0xFF0078D4", out a, out r, out g, out b));
        Assert.Equal((0xFF, 0x00, 0x78, 0xD4), (a, r, g, b));

        Assert.True(ColorText.TryParse("0X801E6B5A", out a, out r, out g, out b));
        Assert.Equal((0x80, 0x1E, 0x6B, 0x5A), (a, r, g, b));

        Assert.True(ColorText.TryParse("#abc", out a, out r, out g, out b));
        Assert.Equal((0xFF, 0xAA, 0xBB, 0xCC), (a, r, g, b));

        Assert.True(ColorText.TryParse("CornflowerBlue", out a, out r, out g, out b));
        Assert.Equal(0xFF, a);

        Assert.False(ColorText.TryParse("", out _, out _, out _, out _));
        Assert.False(ColorText.TryParse("0x", out _, out _, out _, out _));
        Assert.False(ColorText.TryParse("0x123", out _, out _, out _, out _));
        Assert.False(ColorText.TryParse("#GGGGGG", out _, out _, out _, out _));
        Assert.False(ColorText.TryParse("notacolour", out _, out _, out _, out _));

        var (work, _, _, _, vm) = CreateHarness();
        try
        {
            vm.OpenSession(ProjectFactory.CreateEmpty(), null);
            vm.GoToSection("experience");
            var exp = Assert.IsType<ExperiencePageViewModel>(vm.CurrentPage);

            exp.AccentColor = "0xFF1E6B5A";
            Assert.Equal("0xFF1E6B5A", vm.Session!.Project.Toolkit.FluentAccentColor);
            Assert.Equal("#1E6B5A", exp.AccentColor);

            vm.Toast = null;
            exp.AccentColor = "invalid-hex";
            Assert.Equal("0xFF1E6B5A", vm.Session.Project.Toolkit.FluentAccentColor);
            Assert.NotNull(vm.Toast);
            Assert.Contains("isn't a valid colour", vm.Toast, StringComparison.OrdinalIgnoreCase);

            vm.Toast = null;
            vm.SettingsPage.DefaultAccentColor = "0x0078D4";
            Assert.Equal("0xFF0078D4", vm.Settings.DefaultAccentColor);
            vm.SettingsPage.DefaultAccentColor = "badcolour";
            Assert.Equal("0xFF0078D4", vm.Settings.DefaultAccentColor);
            Assert.NotNull(vm.Toast);
        }
        finally
        {
            vm.Dispose();
            TryDelete(work);
        }
    }

    [Fact]
    public void AppSettingsDefaultsBalloonNotificationsToTrueAndRoundTripsFalse()
    {
        var work = Path.Combine(Path.GetTempPath(), "pw-balloon-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var fresh = new AppSettings { StorageFolder = work, PersistChanges = true };
            Assert.True(fresh.DefaultBalloonNotifications);

            var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
            fresh.ApplyToNewPackage(project);
            Assert.True(project.Toolkit.BalloonNotifications);

            UiPlatform.Current = new TestUiPlatform();
            using var main = new MainWindowViewModel(new RecordingDialogs(), fresh, new ToolkitLibrary(Path.Combine(work, "tk")));
            main.OpenSession(project, null);
            main.GoToSection("overview");
            var overview = Assert.IsType<OverviewPageViewModel>(main.CurrentPage);
            Assert.False(overview.Application.HasCustomUiTimings);
            Assert.Equal("Using toolkit defaults", overview.Application.UiTimingsSummary);

            // Setting false persists cleanly to JSON and applies false to new packages.
            fresh.DefaultBalloonNotifications = false;
            fresh.Save();
            var reloaded = AppSettings.Load(work);
            Assert.False(reloaded.DefaultBalloonNotifications);

            var project2 = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
            reloaded.ApplyToNewPackage(project2);
            Assert.False(project2.Toolkit.BalloonNotifications);

            // Legacy settings.json without defaultBalloonNotifications defaults to true.
            File.WriteAllText(Path.Combine(work, "settings.json"), """{ "author": "Team" }""");
            var legacy = AppSettings.Load(work);
            Assert.True(legacy.DefaultBalloonNotifications);
        }
        finally
        {
            TryDelete(work);
        }
    }

    [Fact]
    public void ExpandersStayOpenWhileEditingAcrossExperienceIntuneDetectionAndFlow()
    {
        var (work, _, _, _, vm) = CreateHarness();
        try
        {
            var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);

            // The installer gives a link, and the section with it starts open to show it.
            project.Intune.InformationUrl = string.Empty;
            vm.OpenSession(project, null);

            // 1. ExperiencePage: Uninstall/Repair auto-expands welcome details and stays expanded during edits.
            vm.GoToSection("experience");
            var exp = Assert.IsType<ExperiencePageViewModel>(vm.CurrentPage);
            Assert.False(exp.ExpandWelcomeDetails);

            exp.ExpandWelcomeDetails = true;
            exp.Welcome.IsAlways = true;
            exp.Welcome.IsNever = true; // Matches Quiet preset again
            Assert.True(exp.ExpandWelcomeDetails);

            exp.SelectedType = DeploymentType.Uninstall;
            Assert.True(exp.ExpandWelcomeDetails);
            exp.Welcome.IsAlways = true;
            exp.Welcome.DeferralsEnabled = true;
            Assert.True(exp.ExpandWelcomeDetails);

            exp.SelectedType = DeploymentType.Repair;
            Assert.True(exp.ExpandWelcomeDetails);
            exp.Welcome.IsWhenAppsToClose = true;
            Assert.True(exp.ExpandWelcomeDetails);

            // 2. IntunePage: clearing last field inside open Expanders never collapses them.
            vm.GoToSection("intune");
            var intune = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage).Intune;
            Assert.False(intune.IsCatalogueDetailsExpanded);
            Assert.False(intune.IsRuntimeOverridesExpanded);

            intune.IsCatalogueDetailsExpanded = true;
            intune.Intune.Categories = "Productivity";
            Assert.True(intune.HasCatalogueDetails);
            intune.Intune.Categories = string.Empty;
            Assert.False(intune.HasCatalogueDetails);
            Assert.True(intune.IsCatalogueDetailsExpanded);

            intune.IsRuntimeOverridesExpanded = true;
            intune.Intune.InstallCommandOverride = "setup.exe /S";
            Assert.True(intune.HasRuntimeOverrides);
            intune.Intune.InstallCommandOverride = string.Empty;
            Assert.False(intune.HasRuntimeOverrides);
            Assert.True(intune.IsRuntimeOverridesExpanded);

            // 3. DetectionPage: clearing last hardware minimum keeps Expander open.
            vm.GoToSection("detection");
            var detection = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage).Detection;
            Assert.False(detection.IsHardwareRequirementsExpanded);
            detection.IsHardwareRequirementsExpanded = true;
            detection.Requirements.MinimumMemoryMB = 4096;
            Assert.True(detection.HasHardwareRequirements);
            detection.Requirements.MinimumMemoryMB = null;
            Assert.False(detection.HasHardwareRequirements);
            Assert.True(detection.IsHardwareRequirementsExpanded);

            // 4. FlowPage StepViewModel: toggling off Retry or resetting Condition keeps Expanders open.
            vm.GoToSection("install");
            var flow = Assert.IsType<DeploymentHubViewModel>(vm.CurrentPage).Install;
            var step = Assert.IsType<StepViewModel>(flow.SelectedStep);
            Assert.False(step.IsConditionExpanded);
            Assert.False(step.IsFailureExpanded);

            step.IsConditionExpanded = true;
            step.SelectedCondition = step.ConditionOptions.First(c => c.Kind == ConditionKind.NetworkConnected);
            Assert.True(step.HasCondition);
            step.SelectedCondition = step.ConditionOptions.First(c => c.Kind == ConditionKind.Always);
            Assert.False(step.HasCondition);
            Assert.True(step.IsConditionExpanded);

            step.IsFailureExpanded = true;
            step.RetryEnabled = true;
            Assert.True(step.HasFailureCustomization);
            step.RetryEnabled = false;
            Assert.False(step.HasFailureCustomization);
            Assert.True(step.IsFailureExpanded);
        }
        finally
        {
            vm.Dispose();
            TryDelete(work);
        }
    }

    [Fact]
    public async Task FilesPageRecheckClearsMissingErrorsOnUnbuiltProjectAndHandlesAddLocateAndMainInstaller()
    {
        var (work, _, _, dialogs, vm) = CreateHarness();
        try
        {
            var msiPath = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msiPath);
            var project = ProjectFactory.CreateFromInstaller(msiPath);
            vm.OpenSession(project, null);

            // Delete source file on an unbuilt project -> validation reports missing file error.
            File.Delete(msiPath);
            vm.RefreshSession(force: true);
            Assert.True(vm.Session!.ErrorCount > 0);

            vm.GoToSection("files");
            var filesPage = Assert.IsType<InstallerHubViewModel>(vm.CurrentPage).Files;
            Assert.True(filesPage.HasMissing);

            // Restore the file and click Refresh (RecheckCommand): clears both local badge and session error.
            File.Copy(TestPaths.Msi, msiPath);
            filesPage.RecheckCommand.Execute(null);
            Assert.False(filesPage.HasMissing);
            Assert.Equal(0, vm.Session.ErrorCount);

            // AddPathsAsync assigns .cab to Files, .txt to SupportFiles, folders as directories, and deduplicates.
            var cab = Path.Combine(work, "payload.cab");
            var txt = Path.Combine(work, "readme.txt");
            var folder = Directory.CreateDirectory(Path.Combine(work, "ExtraData")).FullName;
            File.WriteAllBytes(cab, [1, 2, 3]);
            File.WriteAllText(txt, "hello");
            await filesPage.AddPathsAsync([cab, txt, folder, cab]);

            var cabVm = Assert.Single(filesPage.Files, f => f.Name == "payload.cab");
            var txtVm = Assert.Single(filesPage.Files, f => f.Name == "readme.txt");
            var dirVm = Assert.Single(filesPage.Files, f => f.Name == "ExtraData");
            Assert.Equal(PackageFolder.Files, cabVm.Folder);
            Assert.Equal(PackageFolder.SupportFiles, txtVm.Folder);
            Assert.True(dirVm.File.IsDirectory);

            // LocateCommand reconnects a moved file under the same name.
            var movedDir = Directory.CreateDirectory(Path.Combine(work, "Moved")).FullName;
            var movedTxt = Path.Combine(movedDir, "readme.txt");
            File.Move(txt, movedTxt);
            dialogs.NextOpenFile = movedTxt;
            await filesPage.LocateCommand.ExecuteAsync(txtVm);
            Assert.Equal(movedTxt, txtVm.SourcePath);
            Assert.True(txtVm.Exists);

            // UseAsMainInstaller populates an empty project with default steps and detection.
            vm.OpenSession(ProjectFactory.CreateEmpty(), null);
            vm.GoToSection("files");
            var emptyFiles = Assert.IsType<InstallerHubViewModel>(vm.CurrentPage).Files;
            await emptyFiles.AddPathsAsync([msiPath]);
            var addedMsi = Assert.Single(emptyFiles.Files);
            Assert.True(addedMsi.IsInstaller);
            emptyFiles.UseAsMainInstallerCommand.Execute(addedMsi);
            Assert.NotEmpty(vm.Session!.Project.Install.Main);
            Assert.NotEmpty(vm.Session.Project.Detection.Rules);
        }
        finally
        {
            vm.Dispose();
            TryDelete(work);
        }
    }

    [Fact]
    public async Task HomeViewModelRoutesDropsTracksBusyDepthAndRefreshesRecentAsynchronously()
    {
        var (work, _, settings, _, vm) = CreateHarness();
        try
        {
            // Nested EnterBusy scopes keep IsBusy true until outermost scope disposes.
            Assert.False(vm.Home.IsBusy);
            using (vm.Home.EnterBusy())
            {
                Assert.True(vm.Home.IsBusy);
                using (vm.Home.EnterBusy())
                {
                    Assert.True(vm.Home.IsBusy);
                }

                Assert.True(vm.Home.IsBusy);
            }

            Assert.False(vm.Home.IsBusy);

            // Recent projects refresh filters missing paths off the UI thread and fills Modified timestamps.
            var existingProj = Path.Combine(work, "Existing.pwproj");
            var missingProj = Path.Combine(work, "Missing.pwproj");
            File.WriteAllText(existingProj, "{}");
            settings.RecentProjects.Clear();
            settings.RecentProjects.Add(missingProj);
            settings.RecentProjects.Add(existingProj);

            vm.Home.RefreshRecent();
            await vm.Home.WaitForRecentRefreshAsync();
            var recent = Assert.Single(vm.Home.Recent);
            Assert.Equal(existingProj, recent.Path);
            Assert.NotEmpty(recent.Modified);

            // ToolkitSettingsCommand selects the Toolkits tab even when Branding was active.
            vm.SettingsPage.SelectBranding();
            Assert.Equal(SettingsTab.Branding, vm.SettingsPage.SelectedTab);
            vm.Home.ToolkitSettingsCommand.Execute(null);
            Assert.Same(vm.SettingsPage, vm.CurrentPage);
            Assert.Equal(SettingsTab.Toolkits, vm.SettingsPage.SelectedTab);

            // Dropping a .log file on Start shows a toast rather than opening a project.
            var logFile = Path.Combine(work, "deploy.log");
            File.WriteAllText(logFile, "log");
            vm.Toast = null;
            await vm.Home.OpenDroppedAsync(logFile);
            Assert.Null(vm.Session);
            Assert.Contains("log viewer", vm.Toast, StringComparison.OrdinalIgnoreCase);

            // Dropping a folder on the Remediation tile shows guidance; dropping an MSI opens remediation-only mode.
            var folder = Directory.CreateDirectory(Path.Combine(work, "FolderDrop")).FullName;
            vm.Toast = null;
            await vm.Home.OpenDroppedForRemediationAsync(folder);
            Assert.Null(vm.Session);
            Assert.Contains("installer file", vm.Toast, StringComparison.OrdinalIgnoreCase);

            var msiPath = Path.Combine(work, "RemApp.msi");
            File.Copy(TestPaths.Msi, msiPath);
            await vm.Home.OpenDroppedForRemediationAsync(msiPath);
            Assert.NotNull(vm.Session);
            Assert.True(vm.IsRemediationOnly);
            Assert.Equal("Exporting…", vm.BuildingLabel);
            Assert.False(vm.HasActiveBuild);
            Assert.Contains("export", vm.PrimaryCtaTooltip, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            vm.Dispose();
            TryDelete(work);
        }
    }

    [Fact]
    public async Task InstallerPageMarksSessionDirtyWhenAnalysisChangesWithoutTouchingSteps()
    {
        var (work, _, _, _, vm) = CreateHarness();
        try
        {
            var exePath = Path.Combine(work, "CustomSetup.exe");
            File.Copy(TestPaths.NsisExe, exePath);
            var project = ProjectFactory.CreateFromInstaller(exePath);
            // Count the winget catalogue and packed-options scan as checked. Otherwise the installer page starts
            // background lookups that update the analysis between the saves below.
            project.Files[0].Analysis!.Winget = new WingetFinding { CheckedUtc = DateTime.UtcNow };
            project.Files[0].Analysis!.Options = new OptionFinding { CheckedUtc = DateTime.UtcNow };
            var projFile = Path.Combine(work, "CustomSetup.pwproj");
            vm.OpenSession(project, null);
            vm.Session!.Save(projFile);
            Assert.False(vm.Session.IsDirty);

            vm.GoToSection("installer");
            var installer = Assert.IsType<InstallerHubViewModel>(vm.CurrentPage).Installer;

            // Remove the install step and edit InstallArguments -> only non-observable Analysis changes, yet Session marks dirty.
            project.Install.Main.Clear();
            vm.Session.Save(projFile);
            Assert.False(vm.Session.IsDirty);

            installer.InstallArguments = "/S /CUSTOM";
            Assert.True(vm.Session.Refresh());
            Assert.True(vm.Session.IsDirty);

            // ReadInstallerAgainCommand runs through RunCheckAsync and marks session dirty when analysis updates.
            project.Files[0].Analysis!.Notes.Clear();
            vm.Session.Save(projFile);
            Assert.False(vm.Session.IsDirty);

            await installer.ReadInstallerAgainCommand.ExecuteAsync(null);
            // Force a fresh analysis with differing candidate note via UseCandidate on existing args:
            var candidate = new SwitchCandidate { Install = "/S", Source = SwitchSource.Winget, Confidence = Confidence.High, Reason = "Verified by winget" };
            project.Files[0].Analysis!.SwitchCandidates.Insert(0, candidate);
            vm.Session.Save(projFile);
            Assert.False(vm.Session.IsDirty);

            installer.OnShown();
            var candidateVm = installer.Candidates.First(c => c.Candidate.Source == SwitchSource.Winget);
            installer.UseCandidateCommand.Execute(candidateVm);
            Assert.True(vm.Session.IsDirty);
        }
        finally
        {
            vm.Dispose();
            TryDelete(work);
        }
    }

    [Fact]
    public async Task ProjectSessionErrorCountRemainsThreadSafeDuringConcurrentRefreshAndDispose()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var session = new ProjectSession(project, null);
        using var cts = new CancellationTokenSource();
        var reader = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                _ = session.ErrorCount;
                _ = session.WarningCount;
            }
        });

        for (var i = 0; i < 40; i++)
        {
            project.App.Name = i % 2 == 0 ? string.Empty : "Agent";
            session.Refresh(force: true);
        }

        session.Dispose();
        cts.Cancel();
        await reader;
        Assert.False(session.Refresh(force: true));
    }

    [Fact]
    public void StepPaletteFilters42StepsOn41ToolkitAndRefreshesWhenDefaultToolkitChanges()
    {
        var work = Path.Combine(Path.GetTempPath(), "pw-palette42-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            UiPlatform.Current = new TestUiPlatform();
            var library = new ToolkitLibrary(Path.Combine(work, "toolkits"));
            CreateToolkitFolder(Path.Combine(work, "src-418"), "4.1.8", string.Empty);
            CreateToolkitFolder(Path.Combine(work, "src-420rc2"), "4.2.0", "rc2");
            library.Import(Path.Combine(work, "src-418"));
            library.Import(Path.Combine(work, "src-420rc2"));

            var settings = new AppSettings { StorageFolder = work, PersistChanges = false };
            using var vm = new MainWindowViewModel(new RecordingDialogs(), settings, library);
            Assert.Equal("4.1.8", vm.SettingsPage.DefaultToolkit?.Version);

            vm.OpenSession(ProjectFactory.CreateEmpty(), null);
            vm.GoToSection("install");
            var flow = Assert.IsType<DeploymentHubViewModel>(vm.CurrentPage).Install;

            var steps42 = StepCatalog.All.Where(d => string.Equals(d.MinToolkitVersion, "4.2", StringComparison.Ordinal)).Select(d => d.Id).ToList();
            Assert.NotEmpty(steps42);

            var ids41 = flow.Palette.Groups.SelectMany(g => g.Items).Select(i => i.Definition.Id).ToList();
            foreach (var id in steps42)
            {
                Assert.DoesNotContain(id, ids41);
            }

            // Switch default toolkit to 4.2.0-rc2 -> palette updates to offer 4.2+ steps.
            var rcRow = vm.SettingsPage.Toolkits.Single(t => t.Toolkit.Version == "4.2.0-rc2");
            rcRow.MakeDefaultCommand.Execute(null);
            var ids42 = flow.Palette.Groups.SelectMany(g => g.Items).Select(i => i.Definition.Id).ToList();
            foreach (var id in steps42)
            {
                Assert.Contains(id, ids42);
            }

            // Switching back to 4.1.8 hides 4.2+ steps again.
            var stableRow = vm.SettingsPage.Toolkits.Single(t => t.Toolkit.Version == "4.1.8");
            stableRow.MakeDefaultCommand.Execute(null);
            var idsBackTo41 = flow.Palette.Groups.SelectMany(g => g.Items).Select(i => i.Definition.Id).ToList();
            foreach (var id in steps42)
            {
                Assert.DoesNotContain(id, idsBackTo41);
            }
        }
        finally
        {
            TryDelete(work);
        }
    }

    [Fact]
    public void OverviewSurfacesToolkitAndMissingIconWarningsWhileExcludingInlinePublisherAndVersion()
    {
        var (work, _, _, _, vm) = CreateHarness();
        try
        {
            var msiPath = Path.Combine(work, "Contoso.msi");
            File.Copy(TestPaths.Msi, msiPath);
            var project = ProjectFactory.CreateFromInstaller(msiPath);
            project.App.Vendor = string.Empty;
            project.App.Version = string.Empty;
            project.App.IconPath = Path.Combine(work, "missing-icon.png");
            project.Toolkit.LogPath = string.Empty;
            project.Toolkit.LogToSubfolder = true;

            vm.OpenSession(project, null);
            vm.GoToSection("overview");
            var overview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);

            Assert.Contains(vm.Session!.Issues, i => i.Severity == IssueSeverity.Warning && i.Message.Contains("publisher", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(vm.Session.Issues, i => i.Severity == IssueSeverity.Warning && i.Message.Contains("application version", StringComparison.OrdinalIgnoreCase));

            // Overview AttentionIssues hides inline Publisher/Version warnings but surfaces missing icon and Intune subfolder log warnings.
            Assert.DoesNotContain(overview.AttentionIssues, i => i.Message.Contains("publisher", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(overview.AttentionIssues, i => i.Message.Contains("application version", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(overview.AttentionIssues, i => i.Message.Contains("missing-icon.png", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(overview.AttentionIssues, i => i.Message.Contains("Intune diagnostics", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("warnings", overview.Next.Key);
        }
        finally
        {
            vm.Dispose();
            TryDelete(work);
        }
    }

    [Fact]
    public async Task NavigationTargetsExactSubTabsIntuneIsolatesSectionIssuesScriptExportsTxtAndSettingsRechecksLogos()
    {
        var (work, _, _, dialogs, vm) = CreateHarness();
        try
        {
            var msiPath = Path.Combine(work, "Contoso.msi");
            File.Copy(TestPaths.Msi, msiPath);
            var project = ProjectFactory.CreateFromInstaller(msiPath);
            project.Experience.UninstallProgress.Enabled = true;
            project.Intune.InformationUrl = "not-a-url";
            vm.OpenSession(project, null);

            // 1. Extension issue with Target == "Extensions" routes to Overview -> Extensions.
            vm.GoTo(new ValidationIssue(IssueSeverity.Error, IssueArea.Application, "PSADT extension 'Broken' can't be found.", Target: "Extensions"));
            var overview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);
            Assert.Equal(OverviewTab.Extensions, overview.SelectedTab);

            // 2. IssueArea.Toolkit and Build.OpenToolkitSettingsCommand both select Settings -> Toolkits.
            vm.SettingsPage.SelectBranding();
            vm.GoTo(new ValidationIssue(IssueSeverity.Error, IssueArea.Toolkit, "Toolkit missing."));
            Assert.Same(vm.SettingsPage, vm.CurrentPage);
            Assert.Equal(SettingsTab.Toolkits, vm.SettingsPage.SelectedTab);

            vm.SettingsPage.SelectDefaults();
            vm.GoToSection("build");
            var build = Assert.IsType<BuildPageViewModel>(vm.CurrentPage);
            build.OpenToolkitSettingsCommand.Execute(null);
            Assert.Same(vm.SettingsPage, vm.CurrentPage);
            Assert.Equal(SettingsTab.Toolkits, vm.SettingsPage.SelectedTab);

            // 3. Experience issues route to exact sub-tab and deployment type.
            vm.GoTo(new ValidationIssue(IssueSeverity.Warning, IssueArea.Experience, "Dark mode logo dark.png can't be found."));
            var exp = Assert.IsType<ExperiencePageViewModel>(vm.CurrentPage);
            Assert.Equal(ExperienceTab.Branding, exp.SelectedTab);

            vm.GoTo(new ValidationIssue(IssueSeverity.Error, IssueArea.Experience, "Restart prompt uses options that require PSAppDeployToolkit 4.2 or later."));
            Assert.Equal(ExperienceTab.Progress, exp.SelectedTab);
            Assert.Equal(DeploymentType.Install, exp.SelectedType);

            vm.GoTo(new ValidationIssue(IssueSeverity.Warning, IssueArea.Experience, "Uninstall welcome dialog allows deferral without a limit."));
            Assert.Equal(ExperienceTab.Welcome, exp.SelectedTab);
            Assert.Equal(DeploymentType.Uninstall, exp.SelectedType);
            Assert.True(exp.ExpandWelcomeDetails);

            // 4. RefreshPagesAfterBulkChange preserves ExperiencePage SelectedTab and SelectedType.
            exp.SelectBranding();
            exp.SelectedType = DeploymentType.Repair;
            vm.RefreshPagesAfterBulkChange();
            var expAfter = Assert.IsType<ExperiencePageViewModel>(vm.CurrentPage);
            Assert.Equal(ExperienceTab.Branding, expAfter.SelectedTab);
            Assert.Equal(DeploymentType.Repair, expAfter.SelectedType);

            // 5. FlowPage "Change" button on Uninstall Progress window opens Experience -> Progress (Uninstall).
            vm.GoToSection("uninstall");
            var uninstallFlow = Assert.IsType<DeploymentHubViewModel>(vm.CurrentPage).Uninstall;
            var progressAction = Assert.Single(uninstallFlow.Phases[0].ToolkitBefore, a => a.Title == "Progress window");
            uninstallFlow.EditToolkitActionCommand.Execute(progressAction);
            var expFromFlow = Assert.IsType<ExperiencePageViewModel>(vm.CurrentPage);
            Assert.Equal(ExperienceTab.Progress, expFromFlow.SelectedTab);
            Assert.Equal(DeploymentType.Uninstall, expFromFlow.SelectedType);

            // 6. IntunePage splits Company Portal issues from Remediation issues and GoTo expands Catalogue details.
            vm.RefreshSession(force: true);
            vm.GoToSection("intune");
            var intuneHub = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage);
            Assert.Contains(intuneHub.Intune.CompanyPortalIssues, i => i.Message.Contains("Information URL", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(intuneHub.Intune.RemediationIssues, i => i.Message.Contains("Information URL", StringComparison.OrdinalIgnoreCase));

            intuneHub.Intune.IsCatalogueDetailsExpanded = false;
            var urlIssue = vm.Session!.Issues.First(i => i.Area == IssueArea.Intune && i.Message.Contains("Information URL", StringComparison.OrdinalIgnoreCase));
            vm.GoTo(urlIssue);
            Assert.Equal(IntuneHubTab.CompanyPortal, intuneHub.SelectedTab);
            Assert.True(intuneHub.Intune.IsCatalogueDetailsExpanded);

            // 7. ScriptPageViewModel.Export uses Text files (*.txt) filter for Toolkit-settings.txt.
            vm.GoToSection("script");
            var scriptPage = Assert.IsType<DeploymentHubViewModel>(vm.CurrentPage).Script;
            scriptPage.SelectedFile = scriptPage.Files.First(f => f.Kind == GeneratedFileKind.Settings);
            dialogs.NextSaveFile = Path.Combine(work, "Toolkit-settings.txt");
            await scriptPage.ExportCommand.ExecuteAsync(null);
            var saveCall = Assert.Single(dialogs.SaveCalls);
            Assert.Equal("txt", saveCall.DefaultExt);
            Assert.Contains("*.txt", saveCall.Types[0].Patterns);
            Assert.True(File.Exists(dialogs.NextSaveFile));

            // 8. SettingsPageViewModel.OnShown re-checks default logo file existence after external deletion.
            var logoPath = Path.Combine(work, "logo.png");
            File.WriteAllBytes(logoPath, [0x89, 0x50, 0x4E, 0x47]);
            vm.SettingsPage.DefaultLogoPath = logoPath;
            Assert.False(vm.SettingsPage.HasDefaultLogoProblem);
            File.Delete(logoPath);
            var logoProblemChanged = false;
            vm.SettingsPage.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SettingsPageViewModel.HasDefaultLogoProblem))
                {
                    logoProblemChanged = true;
                }
            };
            vm.SettingsPage.OnShown();
            Assert.True(logoProblemChanged);
            Assert.True(vm.SettingsPage.HasDefaultLogoProblem);
        }
        finally
        {
            vm.Dispose();
            TryDelete(work);
        }
    }

    [Fact]
    public async Task TitleBarAndSidebarShowAppNameWithoutPrependingThePublisher()
    {
        var (work, _, _, dialogs, vm) = CreateHarness();
        try
        {
            var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
            project.App.Vendor = "Citrix Systems";
            project.App.Name = "Citrix Workspace";
            project.App.Version = "26.10.0";
            vm.OpenSession(project, null);

            Assert.Equal("Citrix Workspace", vm.ProjectPrimaryLabel);
            Assert.Equal("v26.10.0 · Not saved yet", vm.ProjectSecondaryLabel);
            Assert.Equal("Citrix Workspace 26.10.0", vm.Session!.DisplayName);
            Assert.Equal("Citrix Workspace 26.10.0 • – Packwright", vm.WindowTitle);
            Assert.Equal("Citrix Workspace 26.10.0", vm.Home.OpenProjectName);

            dialogs.NextSaveFile = null;
            await vm.SaveAsAsync();
            var saveCall = Assert.Single(dialogs.SaveCalls);
            Assert.Equal("Citrix Workspace 26.10.0.pwproj", saveCall.DefaultName);

            // Falling back to the publisher happens only when the app name itself is blank.
            project.App.Name = string.Empty;
            vm.RefreshSession(force: true);
            Assert.Equal("Citrix Systems", vm.ProjectPrimaryLabel);
            Assert.Equal("Citrix Systems 26.10.0", vm.Session.DisplayName);

            // With neither name nor publisher set, avoid showing a bare version number as the title.
            project.App.Vendor = string.Empty;
            vm.RefreshSession(force: true);
            Assert.Equal(string.Empty, project.App.NameWithVersion);
            Assert.Equal("New package", vm.Session.DisplayName);
            Assert.Equal("New package", vm.ProjectPrimaryLabel);
        }
        finally
        {
            vm.Dispose();
            TryDelete(work);
        }
    }
}
