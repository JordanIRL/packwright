using Packwright.App.ViewModels;
using Packwright.Core;
using Packwright.Core.Catalog;
using Packwright.Core.Models;
using Packwright.Core.Serialization;

namespace Packwright.Core.Tests;

[Collection("Presentation")]
public sealed class ProductionHardeningPresentationTests
{
    [Fact]
    public async Task DisposingMainWindowViewModelPreventsOpenSessionFromResurrectingSession()
    {
        using var app = new AppHarness();
        await app.CreateAsync(TestPaths.Msi);
        var before = app.Vm.Session;
        Assert.NotNull(before);

        app.Vm.Dispose();

        var fresh = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        fresh.App.Name = "Replacement App";
        var opened = await app.Vm.OpenSessionAsync(fresh, null);
        Assert.False(opened);

        app.Vm.OpenSession(fresh, null);
        Assert.Same(before, app.Vm.Session);
    }

    [Fact]
    public async Task OpeningDifferentProjectConfirmsUnsavedEditsAfterLoadingNewFile()
    {
        using var app = new AppHarness();
        using var dir = TestPaths.Temp();

        var firstPath = Path.Combine(dir, "First.pwproj");
        var first = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        first.App.Name = "First App";
        ProjectSerializer.Save(first, firstPath);

        var secondPath = Path.Combine(dir, "Second.pwproj");
        var second = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        second.App.Name = "Second App";
        ProjectSerializer.Save(second, secondPath);

        await app.Vm.OpenProjectAsync(firstPath);
        Assert.Equal("First App", app.Vm.Session!.Project.App.Name);

        // Dirty the open project and decline discarding when opening the second project.
        app.Vm.Session.Project.App.Name = "Edited First App";
        app.Vm.Session.MarkDirty();
        app.Dialogs.Answer = 2; // Cancel

        await app.Vm.OpenProjectAsync(secondPath);

        Assert.Equal("Edited First App", app.Vm.Session!.Project.App.Name);
        Assert.Single(app.Dialogs.Asked, q => q.Title.Contains("Save changes", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task StepRetryCountAndRetryDelaySnapBackOnNaNAndClampedRepeatValues()
    {
        using var app = new AppHarness();
        var project = await app.CreateAsync(TestPaths.Msi);
        var step = StepCatalog.Create("custom", new Dictionary<string, string> { ["Script"] = "Write-Output 'hi'" });
        step.RetryCount = 20;
        step.RetryDelaySeconds = 3600;
        project.Install.Main.Add(step);

        var flow = app.OpenFlow(DeploymentType.Install);
        flow.Select(step);
        var selected = flow.SelectedStep!;

        var notified = new List<string>();
        selected.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
            {
                notified.Add(e.PropertyName);
            }
        };

        selected.RetryCount = double.NaN;
        Assert.Contains(nameof(StepViewModel.RetryCount), notified);
        Assert.Equal(20, selected.RetryCount);

        notified.Clear();
        selected.RetryCount = 999; // Clamps to 20 (same as stored), must still notify NumberBox to snap back.
        Assert.Contains(nameof(StepViewModel.RetryCount), notified);
        Assert.Equal(20, selected.RetryCount);

        notified.Clear();
        selected.RetryDelaySeconds = double.NaN;
        Assert.Contains(nameof(StepViewModel.RetryDelaySeconds), notified);
        Assert.Equal(3600, selected.RetryDelaySeconds);

        notified.Clear();
        selected.RetryDelaySeconds = 99999; // Clamps to 3600 (same as stored), must still notify NumberBox to snap back.
        Assert.Contains(nameof(StepViewModel.RetryDelaySeconds), notified);
        Assert.Equal(3600, selected.RetryDelaySeconds);
    }

    [Fact]
    public async Task ExportingRemediationClearsIsExportingFlagAfterWritingFiles()
    {
        using var app = new AppHarness();
        using var dir = TestPaths.Temp();
        await app.CreateAsync(TestPaths.NsisExe);

        app.Vm.GoToSection("remediation");
        var intune = Assert.IsType<IntuneHubViewModel>(app.Vm.CurrentPage).Intune;
        app.Dialogs.FolderPath = Path.Combine(dir, "RemOut");

        await intune.ExportRemediationCommand.ExecuteAsync(null);

        Assert.False(intune.IsExportingRemediation);
        Assert.True(string.IsNullOrEmpty(intune.ExportError));
        Assert.True(intune.HasExportedRemediation);
        Assert.False(app.Vm.IsBuilding);
    }

    [Fact]
    public async Task BuildOnceSandboxClosesStopsWaitingCleanlyOnInvalidOutputPath()
    {
        using var app = new AppHarness();
        await app.CreateAsync(TestPaths.Msi);
        app.Vm.GoToSection("build");
        var build = Assert.IsType<BuildPageViewModel>(app.Vm.CurrentPage);

        // Set an invalid path that would cause Path.GetFullPath to throw; BuildOnceSandboxClosesAsync must not fault.
        build.Project.Status.LastBuildOutput = "C:\\Bad\0Path";
        build.IsWaitingForSandbox = true;

        await build.BuildOnceSandboxClosesAsync();

        Assert.False(build.IsWaitingForSandbox);
    }
}
