using System.Text.Json;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Workflow;

namespace Packwright.Core.Tests;

public class BuildFreshnessTests
{
    private static PackageProject CreateProject(string folder)
    {
        var installer = Path.Combine(folder, "Setup.msi");
        File.Copy(TestPaths.Msi, installer);
        return ProjectFactory.CreateFromInstaller(installer);
    }

    private static void RecordBuild(PackageProject project, BuildResult result)
    {
        project.Status.LastBuilt = DateTimeOffset.Now;
        project.Status.LastBuildFingerprint = result.Fingerprint;
        project.Status.LastBuildId = result.BuildId;
    }

    [Fact]
    public async Task ReplacedInstallerInvalidatesTestAndPublicationEvenWithSameLengthAndTimestamp()
    {
        var folder = TestPaths.NewTempDirectory();
        var project = CreateProject(folder);
        var installer = project.Files[0].SourcePath;
        var file = Path.Combine(folder, "Agent.pwproj");
        var options = new BuildOptions { ToolkitPath = TestPaths.CreateToolkit(), OutputPath = Path.Combine(folder, "Output") };
        var first = await PackageBuilder.BuildAsync(project, options);
        RecordBuild(project, first);
        project.Status.LastTest = new TestSummary { Fingerprint = first.Fingerprint, BuildId = first.BuildId, Passed = 1 };
        project.Status.Published = DateTimeOffset.Now;
        project.Status.PublishedFingerprint = first.Fingerprint;
        ProjectSerializer.Save(project, file);
        Assert.Equal(WorkflowStage.Published, Workspace.Load(file).Stage);

        var bytes = File.ReadAllBytes(installer);
        var time = File.GetLastWriteTimeUtc(installer);
        bytes[^1] ^= 1;
        File.WriteAllBytes(installer, bytes);
        File.SetLastWriteTimeUtc(installer, time);

        var state = Workspace.Load(file).State!;
        Assert.True(state.ChangedSinceBuild);
        Assert.Contains("Source files", state.RebuildReason);
        Assert.Equal(WorkflowStage.ReadyToBuild, state.Stage);
        Assert.Equal("build", state.Next!.Key);
        Assert.NotEqual(first.Fingerprint, ProjectFingerprint.Compute(project));

        var second = await PackageBuilder.BuildAsync(project, options);
        RecordBuild(project, second);
        Assert.Equal(WorkflowStage.Built, PackageWorkflow.Evaluate(project, []).Stage);
        Assert.Equal("test", PackageWorkflow.Evaluate(project, []).Next!.Key);
    }

    [Fact]
    public async Task StagedContentsMatchAfterSaveIncludingFoldersAndBranding()
    {
        var root = TestPaths.NewTempDirectory();
        var project = CreateProject(root);
        var data = Directory.CreateDirectory(Path.Combine(root, "Data")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(data, "Nested")).FullName;
        var config = Path.Combine(nested, "config.json");
        File.WriteAllText(config, "abc");
        File.WriteAllText(Path.Combine(data, "other.txt"), "xyz");
        project.Files.Add(new PackageFile { SourcePath = data, IsDirectory = true, Folder = PackageFolder.SupportFiles, SubFolder = "extra" });
        project.Toolkit.LogoPath = Path.Combine(root, "company.png");
        project.Toolkit.LogoDarkPath = Path.Combine(root, "night.png");
        project.Toolkit.BannerPath = Path.Combine(root, "header.png");
        project.Intune.IconPath = Path.Combine(root, "portal.png");
        foreach (var image in new[] { project.Toolkit.LogoPath, project.Toolkit.LogoDarkPath, project.Toolkit.BannerPath, project.Intune.IconPath })
        {
            File.Copy(Path.Combine(TestPaths.ToolkitTemplate, "Assets", "AppIcon.png"), image);
        }

        var result = await PackageBuilder.BuildAsync(project, new BuildOptions
        {
            ToolkitPath = TestPaths.CreateToolkit(), OutputPath = Path.Combine(root, "Output"),
        });
        RecordBuild(project, result);
        ProjectSerializer.Save(project, Path.Combine(root, "Agent.pwproj"));
        File.SetLastWriteTimeUtc(config, DateTime.UtcNow.AddMinutes(-3));
        Assert.Equal(result.Fingerprint, ProjectFingerprint.Compute(project));
        File.WriteAllText(config, "def");
        Assert.True(PackageWorkflow.Evaluate(project, []).ChangedSinceBuild);
        File.WriteAllText(config, "abc");
        Assert.False(PackageWorkflow.Evaluate(project, []).ChangedSinceBuild);
        File.Move(config, Path.Combine(nested, "renamed.json"));
        Assert.True(PackageWorkflow.Evaluate(project, []).ChangedSinceBuild);
        File.Move(Path.Combine(nested, "renamed.json"), config);
        Directory.CreateDirectory(Path.Combine(data, "Empty"));
        Assert.True(PackageWorkflow.Evaluate(project, []).ChangedSinceBuild);
        Directory.Delete(Path.Combine(data, "Empty"));
        File.AppendAllText(project.ResolvePath(project.Intune.IconPath), "different");
        Assert.True(PackageWorkflow.Evaluate(project, []).ChangedSinceBuild);
    }

    [Fact]
    public async Task FingerprintDescribesTheCopiedBytesIfTheSourceChangesDuringBuild()
    {
        var root = TestPaths.NewTempDirectory();
        var project = CreateProject(root);
        var before = ProjectFingerprint.Compute(project);
        var result = await PackageBuilder.BuildAsync(project, new BuildOptions
        {
            ToolkitPath = TestPaths.CreateToolkit(), OutputPath = Path.Combine(root, "Output"),
        }, new ChangeAfterCopy(project.Files[0].SourcePath));

        Assert.Equal(before, result.Fingerprint);
        Assert.NotEqual(before, ProjectFingerprint.Compute(project));
    }

    private sealed class ChangeAfterCopy(string installer) : IProgress<string>
    {
        public void Report(string value)
        {
            if (value.StartsWith("Copied Setup.msi", StringComparison.Ordinal))
            {
                File.AppendAllText(installer, "new");
            }
        }
    }

    [Fact]
    public void MissingSourceCannotMatchAnUnverifiedDigest()
    {
        var project = CreateProject(TestPaths.NewTempDirectory());
        project.Status.LastBuilt = DateTimeOffset.Now;
        project.Status.LastBuildFingerprint = ProjectFingerprint.Compute(project);
        File.Delete(project.Files[0].SourcePath);
        var state = PackageWorkflow.Evaluate(project, []);
        Assert.True(state.ChangedSinceBuild);
        Assert.Contains("couldn't read", state.RebuildReason);
        Assert.False(ProjectFingerprint.Matcher(project)(ProjectFingerprint.Compute(project)));
    }

    [Fact]
    public void BoardChecksOpenEditsWithoutWritingToDiskAndCanCancelSourceReads()
    {
        var root = TestPaths.NewTempDirectory();
        var project = CreateProject(root);
        var path = Path.Combine(root, "Original.pwproj");
        project.Status.LastBuilt = DateTimeOffset.Now;
        project.Status.LastBuildFingerprint = ProjectFingerprint.Compute(project);
        ProjectSerializer.Save(project, path);
        project.App.Version = "9.0";
        var app = Workspace.Load(path, CancellationToken.None, ProjectSerializer.Snapshot(project));
        Assert.Equal("9.0", app.Version);
        Assert.True(app.State!.ChangedSinceBuild);
        Assert.Equal(WorkflowStage.Built, Workspace.Load(path).Stage);

        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => Workspace.Load(path, cancel.Token));
        Assert.Throws<OperationCanceledException>(() => PackageWorkflow.Evaluate(project, [], ct: cancel.Token));
    }

    [Fact]
    public void SettingsOnlyBuildsStillMatchUntilRebuilt()
    {
        var project = CreateProject(TestPaths.NewTempDirectory());
        project.Status.LastBuildFingerprint = ProjectFingerprint.Compute(project).Split(':')[0];
        project.Status.LastBuilt = DateTimeOffset.Now;
        project.Files[0].Analysis!.Manufacturer = "New analysis";
        Assert.Equal(WorkflowStage.Built, PackageWorkflow.Evaluate(project, []).Stage);
        project.App.Version = "9.0";
        Assert.True(PackageWorkflow.Evaluate(project, []).ChangedSinceBuild);
    }

    [Fact]
    public async Task RebuildingIdenticalInputsDoesNotReuseSandboxReports()
    {
        var root = TestPaths.NewTempDirectory();
        var project = CreateProject(root);
        var options = new BuildOptions { ToolkitPath = TestPaths.CreateToolkit(), OutputPath = Path.Combine(root, "Output") };
        var first = await PackageBuilder.BuildAsync(project, options);
        RecordBuild(project, first);
        project.Status.LastTest = new TestSummary { BuildId = first.BuildId, Fingerprint = first.Fingerprint, Passed = 1 };
        Assert.Equal(WorkflowStage.Tested, PackageWorkflow.Evaluate(project, []).Stage);
        var second = await PackageBuilder.BuildAsync(project, options);
        RecordBuild(project, second);
        Assert.Equal(first.Fingerprint, second.Fingerprint);
        Assert.NotEqual(first.BuildId, second.BuildId);
        Assert.Equal(WorkflowStage.Built, PackageWorkflow.Evaluate(project, []).Stage);
        Assert.False(SandboxConfig.MatchesBuild(second.SandboxPath, first.BuildId));
        Assert.True(SandboxConfig.MatchesBuild(second.SandboxPath, second.BuildId));
        Assert.Contains("buildId = $config.buildId", File.ReadAllText(Path.Combine(second.SandboxPath, "Run-Test.ps1")));

        var passed = new TestCheck { Status = "passed" };
        var old = new TestReport { BuildId = first.BuildId, Finished = DateTimeOffset.Now.AddMinutes(2), Checks = [passed] };
        var legacy = new TestReport { Finished = DateTimeOffset.Now.AddMinutes(3), Checks = [passed] };
        var running = new TestReport { BuildId = second.BuildId, Checks = [passed] };
        Assert.Null(TestReport.LatestForBuild([old, legacy, running], project.Status));
        var path = Path.Combine(second.SandboxPath, "Results", "results.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new { buildId = second.BuildId, finished = DateTimeOffset.Now,
            checks = new[] { new { status = "passed" } } }));
        var current = TestReport.Read(path)!;
        Assert.Equal("1 check passed", current.Summary);
        Assert.Same(current, TestReport.LatestForBuild([old, legacy, current, running], project.Status));
    }

    [Fact]
    public void EmptyAndSkippedReportsCannotGiveABuildAPass()
    {
        var status = new ProjectStatus { LastBuilt = DateTimeOffset.Now, LastBuildId = Guid.NewGuid() };
        var report = new TestReport { BuildId = status.LastBuildId, Finished = DateTimeOffset.Now };
        Assert.False(report.Succeeded);
        Assert.Null(TestReport.LatestForBuild([report], status));
        report.Checks.Add(new TestCheck { Status = "skipped" });
        Assert.False(report.Succeeded);
        Assert.Null(TestReport.LatestForBuild([report], status));
        report.Checks.Add(new TestCheck { Status = "failed" });
        Assert.Same(report, TestReport.LatestForBuild([report], status));
        Assert.False(report.Succeeded);
    }

    [Fact]
    public async Task ReusedOutputNeverOffersAnOlderArchiveOrSandboxForANewBuild()
    {
        var root = TestPaths.NewTempDirectory();
        var project = CreateProject(root);
        var options = new BuildOptions { ToolkitPath = TestPaths.CreateToolkit(), OutputPath = Path.Combine(root, "Output") };
        var first = await PackageBuilder.BuildAsync(project, options);
        Assert.True(PackageBuilder.HasPublishFiles(first.IntunePath, first.BuildId));
        Assert.False(PackageBuilder.HasPublishFiles(first.IntunePath, null));
        var original = File.ReadAllBytes(first.IntuneWinFile!);

        var second = await PackageBuilder.BuildAsync(project, new BuildOptions
        {
            ToolkitPath = options.ToolkitPath, OutputPath = options.OutputPath,
            CreateIntuneWin = false, CreateSandboxFiles = false,
        });
        Assert.Equal(original, File.ReadAllBytes(first.IntuneWinFile!));
        Assert.Contains(second.Warnings, w => w.Contains("earlier build"));
        Assert.False(PackageBuilder.HasPublishFiles(second.IntunePath, first.BuildId));
        Assert.False(PackageBuilder.HasPublishFiles(second.IntunePath, second.BuildId));
        Assert.False(SandboxConfig.MatchesBuild(second.SandboxPath, second.BuildId));

        var third = await PackageBuilder.BuildAsync(project, options);
        Assert.True(PackageBuilder.HasPublishFiles(third.IntunePath, third.BuildId));
        File.WriteAllBytes(third.IntuneWinFile!, original);
        Assert.False(PackageBuilder.HasPublishFiles(third.IntunePath, third.BuildId));
        File.WriteAllText(third.IntuneWinFile!, "corrupt");
        Assert.False(PackageBuilder.HasPublishFiles(third.IntunePath, third.BuildId));
        File.Delete(third.IntuneWinFile!);
        Assert.False(PackageBuilder.HasPublishFiles(third.IntunePath, third.BuildId));
    }

    [Fact]
    public void LegacyOutputAndMalformedMetadataAreHandledWithoutGuessingBuildIds()
    {
        var folder = TestPaths.NewTempDirectory();
        var definition = Path.Combine(folder, "IntuneApp.json");
        var config = Path.Combine(folder, "test-config.json");
        File.WriteAllText(definition, """{"packageFile":"app.intunewin"}""");
        File.WriteAllText(Path.Combine(folder, "app.intunewin"), "legacy");
        File.WriteAllText(Path.Combine(folder, "Publish-IntuneApp.ps1"), "");
        File.WriteAllText(config, "{}");
        Assert.True(PackageBuilder.HasPublishFiles(folder, null));
        Assert.True(SandboxConfig.MatchesBuild(folder, null));
        Assert.False(PackageBuilder.HasPublishFiles(folder, Guid.NewGuid()));
        Assert.False(SandboxConfig.MatchesBuild(folder, Guid.NewGuid()));
        foreach (var invalid in new[] { "{", "[]", """{"buildId":42}""" })
        {
            File.WriteAllText(definition, invalid);
            File.WriteAllText(config, invalid);
            Assert.False(PackageBuilder.HasPublishFiles(folder, null));
            Assert.False(SandboxConfig.MatchesBuild(folder, null));
        }
    }

    [Fact]
    public void LegacyReportsMustHaveStartedAfterTheirLegacyBuild()
    {
        var built = DateTimeOffset.Now;
        var status = new ProjectStatus { LastBuilt = built };
        Assert.False(new TestReport { Started = built.AddHours(-1), Finished = built.AddSeconds(1) }.MatchesBuild(status));
        Assert.True(new TestReport { Started = built.AddSeconds(1), Finished = built.AddHours(1) }.MatchesBuild(status));
    }
}
