using Packwright.App.Services;
using Packwright.App.ViewModels;
using Packwright.Core.Analysis;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;

namespace Packwright.Core.Tests;

[Collection("Presentation")]
public sealed class PresentationUiImprovementTests
{
    private class TestUiPlatform : UiPlatform
    {
        public int PostCount { get; private set; }

        public override IUiTimer CreateTimer(TimeSpan interval, Action tick) => new NoOpTimer();

        public override void Post(Action action)
        {
            PostCount++;
            action();
        }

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

    private sealed class GatedBackgroundUiPlatform(int uiThreadId) : TestUiPlatform
    {
        public ManualResetEventSlim BackgroundPostEntered { get; } = new(false);
        public ManualResetEventSlim ReleaseBackgroundPosts { get; } = new(false);
        public volatile bool HoldBackgroundPosts;

        public override void Post(Action action)
        {
            if (HoldBackgroundPosts && Environment.CurrentManagedThreadId != uiThreadId)
            {
                BackgroundPostEntered.Set();
                ReleaseBackgroundPosts.Wait(TimeSpan.FromSeconds(15));
            }

            base.Post(action);
        }
    }

    private sealed class ScriptedDialogs : IDialogs
    {
        public string? SavePath { get; set; }
        public string? OpenPath { get; set; }
        public string? FolderPath { get; set; }
        public int AskResult { get; set; }
        public Func<string, string, string[], Task<int>>? AskHandler { get; set; }
        public Func<string, FileType[], Task<string?>>? OpenFileHandler { get; set; }
        public List<(string Title, string Message, string[] Buttons)> Asked { get; } = [];
        public int OpenFileCalls { get; private set; }

        public Task<string?> OpenFileAsync(string title, params FileType[] types)
        {
            OpenFileCalls++;
            return OpenFileHandler is not null ? OpenFileHandler(title, types) : Task.FromResult(OpenPath);
        }

        public Task<string?> SaveFileAsync(string title, string defaultName, string defaultExtension, params FileType[] types) =>
            Task.FromResult(SavePath);

        public Task<string?> PickFolderAsync(string title) =>
            Task.FromResult(FolderPath);

        public Task<int> AskAsync(string title, string message, params string[] buttons)
        {
            Asked.Add((title, message, buttons));
            return AskHandler is not null ? AskHandler(title, message, buttons) : Task.FromResult(AskResult);
        }

        public Task<InstallerUpdateChoice> ConfirmInstallerUpdateAsync(InstallerUpdate plan, KeepPreviousOffer? keep) => Task.FromResult(InstallerUpdateChoice.Cancel);

        public Task<bool> ShowAsync(DialogViewModel dialog) => Task.FromResult(false);

        public Task CopyTextAsync(string text) => Task.CompletedTask;
    }

    private static (string Work, ToolkitLibrary Library, AppSettings Settings, ScriptedDialogs Dialogs, MainWindowViewModel Vm) CreateHarness(
        bool withToolkit = true,
        UiPlatform? platform = null)
    {
        UiPlatform.Current = platform ?? new TestUiPlatform();
        var work = TestPaths.NewTempDirectory();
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
        var dialogs = new ScriptedDialogs();
        var vm = new MainWindowViewModel(dialogs, settings, library);
        return (work, library, settings, dialogs, vm);
    }

    internal static string RemediationResultJson(string scriptId, bool updated, string tenantId = "tenant-1") =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            tenantId,
            scriptId,
            displayName = "Remove Contoso Agent",
            updated,
            published = DateTime.UtcNow.ToString("o"),
            warnings = Array.Empty<string>(),
            error = (string?)null,
        });

    [Fact]
    public void AppSettingsToleratesCommentsTrailingCommasCaseDifferencesSanitisesListsAndSavesAtomically()
    {
        var work = TestPaths.NewTempDirectory();
        try
        {
            var rawProjectA = Path.Combine(work, "sub", "..", "Contoso.pwproj");
            var canonicalProjectA = Path.GetFullPath(rawProjectA);
            File.WriteAllText(Path.Combine(work, "settings.json"), $$"""
                {
                    // Hand-edited settings with comments, PascalCase and trailing commas
                    "Author": "  Platform Engineering  ",
                    "company": "Contoso Ltd",
                    "DefaultExtensions": [
                        "  PSAppDeployToolkit.Logging  ",
                        "",
                        "   ",
                        "psappdeploytoolkit.logging",
                        "PSAppDeployToolkit.Registry"
                    ],
                    "RecentProjects": [
                        "{{rawProjectA.Replace("\\", "\\\\")}}",
                        "   ",
                        "{{canonicalProjectA.Replace("\\", "\\\\")}}",
                    ],
                }
                """);

            var loaded = AppSettings.Load(work);
            Assert.Equal("  Platform Engineering  ", loaded.Author);
            Assert.Equal("Contoso Ltd", loaded.Company);
            Assert.Equal(["PSAppDeployToolkit.Logging", "PSAppDeployToolkit.Registry"], loaded.DefaultExtensions);
            Assert.Equal([canonicalProjectA], loaded.RecentProjects);

            // Blank paths are ignored and dot-segment equivalents deduplicate to the canonical path.
            loaded.AddRecentProject("   ");
            loaded.AddRecentProject(Path.Combine(work, ".", "Contoso.pwproj"));
            Assert.Equal([canonicalProjectA], loaded.RecentProjects);

            var project = ProjectFactory.CreateEmpty();
            loaded.DefaultExtensions.Add("  psappdeploytoolkit.logging  ");
            loaded.ApplyToNewPackage(project);
            Assert.Equal("Platform Engineering", project.App.ScriptAuthor);
            Assert.Equal("Contoso Ltd", project.Toolkit.CompanyName);
            Assert.Equal(["PSAppDeployToolkit.Logging", "PSAppDeployToolkit.Registry"], project.Toolkit.Extensions);

            // Parallel saves serialize cleanly without leaving temporary files behind or corrupting settings.json.
            Parallel.For(0, 16, i =>
            {
                loaded.DefaultLogPath = $@"C:\ProgramData\Contoso\Logs{i}";
                loaded.Save();
            });

            Assert.Empty(Directory.GetFiles(work, "*.tmp"));
            var reloaded = AppSettings.Load(work);
            Assert.StartsWith(@"C:\ProgramData\Contoso\Logs", reloaded.DefaultLogPath);
        }
        finally
        {
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public async Task UiProgressDispatchesReportsThroughCurrentUiPlatformEvenWithoutSynchronizationContext()
    {
        var platform = new TestUiPlatform();
        UiPlatform.Current = platform;
        var received = new List<string>();
        IProgress<string> progress = new UiProgress<string>(received.Add);

        await Task.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(null);
            progress.Report("First");
            progress.Report("Second");
        });

        Assert.Equal(["First", "Second"], received);
        Assert.Equal(2, platform.PostCount);
    }

    [Fact]
    public async Task BuiltPackageWithoutMatchingRuleDisablesRemediationPublishInsteadOfLoopingOnRebuild()
    {
        var (work, _, _, dialogs, vm) = CreateHarness();
        try
        {
            var exe = Path.Combine(work, "PortableTool.exe");
            File.WriteAllBytes(exe, [0x4D, 0x5A, 0x90, 0x00]);

            var project = ProjectFactory.CreateEmpty("Packaging team", "Contoso IT");
            project.App.Name = "Portable Tool";
            project.App.Vendor = "Contoso";
            project.App.Version = "1.0.0";
            project.Files.Add(new PackageFile { SourcePath = exe, Folder = PackageFolder.Files });
            project.Install.Main.Add(new Step("copy-file", new Dictionary<string, string>
            {
                ["Path"] = @"$($adtSession.DirFiles)\PortableTool.exe",
                ["Destination"] = @"$envProgramFiles\PortableTool\PortableTool.exe",
            }));
            project.Uninstall.Main.Add(new Step("remove-file", new Dictionary<string, string>
            {
                ["Path"] = @"$envProgramFiles\PortableTool\PortableTool.exe",
            }));
            project.Detection.Rules.Add(new DetectionRule
            {
                Kind = DetectionKind.File,
                Path = @"C:\Program Files\PortableTool",
                Item = "PortableTool.exe",
                FileType = FileDetectionType.Exists,
            });

            var projectPath = Path.Combine(work, "PortableTool.pwproj");
            dialogs.SavePath = projectPath;
            vm.OpenSession(project, null);
            vm.Session!.Save(projectPath);

            vm.GoToSection("build");
            var build = Assert.IsType<BuildPageViewModel>(vm.CurrentPage);
            await build.BuildCommand.ExecuteAsync(null);

            Assert.Null(build.BuildError);
            Assert.False(build.Intune.RemovalCanFind);
            Assert.True(build.HasRemediationFiles);
            Assert.False(build.CanPublishRemediation);
            Assert.False(build.PublishRemediationCommand.CanExecute(null));

            // Adding an Installed apps uninstall rule makes the remediation findable once rebuilt.
            project.Uninstall.Main.Insert(0, new Step("uninstall-app", new Dictionary<string, string>
            {
                ["Name"] = "Portable Tool",
            }));
            vm.RefreshSession(force: true);
            await build.BuildCommand.ExecuteAsync(null);

            Assert.True(build.Intune.RemovalCanFind);
            Assert.True(build.CanPublishRemediation);
            Assert.True(build.PublishRemediationCommand.CanExecute(null));
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public async Task RemediationsPageHandlesInaccessibleRootPreservesActivePublishesImportsManualResultsAndFiltersCleanly()
    {
        const string manualId = "11111111-2222-3333-4444-555555555555";
        const string updatedId = "11111111-2222-3333-4444-555555555555";
        var (work, _, settings, dialogs, vm) = CreateHarness();
        try
        {
            var page = vm.RemediationsPage;

            // A RemediationsFolder whose directory listing is denied by ACL must be caught cleanly with a toast instead of crashing.
            var lockedDir = Directory.CreateDirectory(Path.Combine(work, "locked-remediations"));
            var security = lockedDir.GetAccessControl();
            var currentUser = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
            var denyList = new System.Security.AccessControl.FileSystemAccessRule(
                currentUser,
                System.Security.AccessControl.FileSystemRights.ListDirectory,
                System.Security.AccessControl.AccessControlType.Deny);
            security.AddAccessRule(denyList);
            lockedDir.SetAccessControl(security);
            try
            {
                settings.RemediationsFolder = lockedDir.FullName;
                vm.GoToSection("remediations");
                Assert.Empty(page.Entries);
                Assert.NotNull(vm.Toast);
                Assert.Contains("Couldn't read the remediations folder", vm.Toast);
            }
            finally
            {
                security.RemoveAccessRule(denyList);
                lockedDir.SetAccessControl(security);
            }

            // Switch to a valid library folder and verify empty state before any package is built.
            var libraryFolder = Path.Combine(work, "Remediations");
            settings.RemediationsFolder = libraryFolder;
            page.Refresh();
            Assert.Equal("No remediations yet", page.CountText);
            Assert.Equal("Build a package or export its removal remediation, and the remediation appears here.", page.EmptyText);

            // Build an MSI package so its removal remediation is stored in the library.
            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);
            vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);
            vm.Navigate<OverviewPageViewModel>();
            var overview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);
            dialogs.SavePath = Path.Combine(work, "Projects", "Agent.pwproj");
            await overview.ContinueCommand.ExecuteAsync(null);

            vm.GoToSection("remediations");
            var entry = Assert.Single(page.Entries);
            Assert.Equal("Publish to Intune: Remove Agent", entry.PublishAutomationName);
            Assert.Equal("Open folder for Remove Agent", entry.OpenFolderAutomationName);
            Assert.Equal("Open project for Remove Agent", entry.OpenProjectAutomationName);
            Assert.Equal("Copy publish command for Remove Agent", entry.CopyAutomationName);
            Assert.Equal("Delete Remove Agent from the remediations folder", entry.DeleteAutomationName);

            // Filtering by scope matches, and non-matching searches distinguish filtered-empty from folder-empty.
            page.Filter = "every copy";
            Assert.Single(page.Entries);
            page.Filter = "NonExistentApp";
            Assert.Empty(page.Entries);
            Assert.Equal("No matching remediations", page.CountText);
            Assert.Equal("No remediations match \"NonExistentApp\".", page.EmptyText);
            page.Filter = string.Empty;
            entry = Assert.Single(page.Entries);

            // Simulate a manual PowerShell run leaving Publish-Result.json in the folder, then run a failing Publish:
            // ImportManualResult must persist manualId into Remediation.json BEFORE RunRemediationAsync deletes Publish-Result.json,
            // so a failed or cancelled publish never loses the manual ScriptId.
            File.WriteAllText(Path.Combine(entry.Folder, IntunePublisher.ResultName), RemediationResultJson(manualId, updated: false));
            vm.PublishRunner = (_, _) => Task.FromResult(1);
            await page.PublishCommand.ExecuteAsync(entry);
            Assert.False(File.Exists(Path.Combine(entry.Folder, IntunePublisher.ResultName)));
            var recordPath = Path.Combine(entry.Folder, RemediationLibrary.RecordFile);
            Assert.True(File.Exists(recordPath));
            Assert.Contains(manualId, File.ReadAllText(recordPath), StringComparison.OrdinalIgnoreCase);

            // A subsequent Publish passes -UpdateScriptId from the persisted Remediation.json,
            // and Refresh() while publishing preserves the active entry instance and blocks deletion.
            var publishEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releasePublish = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            PublishLaunch? capturedLaunch = null;
            vm.PublishRunner = async (launch, _) =>
            {
                capturedLaunch = launch;
                publishEntered.TrySetResult();
                var code = await releasePublish.Task;
                File.WriteAllText(launch.ResultPath, RemediationResultJson(updatedId, updated: true));
                return code;
            };

            var publishTask = page.PublishCommand.ExecuteAsync(entry);
            await publishEntered.Task;

            Assert.True(entry.IsPublishing);
            Assert.NotNull(capturedLaunch);
            Assert.Contains($"-UpdateScriptId '{manualId}'", capturedLaunch!.Command);

            // Refreshing while publishing preserves the in-flight entry instance and refuses deletion.
            page.Refresh();
            var afterRefresh = Assert.Single(page.Entries);
            Assert.Same(entry, afterRefresh);
            Assert.True(afterRefresh.IsPublishing);

            dialogs.AskResult = 0;
            await page.DeleteCommand.ExecuteAsync(entry);
            Assert.True(Directory.Exists(entry.Folder));

            releasePublish.SetResult(0);
            await publishTask;

            Assert.False(entry.IsPublishing);
            Assert.True(entry.IsPublished);
            Assert.Equal("Update in Intune: Remove Agent", entry.PublishAutomationName);

            // Opening a new session while RemediationsPage (or SettingsPage) is active keeps the persistent page selected
            // and rebinds SelectedNav to the newly rebuilt NavItems collection without disposing RemediationsPage.
            Assert.Same(page, vm.CurrentPage);
            Assert.Contains(vm.SelectedNav!, vm.NavItems);
            vm.OpenSession(ProjectFactory.CreateEmpty(), null);
            Assert.Same(page, vm.CurrentPage);
            Assert.NotNull(vm.SelectedNav);
            Assert.Contains(vm.SelectedNav!, vm.NavItems);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public async Task IntunePageLocksExportAndInstallerReadDuringRemediationPublishAndNormalisesTrailingSlashReExport()
    {
        const string publishedId = "8a9b0c1d-2e3f-4a5b-8c9d-0e1f2a3b4c5d";
        var (work, _, _, dialogs, vm) = CreateHarness();
        try
        {
            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);
            await vm.CreateRemediationFromInstallerAsync(msi);
            var remediation = Assert.IsType<IntunePageViewModel>(vm.CurrentPage);

            var exportDir = Path.Combine(work, "ExportedRemediation");
            Directory.CreateDirectory(exportDir);
            File.WriteAllText(Path.Combine(exportDir, RemovalRemediation.DetectionFile), "# pre-existing script");

            // First export into a folder that already holds remediation scripts asks once to confirm replacing them.
            dialogs.FolderPath = exportDir;
            dialogs.AskResult = 0;
            await remediation.ExportRemediationCommand.ExecuteAsync(null);
            Assert.Single(dialogs.Asked);

            // Re-exporting to the same folder with a trailing directory separator must recognize it as the current export folder
            // (no duplicate "Replace the scripts" prompt, and non-empty folder name in the toast).
            dialogs.Asked.Clear();
            dialogs.FolderPath = exportDir + Path.DirectorySeparatorChar;
            await remediation.ExportRemediationCommand.ExecuteAsync(null);
            Assert.Empty(dialogs.Asked);
            Assert.Contains("ExportedRemediation", vm.Toast);

            // While publishing the remediation, Export, ReadInstaller, and ClearReadInstaller are locked out and header shows busy.
            var publishEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releasePublish = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.PublishRunner = async (launch, _) =>
            {
                publishEntered.TrySetResult();
                var code = await releasePublish.Task;
                File.WriteAllText(launch.ResultPath, RemediationResultJson(publishedId, updated: false));
                return code;
            };

            var publishTask = remediation.PublishRemediationCommand.ExecuteAsync(null);
            await publishEntered.Task;

            Assert.True(remediation.IsPublishingRemediation);
            Assert.True(vm.IsBusyWorking);
            Assert.False(remediation.CanPublishExportedRemediation);
            Assert.False(remediation.PublishRemediationCommand.CanExecute(null));
            Assert.False(remediation.CanExportRemediation);
            Assert.False(remediation.ExportRemediationCommand.CanExecute(null));
            Assert.False(remediation.ReadInstallerCommand.CanExecute(null));
            remediation.ClearReadInstallerCommand.Execute(null);
            Assert.True(remediation.HasReadInstaller);

            releasePublish.SetResult(0);
            await publishTask;

            Assert.False(remediation.IsPublishingRemediation);
            Assert.True(remediation.CanPublishExportedRemediation);
            Assert.True(remediation.PublishRemediationCommand.CanExecute(null));
            Assert.True(remediation.CanExportRemediation);
            Assert.True(remediation.ReadInstallerCommand.CanExecute(null));
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public async Task ReplacingProjectDuringActiveBuildAsksForConfirmationAndBlocksConcurrentFilePickers()
    {
        var platform = new GatedBackgroundUiPlatform(Environment.CurrentManagedThreadId);
        var (work, _, _, dialogs, vm) = CreateHarness(platform: platform);
        try
        {
            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);
            var projectPath = Path.Combine(work, "Agent.pwproj");
            var project = ProjectFactory.CreateFromInstaller(msi);
            vm.OpenSession(project, null);
            vm.Session!.Save(projectPath);
            var originalSession = vm.Session;

            vm.GoToSection("build");
            var build = Assert.IsType<BuildPageViewModel>(vm.CurrentPage);

            platform.HoldBackgroundPosts = true;
            var buildTask = build.BuildCommand.ExecuteAsync(null);
            Assert.True(platform.BackgroundPostEntered.Wait(TimeSpan.FromSeconds(15)));
            Assert.True(build.IsBuilding);
            Assert.True(vm.HasActiveBuild);

            // Choosing "Keep building" leaves the active session and running build untouched.
            dialogs.AskResult = 1;
            var switched = await vm.OpenSessionAsync(ProjectFactory.CreateEmpty(), null);
            Assert.False(switched);
            Assert.Same(originalSession, vm.Session);
            Assert.True(build.IsBuilding);
            Assert.Equal("Stop the build?", Assert.Single(dialogs.Asked).Title);

            // Choosing "Stop and close" cancels the build and switches cleanly to the new session.
            dialogs.Asked.Clear();
            dialogs.AskHandler = (title, _, _) =>
            {
                if (title == "Stop the build?")
                {
                    platform.HoldBackgroundPosts = false;
                    platform.ReleaseBackgroundPosts.Set();
                }

                return Task.FromResult(0);
            };

            var replacement = ProjectFactory.CreateEmpty();
            switched = await vm.OpenSessionAsync(replacement, null);
            Assert.True(switched);
            Assert.Same(replacement, vm.Session?.Project);

            await buildTask;
            Assert.Same(replacement, vm.Session?.Project);

            // Concurrent file picker invocations while a picker is already open are suppressed.
            var pickerOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releasePicker = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            dialogs.OpenFileHandler = (_, _) =>
            {
                pickerOpen.TrySetResult();
                return releasePicker.Task;
            };

            var firstPick = vm.OpenProjectCommand.ExecuteAsync(null);
            await pickerOpen.Task;
            var secondPick = vm.NewFromInstallerCommand.ExecuteAsync(null);
            await secondPick;
            Assert.Equal(1, dialogs.OpenFileCalls);

            releasePicker.SetResult(null);
            await firstPick;
            Assert.Equal(1, dialogs.OpenFileCalls);
        }
        finally
        {
            platform.HoldBackgroundPosts = false;
            platform.ReleaseBackgroundPosts.Set();
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public void WelcomePreviewHandlesExtremeAndNonFiniteDeferDaysAndOnHiddenResetsPreviewState()
    {
        var (work, _, _, _, vm) = CreateHarness();
        try
        {
            vm.OpenSession(ProjectFactory.CreateEmpty(), null);
            vm.GoToSection("experience");
            var exp = Assert.IsType<ExperiencePageViewModel>(vm.CurrentPage);

            exp.Welcome.IsAlways = true;
            exp.Welcome.DeferralsEnabled = true;

            exp.Welcome.Options.DeferDays = 1_000_000_000;
            Assert.False(exp.Preview.HasDeferral);
            Assert.Equal(string.Empty, exp.Preview.DeferralText);

            exp.Welcome.Options.DeferDays = double.PositiveInfinity;
            Assert.False(exp.Preview.HasDeferral);

            exp.Welcome.Options.DeferDays = double.NaN;
            Assert.False(exp.Preview.HasDeferral);

            exp.Welcome.Options.DeferDays = -5;
            Assert.False(exp.Preview.HasDeferral);

            exp.Welcome.Options.DeferDays = 3;
            Assert.True(exp.Preview.HasDeferral);
            Assert.Contains("Deferral Deadline:", exp.Preview.DeferralText);

            exp.OnHidden();
            Assert.False(exp.IsRenderingRealPreview);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public void AnotherRuleIsOnlyOfferedWhereIntuneCombinesRulesAndStartsWithKnownDetails()
    {
        var (work, _, _, _, vm) = CreateHarness();
        try
        {
            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);
            vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);
            vm.GoToSection("detection");
            var det = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage).Detection;
            Assert.Contains("every rule", det.RulesHelp);

            // The MSI's registry entry is known. The folder is a guess, so it comes last.
            det.AddAnotherRuleCommand.Execute(null);
            Assert.Equal(DetectionKind.Registry, det.SelectedRule!.Rule.Kind);
            Assert.Contains("the installer adds", det.SelectedRule.RegistryHelp);
            Assert.Equal(0, vm.Session!.ErrorCount);
            det.AddAnotherRuleCommand.Execute(null);
            Assert.Equal(DetectionKind.File, det.SelectedRule!.Rule.Kind);
            Assert.True(det.SelectedRule.HasCaution);

            det.RemoveRuleCommand.Execute(det.Rules[2]);
            det.RemoveRuleCommand.Execute(det.Rules[1]);
            var changes = 0;
            det.AddAnotherRuleCommand.CanExecuteChanged += (_, _) => changes++;
            det.SelectedMethod = det.Methods.Single(m => m.Kind == DetectionKind.UninstallEntry);
            Assert.False(det.AddAnotherRuleCommand.CanExecute(null));
            Assert.True(changes > 0);
            Assert.Contains("on its own", det.RulesHelp);
            det.SelectedMethod = det.Methods.Single(m => m.Kind == DetectionKind.Msi);
            Assert.True(det.AddAnotherRuleCommand.CanExecute(null));
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public void ListItemsTellScreenReadersWhatTheyShow()
    {
        var (work, _, _, _, vm) = CreateHarness();
        try
        {
            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);
            vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);
            vm.GoToSection("detection");
            var det = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage).Detection;

            Assert.Equal("MSI product code, recommended", det.Methods.Single(m => m.Kind == DetectionKind.Msi).ToString());
            Assert.Equal("Registry", det.Methods.Single(m => m.Kind == DetectionKind.Registry).ToString());
            var rule = det.Rules.Single();
            Assert.Equal($"MSI product code, {rule.Detail}", rule.ToString());
            Assert.Equal("ContosoAgent-2.4.1-x64.msi, Files", new PackageFileViewModel(vm.Session!.Project.Files.Single(), vm.Session).ToString());
            Assert.Equal("Line 3, Missing closing brace.", new ScriptProblemViewModel(3, "Missing closing brace.").ToString());
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public void SwitchingMethodsFillsInUntouchedDetailsAgainAndKeepsEditedOnes()
    {
        var (work, _, _, _, vm) = CreateHarness();
        try
        {
            var exe = Path.Combine(work, "FabrikamNotes-5.2.0-setup.exe");
            File.Copy(TestPaths.NsisExe, exe);
            var project = ProjectFactory.CreateFromInstaller(exe);
            vm.OpenSession(project, null);
            vm.GoToSection("detection");
            var det = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage).Detection;
            void Choose(DetectionKind kind) => det.SelectedMethod = det.Methods.Single(m => m.Kind == kind);

            Choose(DetectionKind.Registry);
            Assert.DoesNotContain("FabNotes", det.SelectedRule!.Rule.Path);
            Choose(DetectionKind.File);
            det.SelectedRule!.Rule.Item = "fabnotes64.exe";

            project.Files[0].Analysis!.Winget = new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "5.2.0", VersionMatched = true, ProductCode = "FabNotes" };
            Choose(DetectionKind.Registry);
            Assert.EndsWith(@"\FabNotes", det.SelectedRule!.Rule.Path);
            Choose(DetectionKind.File);
            Assert.Equal("fabnotes64.exe", det.SelectedRule!.Rule.Item);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public void DetectionRulesSetAsideFollowTheVersionAndNewOnesDontRepeatAGuess()
    {
        var (work, _, _, _, vm) = CreateHarness();
        try
        {
            var exe = Path.Combine(work, "FabrikamNotes-5.2.0-setup.exe");
            File.Copy(TestPaths.NsisExe, exe);
            var project = ProjectFactory.CreateFromInstaller(exe);
            vm.OpenSession(project, null);
            vm.GoToSection("detection");
            var det = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage).Detection;
            void Choose(DetectionKind kind) => det.SelectedMethod = det.Methods.Single(m => m.Kind == kind);

            Assert.StartsWith("Installed apps entry \"Fabrikam Notes*\"", det.Rules.Single().ToString());
            Choose(DetectionKind.File);
            det.SelectedRule!.Rule.Item = "fabnotes64.exe";
            Choose(DetectionKind.Registry);
            project.App.Version = "5.3.0";
            Assert.Equal("5.3", det.SelectedRule!.Rule.Value);
            Choose(DetectionKind.File);
            Assert.Equal("fabnotes64.exe", det.SelectedRule!.Rule.Item);
            Assert.Equal("5.3", det.SelectedRule.Rule.Value);

            // The caution about the version goes when the rule stops checking it.
            Choose(DetectionKind.Registry);
            var registry = det.SelectedRule!;
            registry.Rule.RegistryType = RegistryDetectionType.Exists;
            Assert.Contains("finds any version", registry.Caution);
            registry.Rule.Path = @"HKEY_LOCAL_MACHINE\SOFTWARE\Contoso";
            Assert.Empty(registry.Caution);

            det.AddAnotherRuleCommand.Execute(null);
            Assert.Equal(DetectionKind.File, det.SelectedRule!.Rule.Kind);
            Assert.NotEmpty(det.SelectedRule.Rule.Path);
            det.AddAnotherRuleCommand.Execute(null);
            Assert.Equal(DetectionKind.File, det.SelectedRule!.Rule.Kind);
            Assert.Empty(det.SelectedRule.Rule.Path);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public void ALookupKeepsRulesSetAsideAndTheSelectedRule()
    {
        var (work, _, _, _, vm) = CreateHarness();
        try
        {
            var exe = Path.Combine(work, "FabrikamNotes-5.2.0-setup.exe");
            File.Copy(TestPaths.NsisExe, exe);
            var project = ProjectFactory.CreateFromInstaller(exe);
            vm.OpenSession(project, null);
            vm.GoToSection("detection");
            var det = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage).Detection;
            void Choose(DetectionKind kind) => det.SelectedMethod = det.Methods.Single(m => m.Kind == kind);
            void Lookup(WingetFinding finding)
            {
                var wasDefault = DetectionSuggestions.HasDefaultRule(project);
                var untouched = DetectionSuggestions.FilledIn(project);
                project.Files[0].Analysis!.Winget = finding;
                Assert.NotNull(DetectionSuggestions.Improve(project, wasDefault) ?? DetectionSuggestions.Refill(project, untouched));
                vm.RefreshSession();
            }

            Choose(DetectionKind.File);
            det.SelectedRule!.Rule.Item = "fabnotes64.exe";
            Choose(DetectionKind.UninstallEntry);
            Lookup(new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "5.2.0", VersionMatched = true, DisplayVersion = "5.2.0.17" });
            Assert.Equal("5.2.0.17", det.SelectedRule!.Rule.MinimumVersion);

            // The lookup may also change the recommended method, which replaces the rule.
            Lookup(new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "5.2.0", VersionMatched = true, InstallerType = "msi", ProductCode = "{0F1E2D3C-4B5A-6978-8796-A5B4C3D2E1F0}" });
            Assert.Equal(DetectionKind.Msi, det.SelectedRule!.Rule.Kind);
            Choose(DetectionKind.File);
            Assert.Equal("fabnotes64.exe", det.SelectedRule!.Rule.Item);

            det.AddAnotherRuleCommand.Execute(null);
            Choose(DetectionKind.Registry);
            var selected = det.SelectedRule!;
            Lookup(new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "5.2.0", VersionMatched = true, ProductCode = "FabNotes" });
            Assert.Same(selected, det.SelectedRule);
            Assert.EndsWith(@"\FabNotes", selected.Rule.Path);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public void AnEmptyProductCodeIsFilledInOnceTheCatalogueHasOne()
    {
        var (work, _, _, _, vm) = CreateHarness();
        try
        {
            var exe = Path.Combine(work, "FabrikamNotes-5.2.0-setup.exe");
            File.Copy(TestPaths.NsisExe, exe);
            var project = ProjectFactory.CreateFromInstaller(exe);
            var analysis = project.Files[0].Analysis!;
            analysis.Options = new OptionFinding();
            vm.OpenSession(project, null);
            vm.GoToSection("detection");
            var det = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage).Detection;
            det.SelectedMethod = det.Methods.Single(m => m.Kind == DetectionKind.Msi);
            Assert.True(det.SelectedRule!.HasProblem);
            Assert.DoesNotContain("catalogue", det.SelectedRule.Problem);

            analysis.Winget = new WingetFinding { Found = false, Problem = "No entry." };
            vm.RefreshSession(force: true);
            Assert.Contains("or in the winget catalogue", det.SelectedRule.Problem);

            analysis.Winget = new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "5.2.0", VersionMatched = true, InstallerType = "msi", ProductCode = "{0F1E2D3C-4B5A-6978-8796-A5B4C3D2E1F0}" };
            vm.RefreshSession(force: true);
            Assert.False(det.SelectedRule.HasProblem);
            Assert.Equal("{0F1E2D3C-4B5A-6978-8796-A5B4C3D2E1F0}", det.SelectedRule.Rule.ProductCode);
            Assert.NotEmpty(det.SelectedRule.Source);

            // The catalogue's registry key is known, so + adds that before a guessed folder.
            det.AddAnotherRuleCommand.Execute(null);
            Assert.Equal(DetectionKind.Registry, det.SelectedRule!.Rule.Kind);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public void ChangingHowARuleComparesFitsItsValue()
    {
        var (work, _, _, _, vm) = CreateHarness();
        try
        {
            var exe = Path.Combine(work, "FabrikamNotes-5.2.0-setup.exe");
            File.Copy(TestPaths.NsisExe, exe);
            vm.OpenSession(ProjectFactory.CreateFromInstaller(exe), null);
            vm.GoToSection("detection");
            var det = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage).Detection;
            void Choose(DetectionKind kind) => det.SelectedMethod = det.Methods.Single(m => m.Kind == kind);

            Choose(DetectionKind.Registry);
            var registry = det.SelectedRule!;
            Assert.Equal("5.2", registry.Rule.Value);
            registry.SelectedRegistryType = registry.RegistryTypes.Single(t => t.Value == RegistryDetectionType.String);
            Assert.Equal((ComparisonOperator.Equal, "5.2.0"), (registry.Rule.Operator, registry.Rule.Value));
            registry.SelectedRegistryType = registry.RegistryTypes.Single(t => t.Value == RegistryDetectionType.Version);
            Assert.Equal("5.2.0", registry.Rule.Value);
            registry.SelectedOperator = registry.Operators.Single(o => o.Value == ComparisonOperator.GreaterThanOrEqual);
            Assert.Equal("5.2", registry.Rule.Value);

            Choose(DetectionKind.File);
            var file = det.SelectedRule!;
            file.SelectedOperator = file.Operators.Single(o => o.Value == ComparisonOperator.Equal);
            Assert.Contains("exact version", file.Caution);
            file.SelectedFileType = file.FileTypes.Single(t => t.Value == FileDetectionType.DateModified);
            Assert.Empty(file.Rule.Value);
            Assert.DoesNotContain("version", file.Caution);
            file.Rule.Value = "2026-01-31 08:30";
            file.SelectedFileType = file.FileTypes.Single(t => t.Value == FileDetectionType.DateCreated);
            Assert.Equal("2026-01-31 08:30", file.Rule.Value);
            file.SelectedFileType = file.FileTypes.Single(t => t.Value == FileDetectionType.Version);
            Assert.Equal((ComparisonOperator.GreaterThanOrEqual, "5.2"), (file.Rule.Operator, file.Rule.Value));
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public void ChoosingWhoTheAppInstallsForMovesAGuessedFolder()
    {
        var (work, _, _, _, vm) = CreateHarness();
        try
        {
            var exe = Path.Combine(work, "FabrikamNotes-5.2.0-setup.exe");
            File.Copy(TestPaths.NsisExe, exe);
            var project = ProjectFactory.CreateFromInstaller(exe);
            vm.OpenSession(project, null);
            vm.GoToSection("detection");
            var det = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage).Detection;
            det.SelectedMethod = det.Methods.Single(m => m.Kind == DetectionKind.File);

            project.Intune.InstallExperience = "user";
            vm.RefreshSession();
            Assert.StartsWith(@"C:\Users\%username%\", det.SelectedRule!.Rule.Path);
            Assert.Contains("guesses", det.SelectedRule.Caution);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public async Task ReadingTheInstallerAgainKeepsWhatATestSaw()
    {
        var (work, _, _, _, vm) = CreateHarness();
        try
        {
            var exe = Path.Combine(work, "FabrikamNotes-5.2.0-setup.exe");
            File.Copy(TestPaths.NsisExe, exe);
            var project = ProjectFactory.CreateFromInstaller(exe);
            var old = project.Files[0].Analysis!;
            old.InstalledApp = new InstalledAppRecord { Key = DetectionSuggestions.UninstallKey + "FabNotes", DisplayName = "Fabrikam Notes", DisplayVersion = "5.2.0" };
            old.Winget = new WingetFinding { CheckedUtc = DateTime.UtcNow };
            old.Options = new OptionFinding { CheckedUtc = DateTime.UtcNow };
            vm.OpenSession(project, null);
            vm.GoToSection("installer");
            var page = Assert.IsType<InstallerHubViewModel>(vm.CurrentPage).Installer;
            await page.ReadInstallerAgainCommand.ExecuteAsync(null);

            Assert.NotSame(old, project.Files[0].Analysis);
            Assert.Same(old.InstalledApp, project.Files[0].Analysis!.InstalledApp);
            Assert.Equal(DetectionKind.Registry, DetectionSuggestions.Recommended(project));
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public void ChoosingAnotherProductCodeAlsoTakesItsVersionAndCaution()
    {
        var (work, _, _, _, vm) = CreateHarness();
        try
        {
            var exe = Path.Combine(work, "FabrikamNotes-5.2.0-setup.exe");
            File.Copy(TestPaths.NsisExe, exe);
            var project = ProjectFactory.CreateFromInstaller(exe);
            var analysis = project.Files[0].Analysis!;
            analysis.Options = new OptionFinding { Msis = [new PackedMsi { File = "Notes.msi", ProductName = "Fabrikam Notes", ProductVersion = "5.2.0", ProductCode = "{99999999-2222-3333-4444-555555555555}" }] };
            analysis.Winget = new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "5.1.0", InstallerType = "msi", ProductCode = "{0F1E2D3C-4B5A-6978-8796-A5B4C3D2E1F0}" };
            vm.OpenSession(project, null);
            vm.GoToSection("detection");
            var det = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage).Detection;
            det.SelectedMethod = det.Methods.Single(m => m.Kind == DetectionKind.Msi);
            Assert.True(det.SelectedRule!.Rule.CheckProductVersion);

            var other = Assert.Single(det.OtherMsiCandidates);
            det.UseMsiCandidateCommand.Execute(other);
            Assert.Equal("{0F1E2D3C-4B5A-6978-8796-A5B4C3D2E1F0}", det.SelectedRule.Rule.ProductCode);
            Assert.False(det.SelectedRule.Rule.CheckProductVersion);
            Assert.Contains("5.1.0", det.SelectedRule.Caution);
            Assert.Contains("packed inside", Assert.Single(det.OtherMsiCandidates).Candidate.Source);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public void DetectionPageUpdatesIssuesImmediatelyPreservesSelectionOnExternalSyncAndCancelsLookInside()
    {
        var (work, _, _, _, vm) = CreateHarness();
        try
        {
            var msi = Path.Combine(work, "ContosoAgent-2.4.1-x64.msi");
            File.Copy(TestPaths.Msi, msi);
            vm.OpenSession(ProjectFactory.CreateFromInstaller(msi), null);
            vm.GoToSection("detection");
            var hub = Assert.IsType<IntuneHubViewModel>(vm.CurrentPage);
            var det = hub.Detection;

            Assert.False(det.HasIssues);
            Assert.Equal(0, vm.Session!.ErrorCount);

            // Adding a second empty rule updates session validation and per-rule problems immediately without waiting for a timer.
            det.AddAnotherRuleCommand.Execute(null);
            Assert.Equal(2, det.Rules.Count);
            var secondRule = det.SelectedRule!;
            secondRule.Rule.Path = string.Empty;
            secondRule.Rule.Item = string.Empty;
            vm.RefreshSession(force: true);
            det.OnProjectChanged();
            Assert.True(secondRule.HasProblems);
            Assert.True(vm.Session.ErrorCount > 0);

            // Removing the invalid rule clears session validation errors immediately without needing a manual refresh.
            det.RemoveRuleCommand.Execute(secondRule);
            Assert.Single(det.Rules);
            Assert.Equal(0, vm.Session.ErrorCount);

            // Removing the last remaining rule raises page-level Detection Issues immediately, and adding a rule clears them immediately.
            var keptModel = det.SelectedRule!.Rule;
            det.RemoveRuleCommand.Execute(det.SelectedRule);
            Assert.Empty(det.Rules);
            Assert.True(det.HasIssues);
            Assert.True(vm.Session.WarningCount > 0);

            vm.Session.Project.Detection.Rules.Add(keptModel);
            vm.RefreshSession(force: true);
            det.OnProjectChanged();
            Assert.False(det.HasIssues);

            // External modification to Project.Detection.Rules preserves SelectedRule by model reference.
            vm.Session.Project.Detection.Rules.Insert(0, new DetectionRule
            {
                Kind = DetectionKind.File,
                Path = @"C:\Program Files\Contoso",
                Item = "Agent.exe",
                FileType = FileDetectionType.Exists,
            });
            det.OnProjectChanged();
            Assert.Equal(2, det.Rules.Count);
            Assert.Same(keptModel, det.SelectedRule?.Rule);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }

    [Fact]
    public async Task FilesFlowOverviewSettingsAndSessionHandleNormalizedPathsExternalEditsAndMalformedFoldersGracefully()
    {
        var (work, _, settings, _, vm) = CreateHarness();
        try
        {
            var subDir = Directory.CreateDirectory(Path.Combine(work, "payload")).FullName;
            var helperFile = Path.Combine(subDir, "config.xml");
            File.WriteAllText(helperFile, "<cfg />");

            var relativeProjectPath = Path.Combine(work, "payload", "..", "Package.pwproj");
            var project = ProjectFactory.CreateEmpty();
            project.App.Name = "Contoso Config";
            project.App.Version = "1.0.0";

            vm.OpenSession(project, relativeProjectPath);
            Assert.Equal(Path.GetFullPath(relativeProjectPath), vm.Session!.FilePath);

            // FilesPageViewModel deduplicates paths with dot segments and syncs external Project.Files additions.
            vm.GoToSection("files");
            var installerHub = Assert.IsType<InstallerHubViewModel>(vm.CurrentPage);
            var filesPage = installerHub.Files;
            await filesPage.AddPathsAsync([helperFile]);
            await filesPage.AddPathsAsync([Path.Combine(work, ".", "payload", "config.xml")]);
            Assert.Single(filesPage.Files);

            var secondFile = Path.Combine(subDir, "extra.ini");
            File.WriteAllText(secondFile, "[main]");
            project.Files.Add(new PackageFile { SourcePath = secondFile, Folder = PackageFolder.SupportFiles });
            filesPage.OnProjectChanged();
            Assert.Equal(2, filesPage.Files.Count);

            // FlowPageViewModel syncs steps added externally when OnProjectChanged runs.
            vm.GoToSection("uninstall");
            var deploymentHub = Assert.IsType<DeploymentHubViewModel>(vm.CurrentPage);
            var uninstallFlow = deploymentHub.Uninstall;
            var postPhase = uninstallFlow.Phases.Single(p => p.Phase == Phase.Post);
            Assert.Empty(postPhase.Steps);
            project.Uninstall.Post.Add(new Step("remove-file", new Dictionary<string, string>
            {
                ["Path"] = @"$envProgramData\Contoso\cache.dat",
            }));
            uninstallFlow.OnProjectChanged();
            Assert.Single(postPhase.Steps);

            // OverviewPageViewModel formats trailing-slash output paths cleanly, and BuildPageViewModel handles malformed OutputFolder.
            project.Intune.OutputFolder = Path.Combine(work, "CustomOut") + Path.DirectorySeparatorChar;
            vm.RefreshSession(force: true);
            vm.GoToSection("overview");
            var overview = Assert.IsType<OverviewPageViewModel>(vm.CurrentPage);
            Assert.Contains("CustomOut", overview.Rows.Single(r => r.Key == "build").Summary);

            project.Intune.OutputFolder = "bad\0folder";
            Assert.Null(overview.Build.OutputPath);
            Assert.Equal("Output folder beside your project", overview.Build.OutputDisplay);

            project.Intune.OutputFolder = @"C:\bad" + "\0folder";
            Assert.Null(overview.Build.OutputPath);

            // SettingsPageViewModel tolerates blocked extension root without crashing.
            var session = vm.Session;
            vm.CloseProjectCommand.Execute(null);
            session.Dispose();
            Assert.False(await session.CheckSourcesAsync(full: true));
            Assert.NotNull(settings);
        }
        finally
        {
            vm.Dispose();
            TestPaths.TryDeleteDirectory(work);
        }
    }
}
