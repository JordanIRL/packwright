using System.Text.Json;
using Packwright.Core.Models;
using Packwright.Core.Packaging;

namespace Packwright.Core.Tests;

public class OutputCleanupTests
{
    private static PackageProject Project()
    {
        var project = new PackageProject();
        project.App.Vendor = "Contoso";
        project.App.Name = "Agent";
        project.App.Version = "2.0";
        return project;
    }

    private static string Report(string sandbox, string folder, string app, string scenario, Guid build, DateTimeOffset? finished, bool uninstalled = true)
    {
        var path = Path.Combine(sandbox, "Results", folder);
        Directory.CreateDirectory(path);
        var checks = uninstalled ? new[] { new { id = "uninstall-apps", title = "Removed", status = "passed", detail = "", run = "Uninstall" } } : [];
        File.WriteAllText(Path.Combine(path, "results.json"), JsonSerializer.Serialize(new
        {
            buildId = build,
            scenario,
            appName = app,
            started = finished?.AddMinutes(-10) ?? DateTimeOffset.Now,
            finished,
            checks,
            runs = Array.Empty<object>(),
            leftovers = Array.Empty<string>(),
        }));
        return path;
    }

    [Fact]
    public void ABuildRemovesTheAppsEarlierArchivesButNotOtherFiles()
    {
        var intune = TestPaths.NewTempDirectory();
        foreach (var name in new[] { "Contoso_Agent_1.0.intunewin", "Contoso_Agent_2.0.intunewin", "Fabrikam_Notes_1.0.intunewin", "notes.txt" })
        {
            File.WriteAllText(Path.Combine(intune, name), "x");
        }

        Assert.Equal(1, OutputCleanup.Clean(Project(), intune, TestPaths.NewTempDirectory(), "Contoso_Agent_2.0.intunewin", Guid.NewGuid()));

        Assert.Equal(["Contoso_Agent_2.0.intunewin", "Fabrikam_Notes_1.0.intunewin", "notes.txt"], Directory.GetFiles(intune).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void ABuildDoesNotDeleteArchivesOfOtherAppsSharingTheSameNamePrefix()
    {
        var intune = TestPaths.NewTempDirectory();
        foreach (var name in new[]
        {
            "Contoso_Agent_1.0.intunewin",
            "Contoso_Agent.intunewin",
            "Contoso_Agent_2.0.intunewin",
            "Contoso_Agent_Helper_1.0.intunewin",
            "Contoso_Agent_Pro_2.0.intunewin",
        })
        {
            File.WriteAllText(Path.Combine(intune, name), "x");
        }

        Assert.Equal(2, OutputCleanup.Clean(Project(), intune, TestPaths.NewTempDirectory(), "Contoso_Agent_2.0.intunewin", Guid.NewGuid()));

        Assert.Equal(
            ["Contoso_Agent_2.0.intunewin", "Contoso_Agent_Helper_1.0.intunewin", "Contoso_Agent_Pro_2.0.intunewin"],
            Directory.GetFiles(intune).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void ABuildKeepsTheTestsStillUsefulAndRemovesTheAppsOlderOnes()
    {
        var sandbox = TestPaths.NewTempDirectory();
        var now = DateTimeOffset.Now;
        var current = Guid.NewGuid();
        var earlier = Guid.NewGuid();
        var latest = Report(sandbox, "3-Lifecycle", "Contoso Agent 2.0", "Lifecycle", earlier, now.AddHours(-1));
        var older = Report(sandbox, "2-Lifecycle", "Contoso Agent 1.0", "Lifecycle", earlier, now.AddHours(-2));
        var oldest = Report(sandbox, "1-Lifecycle", "Contoso Agent 1.0", "Lifecycle", Guid.NewGuid(), now.AddDays(-3));
        var interactive = Report(sandbox, "1-Interactive", "Contoso Agent 1.0", "Interactive", Guid.NewGuid(), now.AddDays(-3));
        var running = Report(sandbox, "4-Lifecycle", "Contoso Agent 2.0", "Lifecycle", earlier, finished: null);
        var thisBuild = Report(sandbox, "5-Interactive", "Contoso Agent 2.0", "Interactive", current, finished: null);
        var otherApp = Report(sandbox, "0-Lifecycle", "Fabrikam Notes 1.0", "Lifecycle", Guid.NewGuid(), now.AddDays(-5));

        Assert.Equal(2, OutputCleanup.Clean(Project(), TestPaths.NewTempDirectory(), sandbox, "Contoso_Agent_2.0.intunewin", current));

        Assert.False(Directory.Exists(older));
        Assert.False(Directory.Exists(oldest));
        Assert.All(new[] { latest, interactive, running, thisBuild, otherApp }, f => Assert.True(Directory.Exists(f), f));
    }

    [Fact]
    public void TheTestTheRemovalRemediationUsesIsKept()
    {
        var sandbox = TestPaths.NewTempDirectory();
        var now = DateTimeOffset.Now;
        var used = Report(sandbox, "1-Lifecycle", "Contoso Agent 2.0", "Lifecycle", Guid.NewGuid(), now.AddHours(-2));
        var newest = Report(sandbox, "2-Lifecycle", "Contoso Agent 2.0", "Lifecycle", Guid.NewGuid(), now.AddHours(-1), uninstalled: false);

        Assert.Equal(0, OutputCleanup.Clean(Project(), TestPaths.NewTempDirectory(), sandbox, "Contoso_Agent_2.0.intunewin", Guid.NewGuid()));

        Assert.True(Directory.Exists(used));
        Assert.True(Directory.Exists(newest));
    }
}
