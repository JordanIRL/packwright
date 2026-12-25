using Packwright.App.Services;
using Packwright.App.ViewModels;
using Packwright.Core.Models;

namespace Packwright.Core.Tests;

/// <summary>What the app shows and allows while something else goes on.</summary>
public class AppStateTests
{
    private static async Task<AppHarness> SavedAsync()
    {
        var app = new AppHarness();
        await app.CreateAsync(TestPaths.Msi);
        app.Dialogs.SavePath = Path.Combine(app.Work, "Projects", "Agent.pwproj");
        Assert.True(await app.Vm.SaveAsync());
        return app;
    }

    [Theory]
    [InlineData("install")]
    [InlineData("experience")]
    [InlineData("detection")]
    public async Task AFailedBuildIsVisibleOnEveryPageUntilTheNextOneWorks(string section)
    {
        using var app = await SavedAsync();

        // Something only the build itself finds out: the output folder is a file.
        var blocked = Path.Combine(app.Work, "Projects", "Output");
        File.WriteAllText(blocked, "x");
        app.Vm.GoToSection(section);
        var page = app.Vm.CurrentPage;

        await app.Vm.PrimaryCtaCommand.ExecuteAsync(null);

        Assert.Same(page, app.Vm.CurrentPage);
        Assert.Equal(("Build failed", "Error", "See what went wrong"), (app.Vm.StagePillText, app.Vm.StagePillTone, app.Vm.PrimaryCtaLabel));
        Assert.Contains("The build failed", app.Vm.Toast);

        await app.Vm.PrimaryCtaCommand.ExecuteAsync(null);

        var build = Assert.IsType<BuildPageViewModel>(app.Vm.CurrentPage);
        Assert.Contains("Output", build.BuildError);
        Assert.Equal(("Ready to build", "Build package"), (app.Vm.StagePillText, app.Vm.PrimaryCtaLabel));

        File.Delete(blocked);
        await app.Vm.PrimaryCtaCommand.ExecuteAsync(null);
        app.Vm.GoToSection(section);
        Assert.False(build.HasBuildError);
        Assert.Equal("Built", app.Vm.StagePillText);
    }

    [Fact]
    public async Task ABuildFromAnotherPageSaysWhenItIsDone()
    {
        using var app = await SavedAsync();
        app.Vm.GoToSection("install");

        await app.Vm.SaveAndBuildCommand.ExecuteAsync(null);

        Assert.StartsWith("Built ", app.Vm.Toast);
    }

    [Fact]
    public async Task ActionsThatRecreateThePagesWaitForTheBuild()
    {
        using var app = await SavedAsync();
        var started = new TaskCompletionSource();
        using var go = new ManualResetEventSlim();
        app.Vm.Signer = new FakeSigner { BeforeSigning = () => { started.TrySetResult(); go.Wait(TimeSpan.FromSeconds(30)); } };
        app.Vm.GoToSection("signing");
        var build = Assert.IsType<BuildPageViewModel>(app.Vm.CurrentPage);
        build.Signing.IsEnabled = true;
        var running = build.BuildCommand.ExecuteAsync(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var steps = app.Vm.Session!.Project.Install.Main.Count;
        app.Dialogs.OpenPath = TestPaths.NsisExe;

        app.Vm.GoToSection("files");
        var hub = Assert.IsType<InstallerHubViewModel>(app.Vm.CurrentPage);
        hub.Files.UseAsMainInstallerCommand.Execute(hub.Files.SelectedFile);
        Assert.Contains("Wait for the build", app.Vm.Toast);
        await hub.Installer.AddInstallerCommand.ExecuteAsync(null);

        Assert.True(app.Vm.HasActiveBuild);
        Assert.Equal(steps, app.Vm.Session.Project.Install.Main.Count);
        Assert.Single(app.Vm.Session.Project.Files);
        go.Set();
        await running;
        Assert.Null(build.BuildError);
        Assert.NotNull(app.Vm.Session.Project.Status.LastBuildId);
    }

    [Fact]
    public async Task TheConditionStaysSelectedWhileTheStepChanges()
    {
        using var app = new AppHarness();
        await app.CreateAsync(TestPaths.Msi);
        var flow = app.OpenFlow(DeploymentType.Install);
        flow.SelectStepCommand.Execute(flow.Phases.SelectMany(p => p.Steps).First());
        var step = flow.SelectedStep!;
        step.SelectedCondition = step.ConditionOptions.Single(o => o.Kind == ConditionKind.FileExists);
        var options = step.ConditionOptions;
        var raised = new List<string?>();
        step.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        step.Fields.First(f => f.Definition.Name == "FilePath").Value = "other.msi";

        // A box drops its selection when it gets another list, so it has to be the same one, and the selection comes after it.
        Assert.Same(options, step.ConditionOptions);
        Assert.True(raised.LastIndexOf(nameof(step.SelectedCondition)) > raised.LastIndexOf(nameof(step.ConditionOptions)));
        Assert.Equal(ConditionKind.FileExists, step.SelectedCondition.Kind);

        // Toolkit 4.2 has more conditions.
        app.UseToolkit("4.2.0");
        Assert.NotEqual(options, step.ConditionOptions);
        Assert.Contains(step.SelectedCondition, step.ConditionOptions);
    }

    [Fact]
    public void TheAppKeepsRemediationsInDocumentsUntilSomeoneClearsTheFolder()
    {
        using var folder = TestPaths.Temp();
        Assert.Equal(AppSettings.DefaultRemediationsFolder, AppSettings.LoadForApp(folder).RemediationsRoot);

        // Tests load settings too, and must never write to Documents.
        Assert.Null(AppSettings.Load(folder).RemediationsRoot);

        File.WriteAllText(Path.Combine(folder, "settings.json"), "{}");
        Assert.Equal(AppSettings.DefaultRemediationsFolder, AppSettings.LoadForApp(folder).RemediationsRoot);
        var settings = AppSettings.LoadForApp(folder);
        settings.RemediationsFolder = string.Empty;
        settings.Save();
        Assert.Null(AppSettings.LoadForApp(folder).RemediationsRoot);
    }
}
