using Packwright.App.ViewModels;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;

namespace Packwright.Core.Tests;

/// <summary>Bulk runs leave project remediations and ones being published alone.</summary>
[Collection("Presentation")]
public sealed class BulkRemediationSafetyTests
{
    private const string ScriptId = "11111111-1111-1111-1111-111111111111";

    /// <summary>A remediation in the library with cleanup that only its project knows.</summary>
    private static string SaveTailored(string root, string? projectPath)
    {
        var project = ProjectFactory.CreateForRemovalFromInstaller(TestPaths.Msi);
        project.Uninstall.Post.Add(new Step("remove-leftovers", new Dictionary<string, string> { ["Folders"] = @"$envProgramData\Tailored" }));
        var plan = RemovalPlan.For(project);
        using var built = TestPaths.Temp();
        RemovalRemediation.WriteTo(built, project, plan);
        return RemediationLibrary.Save(root, built, plan, projectPath, [Publication("sent")])!;
    }

    private static PublishedRemediation Publication(string hash) => new()
    {
        TenantId = "tenant", ScriptId = ScriptId, PublishedAt = new DateTimeOffset(2026, 3, 1, 9, 0, 0, TimeSpan.Zero), ScriptsHash = hash, Scope = nameof(RemovalScope.Everywhere),
    };

    private static string Remediate(string folder) => File.ReadAllText(Path.Combine(folder, RemovalRemediation.RemediationFile));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABulkRunKeepsScriptsMadeFromAProjectUnlessToldToReplaceThem(bool projectIsSaved)
    {
        using var work = TestPaths.Temp();
        var root = Path.Combine(work, "Library");
        var path = Path.Combine(work, "Contoso Agent.pwproj");
        File.WriteAllText(path, "{}");
        var folder = SaveTailored(root, projectIsSaved ? path : null);
        var files = Directory.GetFiles(folder).ToDictionary(f => f, File.ReadAllText);

        var kept = Assert.Single((await BulkRemediation.GenerateAsync([TestPaths.Msi], root)).Items);

        Assert.Equal((BulkRemediationOutcome.Skipped, folder), (kept.Outcome, kept.OutputFolder));
        Assert.Equal(projectIsSaved ? "Kept the scripts from Contoso Agent.pwproj. Open the project to change them." : "Kept the scripts exported from a project.", kept.Message);
        Assert.Equal(projectIsSaved ? path : null, kept.ProjectPath);
        Assert.Equal(files, Directory.GetFiles(folder).ToDictionary(f => f, File.ReadAllText));

        var replaced = Assert.Single((await BulkRemediation.GenerateAsync([TestPaths.Msi], root, new BulkRemediationOptions { ReplaceProjectRemediations = true })).Items);

        Assert.Equal((BulkRemediationOutcome.Updated, folder), (replaced.Outcome, replaced.OutputFolder));
        Assert.Contains("The project's own cleanup, processes and scope tags aren't in the new scripts.", replaced.Warnings);
        Assert.DoesNotContain("Tailored", Remediate(folder), StringComparison.Ordinal);
        var record = RemediationLibrary.ReadRecord(folder);
        Assert.False(record.IsFromProject);
        Assert.Equal(ScriptId, Assert.Single(record.Published).ScriptId);

        // Now it's a bulk remediation like any other.
        var next = Assert.Single((await BulkRemediation.GenerateAsync([TestPaths.Msi], root, new BulkRemediationOptions { RestartIntuneAfterRemoval = true })).Items);
        Assert.Equal(BulkRemediationOutcome.Updated, next.Outcome);
        Assert.Empty(next.Warnings);
    }

    [Fact]
    public async Task ReplacingProjectRemediationsIsOffEachTimeAndAKeptOneOpensItsProject()
    {
        using var app = new AppHarness();
        var root = Path.Combine(app.Work, "Library");
        var path = Path.Combine(app.Work, "Contoso Agent.pwproj");
        Serialization.ProjectSerializer.Save(ProjectFactory.CreateForRemovalFromInstaller(TestPaths.Msi), path);
        SaveTailored(root, path);
        app.Vm.SettingsPage.RemediationsFolder = root;
        app.Vm.GoToSection("remediations");
        var page = app.Vm.RemediationsPage;
        Assert.StartsWith(page.Entries.Single().Record.Publisher!, page.Entries.Single().Details, StringComparison.Ordinal);

        app.Dialogs.On<BulkRemediationDialogViewModel>(dialog =>
        {
            Assert.False(dialog.ReplaceProjectRemediations);
            Assert.EndsWith("except ones made from a project.", dialog.SourceDetail, StringComparison.Ordinal);
            return true;
        });
        await page.StartBulkFromPathsAsync([TestPaths.Msi]);
        var row = Assert.Single(page.BulkResults);
        Assert.Equal(BulkRemediationOutcome.Skipped, row.Outcome);
        Assert.True(row.HasProject);
        Assert.StartsWith(row.Item.Publisher, row.Subtitle, StringComparison.Ordinal);

        app.Dialogs.On<BulkRemediationDialogViewModel>(dialog => dialog.ReplaceProjectRemediations = true);
        await page.StartBulkFromPathsAsync([TestPaths.Msi]);
        Assert.Equal(BulkRemediationOutcome.Updated, Assert.Single(page.BulkResults).Outcome);
        Assert.False(Assert.Single(page.BulkResults).HasProject);

        app.Dialogs.On<BulkRemediationDialogViewModel>(dialog =>
        {
            Assert.False(dialog.ReplaceProjectRemediations);
            return false;
        });
        await page.StartBulkFromPathsAsync([TestPaths.Msi]);

        await page.OpenBulkItemProjectCommand.ExecuteAsync(row);
        Assert.Equal(path, app.Vm.Session!.FilePath);
    }

    [Fact]
    public async Task ABulkRunDoesNotStartWhileARemediationIsBeingPublished()
    {
        using var app = new AppHarness();
        var root = Path.Combine(app.Work, "Library");
        await BulkRemediation.GenerateAsync([TestPaths.Msi], root);
        app.Vm.SettingsPage.RemediationsFolder = root;
        app.Vm.GoToSection("remediations");
        var page = app.Vm.RemediationsPage;
        var entry = Assert.Single(page.Entries);
        app.Dialogs.On<BulkRemediationDialogViewModel>(_ => true);
        var before = Remediate(entry.Folder);
        var bulkCouldStart = true;
        app.Vm.PublishRunner = async (_, _) =>
        {
            bulkCouldStart = page.CanStartBulk || page.GenerateFromFolderCommand.CanExecute(null) || page.GenerateFromFilesCommand.CanExecute(null);
            await page.StartBulkFromPathsAsync([TestPaths.NsisExe]);
            return 1;
        };

        await page.PublishCommand.ExecuteAsync(entry);

        Assert.False(bulkCouldStart);
        Assert.Equal(0, app.Dialogs.Shown);
        Assert.Equal(before, Remediate(entry.Folder));
        Assert.Single(RemediationLibrary.List(root));
        Assert.True(page.CanStartBulk);

        // A publish that started while the options were open stops the run too.
        app.Dialogs.On<BulkRemediationDialogViewModel>(_ => entry.IsPublishing = true);
        await page.StartBulkFromPathsAsync([TestPaths.NsisExe]);
        Assert.Equal(1, app.Dialogs.Shown);
        Assert.Single(RemediationLibrary.List(root));
        entry.IsPublishing = false;
        Assert.True(page.CanStartBulk);
    }

    [Fact]
    public async Task PublishingAndDeletingWaitForABulkRun()
    {
        using var app = new AppHarness();
        var root = Path.Combine(app.Work, "Library");
        await BulkRemediation.GenerateAsync([TestPaths.Msi], root);
        app.Vm.SettingsPage.RemediationsFolder = root;
        app.Vm.GoToSection("remediations");
        var page = app.Vm.RemediationsPage;
        var entry = Assert.Single(page.Entries);
        var publishes = 0;
        app.Vm.PublishRunner = (_, _) => Task.FromResult(++publishes);
        app.Dialogs.On<BulkRemediationDialogViewModel>(_ => true);
        var (sawRun, couldChange, notified) = (false, false, false);
        entry.PropertyChanged += (_, e) => notified |= e.PropertyName == nameof(RemediationEntryViewModel.CanChange);
        page.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(RemediationsPageViewModel.BulkStatusText) && page.IsGenerating && !sawRun)
            {
                sawRun = true;
                couldChange = entry.CanChange;
                page.PublishCommand.Execute(entry);
                page.DeleteCommand.Execute(entry);
            }
        };

        await page.StartBulkFromPathsAsync([TestPaths.NsisExe]);

        Assert.True(sawRun);
        Assert.False(couldChange);
        Assert.True(notified);
        Assert.Equal(0, publishes);
        Assert.Empty(app.Dialogs.Asked);
        Assert.True(Directory.Exists(entry.Folder));
        Assert.All(page.Entries, e => Assert.True(e.CanChange));
    }

    [Fact]
    public async Task ScriptsThatChangeDuringAPublishStillNeedPublishing()
    {
        using var app = new AppHarness();
        var root = Path.Combine(app.Work, "Library");
        await BulkRemediation.GenerateAsync([TestPaths.Msi], root);
        app.Vm.SettingsPage.RemediationsFolder = root;
        app.Vm.GoToSection("remediations");
        var page = app.Vm.RemediationsPage;
        var entry = Assert.Single(page.Entries);
        var sent = RemediationLibrary.ScriptsHash(entry.Folder);
        app.Vm.PublishRunner = (launch, _) =>
        {
            File.AppendAllText(Path.Combine(entry.Folder, RemovalRemediation.RemediationFile), "\r\n# Built again");
            File.WriteAllText(launch.ResultPath, $$"""{"succeeded":true,"scriptId":"{{ScriptId}}","tenantId":"tenant","displayName":"Remove Agent","published":"2026-03-01T09:00:00Z"}""");
            return Task.FromResult(0);
        };

        await page.PublishCommand.ExecuteAsync(entry);

        Assert.Equal(sent, Assert.Single(RemediationLibrary.ReadSavedRecord(entry.Folder)!.Published).ScriptsHash);
        Assert.True(entry.HasUnpublishedChanges);
    }

    [Fact]
    public async Task ABulkRunKeepsAProjectsScriptsAfterItsFileIsRenamed()
    {
        using var work = TestPaths.Temp();
        var root = Path.Combine(work, "Library");
        var path = Path.Combine(work, "Agent.pwproj");
        File.WriteAllText(path, "{}");
        var folder = SaveTailored(root, path);
        File.Move(path, Path.Combine(work, "Agent 2.pwproj"));

        var item = Assert.Single((await BulkRemediation.GenerateAsync([TestPaths.Msi], root)).Items);

        Assert.Equal((BulkRemediationOutcome.Skipped, "Kept the scripts from Agent.pwproj, which was moved or deleted."), (item.Outcome, item.Message));
        Assert.Contains("Tailored", Remediate(folder), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABulkRunAndAPublishFromTheProjectsPageWaitForEachOther()
    {
        using var app = new AppHarness();
        var root = Path.Combine(app.Work, "Library");
        app.Vm.SettingsPage.RemediationsFolder = root;
        await app.CreateAsync(TestPaths.Msi);
        app.Vm.GoToSection("remediation");
        var intune = Assert.IsType<IntuneHubViewModel>(app.Vm.CurrentPage).Intune;
        await intune.ExportRemediationCommand.ExecuteAsync(null);
        var folder = intune.ExportedRemediationPath;
        Assert.StartsWith(root, folder, StringComparison.OrdinalIgnoreCase);
        var sent = RemediationLibrary.ScriptsHash(folder);
        var page = app.Vm.RemediationsPage;
        app.Dialogs.On<BulkRemediationDialogViewModel>(d => d.ReplaceProjectRemediations = d.RestartIntuneAfterRemoval = true);
        var (publishes, couldStart, notified) = (0, true, false);
        page.PropertyChanged += (_, e) => notified |= e.PropertyName == nameof(page.CanStartBulk);
        app.Vm.PublishRunner = async (_, _) =>
        {
            publishes++;
            couldStart = page.CanStartBulk;
            await page.StartBulkFromPathsAsync([TestPaths.Msi]);
            return 1;
        };

        await intune.PublishRemediationAsync(folder);

        Assert.Equal((1, false, true), (publishes, couldStart, notified));
        Assert.Equal(sent, RemediationLibrary.ScriptsHash(folder));
        Assert.True(page.CanStartBulk);

        // The other way round, the scripts can be replaced at any moment.
        Task? during = null;
        page.PropertyChanged += (_, e) =>
        {
            if (page.IsGenerating && during is null)
            {
                during = intune.PublishRemediationAsync(folder);
            }
        };
        await page.StartBulkFromPathsAsync([TestPaths.Msi]);
        Assert.NotNull(during);
        await during;
        Assert.Equal(1, publishes);
        Assert.NotEqual(sent, RemediationLibrary.ScriptsHash(folder));
    }

    [Fact]
    public async Task ARowCannotBePublishedWhileAProjectPublishes()
    {
        using var app = new AppHarness();
        app.Vm.SettingsPage.RemediationsFolder = Path.Combine(app.Work, "Library");
        await app.CreateAsync(TestPaths.Msi);
        app.Vm.GoToSection("remediation");
        var intune = Assert.IsType<IntuneHubViewModel>(app.Vm.CurrentPage).Intune;
        await intune.ExportRemediationCommand.ExecuteAsync(null);
        app.Vm.GoToSection("remediations");
        var page = app.Vm.RemediationsPage;
        var entry = Assert.Single(page.Entries);
        var (publishes, couldChange) = (0, true);
        app.Vm.PublishRunner = async (_, _) =>
        {
            if (++publishes == 1)
            {
                couldChange = entry.CanChange;
                await page.PublishCommand.ExecuteAsync(entry);
            }

            return 1;
        };

        await intune.PublishRemediationAsync(intune.ExportedRemediationPath);

        Assert.Equal((1, false), (publishes, couldChange));
        Assert.True(Assert.Single(page.Entries).CanChange);
    }
}
