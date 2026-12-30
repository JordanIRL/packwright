using System.Collections.Concurrent;
using Microsoft.Win32.SafeHandles;
using Packwright.App.Services;
using Packwright.App.ViewModels;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

[CollectionDefinition("Presentation", DisableParallelization = true)]
public sealed class PresentationCollection;

[Collection("Presentation")]
public sealed class PresentationWorkflowTests
{
    private sealed class TestUiPlatform : UiPlatform
    {
        public List<TestTimer> Timers { get; } = [];

        public override IUiTimer CreateTimer(TimeSpan interval, Action tick)
        {
            var timer = new TestTimer(tick);
            Timers.Add(timer);
            return timer;
        }

        public override void Post(Action action) => action();

        public override void ApplyTheme(string theme)
        {
        }

        public sealed class TestTimer(Action tick) : IUiTimer
        {
            public bool IsRunning { get; private set; }

            public void Start() => IsRunning = true;

            public void Stop() => IsRunning = false;

            public void Fire()
            {
                if (IsRunning)
                {
                    tick();
                }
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
        public string? FolderPath { get; set; }
        public Func<InstallerUpdate, bool>? Review { get; set; }
        public int AskResult { get; set; }
        public List<(string Title, string Message)> Asked { get; } = [];

        public Task<string?> OpenFileAsync(string title, params FileType[] types) => Task.FromResult(InstallerPath);

        public Task<string?> SaveFileAsync(string title, string suggestedName, string extension, params FileType[] types) => Task.FromResult(SavePath);

        public Task<string?> PickFolderAsync(string title) => Task.FromResult(FolderPath);

        public Task<int> AskAsync(string title, string message, params string[] buttons)
        {
            Asked.Add((title, message));
            return Task.FromResult(AskResult);
        }

        public Task<InstallerUpdateChoice> ConfirmInstallerUpdateAsync(InstallerUpdate update, KeepPreviousOffer? keep) =>
            Task.FromResult(Review?.Invoke(update) == true ? InstallerUpdateChoice.Apply : InstallerUpdateChoice.Cancel);

        public Task<bool> ShowAsync(DialogViewModel dialog) => Task.FromResult(false);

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
            Author = "Packaging team",
            Company = "Contoso IT",
        };
        var dialogs = new TestDialogs();
        var vm = new MainWindowViewModel(dialogs, settings, library);
        return (work, library, settings, dialogs, vm);
    }

    [Fact]
    public void NavigationShowsThePagesAndSyncsTheInstallAccountAndPromptPresets()
    {
        var (work, _, _, _, vm) = CreateHarness();
        try
        {
            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);
            vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);
            vm.Navigate<OverviewPageViewModel>();

            var overview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);
            Assert.Equal(5, vm.PackageItems.Count());
            Assert.Single(vm.OutputItems);
            Assert.Equal(4, vm.ToolItems.Count());
            Assert.Equal("build", overview.Next.Key);
            Assert.Null(overview.Build.OutputPath);

            overview.Intune.SelectedInstallExperience = overview.Intune.InstallExperiences.Single(x => x.Value == "user");
            Assert.Equal("user", overview.Session.Project.Intune.InstallExperience);
            Assert.False(overview.App.RequireAdmin);

            overview.OpenCommand.Execute("intune");
            var intuneHub = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage);
            Assert.Equal(IntuneHubTab.CompanyPortal, intuneHub.SelectedTab);
            var intune = intuneHub.Intune;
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
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public async Task PublishingRecordsTheAppAndTheNextVersionSupersedesItWithTheChosenOptions()
    {
        const string first = "aaaaaaaa-1111-4111-8111-111111111111";
        const string second = "bbbbbbbb-2222-4222-8222-222222222222";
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
            var build = overview.Build;
            Assert.True(build.CanPublish);
            Assert.False(build.HasPreviousVersion);
            Assert.False(build.IsPublished);
            Assert.Equal("Publish to Intune", build.PublishButtonLabel);
            Assert.Equal(".\\Publish-IntuneApp.ps1", build.PublishCommandText);

            // PowerShell runs the script in its own window and the script reports the app it created.
            var launches = new List<PublishLaunch>();
            vm.PublishRunner = (launch, _) =>
            {
                launches.Add(launch);
                File.WriteAllText(launch.ResultPath, PublishResultJson(build.Project.Status.LastBuildId, first));
                return Task.FromResult(0);
            };
            await build.PublishCommand.ExecuteAsync(null);

            var launch = Assert.Single(launches);
            Assert.Equal(Path.Combine(build.IntuneFolder!, IntunePublisher.ScriptName), launch.ScriptPath);
            Assert.Equal(Path.Combine(build.IntuneFolder!, IntunePublisher.ResultName), launch.ResultPath);
            Assert.False(launch.Start.CreateNoWindow);
            Assert.Equal(["-NoProfile", "-ExecutionPolicy", "Bypass", "-EncodedCommand"], launch.Start.ArgumentList.Take(4));
            Assert.Equal(launch.Command, System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(launch.Start.ArgumentList[4])));
            Assert.Empty(ScriptAnalyzer.SyntaxErrors(launch.Command));
            Assert.DoesNotContain("-SupersedeAppId", launch.Command);
            Assert.True(build.IsPublished);
            Assert.Equal(first, build.PublishedAppId);
            Assert.StartsWith("Published Contoso Agent 2.4.1 on ", build.PublishedText);
            Assert.EndsWith("Assign it in the Intune admin center under Apps > Windows.", build.PublishedText);
            Assert.Equal("Publish again", build.PublishButtonLabel);
            Assert.True(build.Session.IsSavedAndClean);
            Assert.Equal(first, Assert.Single(ProjectSerializer.Load(dialogs.SavePath).Publishing.History).AppId);

            // Publishing changes nothing in the package, and the same build is never its own earlier version.
            Assert.True(build.IsBuiltForCurrentVersion);
            Assert.False(build.HasPreviousVersion);

            // Publishing the same build again asks first.
            dialogs.AskResult = 1;
            await build.PublishCommand.ExecuteAsync(null);
            Assert.Single(launches);
            Assert.Equal("Publish this build again?", dialogs.Asked[^1].Title);

            // The next version supersedes the app this project published, with the options chosen on the tab.
            overview.App.Description = "Second release";
            vm.RefreshSession(force: true);
            await SourcesCheckedAsync(overview);
            await overview.ContinueCommand.ExecuteAsync(null);
            Assert.True(build.HasPreviousVersion);
            Assert.StartsWith("Last published from this project: Contoso Agent 2.4.1, on ", build.PreviousVersionText);
            Assert.True(build.ShowAssignmentReminder);
            build.UninstallPrevious = true;
            build.CopyAssignments = true;
            Assert.False(build.ShowAssignmentReminder);
            Assert.True(build.CanPublish);
            Assert.False(build.Session.IsSavedAndClean);
            Assert.Equal($".\\Publish-IntuneApp.ps1 -SupersedeAppId '{first}' -UninstallPreviousVersion -CopyAssignments", build.PublishCommandText);

            vm.PublishRunner = (next, _) =>
            {
                launches.Add(next);
                File.WriteAllText(next.ResultPath, PublishResultJson(build.Project.Status.LastBuildId, second, first, "replace", 3, "Copied the assignments without updating copies people installed from Company Portal."));
                return Task.FromResult(0);
            };
            await build.PublishCommand.ExecuteAsync(null);

            Assert.Contains($" -ResultPath $resultPath -SupersedeAppId '{first}' -UninstallPreviousVersion -CopyAssignments", launches[^1].Command);
            Assert.Contains("It replaces Contoso Agent 2.4.1: Intune uninstalls that first.", build.PublishedText);
            Assert.EndsWith("It has the earlier version's 3 assignments.", build.PublishedText);
            Assert.True(build.HasPublishWarnings);
            Assert.True(build.Session.IsSavedAndClean);
            var saved = ProjectSerializer.Load(dialogs.SavePath).Publishing;
            Assert.True(saved.UninstallPrevious);
            Assert.True(saved.CopyAssignments);
            Assert.Equal([first, second], saved.History.Select(p => p.AppId));
            Assert.Equal("replace", saved.History[1].SupersedenceType);

            // A window closed before the script finished reports it and records nothing.
            vm.PublishRunner = (_, _) => Task.FromResult(1);
            dialogs.AskResult = 0;
            await build.PublishCommand.ExecuteAsync(null);
            Assert.True(build.HasPublishError);
            Assert.Contains("closed before publishing finished", build.PublishError);
            Assert.Equal(2, build.Project.Publishing.History.Count);
            Assert.False(build.IsPublishing);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public async Task ARunFromPowerShellIsRecordedOnlyForTheCurrentBuild()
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
            var build = overview.Build;
            var result = Path.Combine(build.IntuneFolder!, IntunePublisher.ResultName);

            File.WriteAllText(result, PublishResultJson(Guid.NewGuid(), "cccccccc-3333-4333-8333-333333333333"));
            vm.Navigate<BuildPageViewModel>();
            Assert.Empty(build.Project.Publishing.History);

            File.WriteAllText(result, PublishResultJson(build.Project.Status.LastBuildId, "dddddddd-4444-4444-8444-444444444444"));
            build.OnShown();
            Assert.Equal("dddddddd-4444-4444-8444-444444444444", Assert.Single(build.Project.Publishing.History).AppId);
            Assert.True(build.IsPublished);
            Assert.True(build.Session.IsSavedAndClean);

            File.WriteAllText(result, """{ "error": "Intune stopped the upload: commitFileFailed." }""");
            build.OnShown();
            Assert.Single(build.Project.Publishing.History);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public async Task TheRemovalRemediationPublishesFromTheAppAndLaterPublishesUpdateIt()
    {
        const string first = "6c2a0f41-3b7e-4f0e-9a51-2d7f9b8e4c10";
        var (work, _, _, dialogs, vm) = CreateHarness(withToolkit: false);
        try
        {
            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);
            vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);
            vm.GoToSection("remediation");
            var intune = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage).Intune;
            Assert.False(intune.CanPublishExportedRemediation);

            var folder = Path.Combine(work, "Remediation");
            dialogs.FolderPath = folder;
            await intune.ExportRemediationCommand.ExecuteAsync(null);
            Assert.True(intune.CanPublishExportedRemediation);
            Assert.False(intune.HasPreviousRemediation);
            Assert.Equal("Publish to Intune", intune.PublishRemediationLabel);
            Assert.Equal(".\\Publish-Remediation.ps1", intune.RemediationPublishCommandText);

            var launches = new List<PublishLaunch>();
            var (id, updated) = (first, false);
            vm.PublishRunner = (launch, _) =>
            {
                launches.Add(launch);
                File.WriteAllText(launch.ResultPath, PresentationUiImprovementTests.RemediationResultJson(id, updated));
                return Task.FromResult(0);
            };
            await intune.PublishRemediationCommand.ExecuteAsync(null);

            var launch = Assert.Single(launches);
            Assert.Equal(Path.Combine(folder, Core.Generation.RemovalRemediation.PublishFile), launch.ScriptPath);
            Assert.Equal(Path.Combine(folder, IntunePublisher.ResultName), launch.ResultPath);
            Assert.False(launch.Start.CreateNoWindow);
            Assert.Empty(ScriptAnalyzer.SyntaxErrors(launch.Command));
            Assert.DoesNotContain("-UpdateScriptId", launch.Command);
            Assert.Equal(first, Assert.Single(intune.Project.Publishing.Remediations).ScriptId);
            Assert.StartsWith("Published Remove Contoso Agent on ", intune.RemediationPublishedText);
            Assert.EndsWith("Assign it in the Intune admin center under Devices > Scripts and remediations.", intune.RemediationPublishedText);

            // The next publish updates the same remediation, which keeps its assignments.
            Assert.Equal("Update in Intune", intune.PublishRemediationLabel);
            Assert.Equal($".\\Publish-Remediation.ps1 -UpdateScriptId '{first}'", intune.RemediationPublishCommandText);
            updated = true;
            await intune.PublishRemediationCommand.ExecuteAsync(null);
            Assert.Contains($" -ResultPath $resultPath -UpdateScriptId '{first}'", launches[^1].Command);
            Assert.StartsWith("Updated Remove Contoso Agent on ", intune.RemediationPublishedText);
            Assert.Equal(2, intune.Project.Publishing.Remediations.Count);

            // Without updating, the next publish adds a new remediation.
            intune.UpdateRemediation = false;
            Assert.Equal(".\\Publish-Remediation.ps1", intune.RemediationPublishCommandText);
            Assert.Equal("Publish to Intune", intune.PublishRemediationLabel);
            intune.UpdateRemediation = true;

            // A run from PowerShell is recorded when the page opens. Exporting again records it before replacing the scripts.
            File.WriteAllText(Path.Combine(folder, IntunePublisher.ResultName), PresentationUiImprovementTests.RemediationResultJson("7d3b1e52-4c8f-4a1f-8b62-3e8a0c9f5d21", false));
            intune.OnShown();
            Assert.Equal(3, intune.Project.Publishing.Remediations.Count);
            await intune.ExportRemediationCommand.ExecuteAsync(null);
            Assert.Null(IntunePublisher.ReadManualResult(folder));
            Assert.Equal(3, intune.Project.Publishing.Remediations.Count);

            // The Publish tab publishes the same export.
            vm.GoToSection("publish");
            var build = Assert.IsType<BuildPageViewModel>(vm.CurrentPage);
            Assert.True(build.PublishRemediationCommand.CanExecute(null));
            await build.PublishRemediationCommand.ExecuteAsync(null);
            Assert.Equal(Path.Combine(folder, Core.Generation.RemovalRemediation.PublishFile), launches[^1].ScriptPath);
            Assert.Equal(4, intune.Project.Publishing.Remediations.Count);

            // A window closed early reports it and records nothing.
            vm.PublishRunner = (_, _) => Task.FromResult(1);
            await intune.PublishRemediationCommand.ExecuteAsync(null);
            Assert.True(intune.HasRemediationPublishError);
            Assert.Equal(4, intune.Project.Publishing.Remediations.Count);
            Assert.False(intune.IsPublishingRemediation);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExportingChangedScriptsOnlyUpdatesIntuneWhileAutomaticUpdatesAreOn(bool automatic)
    {
        const string published = "6c2a0f41-3b7e-4f0e-9a51-2d7f9b8e4c10";
        var (work, _, settings, dialogs, vm) = CreateHarness(withToolkit: false);
        try
        {
            settings.UpdateIntuneAutomatically = automatic;
            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);
            vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);
            vm.GoToSection("remediation");
            var intune = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage).Intune;
            var launches = new List<PublishLaunch>();
            vm.PublishRunner = (launch, _) =>
            {
                launches.Add(launch);
                File.WriteAllText(launch.ResultPath, PresentationUiImprovementTests.RemediationResultJson(published, launches.Count > 1));
                return Task.FromResult(0);
            };

            // Nothing was published yet, so even automatic updates leave the first publish to someone.
            dialogs.FolderPath = Path.Combine(work, "Remediation");
            await intune.ExportRemediationCommand.ExecuteAsync(null);
            Assert.Empty(launches);
            await intune.PublishRemediationCommand.ExecuteAsync(null);
            Assert.Single(launches);
            Assert.False(intune.ExportHasUnpublishedChanges);

            intune.Project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "ContosoAgent" });
            await intune.ExportRemediationCommand.ExecuteAsync(null);
            Assert.Equal(automatic ? 2 : 1, launches.Count);
            Assert.Equal(!automatic, intune.ExportHasUnpublishedChanges);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public async Task TheBuildsRemovalRemediationPublishesFromThePublishTabAndARebuildRecordsAnyRunFirst()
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
            var build = overview.Build;
            var folder = Path.Combine(build.OutputPath!, Core.Generation.RemovalRemediation.FolderName);
            Assert.True(build.PublishRemediationCommand.CanExecute(null));

            var launches = new List<PublishLaunch>();
            vm.PublishRunner = (launch, _) =>
            {
                launches.Add(launch);
                File.WriteAllText(launch.ResultPath, PresentationUiImprovementTests.RemediationResultJson("6c2a0f41-3b7e-4f0e-9a51-2d7f9b8e4c10", false));
                return Task.FromResult(0);
            };
            await build.PublishRemediationCommand.ExecuteAsync(null);

            Assert.Equal(Path.Combine(folder, Core.Generation.RemovalRemediation.PublishFile), Assert.Single(launches).ScriptPath);
            Assert.Single(build.Project.Publishing.Remediations);
            Assert.True(build.Session.IsSavedAndClean);
            Assert.True(build.IsBuiltForCurrentVersion);
            Assert.Contains("-UpdateScriptId '6c2a0f41-3b7e-4f0e-9a51-2d7f9b8e4c10'", build.RemediationPublishCommandText);

            // Someone's own run is recorded before a rebuild replaces the scripts and drops its result.
            File.WriteAllText(Path.Combine(folder, IntunePublisher.ResultName), PresentationUiImprovementTests.RemediationResultJson("7d3b1e52-4c8f-4a1f-8b62-3e8a0c9f5d21", true));
            overview.App.Description = "Second release";
            vm.RefreshSession(force: true);
            await SourcesCheckedAsync(overview);
            await overview.ContinueCommand.ExecuteAsync(null);
            Assert.Equal(2, build.Project.Publishing.Remediations.Count);
            Assert.True(build.Project.Publishing.Remediations[1].Updated);
            Assert.Null(IntunePublisher.ReadManualResult(folder));
            Assert.Equal(2, ProjectSerializer.Load(dialogs.SavePath).Publishing.Remediations.Count);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public async Task ABuildFromAnEarlierPackwrightIsBuiltAgainBeforeItsScriptsArePublished()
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
            var build = overview.Build;
            build.Project.Publishing.History.Add(new PublishedApp { TenantId = "tenant-1", AppId = "aaaaaaaa-1111-4111-8111-111111111111", BuildId = Guid.NewGuid(), PublishedAt = DateTimeOffset.Now });
            build.Project.Publishing.Remediations.Add(new PublishedRemediation { TenantId = "tenant-1", ScriptId = "6c2a0f41-3b7e-4f0e-9a51-2d7f9b8e4c10", PublishedAt = DateTimeOffset.Now });
            build.Project.Publishing.UpdateRemediationAfterBuild = false;

            // Scripts written before Packwright published from the app take no parameters.
            var appScript = Path.Combine(build.IntuneFolder!, IntunePublisher.ScriptName);
            var remediationScript = Path.Combine(build.OutputPath!, Core.Generation.RemovalRemediation.FolderName, Core.Generation.RemovalRemediation.PublishFile);
            File.WriteAllText(appScript, "[CmdletBinding()]\r\nparam ()\r\n");
            File.WriteAllText(remediationScript, "[CmdletBinding()]\r\nparam ()\r\n");
            vm.Navigate<BuildPageViewModel>();
            Assert.True(build.CanPublish);
            Assert.Equal(".\\Publish-IntuneApp.ps1", build.PublishCommandText);
            Assert.Equal(".\\Publish-Remediation.ps1", build.RemediationPublishCommandText);

            var launches = new List<PublishLaunch>();
            vm.PublishRunner = (launch, _) =>
            {
                launches.Add(launch);
                File.WriteAllText(launch.ResultPath, launch.ScriptPath.EndsWith(IntunePublisher.ScriptName, StringComparison.Ordinal)
                    ? PublishResultJson(build.Project.Status.LastBuildId, "bbbbbbbb-2222-4222-8222-222222222222")
                    : PresentationUiImprovementTests.RemediationResultJson("6c2a0f41-3b7e-4f0e-9a51-2d7f9b8e4c10", true));
                return Task.FromResult(0);
            };

            dialogs.AskResult = 1;
            await build.PublishCommand.ExecuteAsync(null);
            Assert.Equal("Build again first?", dialogs.Asked[^1].Title);
            Assert.Empty(launches);

            dialogs.AskResult = 0;
            var before = build.Project.Status.LastBuildId;
            await build.PublishCommand.ExecuteAsync(null);
            Assert.NotEqual(before, build.Project.Status.LastBuildId);
            Assert.True(IntunePublisher.CanReportResult(appScript));
            Assert.Contains("-SupersedeAppId 'aaaaaaaa-1111-4111-8111-111111111111'", Assert.Single(launches).Command);
            Assert.True(build.IsPublished);

            File.WriteAllText(remediationScript, "[CmdletBinding()]\r\nparam ()\r\n");
            vm.Navigate<OverviewPageViewModel>();
            vm.Navigate<BuildPageViewModel>();
            Assert.Equal(".\\Publish-Remediation.ps1", build.RemediationPublishCommandText);
            await build.PublishRemediationCommand.ExecuteAsync(null);
            Assert.Equal("Build again first?", dialogs.Asked[^1].Title);
            Assert.True(IntunePublisher.CanReportResult(remediationScript));
            Assert.Contains("-UpdateScriptId '6c2a0f41-3b7e-4f0e-9a51-2d7f9b8e4c10'", launches[^1].Command);
            Assert.EndsWith(Core.Generation.RemovalRemediation.PublishFile, launches[^1].ScriptPath);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public async Task EachBuildKeepsTheRemediationInTheCentralFolderAndOnlyUpdatesIntuneOnceAutomaticUpdatesAreOn()
    {
        const string published = "6c2a0f41-3b7e-4f0e-9a51-2d7f9b8e4c10";
        var (work, _, settings, dialogs, vm) = CreateHarness();
        try
        {
            settings.RemediationsFolder = Path.Combine(work, "Remediations");
            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);
            vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);
            vm.Navigate<OverviewPageViewModel>();
            var overview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);
            dialogs.SavePath = Path.Combine(work, "Projects", "Agent.pwproj");
            var launches = new List<PublishLaunch>();
            vm.PublishRunner = (launch, _) =>
            {
                launches.Add(launch);
                File.WriteAllText(launch.ResultPath, PresentationUiImprovementTests.RemediationResultJson(published, launch.Command.Contains("-UpdateScriptId", StringComparison.Ordinal)));
                return Task.FromResult(0);
            };

            await overview.ContinueCommand.ExecuteAsync(null);
            var build = overview.Build;
            var folder = Path.Combine(build.OutputPath!, Core.Generation.RemovalRemediation.FolderName);
            var copy = Path.Combine(settings.RemediationsFolder, Core.Generation.RemovalPlan.For(build.Project).AppName);
            Assert.Equal(RemediationLibrary.ScriptsHash(folder), RemediationLibrary.ScriptsHash(copy));
            Assert.Empty(launches);

            // Not published yet, so builds don't touch Intune. Publishing records which scripts it sent.
            await build.PublishRemediationCommand.ExecuteAsync(null);
            Assert.Single(launches);
            Assert.Equal(RemediationLibrary.ScriptsHash(folder), build.Project.Publishing.Remediations[^1].ScriptsHash);

            // A rebuild that leaves the scripts as they were doesn't publish them again.
            overview.App.Description = "Second release";
            vm.RefreshSession(force: true);
            await SourcesCheckedAsync(overview);
            await overview.ContinueCommand.ExecuteAsync(null);
            Assert.Single(launches);

            Assert.False(build.RemediationHasUnpublishedChanges);

            // New scripts replace the central copy, and Intune keeps the earlier ones until someone chooses to update it.
            build.Project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "ContosoAgent" });
            vm.RefreshSession(force: true);
            await SourcesCheckedAsync(overview);
            await overview.ContinueCommand.ExecuteAsync(null);
            Assert.Single(launches);
            Assert.True(build.Project.Publishing.UpdateRemediationAfterBuild);
            Assert.False(build.Intune.ShowUpdateAfterBuildOption);
            Assert.True(build.RemediationHasUnpublishedChanges);
            Assert.Equal("The remediation's scripts changed. Intune has the earlier ones until you publish these.", vm.Toast);
            Assert.Equal(RemediationLibrary.ScriptsHash(folder), RemediationLibrary.ScriptsHash(copy));
            Assert.Contains("'ContosoAgent'", File.ReadAllText(Path.Combine(copy, Core.Generation.RemovalRemediation.RemediationFile)));

            await build.PublishRemediationCommand.ExecuteAsync(null);
            Assert.Equal(2, launches.Count);
            Assert.Contains($"-UpdateScriptId '{published}'", launches[^1].Command);
            Assert.False(build.RemediationHasUnpublishedChanges);

            // With automatic updates on, the build updates the remediation in Intune, which keeps its assignments.
            dialogs.AskResult = 0;
            await vm.SettingsPage.SetUpdateIntuneAutomaticallyAsync(true);
            Assert.True(build.Intune.ShowUpdateAfterBuildOption);
            build.Project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "ContosoTray" });
            vm.RefreshSession(force: true);
            await SourcesCheckedAsync(overview);
            await overview.ContinueCommand.ExecuteAsync(null);
            Assert.Equal(3, launches.Count);
            Assert.Contains($"-UpdateScriptId '{published}'", launches[^1].Command);
            Assert.True(build.Project.Publishing.Remediations[^1].Updated);
            Assert.False(build.RemediationHasUnpublishedChanges);
            Assert.True(build.Session.IsSavedAndClean);

            // A project can stay out of them; the central copy still follows the build.
            build.Intune.UpdateRemediationAfterBuild = false;
            build.Project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "ContosoHelper" });
            vm.RefreshSession(force: true);
            await SourcesCheckedAsync(overview);
            await overview.ContinueCommand.ExecuteAsync(null);
            Assert.Equal(3, launches.Count);
            Assert.True(build.RemediationHasUnpublishedChanges);
            Assert.Contains("'ContosoHelper'", File.ReadAllText(Path.Combine(copy, Core.Generation.RemovalRemediation.RemediationFile)));
            Assert.False(ProjectSerializer.Load(dialogs.SavePath).Publishing.UpdateRemediationAfterBuild);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public async Task TheRemediationsPageListsEveryKeptRemediationAndPublishesItWithTheProjectsRecord()
    {
        const string published = "6c2a0f41-3b7e-4f0e-9a51-2d7f9b8e4c10";
        var (work, _, settings, dialogs, vm) = CreateHarness();
        try
        {
            var page = vm.RemediationsPage;
            vm.GoToSection("remediations");
            Assert.Same(page, vm.CurrentPage);
            Assert.False(page.HasFolder);
            page.ChooseFolderCommand.Execute(null);
            Assert.Same(vm.SettingsPage, vm.CurrentPage);
            Assert.True(vm.SettingsPage.IsGeneralTab);

            settings.RemediationsFolder = Path.Combine(work, "Remediations");
            vm.GoToSection("remediations");
            Assert.True(page.ShowEmpty);
            Assert.Equal("No remediations yet", page.CountText);

            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);
            vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);
            vm.Navigate<OverviewPageViewModel>();
            var overview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);
            dialogs.SavePath = Path.Combine(work, "Projects", "Agent.pwproj");
            await overview.ContinueCommand.ExecuteAsync(null);
            var project = overview.Build.Project;

            vm.GoToSection("remediations");
            var entry = Assert.Single(page.Entries);
            Assert.Equal("1 remediation", page.CountText);
            Assert.Equal("Remove Agent", entry.DisplayName);
            Assert.StartsWith("Contoso  ·  Removes every copy  ·  Updated ", entry.Details);
            Assert.Equal("Not published to Intune", entry.PublishedText);
            Assert.Equal("Publish to Intune", entry.PublishLabel);
            Assert.True(entry.HasProject);
            Assert.Equal(dialogs.SavePath, entry.ProjectPath);
            Assert.Equal(".\\Publish-Remediation.ps1", entry.CommandText);

            // Publishing from the page records it beside the scripts and in the open project.
            var launches = new List<PublishLaunch>();
            vm.PublishRunner = (launch, _) =>
            {
                launches.Add(launch);
                File.WriteAllText(launch.ResultPath, PresentationUiImprovementTests.RemediationResultJson(published, launch.Command.Contains("-UpdateScriptId", StringComparison.Ordinal)));
                return Task.FromResult(0);
            };
            await page.PublishCommand.ExecuteAsync(entry);
            Assert.Equal(Path.Combine(entry.Folder, Core.Generation.RemovalRemediation.PublishFile), Assert.Single(launches).ScriptPath);
            Assert.StartsWith("Published in Intune on ", entry.PublishedText);
            Assert.Equal("Update in Intune", entry.PublishLabel);
            Assert.Equal($".\\Publish-Remediation.ps1 -UpdateScriptId '{published}'", entry.CommandText);
            Assert.Equal(published, Assert.Single(project.Publishing.Remediations).ScriptId);
            Assert.True(overview.Build.Session.IsSavedAndClean);
            Assert.False(entry.HasUnpublishedChanges);

            // A publish made from the page while the project was closed joins the project at its next build.
            RemediationLibrary.AddPublication(entry.Folder, new PublishedRemediation { TenantId = "tenant-2", ScriptId = "7d3b1e52-4c8f-4a1f-8b62-3e8a0c9f5d21", PublishedAt = DateTimeOffset.UtcNow, Updated = true, ScriptsHash = RemediationLibrary.ScriptsHash(entry.Folder) });
            overview.App.Description = "Second release";
            vm.RefreshSession(force: true);
            await SourcesCheckedAsync(overview);
            await overview.ContinueCommand.ExecuteAsync(null);
            Assert.Equal(2, project.Publishing.Remediations.Count);
            Assert.Single(launches);

            // Searching, then deleting the copy; the next build adds it again with its record.
            vm.GoToSection("remediations");
            page.Filter = "Fabrikam";
            Assert.Empty(page.Entries);
            page.Filter = "agent";
            entry = Assert.Single(page.Entries);
            dialogs.AskResult = 0;
            await page.DeleteCommand.ExecuteAsync(entry);
            Assert.Empty(page.Entries);
            Assert.False(Directory.Exists(entry.Folder));

            vm.Navigate<OverviewPageViewModel>();
            overview.App.Description = "Third release";
            vm.RefreshSession(force: true);
            await SourcesCheckedAsync(overview);
            await overview.ContinueCommand.ExecuteAsync(null);
            vm.GoToSection("remediations");
            page.Filter = string.Empty;
            entry = Assert.Single(page.Entries);
            Assert.Equal(2, entry.Record.Published.Count);
            Assert.Equal("Update in Intune", entry.PublishLabel);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    /// <summary>The comparison with the source files runs in the background, and the next step isn't offered until it's done.</summary>
    private static async Task SourcesCheckedAsync(OverviewPageViewModel overview)
    {
        for (var i = 0; i < 400 && overview.Next.Key == "verifying"; i++)
        {
            await Task.Delay(25);
        }
    }

    private static string PublishResultJson(Guid? build, string appId, string superseded = "", string type = "", int copied = 0, params string[] warnings) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            buildId = build?.ToString(),
            tenantId = "tenant-1",
            appId,
            displayName = "Contoso Agent",
            version = "2.4.1",
            published = DateTime.UtcNow.ToString("o"),
            supersededAppId = superseded,
            supersededDisplayName = superseded.Length > 0 ? "Contoso Agent" : null,
            supersededVersion = superseded.Length > 0 ? "2.4.1" : null,
            supersedenceType = type,
            assignmentsCopied = copied,
            warnings,
            error = (string?)null,
        });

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
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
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

            vm.GoToSection("installer");
            var installerHub = Assert.IsType<InstallerHubViewModel>(vm.CurrentPage);
            Assert.Equal(InstallerHubTab.Installer, installerHub.SelectedTab);
            var installerPage = installerHub.Installer;
            Assert.True(installerPage.SwitchesUnverified);
        }
        finally
        {
            vm.Dispose();
            SynchronizationContext.SetSynchronizationContext(previousSync);
            TestPaths.TryDeleteDirectory(work);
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
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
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
            Assert.True(overview.Build.IsCleanupAdded);
            Assert.EndsWith("built the package again. Test the new build to check it.", overview.Build.CleanupText, StringComparison.Ordinal);
            Assert.False(overview.Build.ShowsEarlierBuildWarning);
            Assert.Contains("Took 8 min.", overview.Build.SelectedReportWhen, StringComparison.Ordinal);

            vm.GoToSection("intune");
            var intuneHub = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage);
            Assert.Equal(IntuneHubTab.CompanyPortal, intuneHub.SelectedTab);
            var intunePage = intuneHub.Intune;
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
            var detectionHub = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage);
            Assert.Equal(IntuneHubTab.Detection, detectionHub.SelectedTab);
            var detectionPage = detectionHub.Detection;
            Assert.Equal(["x64", "ARM64", "x64 and ARM64"], detectionPage.Architectures.Select(a => a.Display).ToArray());
            detectionPage.SelectedArchitecture = detectionPage.Architectures[2];
            Assert.Equal("x64,arm64", vm.Session!.Project.Detection.Requirements.Architecture);
            Assert.Same(detectionPage.Architectures[2], detectionPage.SelectedArchitecture);
            Assert.Equal("Windows 11 24H2 or later", detectionPage.MinimumWindows);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    /// <summary>A saved and built package with a finished lifecycle test, whose sandbox is still open.</summary>
    private static async Task<(BuildPageViewModel Build, Guid BuildId, SafeFileHandle Sandbox)> FinishTestWithSandboxOpen(
        string work, TestDialogs dialogs, MainWindowViewModel vm)
    {
        var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
        File.Copy(TestPaths.Msi, msi);
        vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);
        dialogs.SavePath = Path.Combine(work, "Projects", "Agent.pwproj");
        vm.GoToSection("build");
        var build = Assert.IsType<BuildPageViewModel>(vm.CurrentPage);
        await build.BuildCommand.ExecuteAsync(null);
        var built = build.Result!;
        WriteSampleLifecycleReport(built.SandboxPath, built.BuildId);
        var sandbox = TestPaths.HoldOpen(built.PackagePath);
        build.OnShown();
        await (build.BuildCommand.ExecutionTask ?? Task.CompletedTask);
        return (build, built.BuildId, sandbox);
    }

    [Fact]
    public async Task ThePackageIsBuiltWithTheCleanupOnceWindowsSandboxCloses()
    {
        var (work, _, _, dialogs, vm) = CreateHarness();
        try
        {
            var (build, tested, sandbox) = await FinishTestWithSandboxOpen(work, dialogs, vm);
            using (sandbox)
            {
                Assert.True(build.IsWaitingForSandbox);
                Assert.Null(build.BuildError);
                Assert.Equal(tested, build.Project.Status.LastBuildId);
                Assert.Contains(ProjectSerializer.Load(dialogs.SavePath!).Uninstall.Post, st => st.Type == "remove-leftovers");
                Assert.EndsWith("Building again once Windows Sandbox has closed.", vm.Toast, StringComparison.Ordinal);
                Assert.True(build.IsCleanupAdded);
                Assert.EndsWith("cleanup. Packwright will build the package again once Windows Sandbox has closed and nothing else uses the Package folder.", build.CleanupText, StringComparison.Ordinal);
                Assert.False(build.NeedsBuildBeforeTest);
                Assert.True(build.NeedsBuildBeforeTestOrPublish);

                await build.BuildOnceSandboxClosesAsync();
                Assert.True(build.IsWaitingForSandbox);
                Assert.Equal(tested, build.Project.Status.LastBuildId);

                // Building by hand says why it can't, and the wait goes on.
                await build.BuildCommand.ExecuteAsync(null);
                Assert.StartsWith("Windows Sandbox or another program is using the Package folder.", build.BuildError, StringComparison.Ordinal);
                Assert.True(build.IsWaitingForSandbox);
            }

            // The sandbox can close while another page is open.
            vm.Navigate<OverviewPageViewModel>();
            foreach (var timer in ((TestUiPlatform)UiPlatform.Current).Timers.ToList())
            {
                timer.Fire();
            }

            var until = DateTime.UtcNow.AddSeconds(30);
            while (build.Project.Status.LastBuildId == tested && DateTime.UtcNow < until)
            {
                await Task.Delay(20);
            }

            await build.BuildCommand.ExecutionTask!;
            Assert.False(build.IsWaitingForSandbox);
            Assert.Null(build.BuildError);
            Assert.NotEqual(tested, build.Project.Status.LastBuildId);
            Assert.True(build.IsBuiltForCurrentVersion);
            Assert.EndsWith("built the package again. Test the new build to check it.", build.CleanupText, StringComparison.Ordinal);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public async Task EditingThePackageWhileWindowsSandboxIsOpenLeavesTheBuildToTheUser()
    {
        var (work, _, _, dialogs, vm) = CreateHarness();
        try
        {
            var (build, tested, sandbox) = await FinishTestWithSandboxOpen(work, dialogs, vm);
            using (sandbox)
            {
                build.Project.App.Description = "Changed while the sandbox was open.";
                await build.BuildOnceSandboxClosesAsync();
                Assert.False(build.IsWaitingForSandbox);
                Assert.EndsWith("cleanup. Build the package again, then test it.", build.CleanupText, StringComparison.Ordinal);
                Assert.True(build.NeedsBuildBeforeTest);
            }

            Assert.True(await vm.SaveAsync());
            await build.BuildOnceSandboxClosesAsync();
            Assert.Equal(tested, build.Project.Status.LastBuildId);

            await build.BuildCommand.ExecuteAsync(null);
            Assert.Null(build.BuildError);
            Assert.NotEqual(tested, build.Project.Status.LastBuildId);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Theory]
    [InlineData("edited and saved")]
    [InlineData("saved as another package")]
    [InlineData("missing its installer")]
    public async Task AWaitingBuildIsLeftToTheUserOnceThePackageIs(string change)
    {
        var (work, _, _, dialogs, vm) = CreateHarness();
        try
        {
            var (build, tested, sandbox) = await FinishTestWithSandboxOpen(work, dialogs, vm);
            using (sandbox)
            {
                switch (change)
                {
                    case "edited and saved":
                        build.Project.App.Description = "Saved between two checks.";
                        Assert.True(await vm.SaveAsync());
                        break;
                    case "saved as another package":
                        dialogs.SavePath = Path.Combine(work, "Projects", "Next.pwproj");
                        Assert.True(await vm.SaveAsAsync());
                        break;
                    default:
                        File.Delete(build.Project.ResolvePath(build.Project.Files[0].SourcePath)!);
                        break;
                }

                Assert.True(build.Session.IsSavedAndClean);
            }

            await build.BuildOnceSandboxClosesAsync();

            Assert.False(build.IsWaitingForSandbox);
            Assert.Equal(tested, build.Project.Status.LastBuildId);
            Assert.EndsWith("cleanup. Build the package again, then test it.", build.CleanupText, StringComparison.Ordinal);
            Assert.True(build.NeedsBuildBeforeTest);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public async Task ADeclinedQuestionInAWaitingBuildIsAskedOnce()
    {
        var (work, _, _, dialogs, vm) = CreateHarness();
        try
        {
            var (build, tested, sandbox) = await FinishTestWithSandboxOpen(work, dialogs, vm);
            sandbox.Dispose();
            File.Delete(build.Result!.IntuneWinFile);
            dialogs.AskResult = 2;

            await build.BuildOnceSandboxClosesAsync();
            await build.BuildOnceSandboxClosesAsync();

            Assert.Equal("Replace existing output?", Assert.Single(dialogs.Asked).Title);
            Assert.False(build.IsWaitingForSandbox);
            Assert.Equal(tested, build.Project.Status.LastBuildId);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public async Task ATestOffersTheRegistryEntryItFoundAndKeepsThePackageTested()
    {
        var (work, _, _, dialogs, vm) = CreateHarness();
        try
        {
            var exe = Path.Combine(work, "FabrikamNotes-5.2.0-setup.exe");
            File.Copy(TestPaths.NsisExe, exe);
            vm.OpenSession(ProjectFactory.CreateFromInstaller(exe), null);
            vm.Navigate<OverviewPageViewModel>();
            var overview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);
            dialogs.SavePath = Path.Combine(work, "Projects", "Notes.pwproj");
            await overview.ContinueCommand.ExecuteAsync(null);
            var built = overview.Build.Result!;

            const string key = @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\FabNotes";
            var folder = Path.Combine(built.SandboxPath, "Results", "20261224-101500-Lifecycle");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "results.json"), System.Text.Json.JsonSerializer.Serialize(new
            {
                buildId = built.BuildId,
                scenario = "Lifecycle",
                started = DateTimeOffset.Now.AddMinutes(-3),
                finished = DateTimeOffset.Now,
                runs = new[] { new { run = "Install", deploymentType = "Install", exitCode = 0, result = "success", seconds = 20 } },
                checks = new[]
                {
                    new { id = "Install-detect", title = "Detection finds the app", status = "passed" },
                    new { id = "uninstall-apps", title = "Removed from Installed apps", status = "passed" },
                },
                apps = new[]
                {
                    new { key = "FabNotes", path = key, name = "Fabrikam Notes", version = "5.2.0", publisher = "Fabrikam, Inc.", msi = false, hidden = false, removed = true },
                    new { key = "FabSync", path = key.Replace("FabNotes", "FabSync"), name = "Fabrikam Sync", version = "1.4.0", publisher = "Fabrikam, Inc.", msi = false, hidden = false, removed = true },
                },
            }));

            var build = overview.Build;
            build.OnShown();
            var project = overview.Session.Project;
            Assert.Equal(DetectionKind.UninstallEntry, Assert.Single(project.Detection.Rules).Kind);
            Assert.Equal(2, project.Status.LastTest!.Passed);
            Assert.False(overview.Session.IsDirty);
            Assert.Equal(key, ProjectSerializer.Load(dialogs.SavePath).Files[0].Analysis!.InstalledApp!.Key);
            Assert.True(ProjectFingerprint.Matches(project, project.Status.LastTest.Fingerprint));

            Assert.True(build.HasSeenEntry);
            Assert.Equal(key, build.SeenEntryKey);
            Assert.Equal("Fabrikam Notes, version 5.2.0", build.SeenEntryName);
            Assert.Contains("the app's own entry", build.SeenEntryText);
            Assert.Contains("an entry for another component", build.SeenEntryText);
            Assert.Contains("without a script", build.SeenEntryText);
            build.UseSeenEntryCommand.Execute(null);
            var rule = Assert.Single(project.Detection.Rules);
            Assert.Equal((DetectionKind.Registry, key, "5.2.0"), (rule.Kind, rule.Path, rule.Value));
            Assert.False(build.HasSeenEntry);
            Assert.True(overview.Session.IsDirty);

            vm.Navigate<DetectionPageViewModel>();
            var detection = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage).Detection;
            Assert.True(detection.Methods.Single(m => m.Kind == DetectionKind.Registry).IsRecommended);
            Assert.Contains("Sandbox", detection.SelectedRule!.Source);
            Assert.False(detection.SelectedRule.HasCaution);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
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
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public void SelectingUninstallAndInstallPagesKeepsChoiceFieldIdentityStableWithoutNotificationLoops()
    {
        var (work, _, _, _, vm) = CreateHarness();
        try
        {
            // EXE package: Uninstall uses uninstall-app (NameMatch + ApplicationType choice fields),
            // Install uses exe (advanced WindowStyle + PriorityClass choice fields).
            var exe = Path.Combine(work, "FabrikamNotes-5.2.0-setup.exe");
            File.Copy(TestPaths.NsisExe, exe);
            var exeProject = ProjectFactory.CreateFromInstaller(exe);
            // Include a custom/unknown legacy value and a legacy casing boolean to verify stability.
            exeProject.Uninstall.Main[0].Set("NameMatch", "CustomLegacy");
            exeProject.Uninstall.Main[0].Set("WaitForChildProcesses", "True");
            vm.OpenSession(exeProject, null);

            vm.GoToSection("uninstall");
            var deployHub = Assert.IsType<DeploymentHubViewModel>(vm.CurrentPage);
            Assert.Equal(DeploymentHubTab.Uninstall, deployHub.SelectedTab);
            var uninstall = deployHub.Uninstall;
            Assert.Equal(DeploymentType.Uninstall, uninstall.Type);
            Assert.NotNull(uninstall.SelectedStep);

            foreach (var choiceField in uninstall.SelectedStep.Fields.Where(f => f.Definition.Kind == FieldKind.Choice))
            {
                var items = choiceField.Choices;
                Assert.Same(items, choiceField.Choices);
                Assert.Contains(items, item => ReferenceEquals(item, choiceField.SelectedChoice));

                // Simulate WinUI ComboBox TwoWay SelectedItem binding writing back on PropertyChanged.
                var notifications = 0;
                choiceField.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(FieldViewModel.SelectedChoice))
                    {
                        notifications++;
                        Assert.True(notifications <= 2, "SelectedChoice entered a notification loop.");
                        choiceField.SelectedChoice = choiceField.SelectedChoice;
                    }
                };

                choiceField.SelectedChoice = choiceField.SelectedChoice;
                Assert.Equal(0, notifications);
            }

            // Re-activating the page refreshes all fields without triggering a ComboBox feedback loop.
            uninstall.OnShown();

            var appType = uninstall.SelectedStep.Fields.Single(f => f.Definition.Name == "ApplicationType");
            var msiChoice = appType.Choices.Single(c => c.Value == "MSI");
            appType.SelectedChoice = msiChoice;
            Assert.Equal("MSI", appType.Value);
            Assert.Same(msiChoice, appType.SelectedChoice);

            var customMatch = uninstall.SelectedStep.Fields.Single(f => f.Definition.Name == "NameMatch");
            Assert.Equal("CustomLegacy", customMatch.SelectedChoice?.Value);
            Assert.Same(customMatch.SelectedChoice, customMatch.SelectedChoice);

            // Legacy "True" switch value stays intact when two-way binding writes back the same bool.
            var waitSwitch = uninstall.SelectedStep.Fields.Single(f => f.Definition.Name == "WaitForChildProcesses");
            Assert.True(waitSwitch.IsOn);
            waitSwitch.IsOn = true;
            Assert.Equal("True", waitSwitch.Value);

            // Also verify Install page (exe) and MSI Uninstall/Install pages.
            vm.GoToSection("install");
            deployHub = Assert.IsType<DeploymentHubViewModel>(vm.CurrentPage);
            Assert.Equal(DeploymentHubTab.Install, deployHub.SelectedTab);
            var install = deployHub.Install;
            Assert.Equal(DeploymentType.Install, install.Type);
            foreach (var choiceField in install.SelectedStep!.Fields.Where(f => f.Definition.Kind == FieldKind.Choice))
            {
                Assert.Contains(choiceField.Choices, item => ReferenceEquals(item, choiceField.SelectedChoice));
            }

            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);
            vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);
            vm.GoToSection("uninstall");
            var msiUninstall = Assert.IsType<DeploymentHubViewModel>(vm.CurrentPage).Uninstall;
            var actionField = msiUninstall.SelectedStep!.Fields.Single(f => f.Definition.Name == "Action");
            Assert.Equal("Uninstall", actionField.SelectedChoice?.Value);
            Assert.Contains(actionField.Choices, item => ReferenceEquals(item, actionField.SelectedChoice));
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public void ComboBoxSelectionSettersIgnoreNoOpWritesAndKeepCachedOptionLists()
    {
        var (work, _, _, _, vm) = CreateHarness();
        try
        {
            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);
            vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);

            vm.Navigate<DetectionPageViewModel>();
            var detection = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage).Detection;
            var detectionEvents = 0;
            detection.PropertyChanged += (_, _) => detectionEvents++;
            detection.SelectedArchitecture = detection.SelectedArchitecture;
            Assert.Equal(0, detectionEvents);

            detection.AddAnotherRuleCommand.Execute(null);
            var ruleVm = detection.SelectedRule!;
            var ruleEvents = 0;
            ruleVm.PropertyChanged += (_, _) => ruleEvents++;
            ruleVm.SelectedFileType = ruleVm.SelectedFileType;
            ruleVm.SelectedOperator = ruleVm.SelectedOperator;
            Assert.Equal(0, ruleEvents);

            // Registry string comparison uses a cached operator list rather than reallocating per read.
            detection.SelectedMethod = detection.Methods.Single(m => m.Kind == DetectionKind.Registry);
            var regRule = detection.SelectedRule!;
            regRule.SelectedRegistryType = regRule.RegistryTypes.Single(t => t.Value == RegistryDetectionType.String);
            Assert.Same(regRule.Operators, regRule.Operators);
            var regEvents = 0;
            regRule.PropertyChanged += (_, _) => regEvents++;
            regRule.SelectedRegistryType = regRule.SelectedRegistryType;
            regRule.SelectedOperator = regRule.SelectedOperator;
            Assert.Equal(0, regEvents);

            vm.GoToSection("intune");
            var intune = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage).Intune;
            var intuneEvents = 0;
            intune.PropertyChanged += (_, _) => intuneEvents++;
            intune.SelectedRestartBehavior = intune.SelectedRestartBehavior;
            intune.SelectedDeployMode = intune.SelectedDeployMode;
            intune.MaxRuntime = intune.MaxRuntime;
            Assert.Equal(0, intuneEvents);

            vm.Navigate<ExperiencePageViewModel>();
            var experience = Assert.IsType<ExperiencePageViewModel>(vm.CurrentPage);
            var expEvents = 0;
            experience.PropertyChanged += (_, _) => expEvents++;
            experience.SelectedLanguage = experience.SelectedLanguage;
            Assert.Equal(0, expEvents);

            vm.Navigate<SettingsPageViewModel>();
            var settingsEvents = 0;
            vm.SettingsPage.PropertyChanged += (_, _) => settingsEvents++;
            vm.SettingsPage.SelectedTheme = vm.SettingsPage.SelectedTheme;
            vm.SettingsPage.Author = vm.SettingsPage.Author;
            vm.SettingsPage.Company = vm.SettingsPage.Company;
            Assert.Equal(0, settingsEvents);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public void ExeInstallWithAdvancedSettingsAndCustomChoicesKeepsAllComboBoxSelectionsInsideItemsSource()
    {
        var (work, _, settings, _, vm) = CreateHarness();
        try
        {
            // Mirrors the GlobalSecureAccessInstaller.exe scenario: EXE installer with per-step More options enabled,
            // exposing Choice fields (WindowStyle, PriorityClass) and the When to run Condition ComboBox.
            settings.ShowAdvanced = true;

            var exe = Path.Combine(work, "GlobalSecureAccessInstaller.exe");
            File.Copy(TestPaths.NsisExe, exe);
            var project = ProjectFactory.CreateFromInstaller(exe);
            var analysis = project.Files[0].Analysis!;
            analysis.Options = new OptionFinding
            {
                Options =
                [
                    new InstallerOption
                    {
                        Name = "InstallSource",
                        Prefix = string.Empty,
                        Kind = OptionKind.Value,
                        Origin = OptionOrigin.Msi,
                        Label = "Install source",
                        Choices = [new OptionChoice { Value = "WinGet", Label = "WinGet" }, new OptionChoice { Value = "Portal", Label = "Portal" }],
                    },
                ],
            };
            project.Install.Main[0].Set("ArgumentList", "/quiet /norestart InstallSource=CustomChannel");
            vm.OpenSession(project, null);

            vm.GoToSection("install");
            var install = Assert.IsType<DeploymentHubViewModel>(vm.CurrentPage).Install;
            var step = Assert.IsType<StepViewModel>(install.SelectedStep);
            Assert.False(step.ShowAdvanced);
            install.ToggleAdvancedCommand.Execute(null);
            Assert.True(step.ShowAdvanced);

            // All Choice fields on Install (WindowStyle, PriorityClass) are visible and stay inside Choices.
            var choiceFields = step.Fields.Where(f => f.Definition.Kind == FieldKind.Choice).ToList();
            Assert.NotEmpty(choiceFields);
            foreach (var field in choiceFields)
            {
                Assert.True(field.IsVisible);
                Assert.Contains(field.Choices, item => ReferenceEquals(item, field.SelectedChoice));
            }

            // Custom Choice value applied after construction is added to Choices on refresh so ComboBox can select it.
            var windowStyle = choiceFields.Single(f => f.Definition.Name == "WindowStyle");
            step.Step.Set("WindowStyle", "CustomWindow");
            install.OnShown();
            Assert.Equal("CustomWindow", windowStyle.SelectedChoice?.Value);
            Assert.Contains(windowStyle.Choices, item => ReferenceEquals(item, windowStyle.SelectedChoice));

            // Condition ComboBox keeps SelectedCondition inside ConditionOptions and ignores no-op writes.
            Assert.Contains(step.ConditionOptions, item => ReferenceEquals(item, step.SelectedCondition));
            var conditionEvents = 0;
            step.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(StepViewModel.SelectedCondition))
                {
                    conditionEvents++;
                }
            };
            step.SelectedCondition = step.SelectedCondition;
            Assert.Equal(0, conditionEvents);

            // Sibling InstallerOptionRowViewModel keeps initial and post-edit custom values inside Items.
            vm.GoToSection("installer");
            var installer = Assert.IsType<InstallerHubViewModel>(vm.CurrentPage).Installer;
            var optionRow = Assert.Single(installer.MsiOptions);
            Assert.Equal("CustomChannel", optionRow.Selected?.Value);
            Assert.Contains(optionRow.Items, item => ReferenceEquals(item, optionRow.Selected));

            var optionEvents = 0;
            optionRow.PropertyChanged += (_, _) => optionEvents++;
            optionRow.Selected = optionRow.Selected;
            Assert.Equal(0, optionEvents);

            installer.InstallArguments = "/quiet /norestart InstallSource=AnotherCustom";
            Assert.Equal("AnotherCustom", optionRow.Selected?.Value);
            Assert.Contains(optionRow.Items, item => ReferenceEquals(item, optionRow.Selected));

            // Canonical casing normalization prevents Application and Intune ComboBoxes from rejecting mixed-case values.
            project.App.Architecture = "ARM64";
            Assert.Equal("arm64", project.App.Architecture);
            project.App.Architecture = "neutral";
            Assert.Equal("Neutral", project.App.Architecture);
            project.App.Architecture = "X64";
            Assert.Equal("x64", project.App.Architecture);

            var entry = new ReturnCodeEntry { Code = 3010, Type = "SoftReboot" };
            Assert.Equal("softReboot", entry.Type);
            entry.Type = "FAILED";
            Assert.Equal("failed", entry.Type);
            entry.Type = "unknown";
            Assert.Equal("success", entry.Type);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public void FlowPageStepOperationsGuardStaleStepsPreserveDisabledOnConvertAndSyncAdvanced()
    {
        var (work, _, _, _, vm) = CreateHarness();
        try
        {
            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);
            var project = ProjectFactory.CreateFromInstaller(msi);
            project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "   " });
            project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "winword", Description = "Microsoft Word" });
            project.Experience.UninstallWelcome.Mode = WelcomeMode.Always;
            vm.OpenSession(project, null);

            vm.GoToSection("uninstall");
            var flow = Assert.IsType<DeploymentHubViewModel>(vm.CurrentPage).Uninstall;

            // Whitespace-only process entries are ignored in toolkit action summaries.
            Assert.DoesNotContain(", ,", flow.Phases[0].ToolkitBefore[0].Detail, StringComparison.Ordinal);
            Assert.Contains("Microsoft Word", flow.Phases[0].ToolkitBefore[0].Detail, StringComparison.Ordinal);

            // Per-step "More options" toggle operates locally without any global Advanced switch.
            Assert.False(flow.SelectedStep!.ShowAdvanced);
            flow.ToggleAdvancedCommand.Execute(null);
            Assert.True(flow.SelectedStep.ShowAdvanced);
            flow.ToggleAdvancedCommand.Execute(null);
            Assert.False(flow.SelectedStep.ShowAdvanced);

            // Moving a step across phases updates the destination phase's SelectedStep.
            var mainStep = flow.SelectedStep;
            flow.MoveUpCommand.Execute(mainStep);
            Assert.Same(mainStep, flow.Phases[0].SelectedStep);
            Assert.Null(flow.Phases[1].SelectedStep);
            Assert.Same(mainStep, flow.SelectedStep);

            // Deleting a non-selected step keeps the current selection; stale step commands are safe no-ops.
            flow.AddStep(StepCatalog.Find("log")!, flow.Phases[2]);
            var postStep = flow.SelectedStep!;
            Assert.NotSame(mainStep, postStep);
            flow.DeleteCommand.Execute(mainStep);
            Assert.Same(postStep, flow.SelectedStep);
            flow.DeleteCommand.Execute(mainStep);
            flow.MoveUpCommand.Execute(mainStep);
            flow.MoveDownCommand.Execute(mainStep);
            flow.DuplicateCommand.Execute(mainStep);

            // Converting a disabled step to custom PowerShell preserves its disabled state and note.
            postStep.Enabled = false;
            postStep.Note = "Keep note";
            flow.ConvertToScriptCommand.Execute(null);
            Assert.True(flow.SelectedStep!.IsCustom);
            Assert.False(flow.SelectedStep.Enabled);
            Assert.Equal("Keep note", flow.SelectedStep.Note);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public async Task ReplacingOrDisposingPagesDetachesModelEventsStopsTimersAndClearsClosedStatus()
    {
        var (work, _, _, _, vm) = CreateHarness();
        var platform = (TestUiPlatform)UiPlatform.Current;
        try
        {
            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);
            vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);

            // Switching Experience deployment types detaches the old WelcomeEditorViewModel.
            vm.Navigate<ExperiencePageViewModel>();
            var experience = Assert.IsType<ExperiencePageViewModel>(vm.CurrentPage);
            var oldWelcome = experience.Welcome;
            var oldWelcomeEvents = 0;
            oldWelcome.PropertyChanged += (_, _) => oldWelcomeEvents++;
            experience.SelectedType = DeploymentType.Uninstall;
            experience.Experience.InstallWelcome.Mode = WelcomeMode.Always;
            Assert.Equal(0, oldWelcomeEvents);

            // Reloading the currently selected Uninstall flow inside DeploymentHub updates it and detaches old StepViewModels.
            vm.GoToSection("uninstall");
            var deployHub = Assert.IsType<DeploymentHubViewModel>(vm.CurrentPage);
            var oldFlow = deployHub.Uninstall;
            var oldStepVm = oldFlow.SelectedStep!;
            var oldStepEvents = 0;
            oldStepVm.PropertyChanged += (_, _) => oldStepEvents++;
            vm.ReloadFlowPage(DeploymentType.Uninstall);
            var newFlow = deployHub.Uninstall;
            Assert.NotSame(oldFlow, newFlow);
            oldStepVm.Step.Condition.Kind = ConditionKind.OperatingSystem64Bit;
            Assert.Equal(0, oldStepEvents);

            // Removing a detection rule detaches it from model PropertyChanged notifications.
            vm.Navigate<DetectionPageViewModel>();
            var detection = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage).Detection;
            var removedRuleVm = detection.SelectedRule!;
            var removedRuleEvents = 0;
            removedRuleVm.PropertyChanged += (_, _) => removedRuleEvents++;
            detection.RemoveRuleCommand.Execute(removedRuleVm);
            removedRuleVm.Rule.ProductCode = "{11111111-1111-1111-1111-111111111111}";
            Assert.Equal(0, removedRuleEvents);

            // Closing the project clears StagePillText and stops BuildPageViewModel's polling timer.
            vm.Navigate<BuildPageViewModel>();
            Assert.NotEmpty(vm.StagePillText);
            Assert.True(platform.Timers.Count(t => t.IsRunning) >= 2);
            vm.Session!.Project.Notes = string.Empty;
            vm.Session.Save(Path.Combine(work, "Clean.pwproj"));
            await vm.CloseProjectCommand.ExecuteAsync(null);
            Assert.Null(vm.Session);
            Assert.Equal(string.Empty, vm.StagePillText);

            // Disposing MainWindowViewModel stops all timers cleanly.
            vm.Dispose();
            Assert.DoesNotContain(platform.Timers, t => t.IsRunning);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public async Task OverviewReactsToMissingSandboxFilesScriptExportHandlesErrorsAndSettingsGuardsBusy()
    {
        var (work, _, settings, dialogs, vm) = CreateHarness();
        try
        {
            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);
            vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);
            vm.Navigate<OverviewPageViewModel>();
            var overview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);

            dialogs.SavePath = Path.Combine(work, "Projects", "Agent.pwproj");
            await overview.ContinueCommand.ExecuteAsync(null);
            Assert.Equal("test", overview.Next.Key);

            // Removing Sandbox files outside Packwright updates Overview as soon as it is shown again.
            vm.Navigate<SettingsPageViewModel>();
            var launcher = Path.Combine(overview.Build.OutputPath!, "Sandbox", SandboxConfig.FileName(TestScenario.Lifecycle));
            File.Delete(launcher);
            vm.Navigate<OverviewPageViewModel>();
            await SourcesCheckedAsync(overview);
            Assert.Equal("build", overview.Next.Key);
            Assert.True(overview.Next.Attention);

            // Script export reports IO errors via dialog instead of throwing.
            vm.GoToSection("script");
            var scriptHub = Assert.IsType<DeploymentHubViewModel>(vm.CurrentPage);
            Assert.Equal(DeploymentHubTab.Script, scriptHub.SelectedTab);
            var script = scriptHub.Script;
            dialogs.SavePath = work; // Existing directory cannot be overwritten as a file.
            await script.ExportCommand.ExecuteAsync(null);
            Assert.Contains(dialogs.Asked, a => a.Title == "Couldn't save the file");

            // Settings commands disable while busy and Toolkit validation issues navigate to Settings.
            vm.SettingsPage.IsBusy = true;
            Assert.False(vm.SettingsPage.CheckReleasesCommand.CanExecute(null));
            Assert.False(vm.SettingsPage.ImportZipCommand.CanExecute(null));
            Assert.False(vm.SettingsPage.ImportFolderCommand.CanExecute(null));
            Assert.False(vm.SettingsPage.DownloadCommand.CanExecute(null));
            vm.SettingsPage.IsBusy = false;

            vm.GoTo(new ValidationIssue(IssueSeverity.Error, IssueArea.Toolkit, "Toolkit missing."));
            Assert.Same(vm.SettingsPage, vm.CurrentPage);

            // ForgetRecent matches Windows paths case-insensitively.
            var recentPath = Path.Combine(work, "Projects", "Agent.pwproj");
            settings.RecentProjects.Clear();
            settings.RecentProjects.Add(recentPath.ToUpperInvariant());
            vm.Home.RefreshRecent();
            var recent = Assert.Single(vm.Home.Recent);
            vm.Home.ForgetRecentCommand.Execute(new RecentProjectViewModel(recent.Path.ToLowerInvariant(), vm.Home));
            Assert.Empty(vm.Home.Recent);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public void InstallerPageOrganisesOptionsByScopeSupportsCrossScopeSearchAndKeepsChecksCollapsedInAdvancedMode()
    {
        var (work, _, _, _, vm) = CreateHarness();
        try
        {
            var exe = Path.Combine(work, "CitrixWorkspaceFullInstaller_x64.exe");
            File.WriteAllBytes(exe, new byte[4096]);
            var analysis = new InstallerAnalysis
            {
                Kind = InstallerKind.Exe,
                Framework = InstallerFramework.CitrixSetup,
                Confidence = Confidence.High,
                FileName = Path.GetFileName(exe),
                ProductName = "Citrix Workspace",
                ProductVersion = "26.10.0",
                Manufacturer = "Citrix Systems, Inc.",
                KnownApp = "Citrix Workspace",
                SilentInstallArgs = "/silent",
                SilentUninstallArgs = "/silent /uninstall",
                Evidence = ["It contains TrolleyExpress.", "Matches Citrix Workspace."],
                SwitchCandidates =
                [
                    new SwitchCandidate { Install = "/silent", Uninstall = "/silent /uninstall", Source = SwitchSource.KnownApp, Confidence = Confidence.High, Reason = "Recorded for Citrix Workspace." },
                    new SwitchCandidate { Install = "/silent /noreboot", Uninstall = "/silent /noreboot /uninstall", Source = SwitchSource.PackedHelp, Confidence = Confidence.Medium, Reason = "Usage text lists these." },
                ],
                Winget = new WingetFinding { CheckedUtc = DateTime.UtcNow, Found = false, Problem = "No entry." },
                Options = new OptionFinding
                {
                    CheckedUtc = DateTime.UtcNow,
                    FilesInside = 116,
                    FilesRead = ["Localized_en.xml", "CWAInstaller.dll", "AuthManager.msi", "SelfServicePlugin.msi"],
                    PassesMsiProperties = true,
                    Msis =
                    [
                        new PackedMsi { File = "AuthManager.msi", ProductName = "Citrix Authentication Manager" },
                        new PackedMsi { File = "SelfServicePlugin.msi", ProductName = "SelfServicePlugin" },
                    ],
                    Options =
                    [
                        new InstallerOption { Name = "includeSSON", Prefix = "/", Kind = OptionKind.Flag, Origin = OptionOrigin.Help, Label = "Include single sign-on", Description = "Installs the single sign-on component.", FoundIn = ["Localized_en.xml"] },
                        new InstallerOption
                        {
                            Name = "EnableCEIP", Prefix = "/", Kind = OptionKind.Value, Origin = OptionOrigin.Help, Label = "CEIP",
                            Description = "Enables or disables CEIP.", Default = "true", FoundIn = ["Localized_en.xml"],
                            Choices = [new OptionChoice { Value = "true", Label = "Turn on (true)" }, new OptionChoice { Value = "false", Label = "Turn off (false)" }],
                        },
                        new InstallerOption { Name = "INSTALLDIR", Prefix = string.Empty, Kind = OptionKind.Value, Origin = OptionOrigin.Help, Label = "Install folder", Example = @"C:\myfolder", FoundIn = ["Localized_en.xml"] },
                        new InstallerOption
                        {
                            Name = "InstallMSTeamsPlugin", Prefix = "/", Kind = OptionKind.Value, Origin = OptionOrigin.Code, Label = "Microsoft Teams plug-in",
                            Description = "CWAInstaller.dll checks this option for Y or N.", FoundIn = ["CWAInstaller.dll"],
                            Choices = [new OptionChoice { Value = "Y", Label = "Install (Y)" }, new OptionChoice { Value = "N", Label = "Don't install (N)" }],
                        },
                        new InstallerOption
                        {
                            Name = "InstallZoomPlugin", Prefix = "/", Kind = OptionKind.Value, Origin = OptionOrigin.Code, Label = "Zoom plug-in",
                            Description = "CWAInstaller.dll checks this option for Y or N.", FoundIn = ["CWAInstaller.dll"],
                            Choices = [new OptionChoice { Value = "Y", Label = "Install (Y)" }, new OptionChoice { Value = "N", Label = "Don't install (N)" }],
                        },
                        new InstallerOption
                        {
                            Name = "ENABLE_AUTH_CACHE", Prefix = string.Empty, Kind = OptionKind.Value, Origin = OptionOrigin.Msi, Label = "Auth cache",
                            Description = "A setting of AuthManager.msi, which is TRUE unless you change it.", Default = "TRUE", FoundIn = ["AuthManager.msi"],
                            Choices = [new OptionChoice { Value = "TRUE", Label = "Turn on (TRUE)" }, new OptionChoice { Value = "FALSE", Label = "Turn off (FALSE)" }],
                        },
                        new InstallerOption
                        {
                            Name = "STORE_URL", Prefix = string.Empty, Kind = OptionKind.Value, Origin = OptionOrigin.Msi, Label = "Store URL",
                            Description = "A setting of SelfServicePlugin.msi, empty unless you set it.", FoundIn = ["SelfServicePlugin.msi"],
                        },
                    ],
                },
            };

            var project = ProjectFactory.CreateEmpty();
            ProjectFactory.AddInstaller(project, exe, analysis, populateMetadata: true);
            vm.OpenSession(project, null);
            vm.GoToSection("installer");
            var page = Assert.IsType<InstallerHubViewModel>(vm.CurrentPage).Installer;

            // Evidence disclosure starts collapsed and toggles on demand.
            Assert.False(page.ShowsEvidence);
            page.ToggleEvidenceCommand.Execute(null);
            Assert.True(page.ShowsEvidence);

            // Tabs separate Installer, MSI packages and Changed.
            Assert.True(page.ShowsOptionSearch);
            Assert.True(page.ShowsOptionTabs);
            Assert.Equal(OptionScope.Installer, page.SelectedOptionScope);
            Assert.Equal(["Installer (5)", "MSI packages (2)", "Changed"], page.OptionTabs.Select(t => t.Text));

            // Installer tab separates documented help options from setup code options, suppressing mechanical boilerplate inline.
            Assert.Equal(["From the installer's help", "Found in setup code"], page.VisibleOptionGroups.Select(g => g.Title));
            var ceip = page.MainOptions.Single(r => r.Option.Name == "EnableCEIP");
            var teams = page.MainOptions.Single(r => r.Option.Name == "InstallMSTeamsPlugin");
            var auth = page.MsiOptions.Single(r => r.Option.Name == "ENABLE_AUTH_CACHE");
            Assert.True(ceip.HasDisplayDescription);
            Assert.False(teams.HasDisplayDescription);
            Assert.Contains("CWAInstaller.dll", teams.SourceTooltip, StringComparison.Ordinal);
            Assert.False(auth.HasDisplayDescription);
            Assert.Contains("Citrix Authentication Manager", auth.SourceTooltip, StringComparison.Ordinal);

            // Editing an option updates ActiveOptions and tab counts without replacing VisibleOptionGroups in place.
            var groupsBeforeEdit = page.VisibleOptionGroups;
            ceip.Selected = ceip.Items.Single(i => i.Value == "false");
            var sso = page.MainOptions.Single(r => r.Option.Name == "includeSSON");
            sso.IsOn = true;
            Assert.Same(groupsBeforeEdit, page.VisibleOptionGroups);
            Assert.Equal(["/includeSSON", "/EnableCEIP=false"], page.ActiveOptions.Select(r => r.ActiveToken));
            Assert.Null(sso.Selected);
            Assert.Equal(string.Empty, sso.Text);
            Assert.False(ceip.IsOn);
            Assert.Equal(string.Empty, ceip.Text);
            Assert.True(ceip.CanReset);
            Assert.False(sso.CanReset);
            Assert.Equal("Changed (2)", page.OptionTabs.Single(t => t.Scope == OptionScope.Changed).Text);

            // MSI tab groups by MSI package and prefers the MSI ProductName when it differs from the filename.
            page.SelectedOptionScope = OptionScope.Msi;
            Assert.True(page.ShowsMsiNotice);
            Assert.False(page.IsMsiPassThroughUncertain);
            Assert.Equal(["Citrix Authentication Manager", "SelfServicePlugin.msi"], page.VisibleOptionGroups.Select(g => g.Title));
            Assert.Equal("AuthManager.msi", page.VisibleOptionGroups[0].Subtitle);
            Assert.Equal(string.Empty, page.VisibleOptionGroups[1].Subtitle);

            // Search scans across Help, Code and MSI simultaneously (including MSI product names and switch names).
            page.OptionSearch = "authentication";
            Assert.True(page.IsSearchingOptions);
            Assert.False(page.ShowsOptionTabs);
            Assert.Same(auth, Assert.Single(Assert.Single(page.VisibleOptionGroups).Items));

            page.OptionSearch = "teams plug";
            Assert.Same(teams, Assert.Single(Assert.Single(page.VisibleOptionGroups).Items));

            page.OptionSearch = "nonexistent-option";
            Assert.True(page.ShowsOptionEmptyState);
            Assert.Empty(page.VisibleOptionGroups);

            page.ClearOptionSearchCommand.Execute(null);
            Assert.False(page.IsSearchingOptions);
            Assert.Equal(OptionScope.Msi, page.SelectedOptionScope);

            // Changed tab focuses purely on modified options; Reset and ClearAll keep the base silent switch.
            page.SelectedOptionScope = OptionScope.Changed;
            Assert.Equal(2, Assert.Single(page.VisibleOptionGroups).Items.Count);
            page.ResetOptionCommand.Execute(ceip);
            Assert.Equal("/silent /includeSSON", page.InstallArguments);
            Assert.Single(Assert.Single(page.VisibleOptionGroups).Items);

            page.ClearAllOptionsCommand.Execute(null);
            Assert.Equal("/silent", page.InstallArguments);
            Assert.Empty(page.ActiveOptions);
            Assert.True(page.ShowsOptionEmptyState);

            // Small option sets hide search and tabs, and MSI-only sets select the MSI scope automatically.
            analysis.Options = new OptionFinding
            {
                CheckedUtc = DateTime.UtcNow,
                Options = [auth.Option],
            };
            page.OnProjectChanged();
            Assert.False(page.ShowsOptionSearch);
            Assert.False(page.ShowsOptionTabs);
            Assert.Equal(OptionScope.Msi, page.SelectedOptionScope);
            Assert.Same(auth.Option, Assert.Single(Assert.Single(page.VisibleOptionGroups).Items).Option);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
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

    [Fact]
    public void ApplicationAndExperiencePagesUseCleanDialogTitleSubtitleAndReadOnlyArchitecture()
    {
        var (work, _, _, _, vm) = CreateHarness(withToolkit: true);
        try
        {
            var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi).WithProgressWindow();
            project.App.Vendor = "Citrix Systems";
            project.App.Name = "Citrix Workspace";
            project.App.Version = "26.10.0";
            project.Toolkit.CompanyName = string.Empty;
            vm.OpenSession(project, null);

            vm.GoToSection("application");
            var detailsOverview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);
            Assert.Equal(OverviewTab.Details, detailsOverview.SelectedTab);
            var appPage = detailsOverview.Application;
            Assert.Equal("64-bit (x64)", appPage.ArchitectureDisplay);
            Assert.Equal("Citrix Workspace", appPage.DefaultTitle);

            project.App.Name = "Workspace App";
            Assert.Equal("Workspace App", appPage.DefaultTitle);
            project.App.Name = "Citrix Workspace";

            vm.Navigate<ExperiencePageViewModel>();
            var experiencePage = Assert.IsType<ExperiencePageViewModel>(vm.CurrentPage);
            Assert.Equal("Citrix Workspace", experiencePage.Preview.AppTitle);
            Assert.Equal("Version 26.10.0 · Installation", experiencePage.Preview.Subtitle);
            Assert.True(experiencePage.Preview.ShowProgress);
            Assert.Equal("Progress window · Bottom right", experiencePage.Preview.ProgressHeading);
            Assert.False(experiencePage.Preview.ProgressIsIndeterminate);
            Assert.Equal(64, experiencePage.Preview.ProgressPercent);
            Assert.Equal("Installing… 64%", experiencePage.Preview.ProgressMessage);
            Assert.Equal("Copying new files", experiencePage.Preview.ProgressDetail);

            project.Experience.InstallProgress.LiveProgress = false;
            Assert.True(experiencePage.Preview.ProgressIsIndeterminate);
            Assert.Equal("Installing…", experiencePage.Preview.ProgressMessage);
            Assert.Equal("This window closes automatically when finished.", experiencePage.Preview.ProgressDetail);
            project.Experience.InstallProgress.LiveProgress = true;

            experiencePage.SelectedProgressLocation = experiencePage.ProgressLocations.First(l => l.Value == "TopRight");
            Assert.Equal("TopRight", project.Experience.InstallProgress.WindowLocation);
            Assert.Equal("Progress window · Top right", experiencePage.Preview.ProgressHeading);

            project.Toolkit.CompanyName = "Contoso IT";
            vm.RefreshSession(force: true);
            Assert.Equal("Contoso IT · Version 26.10.0 · Installation", experiencePage.Preview.Subtitle);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public async Task CentralAppIconSyncsAcrossPagesPreviewAndToolkitSettings()
    {
        var (work, _, _, dialogs, vm) = CreateHarness(withToolkit: true);
        try
        {
            var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
            var png = Path.Combine(work, "contoso.png");
            var txt = Path.Combine(work, "readme.txt");
            File.Copy(Path.Combine(TestPaths.ToolkitTemplate, "Assets", "AppIcon.png"), png);
            File.WriteAllText(txt, "not an image");
            vm.OpenSession(project, null);

            vm.Navigate<OverviewPageViewModel>();
            var overview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);
            Assert.False(overview.AppIcon.HasIcon);
            Assert.False(overview.AppIcon.HasPreview);

            // Dropping an unsupported file is rejected with a helpful toast.
            Assert.False(overview.AppIcon.TrySetPath(txt));
            Assert.Equal("Choose a PNG or JPG image.", vm.Toast);
            Assert.False(overview.AppIcon.HasIcon);

            // Choosing a PNG via Browse updates Overview, Application, Experience, Intune and Script together.
            dialogs.InstallerPath = png;
            await overview.AppIcon.BrowseCommand.ExecuteAsync(null);
            Assert.Equal(png, project.App.IconPath);
            Assert.True(overview.AppIcon.HasIcon);
            Assert.True(overview.AppIcon.HasPreview);
            Assert.Equal(png, overview.AppIcon.PreviewPath);
            Assert.Equal("contoso.png", overview.AppIcon.StatusText);

            vm.GoToSection("application");
            var appPage = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage).Application;
            Assert.Same(overview.AppIcon, appPage.AppIcon);

            vm.Navigate<ExperiencePageViewModel>();
            var expPage = Assert.IsType<ExperiencePageViewModel>(vm.CurrentPage);
            Assert.Same(overview.AppIcon, expPage.AppIcon);
            Assert.Equal("contoso.png", expPage.AppIcon.DialogTitleText);
            Assert.Equal("Shared with Company Portal", expPage.AppIcon.DialogSummaryText);

            vm.GoToSection("intune");
            var intunePage = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage).Intune;
            Assert.Same(overview.AppIcon, intunePage.AppIcon);
            intunePage.EditDetailsCommand.Execute(null);
            var editedOverview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);
            Assert.Equal(OverviewTab.Details, editedOverview.SelectedTab);

            vm.GoToSection("script");
            var scriptPage = Assert.IsType<DeploymentHubViewModel>(vm.CurrentPage).Script;
            scriptPage.SelectedFile = scriptPage.Files.Single(f => f.Kind == GeneratedFileKind.Settings);
            Assert.Contains(@"Assets.Logo = '..\Assets\Logo.png'", scriptPage.Text);
            Assert.Contains(@"Assets.LogoDark = '..\Assets\Logo.png'", scriptPage.Text);

            // Deleting the file on disk surfaces a problem state on refresh.
            File.Delete(png);
            overview.AppIcon.Refresh();
            Assert.Contains("can't be found", overview.AppIcon.ProblemText);
            Assert.True(overview.AppIcon.HasProblem);
            Assert.False(overview.AppIcon.HasPreview);

            // Clearing removes the icon everywhere.
            overview.AppIcon.ClearCommand.Execute(null);
            Assert.Equal(string.Empty, project.App.IconPath);
            Assert.False(overview.AppIcon.HasIcon);
            Assert.False(overview.AppIcon.HasProblem);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public void SixHubNavigationRoutesDeepLinksAggregatesBadgesAndCoordinatesWorkspaceHeaderAndBusyLock()
    {
        var (work, _, _, _, vm) = CreateHarness(withToolkit: true);
        try
        {
            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);
            var project = ProjectFactory.CreateFromInstaller(msi);
            vm.OpenSession(project, null);
            vm.Navigate<OverviewPageViewModel>();

            // Stable 6-hub model: 5 Package + 1 Deliver + 4 Footer (Start, Packages, Remediations, Settings).
            Assert.Equal(["Overview", "Installer & files", "Deployment", "User experience", "Intune & detection"],
                vm.PackageItems.Select(i => i.Title).ToArray());
            Assert.Equal(["Build & test"], vm.OutputItems.Select(i => i.Title).ToArray());
            Assert.Equal(["Start", "Packages", "Remediations", "Settings"], vm.ToolItems.Select(i => i.Title).ToArray());

            // Overview keeps stable PackageRow instances updated in-place across refreshes.
            var overview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);
            var rowsBefore = overview.Rows.ToArray();
            project.App.Version = "2.4.2";
            vm.RefreshSession(force: true);
            for (var i = 0; i < rowsBefore.Length; i++)
            {
                Assert.Same(rowsBefore[i], overview.Rows[i]);
            }

            // Deep-link section routing opens the exact hub and sub-tab.
            vm.GoToSection("files");
            var installerHub = Assert.IsType<InstallerHubViewModel>(vm.CurrentPage);
            Assert.Equal(InstallerHubTab.Files, installerHub.SelectedTab);

            vm.GoToSection("repair");
            var deploymentHub = Assert.IsType<DeploymentHubViewModel>(vm.CurrentPage);
            Assert.Equal(DeploymentHubTab.Repair, deploymentHub.SelectedTab);

            vm.GoToSection("script");
            Assert.Same(deploymentHub, vm.CurrentPage);
            Assert.Equal(DeploymentHubTab.Script, deploymentHub.SelectedTab);

            vm.GoToSection("remediation");
            var intuneHub = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage);
            Assert.Equal(IntuneHubTab.Remediation, intuneHub.SelectedTab);

            vm.GoToSection("publish");
            var buildPage = Assert.IsType<BuildPageViewModel>(vm.CurrentPage);
            Assert.Equal(BuildTab.Publish, buildPage.SelectedTab);

            // Multi-area badge aggregation sums errors across child deployment areas and updates workspace header.
            project.Install.Main[0].Set("FilePath", string.Empty);
            project.Uninstall.Main[0].Set("ProductCode", "not-a-guid");
            vm.RefreshSession(force: true);

            var deploymentNav = vm.PackageItems.Single(n => n.Page == deploymentHub);
            Assert.True(deploymentNav.ErrorCount >= 2);
            Assert.Equal("Error", vm.StagePillTone);
            Assert.Contains("problem", vm.StagePillText, StringComparison.Ordinal);

            // GoTo(ValidationIssue) drills into the exact hub, sub-tab and offending step/rule/file.
            var uninstallError = vm.Session!.Issues.First(i => i.Area == IssueArea.Uninstall && i.Severity == IssueSeverity.Error);
            vm.GoTo(uninstallError);
            Assert.Same(deploymentHub, vm.CurrentPage);
            Assert.Equal(DeploymentHubTab.Uninstall, deploymentHub.SelectedTab);
            Assert.Same(uninstallError.Step, deploymentHub.Uninstall.SelectedStep?.Step);

            // Shared toolkit busy lock prevents concurrent toolkit mutations.
            Assert.True(vm.SettingsPage.TryEnterBusy());
            Assert.False(vm.SettingsPage.TryEnterBusy());
            Assert.True(vm.SettingsPage.IsBusy);
            vm.SettingsPage.ExitBusy();
            Assert.False(vm.SettingsPage.IsBusy);

            // Stale AppIconViewModel ignores path mutations after switching sessions.
            var oldIcon = overview.AppIcon;
            var png = Path.Combine(work, "icon.png");
            File.Copy(Path.Combine(TestPaths.ToolkitTemplate, "Assets", "AppIcon.png"), png);
            vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);
            Assert.False(oldIcon.TrySetPath(png));
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public void AppSettingsLoadsAndSavesInTheChosenStorageFolder()
    {
        var work = TestPaths.NewTempDirectory();
        try
        {
            var folder = Path.Combine(work, "LocalState");
            var settings = AppSettings.Load(folder);
            Assert.Equal(folder, settings.StorageFolder);

            settings.Author = "Jordan";
            settings.Company = "Contoso";
            settings.Theme = "Dark";
            settings.AddRecentProject(Path.Combine(work, "Agent.pwproj"));

            var savedFile = Path.Combine(folder, "settings.json");
            Assert.True(File.Exists(savedFile));

            var reloaded = AppSettings.Load(folder);
            Assert.Equal(folder, reloaded.StorageFolder);
            Assert.Equal("Jordan", reloaded.Author);
            Assert.Equal("Contoso", reloaded.Company);
            Assert.Equal("Dark", reloaded.Theme);
            Assert.Single(reloaded.RecentProjects);
        }
        finally
        {
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public async Task RemediationOnlyWorkflowCreatesEditsSavesExportsAndConvertsWithoutAToolkit()
    {
        var (work, _, _, dialogs, vm) = CreateHarness(withToolkit: false);
        try
        {
            await vm.NewRemediationCommand.ExecuteAsync(null);
            Assert.True(vm.IsRemediationOnly);
            Assert.Equal("Remediation", vm.PackageSectionHeader);
            Assert.Equal(2, vm.PackageItems.Count());
            Assert.False(vm.HasOutputItems);

            var remediation = Assert.IsType<IntunePageViewModel>(vm.CurrentPage);
            Assert.True(remediation.IsRemediationOnly);
            Assert.False(remediation.CanExportRemediation);
            Assert.False(remediation.ShowSandboxTestCta);
            Assert.True(remediation.ShowCleanupLink);

            // Fill in the target app directly on the Removal remediation page.
            remediation.Project.App.Vendor = "Fabrikam";
            remediation.Project.App.Name = "Notes";
            remediation.RemovalDisplayName = "Fabrikam Notes";
            remediation.RemovalUninstallArgs = "/S";
            remediation.RemovalProcesses = "FabrikamNotes, NotesHelper";
            vm.RefreshSession(force: true);

            Assert.True(remediation.RemovalCanFind);
            Assert.True(remediation.CanExportRemediation);
            Assert.Equal("Ready to export", vm.StagePillText);
            Assert.Contains(remediation.RemovalSummary, line => line.Contains("Fabrikam Notes", StringComparison.Ordinal));
            Assert.Contains(remediation.RemovalSummary, line => line.Contains("FabrikamNotes.exe", StringComparison.Ordinal));

            // Uninstall & cleanup page only offers remediation-supported step types and syncs with the model.
            remediation.OpenUninstallStepsCommand.Execute(null);
            var flow = Assert.IsType<FlowPageViewModel>(vm.CurrentPage);
            Assert.Equal("Uninstall & cleanup", flow.Title);
            Assert.Single(flow.Phases[1].Steps);
            var paletteIds = flow.Palette.Groups.SelectMany(g => g.Items).Select(i => i.Definition.Id).Order().ToArray();
            Assert.Equal(["msi", "remove-leftovers", "uninstall-app"], paletteIds);

            flow.AddStep(StepCatalog.Find("remove-leftovers")!, flow.Phases[2]);
            flow.SelectedStep!.Step.Set("Folders", @"C:\ProgramData\Fabrikam\Notes");
            vm.GoToSection("remediation");
            Assert.Contains(remediation.RemovalSummary, line => line.Contains("1 folder", StringComparison.Ordinal));

            // Export remediation scripts directly from PrimaryCta without a toolkit.
            var firstExport = Path.Combine(work, "Export1");
            dialogs.FolderPath = firstExport;
            await vm.PrimaryCtaCommand.ExecuteAsync(null);
            Assert.True(remediation.HasExportedRemediation);
            Assert.True(remediation.ExportedMatchesCurrent);
            Assert.Equal("Exported", vm.StagePillText);
            Assert.True(vm.ShowQuickArchive);
            Assert.True(File.Exists(Path.Combine(firstExport, Core.Generation.RemovalRemediation.DetectionFile)));
            Assert.True(File.Exists(Path.Combine(firstExport, Core.Generation.RemovalRemediation.RemediationFile)));
            Assert.True(File.Exists(Path.Combine(firstExport, Core.Generation.RemovalRemediation.PublishFile)));
            Assert.True(File.Exists(Path.Combine(firstExport, Core.Generation.RemovalRemediation.ReadmeFile)));

            // Editing marks the earlier export out of date; exporting over an unrelated folder asks first.
            remediation.RemovalProcesses = "FabrikamNotes";
            vm.RefreshSession(force: true);
            Assert.True(remediation.ExportedOutOfDate);
            Assert.Equal("Export again", vm.StagePillText);

            var secondExport = Path.Combine(work, "Export2");
            Directory.CreateDirectory(secondExport);
            File.WriteAllText(Path.Combine(secondExport, Core.Generation.RemovalRemediation.DetectionFile), "# previous");
            dialogs.FolderPath = secondExport;
            dialogs.AskResult = 0; // Replace
            await remediation.ExportRemediationCommand.ExecuteAsync(null);
            Assert.Contains(dialogs.Asked, q => q.Title.Contains("Replace existing remediation files", StringComparison.Ordinal));
            Assert.Equal(secondExport, remediation.ExportedRemediationPath);
            Assert.True(remediation.ExportedMatchesCurrent);

            // Save and reopen keeps remediation-only mode and lands directly on Removal remediation.
            dialogs.SavePath = Path.Combine(work, "Remove-Notes.pwproj");
            Assert.True(await vm.SaveAsync());
            await vm.CloseProjectCommand.ExecuteAsync(null);
            await vm.OpenProjectAsync(dialogs.SavePath);

            Assert.True(vm.IsRemediationOnly);
            var reopened = Assert.IsType<IntunePageViewModel>(vm.CurrentPage);
            Assert.Equal("Fabrikam Notes", reopened.RemovalDisplayName);
            Assert.Equal("/S", reopened.RemovalUninstallArgs);
            Assert.Equal("FabrikamNotes", reopened.RemovalProcesses);

            // Reading an installer extracts MSI codes and allows converting to a full Intune package later.
            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);
            await reopened.ReadInstallerFromPathAsync(msi);
            Assert.True(reopened.HasReadInstaller);
            Assert.Equal("ContosoAgent-2.4.1-x64.msi", reopened.ReadInstallerName);
            Assert.Contains(reopened.RemovalSummary, line => line.Contains("MSI upgrade code", StringComparison.Ordinal));

            vm.ConvertToPackageCommand.Execute(null);
            Assert.False(vm.IsRemediationOnly);
            Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);
            Assert.Equal(5, vm.PackageItems.Count());
            Assert.Single(vm.OutputItems);
            Assert.NotEmpty(vm.Session!.Project.Install.Main);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public async Task InstallerPackageCanExportRemediationStandaloneWithoutAToolkitOrFullBuild()
    {
        var (work, _, _, dialogs, vm) = CreateHarness(withToolkit: false);
        try
        {
            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);
            vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);

            vm.GoToSection("remediation");
            var hub = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage);
            Assert.Equal(IntuneHubTab.Remediation, hub.SelectedTab);
            Assert.True(hub.Intune.CanExportRemediation);

            var exportDir = Path.Combine(work, "StandaloneRemediation");
            dialogs.FolderPath = exportDir;
            await hub.Intune.ExportRemediationCommand.ExecuteAsync(null);

            Assert.True(hub.Intune.HasExportedRemediation);
            Assert.True(hub.Intune.ExportedMatchesCurrent);
            var detect = File.ReadAllText(Path.Combine(exportDir, Core.Generation.RemovalRemediation.DetectionFile));
            Assert.Contains("D4C3B2A1F6E5B8A4C9D0E1F2A3B4C5D6", detect, StringComparison.Ordinal);

            // Publish tab also recognises the standalone export without needing a full .intunewin build.
            vm.GoToSection("publish");
            var build = Assert.IsType<BuildPageViewModel>(vm.CurrentPage);
            Assert.False(build.CanPublish);
            Assert.True(build.HasRemediationFiles);
            Assert.True(build.CanPublishRemediation);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public async Task InstallerDroppedForRemediationOnlyInspectsAndExportsWithoutAToolkit()
    {
        var (work, _, _, dialogs, vm) = CreateHarness(withToolkit: false);
        try
        {
            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);

            await vm.Home.OpenDroppedForRemediationAsync(msi);
            Assert.True(vm.IsRemediationOnly);
            Assert.Equal("Remediation", vm.PackageSectionHeader);
            Assert.Equal(2, vm.PackageItems.Count());
            Assert.False(vm.HasOutputItems);

            var remediation = Assert.IsType<IntunePageViewModel>(vm.CurrentPage);
            Assert.True(remediation.HasReadInstaller);
            Assert.Equal("ContosoAgent-2.4.1-x64.msi", remediation.ReadInstallerName);
            Assert.Equal("Installer & matching", remediation.AppCardHeading);
            Assert.Equal("Change installer…", remediation.ReadInstallerButtonLabel);
            Assert.True(remediation.CanExportRemediation);
            Assert.Equal("Ready to export", vm.StagePillText);
            Assert.Contains(remediation.RemovalSummary, line => line.Contains("MSI upgrade code", StringComparison.Ordinal));

            var exportDir = Path.Combine(work, "MsiRemediation");
            dialogs.FolderPath = exportDir;
            await vm.PrimaryCtaCommand.ExecuteAsync(null);
            Assert.True(remediation.HasExportedRemediation);
            Assert.Equal("Exported", vm.StagePillText);
            Assert.Contains("D4C3B2A1F6E5B8A4C9D0E1F2A3B4C5D6",
                File.ReadAllText(Path.Combine(exportDir, Core.Generation.RemovalRemediation.DetectionFile)), StringComparison.Ordinal);

            // Picking an installer via NewRemediationFromInstallerCommand also opens in remediation-only mode.
            var exe = Path.Combine(work, "FabrikamNotes-5.2.0-setup.exe");
            File.Copy(TestPaths.NsisExe, exe);
            dialogs.InstallerPath = exe;
            dialogs.AskResult = 1; // Don't save previous unsaved remediation
            await vm.NewRemediationFromInstallerCommand.ExecuteAsync(null);
            var exeRem = Assert.IsType<IntunePageViewModel>(vm.CurrentPage);
            Assert.True(vm.IsRemediationOnly);
            Assert.Equal("FabrikamNotes-5.2.0-setup.exe", exeRem.ReadInstallerName);
            exeRem.SkipInstallerChecksCommand.Execute(null);
            Assert.False(exeRem.IsCheckingInstaller);
            Assert.Equal("Fabrikam Notes", exeRem.RemovalDisplayName);
            Assert.True(exeRem.CanExportRemediation);

            // Clearing the read installer resets generated rules cleanly and surfaces missing-publisher warnings when editing manually.
            exeRem.ClearReadInstallerCommand.Execute(null);
            Assert.False(exeRem.HasReadInstaller);
            Assert.False(exeRem.RemovalCanFind);
            Assert.Empty(exeRem.Project.Detection.Rules);
            exeRem.Project.App.Vendor = string.Empty;
            exeRem.RemovalDisplayName = "Fabrikam Notes";
            Assert.Contains(exeRem.RemediationIssues, i => i.IsWarning && i.Message.Contains("publisher", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public async Task SwitchingRemediationScopeSeparatesLibraryFoldersClearsImeRestartAndNeverOverwritesOtherScopeInIntune()
    {
        const string userScriptId = "6c2a0f41-3b7e-4f0e-9a51-2d7f9b8e4c10";
        var (work, _, settings, dialogs, vm) = CreateHarness();
        try
        {
            settings.RemediationsFolder = Path.Combine(work, "Remediations");
            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);
            var project = ProjectFactory.CreateFromInstaller(msi);
            project.Intune.RemovalScope = RemovalScope.InstalledByUsers;
            project.Intune.RestartIntuneAfterRemoval = true;

            vm.OpenSession(project, null);
            vm.GoToSection("remediation");
            var intune = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage).Intune;

            var launches = new List<PublishLaunch>();
            vm.PublishRunner = (launch, _) =>
            {
                launches.Add(launch);
                File.WriteAllText(launch.ResultPath, PresentationUiImprovementTests.RemediationResultJson(userScriptId, launch.Command.Contains("-UpdateScriptId", StringComparison.Ordinal)));
                return Task.FromResult(0);
            };

            dialogs.FolderPath = Path.Combine(work, "UserExport");
            await intune.ExportRemediationCommand.ExecuteAsync(null);
            await intune.PublishRemediationCommand.ExecuteAsync(null);
            Assert.Single(launches);
            Assert.True(intune.HasPreviousRemediation);

            // Switching to Every copy disables IME restart, separates the library folder, and does NOT auto-PATCH the user-profile remediation in Intune.
            intune.RemovesEveryCopy = true;
            Assert.False(intune.Intune.RestartIntuneAfterRemoval);
            Assert.False(intune.HasPreviousRemediation);
            Assert.Equal(".\\Publish-Remediation.ps1", intune.RemediationPublishCommandText);

            dialogs.FolderPath = Path.Combine(work, "AllExport");
            await intune.ExportRemediationCommand.ExecuteAsync(null);
            Assert.Single(launches);
            Assert.Equal(2, Directory.GetDirectories(settings.RemediationsFolder).Length);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }
}
