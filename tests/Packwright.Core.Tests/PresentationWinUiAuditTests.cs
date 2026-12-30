using Packwright.App.Services;
using Packwright.App.ViewModels;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Models;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

[Collection("Presentation")]
public sealed class PresentationWinUiAuditTests
{
    [Fact]
    public void ClearingTrackedCollectionsAndReplacingStepConditionsUntracksDetachedObjects()
    {
        using var app = new AppHarness();
        var projectPath = Path.Combine(app.Work, "Tracked.pwproj");
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var process = new ProcessToClose { Name = "contoso", Description = "Contoso" };
        project.Experience.ProcessesToClose.Add(process);

        var step = project.Install.Main.Single();
        var oldCondition = step.Condition;
        oldCondition.Kind = ConditionKind.FileExists;
        oldCondition.Value = @"C:\Contoso\old.txt";

        var detachedFile = project.Files.Single();
        var detachedRule = project.Detection.Rules.Single();
        var detachedCode = project.Intune.ReturnCodes.First();

        ProjectSerializer.Save(project, projectPath);
        app.Vm.OpenSession(project, projectPath);
        var session = app.Vm.Session!;
        Assert.False(session.IsDirty);

        var flow = app.OpenFlow(DeploymentType.Install);
        var stepVm = flow.Phases[1].Steps.Single();
        Assert.Contains("old.txt", stepVm.ConditionSummary, StringComparison.Ordinal);

        // Clear collections (NotifyCollectionChangedAction.Reset) and replace Step.Condition.
        project.Files.Clear();
        project.Detection.Rules.Clear();
        project.Experience.ProcessesToClose.Clear();
        project.Intune.ReturnCodes.Clear();
        var newCondition = new StepCondition { Kind = ConditionKind.ServiceExists, Value = "Spooler" };
        step.Condition = newCondition;

        Assert.Contains("Spooler", stepVm.ConditionSummary, StringComparison.Ordinal);
        Assert.Contains("Spooler", stepVm.ConditionHeaderSummary, StringComparison.Ordinal);

        session.Save(projectPath);
        Assert.False(session.IsDirty);

        // Mutating detached objects must neither mark the session dirty nor update StepViewModel.
        detachedFile.SourcePath = @"C:\Contoso\Changed.msi";
        detachedRule.ProductCode = "{11111111-1111-1111-1111-111111111111}";
        process.Name = "changedproc";
        detachedCode.Code = 9999;
        oldCondition.Value = @"C:\Contoso\mutated-old.txt";

        Assert.False(session.Refresh());
        Assert.False(session.IsDirty);
        Assert.Contains("Spooler", stepVm.ConditionSummary, StringComparison.Ordinal);

        // Mutating the live condition and direct Step properties still updates both StepViewModel and ProjectSession.
        newCondition.Value = "WinRM";
        step.Note = "Updated external note";
        step.ContinueOnError = true;
        step.RetryCount = 3;
        step.RetryDelaySeconds = 20;
        step.Enabled = false;

        Assert.Contains("WinRM", stepVm.ConditionSummary, StringComparison.Ordinal);
        Assert.Equal("Updated external note", stepVm.Note);
        Assert.True(stepVm.ContinueOnError);
        Assert.True(stepVm.RetryEnabled);
        Assert.Equal(3, stepVm.RetryCount);
        Assert.Equal(20, stepVm.RetryDelaySeconds);
        Assert.True(stepVm.IsDisabled);
        Assert.True(session.Refresh());
        Assert.True(session.IsDirty);
    }

    [Fact]
    public void ImportingRegistryValuesWithCleanupSyncsTheUninstallTabAndMarksTheSessionDirty()
    {
        using var app = new AppHarness();
        var projectPath = Path.Combine(app.Work, "RegCleanup.pwproj");
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        ProjectSerializer.Save(project, projectPath);
        app.Vm.OpenSession(project, projectPath);
        Assert.False(app.Vm.Session!.IsDirty);

        app.Vm.GoToSection("install");
        var hub = Assert.IsType<DeploymentHubViewModel>(app.Vm.CurrentPage);
        Assert.Equal("Uninstall (1)", hub.UninstallTabLabel);

        hub.Install.OpenPalette(hub.Install.Phases[2]);
        hub.Install.ImportRegistry(
        [
            new RegistryEntry(@"HKCU\Software\Contoso", "Theme", "String", "Dark"),
            new RegistryEntry(@"HKLM\Software\Contoso", "Telemetry", "DWord", "0"),
        ], allUsers: true, cleanup: true);

        Assert.True(app.Vm.Session.IsDirty);
        Assert.Equal("Uninstall (3)", hub.UninstallTabLabel);
        Assert.Equal(["remove-reg-allusers", "remove-reg"], hub.Uninstall.Phases[2].Steps.Select(s => s.Step.Type));
        Assert.Same(project.Install.Post[0], hub.Install.SelectedStep?.Step);
    }

    [Fact]
    public async Task ReorderingDisablingEditingOrDeletingHelperStepsRefreshesActiveScriptEditorDiagnostics()
    {
        using var app = new AppHarness();
        await app.CreateAsync(TestPaths.Msi);
        var project = app.Vm.Session!.Project;

        var caller = new Step("custom", new Dictionary<string, string> { ["Script"] = "Invoke-ADTContosoHelper" });
        var helper = new Step("custom", new Dictionary<string, string> { ["Script"] = "function Invoke-ADTContosoHelper { Write-ADTLogEntry -Message 'ok' }" });
        project.Install.Post.Add(caller);
        project.Install.Post.Add(helper);

        var flow = app.OpenFlow(DeploymentType.Install);
        flow.Select(caller);
        var callerVm = flow.SelectedStep!;
        var helperVm = flow.Phases[2].Steps.Single(s => s.Step == helper);
        var editor = callerVm.Editor!;
        editor.Start(caller.Get("Script"));
        await editor.Checking;

        // Helper is after caller, so Invoke-ADTContosoHelper is not yet defined before caller.
        Assert.Contains(editor.Problems, p => p.Text.Contains("Invoke-ADTContosoHelper", StringComparison.Ordinal));

        // Moving helper above caller makes Invoke-ADTContosoHelper available to caller's active editor.
        flow.MoveUpCommand.Execute(helperVm);
        await editor.Checking;
        Assert.Empty(editor.Problems);

        // Disabling helper removes the function from scope and refreshes caller's active editor.
        flow.ToggleEnabledCommand.Execute(helperVm);
        await editor.Checking;
        Assert.Contains(editor.Problems, p => p.Text.Contains("Invoke-ADTContosoHelper", StringComparison.Ordinal));

        // Re-enabling restores it.
        flow.ToggleEnabledCommand.Execute(helperVm);
        await editor.Checking;
        Assert.Empty(editor.Problems);

        // Renaming the function in helper's FieldViewModel refreshes caller's active editor.
        var helperField = helperVm.Fields.Single();
        helperField.Value = "function Invoke-ADTOtherHelper { }";
        await editor.Checking;
        Assert.Contains(editor.Problems, p => p.Text.Contains("Invoke-ADTContosoHelper", StringComparison.Ordinal));

        helperField.Value = "function Invoke-ADTContosoHelper { }";
        await editor.Checking;
        Assert.Empty(editor.Problems);

        // Deleting helper refreshes caller's active editor.
        flow.DeleteCommand.Execute(helperVm);
        await editor.Checking;
        Assert.Contains(editor.Problems, p => p.Text.Contains("Invoke-ADTContosoHelper", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ScriptEditorDropsFaultsFromStoppedOrSupersededChecksAndClampsOutOfRangeProblemSpans()
    {
        using var app = new AppHarness();
        await app.CreateAsync(TestPaths.Msi);
        var step = new Step("custom", new Dictionary<string, string> { ["Script"] = "Write-ADTLogEntry -Message 'Ready'" });
        app.Vm.Session!.Project.Install.Post.Add(step);
        var flow = app.OpenFlow(DeploymentType.Install);
        flow.Select(step);
        var field = flow.SelectedStep!.Fields.Single();
        var editor = field.Editor!;

        editor.Start(field.Value);
        await editor.Checking;
        Assert.StartsWith("No mistakes found.", editor.Status, StringComparison.Ordinal);

        // 1. A check that already passed Task.Delay and then faults after Stop() must not overwrite Status.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gate = new ManualResetEventSlim();
        editor.Check = (_, script, _) =>
        {
            if (script.Contains("stopped", StringComparison.Ordinal))
            {
                entered.TrySetResult();
                gate.Wait(TimeSpan.FromSeconds(10));
                throw new InvalidOperationException("Late fault after stop.");
            }

            return [];
        };

        editor.Start("Write-ADTLogEntry -Message 'stopped'");
        var stoppedTask = editor.Checking;
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        editor.Stop();
        gate.Set();
        await stoppedTask;
        Assert.DoesNotContain("couldn't be checked", editor.Status, StringComparison.OrdinalIgnoreCase);

        // 2. A superseded check that throws after a newer check finished must not wipe the newer diagnostics.
        var slowEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var slowGate = new ManualResetEventSlim();
        editor.Check = (_, script, _) =>
        {
            if (script.Contains("superseded", StringComparison.Ordinal))
            {
                slowEntered.TrySetResult();
                slowGate.Wait(TimeSpan.FromSeconds(10));
                throw new InvalidOperationException("Superseded check exploded.");
            }

            return [new ScriptProblem(1, "Current mistake") { Start = 0, Length = 5 }];
        };

        editor.Start("Write-ADTLogEntry -Message 'superseded'");
        var slowCheck = editor.Checking;
        await slowEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        editor.Start("Write-ADTLogEntry -Message 'fresh'");
        await editor.Checking;
        Assert.Equal("Line 1: Current mistake", Assert.Single(editor.Problems).Text);

        slowGate.Set();
        await slowCheck;
        Assert.Equal("Line 1: Current mistake", Assert.Single(editor.Problems).Text);
        Assert.DoesNotContain("couldn't be checked", editor.Status, StringComparison.OrdinalIgnoreCase);

        // 3. Out-of-range problem offsets (negative, past EOF, or overflowing length) clamp cleanly without throwing.
        editor.Check = (_, _, _) =>
        [
            new ScriptProblem(1, "Negative start") { Start = -4, Length = 3 },
            new ScriptProblem(1, "Past end") { Start = 500, Length = 10 },
            new ScriptProblem(1, "Overflowing span") { Start = 2, Length = 500 },
        ];

        editor.Start("abcde");
        await editor.Checking;
        Assert.Equal(3, editor.Problems.Count);
        Assert.Equal((0, 3), (editor.Problems[0].Start, editor.Problems[0].Length));
        Assert.Equal((5, 0), (editor.Problems[1].Start, editor.Problems[1].Length));
        Assert.Equal((2, 3), (editor.Problems[2].Start, editor.Problems[2].Length));
    }

    [Fact]
    public async Task ClearingOrChangingRemediationInstallerRemovesStaleInstallAndRepairStepsBeforeConvertingToPackage()
    {
        using var app = new AppHarness();

        // Case 1: Create remediation from MSI, clear read installer, set manual app details, then convert to package.
        await app.Vm.CreateRemediationFromInstallerAsync(TestPaths.Msi);
        var remPage = Assert.IsType<IntunePageViewModel>(app.Vm.CurrentPage);
        var project = app.Vm.Session!.Project;
        Assert.NotEmpty(project.Install.Main);
        Assert.NotEmpty(project.Repair.Main);

        remPage.ClearReadInstallerCommand.Execute(null);
        Assert.Empty(project.Files);
        Assert.Empty(project.Install.Main);
        Assert.Empty(project.Repair.Main);

        project.App.Name = "Manual App";
        remPage.RemovalDisplayName = "Manual App";

        // Earlier versions saved remediations with the progress window on, though no page showed it.
        project.WithProgressWindow();
        Assert.True(app.Vm.ConvertToPackageCommand.CanExecute(null));
        app.Vm.ConvertToPackageCommand.Execute(null);

        Assert.False(project.RemediationOnly);
        Assert.All(Enum.GetValues<DeploymentType>(), type => Assert.False(project.Experience.GetProgress(type).Enabled));
        Assert.Empty(project.Install.Main);
        Assert.Empty(project.Repair.Main);
        Assert.DoesNotContain(app.Vm.Session.Issues, i => i.Message.Contains("ContosoAgent", StringComparison.OrdinalIgnoreCase));

        // Case 2: Create remediation from MSI (populates Repair.Main), switch installer to EXE, then convert to package.
        app.Dialogs.Answer = 1; // Don't save the unsaved package from Case 1.
        await app.Vm.CreateRemediationFromInstallerAsync(TestPaths.Msi);
        remPage = Assert.IsType<IntunePageViewModel>(app.Vm.CurrentPage);
        project = app.Vm.Session!.Project;
        Assert.NotEmpty(project.Repair.Main);

        await remPage.ReadInstallerFromPathAsync(TestPaths.NsisExe);
        Assert.Empty(project.Repair.Main);

        // Stop any background installer checks before converting.
        remPage.SkipInstallerChecksCommand.Execute(null);
        Assert.True(app.Vm.ConvertToPackageCommand.CanExecute(null));
        app.Vm.ConvertToPackageCommand.Execute(null);

        Assert.False(project.RemediationOnly);
        Assert.Empty(project.Repair.Main);
        Assert.DoesNotContain(project.AllSteps(), s => s.Step.Get("FilePath").Contains("ContosoAgent", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ConvertToPackageIsBlockedWhileRemediationReadExportOrPublishIsRunning()
    {
        using var app = new AppHarness();
        await app.Vm.NewRemediationCommand.ExecuteAsync(null);
        var remPage = Assert.IsType<IntunePageViewModel>(app.Vm.CurrentPage);
        var project = app.Vm.Session!.Project;
        project.App.Name = "Contoso Helper";
        remPage.RemovalDisplayName = "Contoso Helper";
        app.Vm.RefreshSession(force: true);

        Assert.True(app.Vm.ConvertToPackageCommand.CanExecute(null));

        remPage.IsReadingInstaller = true;
        Assert.False(app.Vm.ConvertToPackageCommand.CanExecute(null));
        app.Vm.ConvertToPackageCommand.Execute(null);
        Assert.True(project.RemediationOnly);
        remPage.IsReadingInstaller = false;

        Assert.True(app.Vm.ConvertToPackageCommand.CanExecute(null));

        remPage.IsPublishingRemediation = true;
        Assert.False(app.Vm.ConvertToPackageCommand.CanExecute(null));
        app.Vm.ConvertToPackageCommand.Execute(null);
        Assert.True(project.RemediationOnly);
        remPage.IsPublishingRemediation = false;

        Assert.True(app.Vm.ConvertToPackageCommand.CanExecute(null));

        remPage.IsExportingRemediation = true;
        Assert.False(app.Vm.ConvertToPackageCommand.CanExecute(null));
        remPage.IsExportingRemediation = false;

        Assert.True(app.Vm.ConvertToPackageCommand.CanExecute(null));
    }

    [Fact]
    public void RemovalExclusionAndRemediationStepIssuesClassifyAndNavigateToTheRightView()
    {
        using var app = new AppHarness();
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Experience.RemovalExclusions = @"C:\bad\proc*";
        project.Intune.DeployMode = "InvalidMode";
        project.Detection.Requirements.MinimumMemoryMB = -512;
        app.Vm.OpenSession(project, null);

        app.Vm.GoToSection("intune");
        var intuneHub = Assert.IsType<IntuneHubViewModel>(app.Vm.CurrentPage);
        intuneHub.Intune.IsRuntimeOverridesExpanded = false;
        intuneHub.Detection.IsHardwareRequirementsExpanded = false;

        // Removal exclusion issue belongs on Removal remediation, not Company Portal.
        Assert.Contains(intuneHub.Intune.RemediationIssues, i => i.Message.Contains("removal exclusion", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(intuneHub.Intune.CompanyPortalIssues, i => i.Message.Contains("removal exclusion", StringComparison.OrdinalIgnoreCase));

        var exclusionIssue = app.Vm.Session!.Issues.Single(i => i.Message.Contains("removal exclusion", StringComparison.OrdinalIgnoreCase));
        app.Vm.GoToSection("overview");
        app.Vm.GoTo(exclusionIssue);
        Assert.Same(intuneHub, app.Vm.CurrentPage);
        Assert.Equal(IntuneHubTab.Remediation, intuneHub.SelectedTab);

        // Runtime override issue selects Company Portal and expands Runtime Overrides.
        var deployModeIssue = app.Vm.Session.Issues.Single(i => i.Message.Contains("Deploy mode", StringComparison.OrdinalIgnoreCase));
        app.Vm.GoTo(deployModeIssue);
        Assert.Equal(IntuneHubTab.CompanyPortal, intuneHub.SelectedTab);
        Assert.True(intuneHub.Intune.IsRuntimeOverridesExpanded);

        // Negative hardware requirement issue selects Detection and expands Hardware Requirements.
        var memoryIssue = app.Vm.Session.Issues.Single(i => i.Message.Contains("cannot be negative", StringComparison.OrdinalIgnoreCase));
        app.Vm.GoTo(memoryIssue);
        Assert.Equal(IntuneHubTab.Detection, intuneHub.SelectedTab);
        Assert.True(intuneHub.Detection.IsHardwareRequirementsExpanded);

        // In standalone remediation mode, a non-inline step issue navigates directly to Uninstall & cleanup and selects the step.
        var remProject = ProjectFactory.CreateForRemoval("Packaging team", "Contoso");
        remProject.App.Name = "Contoso Agent";
        remProject.App.Vendor = "Contoso";
        var primary = StepCatalog.Create("uninstall-app", new Dictionary<string, string> { ["Name"] = "Contoso Agent" });
        var unsupported = StepCatalog.Create("set-reg", new Dictionary<string, string>
        {
            ["Key"] = @"HKLM\SOFTWARE\Contoso",
            ["Name"] = "Flag",
            ["Type"] = "String",
            ["Value"] = "1",
        });
        remProject.Uninstall.Main.Add(primary);
        remProject.Uninstall.Post.Add(unsupported);
        app.Vm.OpenSession(remProject, null);

        var unsupportedIssue = app.Vm.Session!.Issues.Single(i => i.Area == IssueArea.Intune && i.Step == unsupported);
        app.Vm.GoTo(unsupportedIssue);
        var stepsPage = Assert.IsType<FlowPageViewModel>(app.Vm.CurrentPage);
        Assert.Same(unsupported, stepsPage.SelectedStep?.Step);
    }

    [Fact]
    public void ArchitectureAndIntuneChoicesMatchCaseInsensitivelyAndFollowLinkedAppArchitecture()
    {
        using var app = new AppHarness();
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.App.Architecture = "x64";
        project.Detection.Requirements.Architecture = "X64";
        project.Intune.InstallExperience = "USER";
        project.Intune.RestartBehavior = "SUPPRESS";
        project.Intune.DeployMode = "auto";
        app.Vm.OpenSession(project, null);

        app.Vm.GoToSection("intune");
        var intuneHub = Assert.IsType<IntuneHubViewModel>(app.Vm.CurrentPage);
        Assert.Equal("user", intuneHub.Intune.SelectedInstallExperience.Value);
        Assert.Equal("suppress", intuneHub.Intune.SelectedRestartBehavior.Value);
        Assert.Equal(string.Empty, intuneHub.Intune.SelectedDeployMode.Value);
        Assert.Equal("x64", intuneHub.Detection.SelectedArchitecture?.Value);

        var changedProperties = new HashSet<string>(StringComparer.Ordinal);
        intuneHub.Detection.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
            {
                changedProperties.Add(e.PropertyName);
            }
        };

        // Changing App.Architecture updates linked Requirements.Architecture and notifies SelectedArchitecture.
        project.App.Architecture = "arm64";
        Assert.Equal("arm64", project.Detection.Requirements.Architecture);
        Assert.Contains(nameof(DetectionPageViewModel.SelectedArchitecture), changedProperties);
        Assert.Equal("arm64", intuneHub.Detection.SelectedArchitecture?.Value);

        // Switching to a script-based detection rule notifies CanAddAnotherRule.
        changedProperties.Clear();
        intuneHub.Detection.SelectedMethod = intuneHub.Detection.Methods.Single(m => m.Kind == DetectionKind.Script);
        Assert.False(intuneHub.Detection.CanAddAnotherRule);
        Assert.Contains(nameof(DetectionPageViewModel.CanAddAnotherRule), changedProperties);
    }

    [Fact]
    public void UncheckingOnlyOfferDeferWhenAppsAreOpenKeepsDeferralsEnabled()
    {
        var options = new WelcomeOptions
        {
            Mode = WelcomeMode.Always,
            Silent = false,
            AllowDefer = false,
            AllowDeferOnlyWhenAppsOpen = true,
            DeferTimes = 3,
        };
        var editor = new WelcomeEditorViewModel(options);
        try
        {
            Assert.True(editor.DeferralsEnabled);
            Assert.True(editor.OnlyWhenAppsOpen);

            editor.OnlyWhenAppsOpen = false;

            Assert.True(editor.DeferralsEnabled);
            Assert.True(options.AllowDefer);
            Assert.False(options.AllowDeferOnlyWhenAppsOpen);
        }
        finally
        {
            editor.Detach();
        }
    }

    [Fact]
    public async Task RefreshingAndChoosingPreviousPackageClearsStaleProblemsAndDropsSessionSwitchedReads()
    {
        using var app = new AppHarness();
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Status.PreviousPackage = Path.Combine(app.Work, "missing-previous-output");
        app.Vm.OpenSession(project, null);
        app.Vm.GoToSection("test");
        var build = Assert.IsType<BuildPageViewModel>(app.Vm.CurrentPage);

        await build.RefreshPreviousAsync();
        Assert.True(build.HasPreviousProblem);
        Assert.False(build.HasPrevious);

        // Clearing PreviousPackage and refreshing clears the stale PreviousProblem banner.
        project.Status.PreviousPackage = string.Empty;
        await build.RefreshPreviousAsync();
        Assert.False(build.HasPreviousProblem);
        Assert.Empty(build.PreviousProblem);

        // Build a valid earlier package folder for ChoosePrevious.
        var previousFolder = Directory.CreateDirectory(Path.Combine(app.Work, "prev-1.0.0")).FullName;
        var prevProject = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        prevProject.App.Version = "1.0.0";
        File.WriteAllBytes(Path.Combine(previousFolder, IntuneArtifacts.SetupFile), [0x4D, 0x5A]);
        File.WriteAllText(Path.Combine(previousFolder, "Invoke-AppDeployToolkit.ps1"), ScriptGenerator.Generate(prevProject));

        // Switch sessions while ChoosePrevious is awaiting folder selection; the abandoned build page must ignore it.
        var gatedDialogs = new GatedFolderDialogs();
        var settings = new AppSettings { StorageFolder = app.Work, PersistChanges = false, DefaultToolkitVersion = "4.1.8" };
        using var vm = new MainWindowViewModel(gatedDialogs, settings, app.Vm.Toolkits);
        var firstProject = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        vm.OpenSession(firstProject, null);
        vm.GoToSection("test");
        var firstBuild = Assert.IsType<BuildPageViewModel>(vm.CurrentPage);

        var picking = firstBuild.ChoosePreviousCommand.ExecuteAsync(null);
        var secondProject = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        vm.OpenSession(secondProject, null);

        gatedDialogs.FolderTcs.SetResult(previousFolder);
        await picking;

        Assert.Empty(firstProject.Status.PreviousPackage);
        Assert.Empty(secondProject.Status.PreviousPackage);
        Assert.False(firstBuild.HasPrevious);
    }

    [Fact]
    public async Task AddingSharedExtensionsInSettingsRefreshesOpenViewsAndDisposedWindowIgnoresLateToasts()
    {
        using var app = new AppHarness();
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Toolkit.Extensions.Add("PSAppDeployToolkit.Contoso");
        project.Signing.Enabled = true;
        var custom = new Step("custom", new Dictionary<string, string> { ["Script"] = "Invoke-ADTContosoHelper" });
        project.Install.Post.Add(custom);
        app.Vm.OpenSession(project, null);

        // Start the custom step editor and inspect Build -> Signing before the extension exists in Settings.
        var flow = app.OpenFlow(DeploymentType.Install);
        flow.Select(custom);
        var editor = flow.SelectedStep!.Editor!;
        editor.Start(custom.Get("Script"));
        await editor.Checking;

        Assert.Contains(app.Vm.Session!.Issues, i => i.Message.Contains("PSAppDeployToolkit.Contoso", StringComparison.Ordinal));
        Assert.Contains(editor.Problems, p => p.Text.Contains("Invoke-ADTContosoHelper", StringComparison.Ordinal));

        app.Vm.GoToSection("signing");
        var build = Assert.IsType<BuildPageViewModel>(app.Vm.CurrentPage);
        Assert.DoesNotContain(build.Signing.Files, f => f.Contains("PSAppDeployToolkit.Contoso.psm1", StringComparison.OrdinalIgnoreCase));

        // Navigate to Settings -> Extensions and import the extension into the shared library.
        app.Vm.GoToSection("settings-extensions");
        var extSource = Directory.CreateDirectory(Path.Combine(app.Work, "ext-src", "PSAppDeployToolkit.Contoso")).FullName;
        File.WriteAllText(Path.Combine(extSource, "PSAppDeployToolkit.Contoso.psm1"), "function Invoke-ADTContosoHelper { }");
        app.Vm.Extensions.ImportFolder(extSource);
        app.Vm.SettingsPage.RefreshExtensions();
        await editor.Checking;

        Assert.DoesNotContain(app.Vm.Session.Issues, i => i.Message.Contains("PSAppDeployToolkit.Contoso", StringComparison.Ordinal));
        Assert.Empty(editor.Problems);
        Assert.Contains(build.Signing.Files, f => f.Contains("PSAppDeployToolkit.Contoso.psm1", StringComparison.OrdinalIgnoreCase));

        // Disposing MainWindowViewModel ignores late ShowToast and RefreshSession calls.
        app.Vm.Toast = null;
        app.Vm.Dispose();
        app.Vm.ShowToast("Late background completion");
        app.Vm.RefreshSession(force: true);
        Assert.Null(app.Vm.Toast);
    }

    [Fact]
    public async Task AppSettingsSynchronizesConcurrentRecentProjectUpdatesAndNormalizesThemeCase()
    {
        using var work = TestPaths.Temp();
        File.WriteAllText(Path.Combine(work, "settings.json"), """
            {
              "theme": "dark",
              "defaultExtensions": [ "PSAppDeployToolkit.Contoso" ]
            }
            """);

        var loaded = AppSettings.Load(work);
        Assert.Equal("Dark", loaded.Theme);

        // ApplyBrandingAndToolkitDefaults tolerates null/whitespace entries in existing project extensions.
        var project = ProjectFactory.CreateEmpty();
        project.Toolkit.Extensions.Add(null!);
        loaded.ApplyBrandingAndToolkitDefaults(project);
        Assert.Contains("PSAppDeployToolkit.Contoso", project.Toolkit.Extensions);

        using var app = new AppHarness();
        app.Settings.Theme = "light";
        Assert.Equal("Light", app.Vm.SettingsPage.SelectedTheme.Value);

        // Hammer AddRecentProject, RemoveRecentProject, SnapshotRecentProjects and Save concurrently.
        var tasks = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (var i = 0; i < 40; i++)
            {
                var path = Path.Combine(work, $"Project-{(worker + i) % 16}.pwproj");
                loaded.AddRecentProject(path);
                _ = loaded.SnapshotRecentProjects();
                if (i % 5 == 0)
                {
                    loaded.RemoveRecentProject(path);
                }
            }
        }));

        await Task.WhenAll(tasks);

        var snapshot = loaded.SnapshotRecentProjects();
        Assert.InRange(snapshot.Count, 0, 12);
        Assert.Equal(snapshot.Count, snapshot.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        var reloaded = AppSettings.Load(work);
        Assert.Equal("Dark", reloaded.Theme);
        Assert.InRange(reloaded.RecentProjects.Count, 0, 12);
    }

    private sealed class GatedFolderDialogs : IDialogs
    {
        public TaskCompletionSource<string?> FolderTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string?> OpenFileAsync(string title, params FileType[] types) => Task.FromResult<string?>(null);

        public Task<string?> SaveFileAsync(string title, string defaultName, string defaultExtension, params FileType[] types) => Task.FromResult<string?>(null);

        public Task<string?> PickFolderAsync(string title) => FolderTcs.Task;

        public Task<int> AskAsync(string title, string message, params string[] buttons) => Task.FromResult(0);

        public Task<InstallerUpdateChoice> ConfirmInstallerUpdateAsync(InstallerUpdate plan, KeepPreviousOffer? keep) => Task.FromResult(InstallerUpdateChoice.Cancel);

        public Task<bool> ShowAsync(DialogViewModel dialog) => Task.FromResult(false);

        public Task CopyTextAsync(string text) => Task.CompletedTask;
    }
}
