using Packwright.Core.Analysis;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;
using Packwright.Core.Workflow;

namespace Packwright.Core.Tests;

public class InstallerUpdateTests
{
    private const string OldCode = "{C70F1731-61FE-41E2-8A78-B237E4A4CD52}";

    private static PackageProject PreviousRelease()
    {
        var old = InstallerAnalyzer.Analyze(TestPaths.Msi);
        old.FileName = "Agent.msi";
        old.ProductCode = OldCode;
        old.ProductName = "Contoso Agent 2.3.0 (x64)";
        old.ProductVersion = "2.3.0";
        var project = ProjectFactory.CreateEmpty();
        ProjectFactory.AddInstaller(project, old.FileName, old, true);
        return project;
    }

    private static InstallerUpdate Preview(PackageProject project) =>
        InstallerUpdate.Preview(project, TestPaths.Msi, InstallerAnalyzer.Analyze(TestPaths.Msi));

    [Fact]
    public async Task ThePreviewLeavesTheOriginalAloneAndTheRebuildUsesOnlyTheNewMsi()
    {
        var current = PreviousRelease();
        current.App.Name = "Managed Agent";
        current.App.Description = "Internal deployment";
        current.Experience.ProcessesToClose.Add(new() { Name = "Agent" });
        var install = current.Install.Main[0];
        install.Set("AdditionalArgumentList", "FEATURES=Main");
        install.Condition.Kind = ConditionKind.OperatingSystem64Bit;
        current.Status.LastBuilt = DateTimeOffset.UtcNow;
        current.Status.LastBuildId = Guid.NewGuid();
        current.Status.LastBuildFingerprint = ProjectFingerprint.Compute(current, "OLD");
        var saved = ProjectSerializer.Serialize(current);
        var update = Preview(current);
        var result = update.Updated;
        var file = Assert.Single(result.Files);
        var code = file.Analysis!.ProductCode;

        Assert.Equal(saved, ProjectSerializer.Serialize(current));
        Assert.False(update.HasWarnings);
        Assert.Equal(3, update.StepsChanged);
        Assert.Equal(1, update.RulesChanged);
        Assert.Equal("Managed Agent", result.App.Name);
        Assert.Equal("Internal deployment", result.App.Description);
        Assert.Equal("Agent", Assert.Single(result.Experience.ProcessesToClose).Name);
        Assert.Equal("2.4.1", result.App.Version);
        Assert.Equal(install.Id, result.Install.Main[0].Id);
        Assert.Equal(install.Condition.Kind, result.Install.Main[0].Condition.Kind);
        Assert.Equal("FEATURES=Main", result.Install.Main[0].Get("AdditionalArgumentList"));
        Assert.Equal(file.FileName, result.Install.Main[0].Get("FilePath"));
        Assert.Equal(file.FileName, result.Repair.Main[0].Get("FilePath"));
        Assert.Equal(code, result.Uninstall.Main[0].Get("ProductCode"));
        Assert.Equal(code, result.Detection.Rules[0].ProductCode);
        Assert.Equal("2.4.1", result.Detection.Rules[0].ProductVersion);
        Assert.True(PackageWorkflow.Evaluate(result, []).ChangedSinceBuild);
        Assert.Equal(current.Status.LastBuildId, result.Status.LastBuildId);
        Assert.DoesNotContain(ProjectValidator.Validate(result), i => i.Severity == IssueSeverity.Error);

        var build = await PackageBuilder.BuildAsync(result, new BuildOptions
        {
            ToolkitPath = TestPaths.CreateToolkit(), OutputPath = TestPaths.NewTempDirectory(),
        });
        Assert.True(File.Exists(build.IntuneWinFile));
        Assert.Equal(File.ReadAllBytes(TestPaths.Msi), File.ReadAllBytes(Path.Combine(build.PackagePath, "Files", file.FileName)));
        var script = File.ReadAllText(Path.Combine(build.PackagePath, "Invoke-AppDeployToolkit.ps1"));
        Assert.Contains(code, script);
        Assert.DoesNotContain(OldCode, script);
        Assert.DoesNotContain(OldCode, File.ReadAllText(Path.Combine(build.IntunePath, "IntuneApp.json")));
        Assert.DoesNotContain(OldCode, File.ReadAllText(Path.Combine(build.RemediationPath, "Detect.ps1")));
    }

    [Fact]
    public void OnlyExactPackagePathsAndLinkedProductCodesFollowTheUpdate()
    {
        var project = PreviousRelease();
        project.Files[0].SubFolder = "Setup";
        project.Install.Main[0].Set("FilePath", "setup/AGENT.msi");
        project.Repair.Main[0].Set("FilePath", @"Other\Agent.msi");
        project.Install.Pre.Add(project.Uninstall.Main[0].Clone());
        project.Uninstall.Main[0].Set("ProductCode", OldCode.Trim('{', '}').ToLowerInvariant());
        project.Install.Post.Add(new Step("custom", new Dictionary<string, string> { ["Script"] = @"Write-Output 'Setup\Agent.msi'" }));
        var rule = project.Detection.Rules[0];
        rule.CheckProductVersion = false;
        rule.ProductVersion = "1.5.0";
        var other = new DetectionRule { ProductCode = Guid.NewGuid().ToString("B"), ProductVersion = "2.3.0", CheckProductVersion = true };
        project.Detection.Rules.Add(other);
        var update = Preview(project);
        var result = update.Updated;

        Assert.Equal(@"Setup\ContosoAgent-2.4.1-x64.msi", result.Install.Main[0].Get("FilePath"));
        Assert.Equal(@"Other\Agent.msi", result.Repair.Main[0].Get("FilePath"));
        Assert.Equal(OldCode, result.Install.Pre[0].Get("ProductCode"));
        Assert.Equal(result.Files[0].Analysis!.ProductCode, result.Uninstall.Main[0].Get("ProductCode"));
        Assert.Equal(project.Install.Post[0].Get("Script"), result.Install.Post[0].Get("Script"));
        Assert.Contains(update.Warnings, w => w.Contains("old filename"));
        Assert.False(result.Detection.Rules[0].CheckProductVersion);
        Assert.Equal("1.5.0", result.Detection.Rules[0].ProductVersion);
        Assert.Equal(other.ProductVersion, result.Detection.Rules[1].ProductVersion);
        Assert.Equal(other.ProductCode, result.Detection.Rules[1].ProductCode);
    }

    [Fact]
    public void ARegistryMarkerKeepsItsOwnershipAndFollowsTheVersionWhileCustomValuesStayPut()
    {
        var project = PreviousRelease();
        var id = Guid.NewGuid();
        project.Detection.Rules =
        [
            new() { Kind = DetectionKind.Registry, RegistryType = RegistryDetectionType.Version, RegistryMarkerId = id, Value = project.App.Version },
            new() { Kind = DetectionKind.File, FileType = FileDetectionType.Version, Value = "1.4" },
        ];
        var result = Preview(project).Updated;
        Assert.Equal(id, result.Detection.Rules[0].RegistryMarkerId);
        Assert.Equal("2.4.1", result.Detection.Rules[0].Value);
        Assert.Equal("1.4", result.Detection.Rules[1].Value);
    }

    [Fact]
    public void AFormatChangeUnreadableInstallerDifferentMsiFamilyOrDuplicateDestinationCannotReplaceTheInstaller()
    {
        var project = PreviousRelease();
        var before = ProjectSerializer.Serialize(project);
        var fresh = InstallerAnalyzer.Analyze(TestPaths.Msi);
        Assert.Throws<InvalidOperationException>(() => InstallerUpdate.Preview(project, TestPaths.NsisExe, InstallerAnalyzer.Analyze(TestPaths.NsisExe)));
        Assert.Throws<InvalidOperationException>(() => InstallerUpdate.Preview(project, "Bad.msi", new() { Kind = InstallerKind.Msi }));
        fresh.UpgradeCode = Guid.NewGuid().ToString("B");
        Assert.Throws<InvalidOperationException>(() => InstallerUpdate.Preview(project, TestPaths.Msi, fresh));
        Assert.Equal(before, ProjectSerializer.Serialize(project));
        project.Files.Add(new PackageFile { SourcePath = Path.GetFileName(TestPaths.Msi).ToUpperInvariant() });
        Assert.Throws<InvalidOperationException>(() => Preview(project));
    }

    [Fact]
    public void AnExeKeepsCustomSwitchesAndDropsTheOldFilesCheckResults()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var old = project.Files[0].Analysis!;
        project.Files[0].SourcePath = "OldSetup.exe";
        old.Help = new();
        old.Options = new();
        old.Winget = new() { Found = true, InstallerType = "msi", ProductCode = OldCode, Version = "5.2.0" };
        old.InstalledApp = new() { WindowsInstaller = true, ProductCode = OldCode, DisplayVersion = "5.2.0" };
        project.Detection.Rules[0] = DetectionSuggestions.Create(project, DetectionKind.Msi).Rule;
        project.Install.Main[0].Set("ArgumentList", "/S /Custom");
        project.Repair.Main.Add(project.Install.Main[0].Clone());
        project.Repair.Main[0].Set("ArgumentList", "/repair");
        project.Uninstall.Main[0].Set("ArgumentList", "/remove");
        project.Intune.InstallExperience = "user";
        var fresh = InstallerAnalyzer.Analyze(TestPaths.NsisExe);
        var update = InstallerUpdate.Preview(project, TestPaths.NsisExe, fresh);
        var result = update.Updated;
        Assert.Equal("/S /Custom", result.Install.Main[0].Get("ArgumentList"));
        Assert.Equal("/repair", result.Repair.Main[0].Get("ArgumentList"));
        Assert.Equal("/remove", result.Uninstall.Main[0].Get("ArgumentList"));
        Assert.Equal("user", result.Intune.InstallExperience);
        Assert.Equal(DetectionKind.UninstallEntry, Assert.Single(result.Detection.Rules).Kind);
        Assert.True(update.HasWarnings);
        Assert.True(result.Files[0].Analysis is { Help: null, Winget: null, Options: null, InstalledApp: null });
    }

    [Fact]
    public void AnUpdatedExeShowsNewSwitchSuggestionsWithoutChangingTheReviewedSteps()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var preview = InstallerUpdate.Preview(project, TestPaths.NsisExe, InstallerAnalyzer.Analyze(TestPaths.NsisExe));
        var result = ProjectSerializer.Snapshot(preview.Updated);
        var installer = result.Files[0];
        var analysis = installer.Analysis!;
        var previous = analysis.SwitchCandidates.First();
        analysis.SwitchCandidates.Insert(0, new() { Install = "/quiet", Confidence = Confidence.High });
        Assert.False(InstallerSwitches.TryAdoptSuggestion(result, installer, previous));
        Assert.Equal("/S", result.Install.Main[0].Get("ArgumentList"));
        result.Install.Main[0].Set("ArgumentList", "/old");
        Assert.Equal("installer", PackageWorkflow.Evaluate(result, []).Next!.Key);
        InstallerSwitches.Use(result, installer, analysis.SwitchCandidates.First());
        Assert.Equal("/quiet", result.Install.Main[0].Get("ArgumentList"));
        Assert.Equal("build", PackageWorkflow.Evaluate(result, []).Next!.Key);
    }

    [Fact]
    public void EditingSwitchesAfterAnUpdateLeavesAnotherExeWithTheSameFilenameAlone()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var second = project.Install.Main[0].Clone();
        second.Set("FilePath", @"tools\" + project.Files[0].FileName);
        second.Set("ArgumentList", "/helper");
        project.Install.Main.Insert(0, second);
        var result = InstallerUpdate.Preview(project, TestPaths.NsisExe, InstallerAnalyzer.Analyze(TestPaths.NsisExe)).Updated;
        var installer = result.Files[0];
        Assert.Equal("/S", InstallerSwitches.InstallStep(result, installer)!.Get("ArgumentList"));
        InstallerSwitches.SetInstallArguments(result, installer, "/S /new");
        Assert.Equal("/helper", result.Install.Main[0].Get("ArgumentList"));
        Assert.Equal("/S /new", result.Install.Main[1].Get("ArgumentList"));
    }

    [Fact]
    public void CustomAppVersionAndArchitectureRequirementsSurviveAnOlderInstaller()
    {
        var project = PreviousRelease();
        project.App.Version = "2026.1";
        project.Detection.Requirements.Architecture = "arm64";
        var fresh = InstallerAnalyzer.Analyze(TestPaths.Msi);
        fresh.Architecture = "arm64";
        fresh.ProductVersion = "1.0.0";
        var update = InstallerUpdate.Preview(project, TestPaths.Msi, fresh);
        Assert.Equal("2026.1", update.Updated.App.Version);
        Assert.Equal("1.0.0", update.Updated.Detection.Rules[0].ProductVersion);
        Assert.Equal("arm64", update.Updated.App.Architecture);
        Assert.Equal("arm64", update.Updated.Detection.Requirements.Architecture);
        Assert.Contains(update.Warnings, w => w.Contains("older"));
        Assert.Contains(update.Warnings, w => w.Contains("custom version"));
    }

    [Fact]
    public void AReplacementAtTheSamePathCannotInheritALegacyBuildWithoutAContentHash()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Status.LastBuilt = DateTimeOffset.UtcNow;
        project.Status.LastBuildFingerprint = ProjectFingerprint.ComputeLegacy(project);
        Assert.Equal(WorkflowStage.Built, PackageWorkflow.Evaluate(project, []).Stage);
        var update = Preview(project);
        Assert.True(PackageWorkflow.Evaluate(update.Updated, []).ChangedSinceBuild);
        Assert.Equal(0, update.StepsChanged);
        Assert.Equal(0, update.RulesChanged);
    }

    [Fact]
    public void OnlyTheGeneratedMsixScriptIsReplaced()
    {
        static InstallerAnalysis Msix(string version) => new()
        {
            Kind = InstallerKind.Msix, PackageIdentityName = "Contoso.Agent", PackagePublisher = "CN=Contoso",
            FileSize = 100, ProductName = "Agent", ProductVersion = version,
        };
        var current = ProjectFactory.CreateEmpty();
        ProjectFactory.AddInstaller(current, "1.msix", Msix("1.0.0.0"), true);
        var fresh = Msix("2.0.0.0");
        var result = InstallerUpdate.Preview(current, "2.msix", fresh).Updated;
        Assert.Equal("2.msix", result.Install.Main[0].Get("PackagePath"));
        Assert.Equal("2.msix", result.Repair.Main[0].Get("PackagePath"));
        Assert.Equal(DetectionScriptGenerator.MsixScript("Contoso.Agent", "2.0.0.0"), result.Detection.Rules[0].Script);
        current.Detection.Rules[0].Script += "# custom";
        var custom = InstallerUpdate.Preview(current, "2.msix", fresh);
        Assert.Equal(current.Detection.Rules[0].Script, custom.Updated.Detection.Rules[0].Script);
        Assert.True(custom.HasWarnings);
        fresh.PackagePublisher = "CN=Someone else";
        Assert.Throws<InvalidOperationException>(() => InstallerUpdate.Preview(current, "2.msix", fresh));
    }

    [Fact]
    public void UpdatingAnX86MsiToArm64UpdatesProjectAndRequirementArchitecture()
    {
        var old = InstallerAnalyzer.Analyze(TestPaths.Msi);
        old.Architecture = "x86";
        var project = ProjectFactory.CreateEmpty();
        ProjectFactory.AddInstaller(project, TestPaths.Msi, old, populateMetadata: true);
        Assert.Equal("x64", project.App.Architecture);
        Assert.Equal("x64", project.Detection.Requirements.Architecture);

        var fresh = InstallerAnalyzer.Analyze(TestPaths.Msi);
        fresh.Architecture = "arm64";
        var update = InstallerUpdate.Preview(project, TestPaths.Msi, fresh);

        Assert.Equal("arm64", update.Updated.App.Architecture);
        Assert.Equal("arm64", update.Updated.Detection.Requirements.Architecture);
    }
}
