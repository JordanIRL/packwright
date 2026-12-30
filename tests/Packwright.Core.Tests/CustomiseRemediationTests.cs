using System.Text.Json.Nodes;
using Packwright.App.ViewModels;
using Packwright.Core.Models;
using Packwright.Core.Packaging;

namespace Packwright.Core.Tests;

/// <summary>Opening the installer of a bulk remediation as a project, to change what it removes.</summary>
[Collection("Presentation")]
public sealed class CustomiseRemediationTests : IDisposable
{
    private const string PublishedId = "8f1d4c3b-5a2e-4f90-a6c1-3d2e1f0a9b8c";
    private readonly AppHarness _app = new();
    private readonly string _msi;

    public CustomiseRemediationTests()
    {
        _msi = Path.Combine(_app.Work, "ContosoAgent.msi");
        File.Copy(TestPaths.Msi, _msi);
        _app.Vm.SettingsPage.RemediationsFolder = Path.Combine(_app.Work, "Remediations");
        _app.Vm.GoToSection("remediations");
    }

    private RemediationsPageViewModel Page => _app.Vm.RemediationsPage;

    public void Dispose() => _app.Dispose();

    private async Task RunAsync(Action<BulkRemediationDialogViewModel>? choose = null, params string[] paths)
    {
        _app.Dialogs.On<BulkRemediationDialogViewModel>(d =>
        {
            choose?.Invoke(d);
            return true;
        });
        await Page.StartBulkFromPathsAsync(paths.Length > 0 ? paths : [_msi]);
        await Page.InstallerSearch;
        _app.Dialogs.Ignore();
    }

    [Fact]
    public async Task ABulkResultOpensItsInstallerWithTheChoicesOfTheRun()
    {
        _app.Vm.Signer = new FakeSigner();
        await RunAsync(d =>
        {
            d.RemovesUserCopies = true;
            d.RestartIntuneAfterRemoval = true;
            d.SignScripts = true;
            d.SignPublishScript = true;
        });
        var item = Assert.Single(Page.BulkResults);
        Assert.True(item.CanCustomise);
        Assert.Equal([_msi], RemediationLibrary.ReadRecord(item.OutputFolder!).SourcePaths);

        await Page.CustomiseBulkItemCommand.ExecuteAsync(item);

        var project = _app.Vm.Session!.Project;
        Assert.True(_app.Vm.IsRemediationOnly);
        Assert.Null(_app.Vm.Session.FilePath);
        Assert.Equal("Agent", project.App.Name);
        Assert.Equal(RemovalScope.InstalledByUsers, project.Intune.RemovalScope);
        Assert.True(project.Intune.RestartIntuneAfterRemoval);
        Assert.True(project.Signing is { Enabled: true, Remediation: true, PublishScripts: true });
        Assert.Equal(FakeSigner.Contoso.Thumbprint, project.Signing.Thumbprint);
        Assert.IsType<IntunePageViewModel>(_app.Vm.CurrentPage).SkipInstallerChecksCommand.Execute(null);
    }

    [Fact]
    public async Task ExportingACustomisedRemediationKeepsItsFolderAndHistoryAndMakesItTheProjects()
    {
        await RunAsync(d => d.RemovesUserCopies = true);
        var entry = Assert.Single(Page.Entries);
        RemediationLibrary.AddPublication(entry.Folder, new PublishedRemediation
        {
            ScriptId = PublishedId,
            TenantId = "tenant-1",
            DisplayName = entry.DisplayName,
            PublishedAt = DateTimeOffset.Now,
        });
        Page.Refresh();
        await Page.InstallerSearch;
        entry = Assert.Single(Page.Entries);
        Assert.True(entry.CanCustomise);

        await Page.CustomiseCommand.ExecuteAsync(entry);
        var editor = Assert.IsType<IntunePageViewModel>(_app.Vm.CurrentPage);
        editor.SkipInstallerChecksCommand.Execute(null);
        Assert.Equal(RemovalScope.InstalledByUsers, editor.Project.Intune.RemovalScope);
        await editor.ExportRemediationCommand.ExecuteAsync(null);

        _app.Vm.GoToSection("remediations");
        await Page.InstallerSearch;
        var exported = Assert.Single(Page.Entries);
        Assert.Equal(entry.Folder, exported.Folder);
        Assert.True(exported.Record.IsFromProject);
        Assert.Null(exported.Record.SourcePaths);
        Assert.Equal(PublishedId, Assert.Single(exported.Record.Published).ScriptId);
        Assert.False(exported.CanCustomise);
        Assert.False(Assert.Single(Page.BulkResults).CanCustomise);
    }

    [Fact]
    public async Task ARemediationFromSeveralInstallersCannotBeCustomisedFromOneOfThem()
    {
        var copy = Path.Combine(_app.Work, "ContosoAgent-copy.msi");
        File.Copy(_msi, copy);

        await RunAsync(null, _msi, copy);

        Assert.Equal(2, Assert.Single(Page.Entries).Record.SourcePaths!.Count);
        Assert.False(Assert.Single(Page.Entries).CanCustomise);
        Assert.False(Assert.Single(Page.BulkResults).CanCustomise);
    }

    [Fact]
    public async Task CustomiseIsOnlyOfferedWhileTheInstallerIsThereAndARunFindsItAfterAMove()
    {
        await RunAsync();
        var moved = Path.Combine(_app.Work, "Moved.msi");
        var entry = Assert.Single(Page.Entries);
        Assert.True(entry.CanCustomise);
        File.Move(_msi, moved);

        await Page.CustomiseCommand.ExecuteAsync(entry);

        Assert.Null(_app.Vm.Session);
        Assert.Contains("ContosoAgent.msi", _app.Vm.Toast);
        Assert.False(entry.CanCustomise);

        await RunAsync(null, moved);
        Assert.Equal(BulkRemediationOutcome.Unchanged, Assert.Single(Page.BulkResults).Outcome);
        Assert.True(Assert.Single(Page.Entries).CanCustomise);
    }

    [Fact]
    public async Task ARecordFromAnEarlierVersionOpensWithoutItsInstallers()
    {
        await RunAsync();
        var path = Path.Combine(Assert.Single(Page.Entries).Folder, RemediationLibrary.RecordFile);
        var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.True(json.Remove("sourcePaths"));
        File.WriteAllText(path, json.ToJsonString());

        Page.Refresh();
        await Page.InstallerSearch;

        var entry = Assert.Single(Page.Entries);
        Assert.Equal("Agent", entry.AppName);
        Assert.Null(entry.Record.SourcePaths);
        Assert.False(entry.CanCustomise);
    }
}
