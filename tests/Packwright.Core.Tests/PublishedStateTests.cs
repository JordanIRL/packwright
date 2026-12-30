using System.Globalization;
using System.Text.Json;
using Packwright.App.ViewModels;
using Packwright.Core.Models;

namespace Packwright.Core.Tests;

/// <summary>Overview and the header say when the package is in Intune, instead of asking to publish it again.</summary>
[Collection("Presentation")]
public class PublishedStateTests
{
    private const string AppId = "aaaaaaaa-1111-4111-8111-111111111111";

    private static async Task<(AppHarness App, OverviewPageViewModel Overview, string Path)> BuiltAsync(bool tested)
    {
        var app = new AppHarness();
        await app.CreateAsync(TestPaths.Msi);
        var path = Path.Combine(app.Work, "Projects", "Agent.pwproj");
        app.Dialogs.SavePath = path;
        app.Vm.GoToSection("overview");
        await app.Vm.PrimaryCtaCommand.ExecuteAsync(null);
        await CheckedAsync(app);
        if (tested)
        {
            app.Vm.RecordStatus(app.Vm.Session!, s => s.LastTest = new TestSummary
            {
                BuildId = s.LastBuildId,
                Fingerprint = s.LastBuildFingerprint,
                Scenario = "Lifecycle",
                Passed = 3,
                Finished = DateTimeOffset.Now,
            });
        }

        app.Vm.PublishRunner = (launch, _) =>
        {
            File.WriteAllText(launch.ResultPath, JsonSerializer.Serialize(new
            {
                buildId = app.Vm.Session!.Project.Status.LastBuildId,
                tenantId = "tenant-1",
                appId = AppId,
                displayName = "Contoso Agent",
                version = "2.4.1",
                published = DateTime.UtcNow.ToString("o"),
            }));
            return Task.FromResult(0);
        };
        return (app, Overview(app), path);
    }

    private static OverviewPageViewModel Overview(AppHarness app) => app.Vm.NavItems.Select(n => n.Page).OfType<OverviewPageViewModel>().Single();

    private static async Task CheckedAsync(AppHarness app)
    {
        for (var i = 0; i < 1200 && app.Vm.Session!.IsCheckingSources; i++)
        {
            await Task.Delay(25);
        }

        app.Vm.RefreshSession(force: true);
    }

    private static (string Tone, string Detail) PublishStage(OverviewPageViewModel overview) => (overview.PipelineSteps[^1].Tone, overview.PipelineSteps[^1].Detail);

    private static (string, string, bool) Header(AppHarness app) => (app.Vm.StagePillText, app.Vm.PrimaryCtaLabel, app.Vm.PrimaryCtaAccent);

    private static string Today => "Published on " + DateTime.Now.ToString("d MMM yyyy", CultureInfo.CurrentCulture);

    [Fact]
    public async Task PublishingATestedPackageShowsItAsPublishedEverywhere()
    {
        var (app, overview, _) = await BuiltAsync(tested: true);
        using var _1 = app;
        Assert.Equal(("Tested", "Publish to Intune", true), Header(app));
        Assert.Equal(("Accent", "Publish-IntuneApp.ps1 ready"), PublishStage(overview));

        var publish = app.Vm.PublishRunner;
        (string, string, bool) during = default;
        (string, string) stageDuring = default;
        app.Vm.PublishRunner = (launch, ct) =>
        {
            (during, stageDuring) = (Header(app), PublishStage(overview));
            return publish(launch, ct);
        };
        await overview.Build.PublishCommand.ExecuteAsync(null);

        Assert.Equal(("Tested", "Publish to Intune", true), during);
        Assert.Equal(("Accent", "Publishing…"), stageDuring);
        Assert.Equal(("Published", "View publish details", false), Header(app));
        Assert.Equal("Success", app.Vm.StagePillTone);
        Assert.Equal(("Success", Today), PublishStage(overview));

        // The button only opens the details. It doesn't publish anything.
        await app.Vm.PrimaryCtaCommand.ExecuteAsync(null);
        Assert.Equal(BuildTab.Publish, Assert.IsType<BuildPageViewModel>(app.Vm.CurrentPage).SelectedTab);
        Assert.Single(app.Vm.Session!.Project.Publishing.History);
    }

    [Fact]
    public async Task AChangeAfterPublishingAsksForANewBuildAgain()
    {
        var (app, overview, _) = await BuiltAsync(tested: true);
        using var _1 = app;
        await overview.Build.PublishCommand.ExecuteAsync(null);

        app.Vm.Session!.Project.App.Description = "Changed after publishing";
        app.Vm.RefreshSession(force: true);

        Assert.Equal("Rebuild needed", app.Vm.StagePillText);
        Assert.True(app.Vm.PrimaryCtaAccent);
        Assert.Equal("Default", PublishStage(overview).Tone);
    }

    [Fact]
    public async Task AReopenedProjectShowsItsBuildIsPublished()
    {
        var (app, overview, path) = await BuiltAsync(tested: true);
        using var _1 = app;
        await overview.Build.PublishCommand.ExecuteAsync(null);
        await app.Vm.CloseProjectCommand.ExecuteAsync(null);

        await app.Vm.OpenProjectAsync(path);
        await CheckedAsync(app);

        Assert.Equal(("Published", "View publish details", false), Header(app));
        Assert.Equal(("Success", Today), PublishStage(Overview(app)));
    }

    [Fact]
    public async Task AnUntestedPackageThatIsPublishedStillAsksForATest()
    {
        var (app, overview, _) = await BuiltAsync(tested: false);
        using var _1 = app;

        await overview.Build.PublishCommand.ExecuteAsync(null);

        Assert.Equal(("Built", "Test in Sandbox", true), Header(app));
        Assert.Equal(("Success", Today), PublishStage(overview));
    }

    [Fact]
    public async Task ARunFromPowerShellShowsThePackageAsPublishedToo()
    {
        var (app, overview, _) = await BuiltAsync(tested: true);
        using var _1 = app;
        var result = Path.Combine(overview.Build.IntuneFolder!, Packaging.IntunePublisher.ResultName);
        await app.Vm.PublishRunner(new(new(), string.Empty, result, string.Empty), default);

        app.Vm.GoToSection("installer");
        app.Vm.GoToSection("overview");

        Assert.Equal("Published", app.Vm.StagePillText);
        Assert.Equal(("Success", Today), PublishStage(overview));
    }
}
