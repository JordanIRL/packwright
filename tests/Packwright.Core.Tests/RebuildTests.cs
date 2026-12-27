using System.Security.Cryptography;
using System.Xml.Linq;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public class RebuildTests
{
    private static BuildOptions Options() => new()
    {
        ToolkitPath = TestPaths.CreateToolkit(),
        OutputPath = TestPaths.NewTempDirectory(),
    };

    // Include empty folders and hidden staging files, not just the generated scripts.
    internal static string[] Snapshot(string output) =>
        Directory.GetFileSystemEntries(output, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(path => Path.GetRelativePath(output, path) +
                (Directory.Exists(path) ? "/" : " " + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))))
            .ToArray();

    private sealed class StopAt(string message, CancellationTokenSource cancellation) : IProgress<string>
    {
        public void Report(string value)
        {
            if (value == message)
            {
                cancellation.Cancel();
            }
        }
    }

    [Theory]
    [InlineData("Copied toolkit template")]
    [InlineData("Wrote Windows Sandbox test files")]
    public async Task CancellingARebuildLeavesEveryPreviousOutputIntact(string stopAt)
    {
        var options = Options();
        var first = await PackageBuilder.BuildAsync(ProjectFactory.CreateFromInstaller(TestPaths.Msi), options);
        File.WriteAllText(Path.Combine(first.SandboxPath, "Results", "report.json"), "previous report");
        var before = Snapshot(options.OutputPath);

        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PackageBuilder.BuildAsync(
            ProjectFactory.CreateFromInstaller(TestPaths.NsisExe), options, new StopAt(stopAt, cancel), cancel.Token));

        Assert.Equal(before, Snapshot(options.OutputPath));
        Assert.True(PackageBuilder.HasPublishFiles(first.IntunePath, first.BuildId));
        Assert.True(SandboxConfig.MatchesBuild(first.SandboxPath, first.BuildId));
    }

    [Fact]
    public async Task SandboxConflictRestoresPackageAndIntuneAndLeavesUnrelatedFilesAlone()
    {
        var options = Options();
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var first = await PackageBuilder.BuildAsync(project, options);
        // Keep the archive name unchanged, so the rollback also has to restore the previous archive.
        project.Detection.Rules.Clear();
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.Script, Script = "Write-Output 'Installed'" });
        var conflict = Directory.CreateDirectory(Path.Combine(first.SandboxPath, "Detection.ps1"));
        File.WriteAllText(Path.Combine(conflict.FullName, "mine.txt"), "keep");
        var before = Snapshot(options.OutputPath);

        var error = await Record.ExceptionAsync(() => PackageBuilder.BuildAsync(project, options));

        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        Assert.Equal(before, Snapshot(options.OutputPath));
    }

    [Fact]
    public async Task SuccessfulRebuildMapsFinalFoldersAndKeepsReportsAndEarlierArchives()
    {
        var options = Options();
        var first = await PackageBuilder.BuildAsync(ProjectFactory.CreateFromInstaller(TestPaths.Msi), options);
        var report = Path.Combine(first.SandboxPath, "Results", "report.json");
        var custom = Path.Combine(first.SandboxPath, "Test-InstallUninstall.wsb");
        var retired = Path.Combine(first.SandboxPath, "Test-Install.wsb");
        var notes = Path.Combine(first.IntunePath, "notes.txt");
        File.WriteAllText(report, "history");
        File.WriteAllText(custom, "<Configuration />");
        File.WriteAllText(retired, SandboxConfig.Wsb(first.PackagePath, first.SandboxPath, TestScenario.Lifecycle)
            .Replace("-Scenario Lifecycle", "-Scenario Install"));
        File.WriteAllText(notes, "user notes");

        var second = await PackageBuilder.BuildAsync(ProjectFactory.CreateFromInstaller(TestPaths.NsisExe), options);

        Assert.Equal("history", File.ReadAllText(report));
        Assert.Equal("<Configuration />", File.ReadAllText(custom));
        Assert.False(File.Exists(retired));
        Assert.Equal("user notes", File.ReadAllText(notes));
        Assert.True(File.Exists(first.IntuneWinFile));
        Assert.False(File.Exists(Path.Combine(first.PackagePath, "Files", Path.GetFileName(TestPaths.Msi))));
        Assert.Equal(second.IntuneWinFile, PackageBuilder.FindPublishArchive(second.IntunePath, second.BuildId));
        Assert.Null(PackageBuilder.FindPublishArchive(first.IntunePath, first.BuildId));
        Assert.True(SandboxConfig.MatchesBuild(second.SandboxPath, second.BuildId));
        Assert.Empty(Directory.GetFileSystemEntries(options.OutputPath, ".packwright*"));
        foreach (var scenario in SandboxConfig.Scenarios)
        {
            var config = XDocument.Load(Path.Combine(second.SandboxPath, SandboxConfig.FileName(scenario)));
            Assert.Equal(new[] { second.PackagePath, second.SandboxPath }, config.Descendants("HostFolder").Select(x => x.Value));
        }
    }

    [Theory]
    [InlineData(@"..\..\Intune")]
    [InlineData("nested/../../outside")]
    [InlineData(@"C:\outside")]
    [InlineData("/outside")]
    public async Task InvalidDestinationsAreRejectedBeforeWritingAnyOutput(string subFolder)
    {
        var options = Options();
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Files[0].SubFolder = subFolder;
        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: false, checkGeneratedScript: false);
        Assert.Contains(issues, issue => issue.Area == IssueArea.Files && issue.Severity == IssueSeverity.Error && issue.Target == project.Files[0]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => PackageBuilder.BuildAsync(project, options));
        Assert.Empty(Directory.GetFileSystemEntries(options.OutputPath));
    }

    [Fact]
    public async Task ReopenedProjectRequiresTheSandboxRunnerAndPackageForThisBuild()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var options = Options();
        var build = await PackageBuilder.BuildAsync(project, options);
        project.Status.LastBuildOutput = options.OutputPath;
        project.Status.LastBuildId = build.BuildId;

        foreach (var path in new[]
        {
            Path.Combine(build.PackagePath, "Invoke-AppDeployToolkit.ps1"),
            Path.Combine(build.PackagePath, "Invoke-AppDeployToolkit.exe"),
            Path.Combine(build.SandboxPath, "Test-Detection.ps1"),
            Path.Combine(build.SandboxPath, "Detection.ps1"),
            Path.Combine(build.SandboxPath, "Run-Test.ps1"),
            Path.Combine(build.SandboxPath, SandboxPrep.ScriptFileName),
            Path.Combine(build.SandboxPath, SandboxPrep.CheckMsiFileName),
            Path.Combine(build.SandboxPath, SandboxConfig.FileName(TestScenario.Lifecycle)),
        })
        {
            File.Move(path, path + ".old");
            Assert.False(SandboxConfig.HasTestFiles(project));
            File.Move(path + ".old", path);
            Assert.True(SandboxConfig.HasTestFiles(project));
        }

        project.Status.LastBuildId = Guid.NewGuid();
        Assert.False(SandboxConfig.HasTestFiles(project));
    }

    [Fact]
    public async Task PublishRequiresReferencedScriptAndIcon()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        project.App.IconPath = Path.Combine(TestPaths.ToolkitTemplate, "Assets", "AppIcon.png");
        var built = await PackageBuilder.BuildAsync(project, Options());
        string? Find() => PackageBuilder.FindPublishArchive(built.IntunePath, built.BuildId);
        Assert.Equal(built.IntuneWinFile, Find());
        foreach (var name in new[] { "Detection.ps1", "Icon.png", "Publish-IntuneApp.ps1" })
        {
            var file = Path.Combine(built.IntunePath, name);
            File.Move(file, file + ".old");
            Assert.Null(Find());
            File.Move(file + ".old", file);
            Assert.Equal(built.IntuneWinFile, Find());
        }
    }

    [Fact]
    public void ADefinitionCannotPointToAnUnrelatedFile()
    {
        var folder = TestPaths.NewTempDirectory();
        File.WriteAllText(Path.Combine(folder, "Publish-IntuneApp.ps1"), "");
        File.WriteAllText(Path.Combine(folder, "IntuneApp.json"), """{"packageFile":"Publish-IntuneApp.ps1"}""");
        Assert.Null(PackageBuilder.FindPublishArchive(folder, null));
    }

    [Fact]
    public async Task RebuildRemovesStaleIconAndDetectionScriptFromEarlierBuild()
    {
        var work = TestPaths.NewTempDirectory();
        var png = Path.Combine(work, "app.png");
        var jpg = Path.Combine(work, "app.jpg");
        File.Copy(Path.Combine(TestPaths.ToolkitTemplate, "Assets", "AppIcon.png"), png);
        File.Copy(Path.Combine(TestPaths.ToolkitTemplate, "Assets", "AppIcon.png"), jpg);

        var options = Options();
        var exe = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        exe.App.IconPath = png;
        var first = await PackageBuilder.BuildAsync(exe, options);
        Assert.True(File.Exists(Path.Combine(first.IntunePath, "Icon.png")));
        Assert.True(File.Exists(Path.Combine(first.IntunePath, "Detection.ps1")));
        Assert.True(File.Exists(Path.Combine(first.SandboxPath, "Detection.ps1")));

        // Switching to MSI detection and a JPG icon removes the stale PNG icon and Detection.ps1.
        var msi = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        msi.App.IconPath = jpg;
        var second = await PackageBuilder.BuildAsync(msi, options);
        Assert.False(File.Exists(Path.Combine(second.IntunePath, "Icon.png")));
        Assert.False(File.Exists(Path.Combine(second.IntunePath, "Detection.ps1")));
        Assert.False(File.Exists(Path.Combine(second.SandboxPath, "Detection.ps1")));
        Assert.True(File.Exists(Path.Combine(second.IntunePath, "Icon.jpg")));

        // Clearing the icon removes Icon.jpg as well.
        msi.App.IconPath = string.Empty;
        var third = await PackageBuilder.BuildAsync(msi, options);
        Assert.False(File.Exists(Path.Combine(third.IntunePath, "Icon.jpg")));
    }

    [Fact]
    public async Task RebuildRecoversFromAStaleLockFileLeftByACrash()
    {
        var options = Options();
        Directory.CreateDirectory(options.OutputPath);
        var lockFile = Path.Combine(options.OutputPath, ".packwright.lock");
        File.WriteAllText(lockFile, string.Empty);

        var built = await PackageBuilder.BuildAsync(ProjectFactory.CreateFromInstaller(TestPaths.Msi), options);

        Assert.True(File.Exists(built.IntuneWinFile));
        Assert.False(File.Exists(lockFile));
    }
}
