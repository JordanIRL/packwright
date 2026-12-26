using Packwright.Core.Catalog;
using Packwright.Core.Models;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public sealed class ValidationPerformanceTests
{
    [Fact]
    public void RemapIssuesMapsStepsAndAllTargetKindsBackToLiveProjectInstances()
    {
        var live = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var livePreStep = StepCatalog.Create("log");
        livePreStep.Set("Message", "Starting");
        live.Install.Pre.Add(livePreStep);

        var liveCustomStep = StepCatalog.Create("custom");
        liveCustomStep.Set("Script", "Write-Host 'bad"); // Intentional syntax error for IsInScript = true
        live.Install.Main.Add(liveCustomStep);

        var liveUninstallStep = StepCatalog.Create("uninstall-app");
        liveUninstallStep.Set("Name", "Contoso Agent");
        live.Uninstall.Main.Add(liveUninstallStep);

        var liveFile = new PackageFile { SourcePath = @"C:\missing\extra.txt", Folder = PackageFolder.Files, SubFolder = @"..\escape" };
        live.Files.Add(liveFile);

        var liveRule = new DetectionRule { Kind = DetectionKind.Msi, ProductCode = "not-a-guid" };
        live.Detection.Rules.Add(liveRule);

        var liveLegacy = new LegacyApp { Name = "Old Contoso", Publisher = string.Empty };
        live.Upgrade.LegacyApps.Add(liveLegacy);

        var liveProcess = new ProcessToClose { Name = @"C:\bad\process.exe" };
        live.Experience.ProcessesToClose.Add(liveProcess);

        live.Toolkit.CustomLogName = @"bad/log.txt";
        live.Toolkit.Extensions.Add("PSAppDeployToolkit.Missing");
        live.Toolkit.Extensions.Add("PSAppDeployToolkit.Missing");

        var snapshot = ProjectSerializer.Snapshot(live);
        var snapshotIssues = ProjectValidator.Validate(snapshot, checkFilesOnDisk: false, checkGeneratedScript: false);
        var remappedRealIssues = ProjectValidator.RemapIssues(snapshotIssues, snapshot, live);

        Assert.Contains(remappedRealIssues, i => ReferenceEquals(i.Step, liveCustomStep) && i.IsInScript);
        Assert.Contains(remappedRealIssues, i => ReferenceEquals(i.Target, liveFile));
        Assert.Contains(remappedRealIssues, i => ReferenceEquals(i.Target, liveRule));
        Assert.Contains(remappedRealIssues, i => ReferenceEquals(i.Target, liveLegacy));
        Assert.Contains(remappedRealIssues, i => ReferenceEquals(i.Target, liveProcess));
        Assert.Contains(remappedRealIssues, i => ReferenceEquals(i.Target, live.Toolkit));
        Assert.Contains(remappedRealIssues, i => Equals(i.Target, "Extensions"));

        // Direct checks for every Target kind, IsInScript preservation, positional Step fallback, and unmatched Step fallback.
        var snapSteps = snapshot.AllSteps().Select(s => s.Step).ToList();
        var liveSteps = live.AllSteps().Select(s => s.Step).ToList();
        Assert.Equal(liveSteps.Count, snapSteps.Count);

        var positionalOnlyStep = StepCatalog.Create("log");
        snapshot.Repair.Post.Add(positionalOnlyStep);
        var livePositionalTarget = StepCatalog.Create("log");
        live.Repair.Post.Add(livePositionalTarget); // Distinct Step.Id from positionalOnlyStep

        var unmatchedStep = StepCatalog.Create("log");
        var unmappedTarget = new object();

        var synthetic = new List<ValidationIssue>
        {
            new(IssueSeverity.Error, IssueArea.Install, "script problem", snapshot.Install.Main.Last(), null) { IsInScript = true },
            new(IssueSeverity.Warning, IssueArea.Repair, "positional step", positionalOnlyStep, "Extensions"),
            new(IssueSeverity.Info, IssueArea.Application, "unmatched step", unmatchedStep, unmappedTarget),
            new(IssueSeverity.Error, IssueArea.Files, "file problem", null, snapshot.Files.Last()),
            new(IssueSeverity.Error, IssueArea.Detection, "rule problem", null, snapshot.Detection.Rules.Last()),
            new(IssueSeverity.Error, IssueArea.Upgrade, "legacy problem", null, snapshot.Upgrade.LegacyApps.Last()),
            new(IssueSeverity.Error, IssueArea.Experience, "process problem", null, snapshot.Experience.ProcessesToClose.Last()),
            new(IssueSeverity.Error, IssueArea.Application, "toolkit problem", null, snapshot.Toolkit),
        };

        var remapped = ProjectValidator.RemapIssues(synthetic, snapshot, live);

        Assert.Equal(synthetic.Count, remapped.Count);

        Assert.Same(liveCustomStep, remapped[0].Step);
        Assert.Null(remapped[0].Target);
        Assert.True(remapped[0].IsInScript);
        Assert.Equal(IssueSeverity.Error, remapped[0].Severity);
        Assert.Equal(IssueArea.Install, remapped[0].Area);
        Assert.Equal("script problem", remapped[0].Message);

        Assert.Same(livePositionalTarget, remapped[1].Step);
        Assert.Equal("Extensions", remapped[1].Target);
        Assert.False(remapped[1].IsInScript);

        Assert.Same(unmatchedStep, remapped[2].Step);
        Assert.Same(unmappedTarget, remapped[2].Target);

        Assert.Same(liveFile, remapped[3].Target);
        Assert.Same(liveRule, remapped[4].Target);
        Assert.Same(liveLegacy, remapped[5].Target);
        Assert.Same(liveProcess, remapped[6].Target);
        Assert.Same(live.Toolkit, remapped[7].Target);
    }

    [Fact]
    public void RemapIssuesHandlesDuplicateStepIdsWithoutThrowing()
    {
        var sharedId = Guid.NewGuid();
        var live = new PackageProject();
        live.App.Name = "Contoso";

        var liveFirst = new Step("log", new Dictionary<string, string> { ["Message"] = "First" }) { Id = sharedId };
        var liveSecond = new Step("log", new Dictionary<string, string> { ["Message"] = "Second" }) { Id = sharedId };
        live.Install.Main.Add(liveFirst);
        live.Uninstall.Main.Add(liveSecond);

        var snapshot = ProjectSerializer.Snapshot(live);
        var snapFirst = snapshot.Install.Main[0];
        var snapSecond = snapshot.Uninstall.Main[0];

        var issues = new List<ValidationIssue>
        {
            new(IssueSeverity.Warning, IssueArea.Install, "first issue", snapFirst),
            new(IssueSeverity.Warning, IssueArea.Uninstall, "second issue", snapSecond),
        };

        var remapped = ProjectValidator.RemapIssues(issues, snapshot, live);

        Assert.Same(liveFirst, remapped[0].Step);
        Assert.Same(liveSecond, remapped[1].Step);

        // Also handle a target with fewer steps than source without throwing.
        var shrunkTarget = new PackageProject();
        shrunkTarget.Install.Main.Add(new Step("log", new Dictionary<string, string> { ["Message"] = "Only" }) { Id = sharedId });
        var remappedToShrunk = ProjectValidator.RemapIssues(issues, snapshot, shrunkTarget);

        Assert.Same(shrunkTarget.Install.Main[0], remappedToShrunk[0].Step);
        Assert.Same(shrunkTarget.Install.Main[0], remappedToShrunk[1].Step);
    }

    [Fact]
    public void RepeatedRemediationValidationUsesCacheEvenAfterLargeCustomScriptsRotateParserCache()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var custom = StepCatalog.Create("custom");
        project.Install.Main.Add(custom);

        static string BuildLargeScript(int marker) =>
            $"# Marker {marker}\n" + string.Join('\n', Enumerable.Range(0, 15_000).Select(i => $"$val{i} = {marker + i}"));

        custom.Set("Script", BuildLargeScript(0));
        var baseline = ProjectValidator.Validate(project, checkFilesOnDisk: false, checkGeneratedScript: true);
        var baselineIntuneIssues = baseline.Where(i => i.Area == IssueArea.Intune).ToList();

        // Rotate ScriptSyntax.Recent (capacity 12, 1 MB budget) with 15 distinct >200 KB scripts.
        for (var iteration = 1; iteration <= 15; iteration++)
        {
            var large = BuildLargeScript(iteration);
            Assert.True(large.Length > 200_000);
            _ = ScriptSyntax.Parse(large);
        }

        // Re-validating with the original script keeps identical remediation issues.
        var afterRotation = ProjectValidator.Validate(project, checkFilesOnDisk: false, checkGeneratedScript: true);
        Assert.Equal(baseline, afterRotation);

        // Non-script remediation checks remain evaluated per call when their inputs change.
        var leftoverStep = StepCatalog.Create("remove-leftovers");
        leftoverStep.Set("Folders", @"$envCustomUnknown\Contoso");
        project.Uninstall.Post.Add(leftoverStep);
        var withLeftOut = ProjectValidator.Validate(project, checkFilesOnDisk: false, checkGeneratedScript: true);
        Assert.Contains(withLeftOut, i => i.Area == IssueArea.Intune && i.Message.Contains("toolkit variable", StringComparison.OrdinalIgnoreCase));

        project.Uninstall.Post.Remove(leftoverStep);
        project.Experience.RemovalExclusions = "bad*name";
        var withBadExclusion = ProjectValidator.Validate(project, checkFilesOnDisk: false, checkGeneratedScript: true);
        Assert.Contains(withBadExclusion, i => i.Area == IssueArea.Intune && i.Message.Contains("removal exclusion", StringComparison.OrdinalIgnoreCase));

        project.Experience.RemovalExclusions = null;
        project.Intune.RestartIntuneAfterRemoval = true;
        project.Intune.RemovalScope = RemovalScope.Everywhere;
        var withRestartWarning = ProjectValidator.Validate(project, checkFilesOnDisk: false, checkGeneratedScript: true);
        Assert.Contains(withRestartWarning, i => i.Area == IssueArea.Intune && i.Message.Contains("User profiles only", StringComparison.OrdinalIgnoreCase));

        // Resetting non-script settings restores the exact baseline Intune issues.
        project.Intune.RestartIntuneAfterRemoval = false;
        var restored = ProjectValidator.Validate(project, checkFilesOnDisk: false, checkGeneratedScript: true);
        Assert.Equal(baselineIntuneIssues, restored.Where(i => i.Area == IssueArea.Intune).ToList());

        // Concurrent validation of RemediationOnly projects hits the cache safely.
        var remediationProject = ProjectSerializer.Snapshot(project);
        remediationProject.RemediationOnly = true;
        var expectedRemediation = ProjectValidator.Validate(remediationProject, checkFilesOnDisk: false, checkGeneratedScript: true);
        Parallel.For(0, 8, _ =>
        {
            var copy = ProjectSerializer.Snapshot(remediationProject);
            var actual = ProjectValidator.Validate(copy, checkFilesOnDisk: false, checkGeneratedScript: true);
            Assert.Equal(expectedRemediation, actual);
        });
    }
}
