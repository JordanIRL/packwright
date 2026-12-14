using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public class GeneratorTests
{
    internal static PackageProject RichProject()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Jordan", "Contoso IT");
        project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "contosoagent", Description = "Contoso Agent" });
        project.Experience.ProcessesToClose.Add(new ProcessToClose { Name = "winword.exe" });
        ExperiencePresets.Apply(project.Experience.InstallWelcome, ExperiencePreset.AllowDefer);
        project.Experience.InstallWelcome.AllowDeferOnlyWhenAppsOpen = true;
        project.Experience.InstallWelcome.DeferDeadline = new DateTime(2027, 1, 31, 18, 0, 0);
        project.Experience.InstallWelcome.CloseProcessesCountdown = 600;
        project.Experience.InstallWelcome.PromptToSave = true;
        project.Experience.InstallProgress.StatusMessage = "Installing Contoso Agent. Please wait...";
        project.Experience.CompletionPrompt.Enabled = true;
        project.Experience.CompletionPrompt.Message = "Contoso Agent is ready.\nSign in to get started.";
        project.Experience.RestartPrompt.Enabled = true;

        project.Install.Pre.Add(StepCatalog.Create("uninstall-app", new Dictionary<string, string> { ["Name"] = "Contoso Agent Legacy", ["ApplicationType"] = "MSI" }));
        project.Install.Post.Add(StepCatalog.Create("set-reg", new Dictionary<string, string>
        {
            ["LiteralPath"] = "HKLM\\SOFTWARE\\Contoso\\Agent",
            ["Name"] = "DisableUpdates",
            ["Value"] = "1",
            ["Type"] = "DWord",
        }));
        project.Install.Post.Add(StepCatalog.Create("copy-file", new Dictionary<string, string>
        {
            ["Path"] = "$($adtSession.DirSupportFiles)\\settings.json",
            ["Destination"] = "$envProgramData\\Contoso\\Agent",
        }));
        project.Install.Post.Add(StepCatalog.Create("new-shortcut", new Dictionary<string, string>
        {
            ["LiteralPath"] = "$envCommonStartMenuPrograms\\Contoso\\Contoso Agent.lnk",
            ["TargetPath"] = "$envProgramFiles\\Contoso Agent\\agent.exe",
        }));
        var conditional = StepCatalog.Create("remove-file", new Dictionary<string, string> { ["Path"] = "$envCommonDesktop\\Contoso Agent.lnk" });
        conditional.Condition.Kind = ConditionKind.FileExists;
        conditional.Condition.Value = "$envCommonDesktop\\Contoso Agent.lnk";
        conditional.ContinueOnError = true;
        conditional.Note = "Older versions put a shortcut on the desktop.";
        project.Install.Post.Add(conditional);
        project.Install.Post.Add(StepCatalog.Create("set-reg-allusers", new Dictionary<string, string>
        {
            ["LiteralPath"] = "HKCU\\Software\\Contoso\\Agent",
            ["Name"] = "FirstRun",
            ["Value"] = "0",
            ["Type"] = "DWord",
        }));
        project.Install.Post.Add(StepCatalog.Create("service-startmode", new Dictionary<string, string> { ["Service"] = "ContosoUpdater", ["StartMode"] = "Disabled" }));
        project.Install.Post.Add(StepCatalog.Create("log", new Dictionary<string, string> { ["Message"] = "Contoso Agent configured.", ["Severity"] = "Success" }));
        project.Install.Post.Add(StepCatalog.Create("custom", new Dictionary<string, string> { ["Script"] = "$config = Get-Content -LiteralPath \"$envProgramData\\Contoso\\Agent\\settings.json\" -Raw\nWrite-ADTLogEntry -Message \"Config length: $($config.Length)\"" }));
        project.Uninstall.Post.Add(StepCatalog.Create("remove-folder", new Dictionary<string, string> { ["Path"] = "$envProgramData\\Contoso\\Agent" }));
        return project;
    }

    [Fact]
    public void GeneratedScriptIsValidPowerShellThatOnlyUsesRealToolkitCalls()
    {
        var script = ScriptGenerator.Generate(RichProject());

        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        Assert.Empty(ScriptAnalyzer.Analyze(script));
        Assert.Contains("function Install-ADTDeployment", script);
        Assert.Contains("Start-ADTMsiProcess", script);
        Assert.Contains("AppProcessesToClose = @(@{ Name = 'contosoagent'; Description = 'Contoso Agent' }, @{ Name = 'winword' })", script);
        Assert.Contains("AllowDeferCloseProcesses = $true", script);
        Assert.Contains("DeferDeadline = '2027-01-31 18:00:00'", script);
        Assert.Contains("Show-ADTInstallationRestartPrompt", script);
        Assert.Contains("ModuleVersion = '4.1.8'", script);
        Assert.Contains("\r\n", script);
    }

    [Fact]
    public void EmptyProjectProducesTheTemplateStructure()
    {
        var script = ScriptGenerator.Generate(ProjectFactory.CreateEmpty());

        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        Assert.Contains("## <Perform Installation tasks here>", script);
        Assert.Contains("## MARK: Post-Uninstallation", script);
        Assert.Contains("function Repair-ADTDeployment", script);
    }

    [Fact]
    public void ProjectValidatorAcceptsAGoodProject()
    {
        var issues = ProjectValidator.Validate(RichProject());
        Assert.DoesNotContain(issues, i => i.Severity == IssueSeverity.Error);
    }

    [Fact]
    public void ProjectValidatorFlagsMissingDetails()
    {
        var project = ProjectFactory.CreateEmpty();
        project.Install.Main.Add(StepCatalog.Create("exe"));
        var issues = ProjectValidator.Validate(project, checkFilesOnDisk: false);

        Assert.Contains(issues, i => i.Severity == IssueSeverity.Error && i.Area == IssueArea.Application);
        Assert.Contains(issues, i => i.Severity == IssueSeverity.Error && i.Step is not null);
        Assert.Contains(issues, i => i.Area == IssueArea.Detection);
    }

    [Fact]
    public void DetectionScriptsAreValidPowerShell()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var script = DetectionScriptGenerator.ForProject(project);

        Assert.NotNull(script);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script!));
        Assert.Contains("Fabrikam Notes*", script);
        Assert.Contains("exit 0", script);

        var msix = DetectionScriptGenerator.MsixScript("Contoso.Agent", "1.2.3.0");
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(msix));
    }

    [Fact]
    public void IntunePublishScriptIsValidPowerShell()
    {
        var project = RichProject();
        var script = IntuneArtifacts.PublishScript(project, "Contoso_Contoso Agent_2.4.1.intunewin", null, null);

        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        Assert.Contains("New-IntuneWin32AppDetectionRuleMSI", script);
        Assert.Contains("-ProductCode '{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}'", script);
        Assert.Contains("Invoke-AppDeployToolkit.exe -DeploymentType Install", script);
        Assert.Contains("#Requires -Modules IntuneWin32App", script);

        var json = IntuneArtifacts.AppDefinitionJson(project, "Contoso_Contoso Agent_2.4.1.intunewin", null);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal("packwright.intune-win32app/1", doc.RootElement.GetProperty("schema").GetString());
    }

    [Fact]
    public void NewPackagesNeedWindows11Version25H2AndOfferOnly24H2OrLater()
    {
        Assert.Equal("W11_25H2", new RequirementSettings().MinimumWindowsRelease);
        Assert.Equal(["W11_24H2", "W11_25H2", "W11_26H2"], RequirementSettings.WindowsReleases);
        Assert.Equal("Windows 11 26H2", RequirementSettings.WindowsReleaseTitle("W11_26H2"));
    }

    [Theory]
    [InlineData("W11_24H2", "Windows11_24H2")]
    [InlineData("W11_25H2", "Windows11_25H2")]
    [InlineData("W11_26H2", "Windows11_26H2")]
    public void PublishScriptSetsReleasesTheModuleDoesNotListYet(string release, string intuneValue)
    {
        var project = RichProject();
        project.Detection.Requirements.MinimumWindowsRelease = release;
        var script = IntuneArtifacts.PublishScript(project, "Contoso_Contoso Agent_2.4.1.intunewin", null, null);

        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        Assert.Contains("-MinimumSupportedWindowsRelease 'W11_22H2'", script);
        Assert.Contains($"$requirementRule['minimumSupportedWindowsRelease'] = '{intuneValue}'", script);
    }

    [Fact]
    public void PublishScriptPassesAnOlderSavedReleaseToTheModuleAsItIs()
    {
        var project = RichProject();
        project.Detection.Requirements.MinimumWindowsRelease = "W10_22H2";
        var script = IntuneArtifacts.PublishScript(project, "Contoso_Contoso Agent_2.4.1.intunewin", null, null);

        Assert.Contains("-MinimumSupportedWindowsRelease 'W10_22H2'", script);
        Assert.DoesNotContain("$requirementRule['minimumSupportedWindowsRelease']", script);
    }
}
