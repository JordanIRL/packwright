using Packwright.App.ViewModels;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;

namespace Packwright.Core.Tests;

/// <summary>Bulk removal remediation workflows on RemediationsPage and Start.</summary>
[Collection("Presentation")]
public sealed class BulkRemediationWorkflowTests
{
    [Fact]
    public async Task SelectingAFolderGeneratesRemediationsUpdatesExistingOnesAndRefreshesTheList()
    {
        using var app = new AppHarness();
        var remediationsRoot = Path.Combine(app.Work, "Remediations");
        var installersDir = Directory.CreateDirectory(Path.Combine(app.Work, "Installers")).FullName;
        File.Copy(TestPaths.Msi, Path.Combine(installersDir, "ContosoAgent.msi"));
        File.Copy(TestPaths.NsisExe, Path.Combine(installersDir, "FabrikamNotes.exe"));
        File.WriteAllText(Path.Combine(installersDir, "notes.txt"), "ignored");

        app.Vm.SettingsPage.RemediationsFolder = remediationsRoot;
        app.Vm.GoToSection("remediations");
        var page = app.Vm.RemediationsPage;

        app.Dialogs.FolderPath = installersDir;
        app.Dialogs.On<BulkRemediationDialogViewModel>(dialog =>
        {
            Assert.True(dialog.HasFolders);
            Assert.False(dialog.NeedsOutputFolder);
            Assert.True(dialog.CanConfirm);
            Assert.True(dialog.RemovesEveryCopy);
            return true;
        });

        await page.GenerateFromFolderCommand.ExecuteAsync(null);

        Assert.Equal(1, app.Dialogs.FolderCalls);
        Assert.False(page.IsGenerating);
        Assert.True(page.ShowBulkSummary);
        Assert.Equal("Success", page.BulkSummaryTone);
        Assert.Equal(2, page.BulkResults.Count);
        Assert.All(page.BulkResults, r => Assert.Equal(BulkRemediationOutcome.Created, r.Outcome));
        Assert.Contains("1 other file", page.BulkSummaryDetails);
        Assert.Equal(2, page.Entries.Count);

        // Running again on the same unchanged folder reports Unchanged without duplicating entries.
        await page.GenerateFromFolderCommand.ExecuteAsync(null);

        Assert.Equal(2, page.Entries.Count);
        Assert.Equal(2, page.BulkResults.Count);
        Assert.All(page.BulkResults, r => Assert.Equal(BulkRemediationOutcome.Unchanged, r.Outcome));

        // Dismissing the summary clears the card while keeping the generated library entries.
        page.DismissBulkSummaryCommand.Execute(null);
        Assert.False(page.ShowBulkSummary);
        Assert.Empty(page.BulkResults);
        Assert.Equal(2, page.Entries.Count);
    }

    [Fact]
    public async Task UpdatingAPublishedRemediationInBulkFlagsUnpublishedChangesAndPreservesHistory()
    {
        const string publishedScriptId = "8f1d4c3b-5a2e-4f90-a6c1-3d2e1f0a9b8c";
        using var app = new AppHarness();
        var remediationsRoot = Path.Combine(app.Work, "Remediations");
        app.Vm.SettingsPage.RemediationsFolder = remediationsRoot;
        app.Vm.GoToSection("remediations");
        var page = app.Vm.RemediationsPage;

        // First run creates the remediation in the library.
        app.Dialogs.OpenPaths = [TestPaths.Msi];
        app.Dialogs.On<BulkRemediationDialogViewModel>(_ => true);
        await page.GenerateFromFilesCommand.ExecuteAsync(null);

        Assert.Equal(1, app.Dialogs.OpenFilesCalls);
        var entry = Assert.Single(page.Entries);
        var initialHash = RemediationLibrary.ScriptsHash(entry.Folder);
        Assert.NotEmpty(initialHash);

        // Record a previous Intune publication against the initial scripts.
        RemediationLibrary.AddPublication(entry.Folder, new PublishedRemediation
        {
            ScriptId = publishedScriptId,
            DisplayName = entry.DisplayName,
            PublishedAt = DateTimeOffset.UtcNow.AddDays(-1),
            Scope = nameof(RemovalScope.Everywhere),
            ScriptsHash = initialHash,
        });
        page.Refresh();
        entry = Assert.Single(page.Entries);
        Assert.True(entry.IsPublished);
        Assert.False(entry.HasUnpublishedChanges);

        // Re-run in bulk with RestartIntuneAfterRemoval enabled so the generated scripts change.
        app.Dialogs.On<BulkRemediationDialogViewModel>(dialog =>
        {
            dialog.RestartIntuneAfterRemoval = true;
            Assert.True(dialog.ShowImeRestartConflictWarning);
            return true;
        });
        await page.GenerateFromFilesCommand.ExecuteAsync(null);

        var updatedItem = Assert.Single(page.BulkResults);
        Assert.Equal(BulkRemediationOutcome.Updated, updatedItem.Outcome);
        Assert.True(updatedItem.HasOutputFolder);

        var refreshed = Assert.Single(page.Entries);
        Assert.True(refreshed.IsPublished);
        Assert.Equal(publishedScriptId, Assert.Single(refreshed.Record.Published).ScriptId);
        Assert.True(refreshed.HasUnpublishedChanges);
    }

    [Fact]
    public async Task BulkGenerationPromptsForOutputFolderWhenRemediationsFolderIsUnset()
    {
        using var app = new AppHarness();
        Assert.Null(app.Settings.RemediationsRoot);
        app.Vm.GoToSection("remediations");
        var page = app.Vm.RemediationsPage;
        Assert.False(page.HasFolder);

        var chosenOutput = Path.Combine(app.Work, "ChosenRemediations");
        app.Dialogs.FolderPath = chosenOutput;
        var shown = 0;
        app.Dialogs.On<BulkRemediationDialogViewModel>(dialog =>
        {
            shown++;
            if (shown == 1)
            {
                Assert.True(dialog.NeedsOutputFolder);
                Assert.False(dialog.CanConfirm);
                Assert.True(dialog.HasOutputFolderProblem);
                // Clicking "Choose folder…" closes the dialog so the folder picker can open cleanly.
                dialog.BrowseOutputFolderCommand.Execute(null);
                return false;
            }

            Assert.Equal(chosenOutput, dialog.OutputFolder);
            Assert.True(dialog.CanConfirm);
            Assert.False(dialog.HasOutputFolderProblem);
            return true;
        });

        await page.StartBulkFromPathsAsync([TestPaths.Msi]);

        Assert.Equal(2, shown);
        Assert.Equal(1, app.Dialogs.FolderCalls);
        Assert.Equal(chosenOutput, app.Settings.RemediationsRoot);
        Assert.True(page.HasFolder);
        Assert.Single(page.Entries);
    }

    [Fact]
    public async Task SigningValidationAndOptionsInBulkDialogSignGeneratedScripts()
    {
        using var app = new AppHarness();
        var signer = new FakeSigner();
        app.Vm.Signer = signer;
        var remediationsRoot = Path.Combine(app.Work, "SignedRemediations");
        app.Vm.SettingsPage.RemediationsFolder = remediationsRoot;

        app.Dialogs.On<BulkRemediationDialogViewModel>(dialog =>
        {
            dialog.SignScripts = true;
            // With a single valid certificate, it is selected automatically.
            Assert.Equal(FakeSigner.Contoso, dialog.SelectedCertificate?.Certificate);
            Assert.True(dialog.CanConfirm);

            // An https:// timestamp URL disables Generate until fixed.
            dialog.TimestampServer = "https://timestamp.example.com";
            Assert.True(dialog.HasSigningProblem);
            Assert.False(dialog.CanConfirm);

            dialog.TimestampServer = "http://timestamp.example.com";
            Assert.False(dialog.HasSigningProblem);
            Assert.True(dialog.CanConfirm);

            dialog.SignPublishScript = true;
            return true;
        });

        await app.Vm.RemediationsPage.StartBulkFromPathsAsync([TestPaths.Msi]);

        var item = Assert.Single(app.Vm.RemediationsPage.BulkResults);
        Assert.Equal(BulkRemediationOutcome.Created, item.Outcome);
        Assert.NotNull(item.OutputFolder);
        Assert.True(ScriptSigning.HasSignature(File.ReadAllText(Path.Combine(item.OutputFolder!, RemovalRemediation.DetectionFile))));
        Assert.True(ScriptSigning.HasSignature(File.ReadAllText(Path.Combine(item.OutputFolder!, RemovalRemediation.RemediationFile))));
        Assert.True(ScriptSigning.HasSignature(File.ReadAllText(Path.Combine(item.OutputFolder!, RemovalRemediation.PublishFile))));
    }

    [Fact]
    public async Task DroppingAFolderOrMultipleInstallersOnStartRemediationTileRoutesToBulkRemediations()
    {
        using var app = new AppHarness();
        var remediationsRoot = Path.Combine(app.Work, "StartDropRemediations");
        app.Vm.SettingsPage.RemediationsFolder = remediationsRoot;

        var installersDir = Directory.CreateDirectory(Path.Combine(app.Work, "DroppedInstallers")).FullName;
        File.Copy(TestPaths.Msi, Path.Combine(installersDir, "ContosoAgent.msi"));

        app.Dialogs.On<BulkRemediationDialogViewModel>(dialog =>
        {
            Assert.True(dialog.HasFolders);
            dialog.RemovesUserCopies = true;
            return true;
        });

        await app.Vm.Home.OpenDroppedForRemediationAsync([installersDir]);

        Assert.Same(app.Vm.RemediationsPage, app.Vm.CurrentPage);
        var entry = Assert.Single(app.Vm.RemediationsPage.Entries);
        Assert.Contains("user profile", entry.Record.Scope, StringComparison.OrdinalIgnoreCase);

        // Navigating via the Start top-strip Remediations button also opens RemediationsPage.
        app.Vm.Navigate<HomeViewModel>();
        Assert.Same(app.Vm.Home, app.Vm.CurrentPage);
        app.Vm.Home.RemediationsCommand.Execute(null);
        Assert.Same(app.Vm.RemediationsPage, app.Vm.CurrentPage);
    }

    [Fact]
    public async Task CancellingBulkOptionsDialogDoesNotGenerateAnything()
    {
        using var app = new AppHarness();
        var remediationsRoot = Path.Combine(app.Work, "CancelledBulk");
        app.Vm.SettingsPage.RemediationsFolder = remediationsRoot;
        app.Dialogs.Ignore();

        await app.Vm.RemediationsPage.StartBulkFromPathsAsync([TestPaths.Msi]);

        Assert.False(app.Vm.RemediationsPage.ShowBulkSummary);
        Assert.Empty(app.Vm.RemediationsPage.Entries);
        Assert.False(Directory.Exists(remediationsRoot));
    }

    [Fact]
    public async Task SwitchingToEveryCopyInBulkDialogClearsRestartIntuneOptionAndPreferencesPersistForSession()
    {
        using var app = new AppHarness();
        var remediationsRoot = Path.Combine(app.Work, "PrefsBulk");
        app.Vm.SettingsPage.RemediationsFolder = remediationsRoot;

        app.Dialogs.On<BulkRemediationDialogViewModel>(dialog =>
        {
            dialog.RemovesUserCopies = true;
            dialog.RestartIntuneAfterRemoval = true;
            Assert.False(dialog.ShowImeRestartConflictWarning);

            dialog.RemovesEveryCopy = true;
            Assert.False(dialog.RestartIntuneAfterRemoval);

            dialog.RemovesUserCopies = true;
            dialog.RestartIntuneAfterRemoval = true;
            return true;
        });

        await app.Vm.RemediationsPage.StartBulkFromPathsAsync([TestPaths.Msi]);

        // Second run remembers the scope and IME restart option from the earlier run in this session.
        app.Dialogs.On<BulkRemediationDialogViewModel>(dialog =>
        {
            Assert.True(dialog.RemovesUserCopies);
            Assert.True(dialog.RestartIntuneAfterRemoval);
            return false;
        });

        await app.Vm.RemediationsPage.StartBulkFromPathsAsync([TestPaths.Msi]);
    }

    [Fact]
    public async Task ChoosingAFolderFromStartRemediationMenuNavigatesAndRunsBulkGeneration()
    {
        using var app = new AppHarness();
        var remediationsRoot = Path.Combine(app.Work, "StartFolderRemediations");
        app.Vm.SettingsPage.RemediationsFolder = remediationsRoot;

        var installersDir = Directory.CreateDirectory(Path.Combine(app.Work, "FolderInstallers")).FullName;
        File.Copy(TestPaths.Msi, Path.Combine(installersDir, "ContosoAgent.msi"));

        // Cancelling the folder picker stays on Start without starting bulk generation.
        app.Dialogs.FolderPath = null;
        await app.Vm.Home.NewRemediationFromFolderCommand.ExecuteAsync(null);
        Assert.Equal(1, app.Dialogs.FolderCalls);
        Assert.Same(app.Vm.Home, app.Vm.CurrentPage);
        Assert.False(app.Vm.RemediationsPage.ShowBulkSummary);
        Assert.Empty(app.Vm.RemediationsPage.Entries);

        // Busy guard ignores invocation while Start is busy.
        using (app.Vm.Home.EnterBusy())
        {
            await app.Vm.Home.NewRemediationFromFolderCommand.ExecuteAsync(null);
        }

        Assert.Equal(1, app.Dialogs.FolderCalls);

        // Picking a folder navigates to Remediations and runs bulk generation.
        app.Dialogs.FolderPath = installersDir;
        app.Dialogs.On<BulkRemediationDialogViewModel>(dialog =>
        {
            Assert.True(dialog.HasFolders);
            return true;
        });

        await app.Vm.Home.NewRemediationFromFolderCommand.ExecuteAsync(null);

        Assert.Equal(2, app.Dialogs.FolderCalls);
        Assert.Same(app.Vm.RemediationsPage, app.Vm.CurrentPage);
        Assert.True(app.Vm.RemediationsPage.ShowBulkSummary);
        Assert.Equal(BulkRemediationOutcome.Created, Assert.Single(app.Vm.RemediationsPage.BulkResults).Outcome);
        var entry = Assert.Single(app.Vm.RemediationsPage.Entries);
        Assert.Contains("Agent", entry.AppName, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ChoosingInstallersFromStartRemediationMenuHandlesCancelledSingleAndMultipleSelections()
    {
        using var app = new AppHarness();
        var remediationsRoot = Path.Combine(app.Work, "StartInstallersRemediations");
        app.Vm.SettingsPage.RemediationsFolder = remediationsRoot;

        var msi = Path.Combine(app.Work, "ContosoAgent.msi");
        var exe = Path.Combine(app.Work, "FabrikamNotes.exe");
        File.Copy(TestPaths.Msi, msi);
        File.Copy(TestPaths.NsisExe, exe);

        // Cancelling the file picker stays on Start without opening a project or running bulk.
        app.Dialogs.OpenPaths = [];
        await app.Vm.Home.NewRemediationFromInstallersCommand.ExecuteAsync(null);
        Assert.Equal(1, app.Dialogs.OpenFilesCalls);
        Assert.Same(app.Vm.Home, app.Vm.CurrentPage);
        Assert.Null(app.Vm.Session);
        Assert.Empty(app.Vm.RemediationsPage.Entries);

        // Busy guard ignores invocation while Start is busy.
        using (app.Vm.Home.EnterBusy())
        {
            await app.Vm.Home.NewRemediationFromInstallersCommand.ExecuteAsync(null);
        }

        Assert.Equal(1, app.Dialogs.OpenFilesCalls);

        // Picking a single installer preserves the single-installer remediation editor workflow.
        app.Dialogs.OpenPaths = [msi];
        await app.Vm.Home.NewRemediationFromInstallersCommand.ExecuteAsync(null);
        Assert.Equal(2, app.Dialogs.OpenFilesCalls);
        Assert.True(app.Vm.IsRemediationOnly);
        var remediation = Assert.IsType<IntunePageViewModel>(app.Vm.CurrentPage);
        Assert.True(remediation.HasReadInstaller);
        Assert.Equal("ContosoAgent.msi", remediation.ReadInstallerName);
        remediation.SkipInstallerChecksCommand.Execute(null);

        // Picking multiple installers navigates to Remediations and runs bulk generation.
        app.Vm.Navigate<HomeViewModel>();
        Assert.Same(app.Vm.Home, app.Vm.CurrentPage);
        app.Dialogs.OpenPaths = [msi, exe];
        app.Dialogs.On<BulkRemediationDialogViewModel>(dialog =>
        {
            Assert.False(dialog.HasFolders);
            return true;
        });

        await app.Vm.Home.NewRemediationFromInstallersCommand.ExecuteAsync(null);

        Assert.Equal(3, app.Dialogs.OpenFilesCalls);
        Assert.Same(app.Vm.RemediationsPage, app.Vm.CurrentPage);
        Assert.True(app.Vm.RemediationsPage.ShowBulkSummary);
        Assert.Equal(2, app.Vm.RemediationsPage.Entries.Count);
    }
}
