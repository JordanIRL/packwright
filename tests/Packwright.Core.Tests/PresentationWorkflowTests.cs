using System.Collections.Concurrent;
using Packwright.App.Services;
using Packwright.App.ViewModels;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;

namespace Packwright.Core.Tests;

[CollectionDefinition("Presentation", DisableParallelization = true)]
public sealed class PresentationCollection;

[Collection("Presentation")]
public sealed class PresentationWorkflowTests
{
    private sealed class TestUiPlatform : UiPlatform
    {
        public override IUiTimer CreateTimer(TimeSpan interval, Action tick) => new NoOpTimer();

        public override void Post(Action action) => action();

        public override void ApplyTheme(string theme)
        {
        }

        private sealed class NoOpTimer : IUiTimer
        {
            public void Start()
            {
            }

            public void Stop()
            {
            }
        }
    }

    private sealed class QueuedSyncContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();

        public override void Post(SendOrPostCallback d, object? state) => _queue.Enqueue((d, state));

        public void RunPending()
        {
            while (_queue.TryDequeue(out var item))
            {
                item.Callback(item.State);
            }
        }

        public void Wait(Task task)
        {
            var until = DateTime.UtcNow.AddSeconds(30);
            while (!task.IsCompleted && DateTime.UtcNow < until)
            {
                RunPending();
                Thread.Sleep(5);
            }

            RunPending();
            task.GetAwaiter().GetResult();
        }
    }

    private sealed class TestDialogs : IDialogs
    {
        public string? SavePath { get; set; }
        public string? InstallerPath { get; set; }
        public Func<InstallerUpdate, bool>? Review { get; set; }
        public int AskResult { get; set; }

        public Task<string?> OpenFileAsync(string title, params FileType[] types) => Task.FromResult(InstallerPath);

        public Task<string?> SaveFileAsync(string title, string suggestedName, string extension, params FileType[] types) => Task.FromResult(SavePath);

        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);

        public Task<int> AskAsync(string title, string message, params string[] buttons) => Task.FromResult(AskResult);

        public Task<bool> ConfirmInstallerUpdateAsync(InstallerUpdate update) => Task.FromResult(Review?.Invoke(update) ?? false);

        public Task CopyTextAsync(string text) => Task.CompletedTask;
    }

    private static (string Work, ToolkitLibrary Library, AppSettings Settings, TestDialogs Dialogs, MainWindowViewModel Vm) CreateHarness(bool withToolkit = true)
    {
        UiPlatform.Current = new TestUiPlatform();
        var work = TestPaths.NewTempDirectory();
        var toolkitRoot = Path.Combine(work, "toolkits");
        var library = new ToolkitLibrary(toolkitRoot);
        if (withToolkit)
        {
            var toolkitSource = Path.Combine(work, "toolkit-src");
            ToolkitLibrary.CopyDirectory(TestPaths.ToolkitTemplate, toolkitSource);
            File.WriteAllBytes(Path.Combine(toolkitSource, "Invoke-AppDeployToolkit.exe"), [0x4D, 0x5A]);
            library.Import(toolkitSource);
        }

        var settings = new AppSettings
        {
            PersistChanges = false,
            ShowAdvanced = false,
            Author = "Packaging team",
            Company = "Contoso IT",
        };
        var dialogs = new TestDialogs();
        var vm = new MainWindowViewModel(dialogs, settings, library);
        return (work, library, settings, dialogs, vm);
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

    [Fact]
    public void SimpleAndAdvancedNavigationExposeExpectedPagesAndSyncAccountAndExperiencePresets()
    {
        var (work, _, _, _, vm) = CreateHarness();
        try
        {
            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);
            vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);
            vm.Navigate<OverviewPageViewModel>();

            var overview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);
            Assert.Equal(4, vm.PackageItems.Count());
            Assert.Equal("build", overview.Next.Key);
            Assert.Null(overview.Build.OutputPath);

            vm.Ui.ShowAdvanced = true;
            Assert.Equal(10, vm.PackageItems.Count());
            Assert.Equal(2, vm.OutputItems.Count());
            vm.Ui.ShowAdvanced = false;

            overview.Intune.SelectedInstallExperience = overview.Intune.InstallExperiences.Single(x => x.Value == "user");
            Assert.Equal("user", overview.Session.Project.Intune.InstallExperience);
            Assert.False(overview.App.RequireAdmin);

            overview.OpenCommand.Execute("intune");
            var intune = Assert.IsType<IntunePageViewModel>(vm.CurrentPage);
            Assert.Equal("user", intune.SelectedInstallExperience.Value);
            intune.SelectedInstallExperience = intune.InstallExperiences.Single(x => x.Value == "system");
            Assert.True(overview.App.RequireAdmin);

            vm.Navigate<OverviewPageViewModel>();
            overview.OpenCommand.Execute("experience");
            var experience = Assert.IsType<ExperiencePageViewModel>(vm.CurrentPage);
            Assert.Equal(ExperiencePresets.Default, experience.SelectedPreset?.Preset);
            Assert.True(experience.Welcome.IsNever);

            experience.SelectedPreset = experience.Presets.Single(p => p.Preset == ExperiencePreset.AllowDefer);
            experience.Welcome.DeferralsEnabled = false;
            Assert.False(experience.Welcome.CanDefer);
            experience.Welcome.DeferralsEnabled = true;
            Assert.Equal(ExperiencePreset.AllowDefer, experience.SelectedPreset?.Preset);
            experience.Welcome.IsNever = true;
            Assert.Equal(ExperiencePresets.Default, experience.SelectedPreset?.Preset);
        }
        finally
        {
            TryDelete(work);
        }
    }

    [Fact]
    public async Task FirstBuildSaveCancelRebuildVerificationAndRemediationLifecycleWorkEndToEnd()
    {
        var (work, _, _, dialogs, vm) = CreateHarness();
        try
        {
            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);
            vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);
            vm.Navigate<OverviewPageViewModel>();
            var overview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);

            // Cancelling Save leaves Overview open without building.
            await overview.ContinueCommand.ExecuteAsync(null);
            Assert.Same(overview, vm.CurrentPage);
            Assert.Null(overview.Session.FilePath);
            Assert.Null(overview.Build.Result);

            // Retyping a version keeps MSI detection linked.
            overview.App.Version = "";
            overview.App.Version = "2.4.1";
            Assert.Equal("2.4.1", overview.Session.Project.Detection.Rules[0].ProductVersion);

            // Save and build writes the .intunewin, remediation scripts and saved status.
            dialogs.SavePath = Path.Combine(work, "Projects", "Agent.pwproj");
            await overview.ContinueCommand.ExecuteAsync(null);
            var built = overview.Build.Result;
            Assert.NotNull(built);
            Assert.True(File.Exists(built.IntuneWinFile), overview.Build.BuildError ?? "No .intunewin generated.");
            Assert.True(overview.Build.HasRemediationFiles);
            Assert.True(overview.Session.IsSavedAndClean);
            Assert.Equal(built.BuildId, ProjectSerializer.Load(dialogs.SavePath).Status.LastBuildId);
            Assert.Equal(Path.Combine(work, "Projects", "Output", "Agent"), overview.Build.OutputPath);
            Assert.Same(overview, vm.CurrentPage);
            Assert.True(overview.ShowArchive);
            Assert.True(overview.Build.CanPublish);

            await overview.ContinueCommand.ExecuteAsync(null);
            Assert.Same(overview.Build, vm.CurrentPage);
            Assert.True(overview.Build.HasSandboxFiles);

            // Reopening the current file loads the saved project and restores the archive.
            vm.Navigate<OverviewPageViewModel>();
            var originalOutput = overview.Build.OutputPath!;
            var archive = built.IntuneWinFile;
            var originalPath = dialogs.SavePath;
            overview.Session.Project.Notes = "Keep this change when opening the same project.";
            await vm.OpenProjectAsync(originalPath);
            overview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);
            Assert.Equal("Keep this change when opening the same project.", overview.Session.Project.Notes);
            Assert.True(overview.Session.IsSavedAndClean);
            Assert.True(await vm.VerifySourcesAsync(overview.Session));
            Assert.True(overview.ShowArchive);
            Assert.Equal(Path.GetFileName(archive), overview.Build.IntuneWinName);

            // Edits hide the previous build, and stopping a rebuild preserves the old archive.
            var previousBuild = overview.Session.Project.Status.LastBuildId;
            overview.App.Description = "Updated description";
            vm.RefreshSession(force: true);
            Assert.Equal("Save and build", overview.Next.Label);
            Assert.False(overview.ShowArchive);
            var rebuilding = overview.ContinueCommand.ExecuteAsync(null);
            Assert.True(overview.Build.IsBuilding);
            Assert.Equal("progress", overview.Next.Key);
            Assert.False(overview.Build.Installer.UpdateInstallerCommand.CanExecute(null));
            overview.Build.CancelBuildCommand.Execute(null);
            await rebuilding;
            Assert.Equal(previousBuild, overview.Session.Project.Status.LastBuildId);
            Assert.True(File.Exists(archive));

            // Completing rebuild saves edits and updates the build ID.
            await overview.ContinueCommand.ExecuteAsync(null);
            Assert.True(overview.ShowArchive);
            Assert.NotEqual(previousBuild, overview.Session.Project.Status.LastBuildId);
            Assert.Equal("Updated description", ProjectSerializer.Load(originalPath).App.Description);
            archive = overview.Build.Result!.IntuneWinFile;

            // Missing archive and missing Sandbox files are surfaced on both pages.
            File.Move(archive, archive + ".old");
            vm.Navigate<BuildPageViewModel>();
            Assert.False(overview.Build.CanPublish);
            Assert.True(overview.Build.ShowPublishCard);
            Assert.True(overview.Build.MissingPublishFiles);
            vm.Navigate<OverviewPageViewModel>();
            await vm.VerifySourcesAsync(overview.Session);
            Assert.False(overview.ShowArchive);
            Assert.Equal("build", overview.Next.Key);
            Assert.True(overview.Next.Attention);
            File.Move(archive + ".old", archive);

            var launcher = Path.Combine(originalOutput, "Sandbox", SandboxConfig.FileName(TestScenario.Lifecycle));
            File.Move(launcher, launcher + ".old");
            vm.Navigate<BuildPageViewModel>();
            await vm.VerifySourcesAsync(overview.Session);
            Assert.False(overview.Build.CanUseSandbox);
            Assert.True(overview.Build.ShowTestCard);
            Assert.True(overview.Build.MissingSandboxFiles);
            File.Move(launcher + ".old", launcher);

            // Save as gets a separate default output folder and won't overwrite foreign files.
            vm.Navigate<OverviewPageViewModel>();
            await vm.VerifySourcesAsync(overview.Session);
            dialogs.SavePath = Path.Combine(work, "Projects", "Agent copy.pwproj");
            await vm.SaveAsAsync();
            Assert.NotEqual(originalOutput, overview.Build.OutputPath);

            var occupied = Directory.CreateDirectory(Path.Combine(overview.Build.OutputPath!, "Package")).FullName;
            var keep = Path.Combine(occupied, "keep.txt");
            File.WriteAllText(keep, "Keep");
            var originalId = overview.Session.Project.Status.LastBuildId;
            await overview.Build.BuildCommand.ExecuteAsync(null);
            Assert.True(File.Exists(keep));
            Assert.Equal(originalId, overview.Session.Project.Status.LastBuildId);

            // Missing app name, missing publisher, and technical warnings lead to the right action.
            overview.App.Name = "";
            vm.RefreshSession(force: true);
            Assert.True(overview.NeedsName);
            Assert.True(overview.Next.Attention);

            dialogs.SavePath = null;
            vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);
            vm.Session!.Project.App.Vendor = "";
            vm.Navigate<OverviewPageViewModel>();
            overview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);
            Assert.Equal("build", overview.Next.Key);
            Assert.True(overview.NeedsPublisher);

            vm.Session.Project.Install.Main[0].Set("FilePath", "missing.msi");
            vm.RefreshSession(force: true);
            Assert.Equal("warnings", overview.Next.Key);
            await overview.ContinueCommand.ExecuteAsync(null);
            var buildWithWarnings = Assert.IsType<BuildPageViewModel>(vm.CurrentPage);
            Assert.Null(buildWithWarnings.Result);
            Assert.True(buildWithWarnings.HasWarnings);
        }
        finally
        {
            TryDelete(work);
        }
    }

    [Fact]
    public void SkipChecksIgnoresLateOfflineScanAndUnverifiedExeOffersSwitchReview()
    {
        var previousSync = SynchronizationContext.Current;
        var sync = new QueuedSyncContext();
        SynchronizationContext.SetSynchronizationContext(sync);
        var (work, _, _, _, vm) = CreateHarness();
        try
        {
            var exe = Path.Combine(work, "FabrikamNotes-5.2.0-setup.exe");
            File.Copy(TestPaths.NsisExe, exe);
            vm.OpenSession(ProjectFactory.CreateFromInstaller(exe), null);
            vm.Navigate<OverviewPageViewModel>();
            var overview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);
            var installer = overview.Build.Installer;

            var scan = installer.ScanOptionsCommand.ExecuteAsync(null);
            Assert.Equal("checking", overview.Next.Key);
            Assert.False(overview.Build.BuildCommand.CanExecute(null));
            sync.Wait(overview.ContinueCommand.ExecuteAsync(null));
            sync.Wait(scan);
            Assert.False(installer.IsCheckingInstaller);
            Assert.Null(installer.Analysis!.Options);
            Assert.True(overview.Build.BuildCommand.CanExecute(null));

            var unknownExe = Path.Combine(work, "ContosoSyncSetup.exe");
            File.WriteAllBytes(unknownExe, new byte[48 * 1024]);
            vm.OpenSession(ProjectFactory.CreateFromInstaller(unknownExe), null);
            vm.Navigate<OverviewPageViewModel>();
            overview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);
            Assert.True(overview.ReviewSwitches);
            Assert.True(overview.Next.Attention);

            vm.Navigate<InstallerPageViewModel>();
            var installerPage = Assert.IsType<InstallerPageViewModel>(vm.CurrentPage);
            Assert.False(installerPage.ShowsHowFound);
            Assert.True(installerPage.CanFoldHowFound);
            installerPage.ToggleHowFoundCommand.Execute(null);
            Assert.True(installerPage.ShowsHowFound);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previousSync);
            TryDelete(work);
        }
    }

    [Fact]
    public async Task InstallerUpdateGuardsAgainstCancelProjectSwitchAndStaleEditsAndRebuildsNewMsi()
    {
        var (work, _, _, dialogs, vm) = CreateHarness();
        try
        {
            var projectDir = Path.Combine(work, "Contoso Agent");
            Directory.CreateDirectory(projectDir);
            var msi = Path.Combine(projectDir, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);

            var old = InstallerAnalyzer.Analyze(msi);
            old.FileName = "ContosoAgent-2.3.0-x64.msi";
            old.ProductName = "Contoso Agent 2.3.0 (x64)";
            old.ProductVersion = "2.3.0";
            old.ProductCode = "{C70F1731-61FE-41E2-8A78-B237E4A4CD52}";
            var prior = ProjectFactory.CreateEmpty();
            ProjectFactory.AddInstaller(prior, Path.Combine(projectDir, old.FileName), old, populateMetadata: true);
            var priorPath = Path.Combine(projectDir, "Previous.pwproj");
            ProjectSerializer.Save(prior, priorPath);

            vm.OpenSession(prior, priorPath, [prior.Install.Main[0].Id]);
            vm.Navigate<OverviewPageViewModel>();
            var overview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);
            var command = overview.Build.Installer.UpdateInstallerCommand;
            Assert.True(command.CanExecute(null));

            dialogs.InstallerPath = msi;
            dialogs.Review = _ => false;
            await command.ExecuteAsync(null);
            Assert.Same(overview.Session, vm.Session);
            Assert.True(vm.Session!.IsSavedAndClean);
            Assert.Equal("2.3.0", prior.App.Version);

            dialogs.Review = _ =>
            {
                vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);
                vm.Navigate<OverviewPageViewModel>();
                return true;
            };
            await command.ExecuteAsync(null);
            Assert.Null(vm.Session?.FilePath);
            Assert.NotSame(prior, vm.Session?.Project);

            vm.OpenSession(prior, priorPath, [prior.Install.Main[0].Id]);
            vm.Navigate<OverviewPageViewModel>();
            overview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);
            command = overview.Build.Installer.UpdateInstallerCommand;
            dialogs.Review = _ =>
            {
                prior.App.Description = "Keep this change during review.";
                return true;
            };
            await command.ExecuteAsync(null);
            Assert.Same(overview.Session, vm.Session);
            Assert.Equal("2.3.0", prior.App.Version);

            dialogs.Review = _ => true;
            await command.ExecuteAsync(null);
            overview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);
            Assert.Equal("2.4.1", overview.App.Version);
            Assert.True(overview.Session.IsDirty);
            Assert.Equal("Save and build", overview.Next.Label);
            Assert.Equal(prior.App.Description, overview.App.Description);
            Assert.Contains(prior.Install.Main[0].Id, overview.Session.StepsToReview);
            Assert.Equal("2.3.0", ProjectSerializer.Load(priorPath).App.Version);

            overview.App.Version = "2.4.2";
            Assert.Equal("2.4.2", overview.Session.Project.Detection.Rules[0].ProductVersion);
            overview.App.Version = "2.4.1";

            dialogs.SavePath = Path.Combine(projectDir, "Updated.pwproj");
            await vm.SaveAsAsync();
            Assert.Equal(Path.Combine(projectDir, "Output", "Updated"), overview.Build.OutputPath);
            Assert.Equal("Output", ProjectSerializer.Load(priorPath).Intune.OutputFolder);

            await overview.ContinueCommand.ExecuteAsync(null);
            var updated = overview.Build.Result;
            Assert.NotNull(updated);
            Assert.True(File.Exists(updated.IntuneWinFile));
            Assert.True(File.Exists(Path.Combine(updated.PackagePath, "Files", Path.GetFileName(msi))));
            Assert.False(File.Exists(Path.Combine(updated.PackagePath, "Files", old.FileName)));
            Assert.Equal("2.3.0", ProjectSerializer.Load(priorPath).App.Version);
        }
        finally
        {
            TryDelete(work);
        }
    }

    [Fact]
    public async Task RemovalRemediationCoversEveryCopyAndIncludesLifecycleTestFindings()
    {
        var (work, _, _, dialogs, vm) = CreateHarness();
        try
        {
            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);
            vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);
            vm.Navigate<OverviewPageViewModel>();
            var overview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);

            dialogs.SavePath = Path.Combine(work, "Projects", "Agent.pwproj");
            await overview.ContinueCommand.ExecuteAsync(null);
            var built = overview.Build.Result!;
            WriteSampleLifecycleReport(built.SandboxPath, built.BuildId);
            overview.Build.OnShown();
            if (overview.Build.BuildCommand.ExecutionTask is { } cleanupRebuild)
            {
                await cleanupRebuild;
            }

            Assert.Contains(overview.Session.Project.Uninstall.Post, st => st.Type == "remove-leftovers");
            Assert.NotEqual(built.BuildId, overview.Session.Project.Status.LastBuildId);
            Assert.True(overview.Build.IsCleanupRebuild);
            Assert.False(overview.Build.ShowsEarlierBuildWarning);
            Assert.Contains("Took 8 min.", overview.Build.SelectedReportWhen, StringComparison.Ordinal);

            vm.Navigate<IntunePageViewModel>();
            var intunePage = Assert.IsType<IntunePageViewModel>(vm.CurrentPage);
            Assert.Equal("Agent", intunePage.IntuneName);
            Assert.Equal("Contoso", intunePage.IntunePublisher);
            Assert.Equal("2.4.1", intunePage.IntuneVersion);
            Assert.True(intunePage.RemovalCanFind);
            Assert.True(intunePage.RemovesEveryCopy);
            Assert.True(intunePage.HasRemovalConflict);
            Assert.Contains(intunePage.RemovalSummary, line => line.StartsWith("Then deletes what the uninstall leaves behind", StringComparison.Ordinal));
            Assert.Contains("full lifecycle test on", intunePage.RemovalTestText, StringComparison.Ordinal);
            intunePage.RemovesUserCopies = true;
            Assert.False(intunePage.HasRemovalConflict);
            intunePage.RemovesEveryCopy = true;

            vm.Navigate<DetectionPageViewModel>();
            var detectionPage = Assert.IsType<DetectionPageViewModel>(vm.CurrentPage);
            Assert.Equal(["x64", "arm64"], detectionPage.Architectures.Select(a => a.Value).ToArray());
            Assert.Equal("Windows 11 24H2 or later", detectionPage.MinimumWindows);
        }
        finally
        {
            TryDelete(work);
        }
    }

    [Fact]
    public void MissingToolkitShowsFirstRunDownloadPrompt()
    {
        var (work, _, _, _, vm) = CreateHarness(withToolkit: false);
        try
        {
            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);
            vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);
            vm.Navigate<OverviewPageViewModel>();

            var overview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);
            Assert.True(overview.NeedsToolkit);
            Assert.False(overview.Build.HasToolkits);
        }
        finally
        {
            TryDelete(work);
        }
    }

    private static void WriteSampleLifecycleReport(string sandboxDir, Guid buildId)
    {
        var folder = Path.Combine(sandboxDir, "Results", "20261213-091402-Lifecycle");
        Directory.CreateDirectory(Path.Combine(folder, "Logs"));
        var started = DateTimeOffset.Now.AddMinutes(-9);
        var json = $$"""
        {
          "buildId": "{{buildId}}",
          "scenario": "Lifecycle",
          "appName": "Contoso Agent 2.4.1",
          "started": "{{started:o}}",
          "finished": "{{started.AddMinutes(8):o}}",
          "computer": "WDAGUtilityAccount",
          "windows": "Windows 11 Enterprise 24H2",
          "runs": [
            { "run": "Install", "deploymentType": "Install", "deployMode": "Silent", "exitCode": 0, "result": "Success", "seconds": 102 },
            { "run": "Reinstall", "deploymentType": "Install", "deployMode": "Silent", "exitCode": 0, "result": "Success", "seconds": 41 },
            { "run": "Repair", "deploymentType": "Repair", "deployMode": "Silent", "exitCode": 0, "result": "Success", "seconds": 37 },
            { "run": "Uninstall", "deploymentType": "Uninstall", "deployMode": "Silent", "exitCode": 0, "result": "Success", "seconds": 28 }
          ],
          "checks": [
            { "id": "Install-exit", "title": "Install finished", "status": "passed", "detail": "Exit code 0 (success) after 102 s.", "run": "Install" },
            { "id": "uninstall-apps", "title": "Removed from Installed apps", "status": "failed", "detail": "Still listed: Fabrikam Meeting Plugin 3.1.0.", "run": "Uninstall" },
            { "id": "uninstall-leftovers", "title": "Uninstall leaves nothing behind", "status": "warning", "detail": "4 items remain.", "run": "Uninstall" }
          ],
          "leftovers": [
            "C:\\Program Files\\Contoso\\",
            "C:\\Program Files\\Contoso\\Agent\\",
            "C:\\ProgramData\\Contoso\\",
            "HKEY_LOCAL_MACHINE\\SOFTWARE\\Contoso"
          ],
          "apps": [
            { "key": "{3A1F8A5E-7C34-4C3B-9E0A-2D6F1B7C8A90}", "name": "Contoso Agent", "version": "2.4.1", "publisher": "Contoso Ltd", "installLocation": "", "msi": true, "hidden": false, "removed": true }
          ],
          "logs": []
        }
        """;
        File.WriteAllText(Path.Combine(folder, "results.json"), json);
    }
}
