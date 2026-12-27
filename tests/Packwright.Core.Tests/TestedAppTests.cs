using System.Management.Automation;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;
using Packwright.Core.Analysis;
using Packwright.Core.Models;
using Packwright.Core.Packaging;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

/// <summary>What a Windows Sandbox test sees the app add to Installed apps, and the detection rules filled in from it.</summary>
public class TestedAppTests
{
    private const string Uninstall = DetectionSuggestions.UninstallKey;

    private static PackageProject Notes()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        Assert.Equal(DetectionKind.UninstallEntry, Assert.Single(project.Detection.Rules).Kind);
        return project;
    }

    private static TestApp App(string path, string name = "Fabrikam Notes", string version = "5.2.0") => new()
    {
        Key = path[(path.LastIndexOf('\\') + 1)..], Path = path, Name = name, Version = version, Publisher = "Fabrikam, Inc.", Msi = false, Removed = true,
    };

    private static TestReport Report(params TestApp[] apps) => new()
    {
        Scenario = "Lifecycle",
        Finished = DateTimeOffset.Now,
        Runs = [new TestRun { Run = "Install", DeploymentType = "Install", Result = "success" }],
        Checks = [new TestCheck { Id = "uninstall-apps", Status = "passed" }],
        Apps = [.. apps],
    };

    private static void AssertValid(PackageProject project, DetectionRule rule)
    {
        var copy = ProjectSerializer.Snapshot(project);
        copy.Detection.Rules = [rule];
        Assert.DoesNotContain(ProjectValidator.Validate(copy), i => i.Area == IssueArea.Detection && i.Severity == IssueSeverity.Error);
    }

    [Theory]
    [InlineData(Uninstall + "FabNotes")]
    [InlineData(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\FabNotes")]
    [InlineData(Uninstall + "0f1e2d3c-4b5a-5978-8796-a5b4c3d2e1f0")]
    [InlineData(Uninstall + "{0F1E2D3C-4B5A-6978-8796-A5B4C3D2E1F0}_is1")]
    public void ATestedExeGetsARegistryRuleForItsExactKey(string path)
    {
        var project = Notes();
        var before = ProjectFingerprint.Compute(project);
        var rule = project.Detection.Rules[0];
        Assert.True(TestedApp.Remember(Report(App(path)), project));

        // The test checked the rule in the package, so it stays until someone switches.
        Assert.Same(rule, Assert.Single(project.Detection.Rules));
        Assert.Equal(before, ProjectFingerprint.Compute(project));

        Assert.Equal(DetectionKind.Registry, DetectionSuggestions.Recommended(project));
        var fill = DetectionSuggestions.BetterThanCurrent(project)!;
        Assert.Equal((path, "DisplayVersion", RegistryDetectionType.Version, ComparisonOperator.GreaterThanOrEqual, "5.2.0"),
            (fill.Rule.Path, fill.Rule.Item, fill.Rule.RegistryType, fill.Rule.Operator, fill.Rule.Value));
        Assert.Empty(fill.Caution);
        Assert.False(fill.IsGuess);
        AssertValid(project, fill.Rule);

        project.Detection.Rules[0] = fill.Rule;
        Assert.Null(DetectionSuggestions.BetterThanCurrent(project));
        Assert.True(DetectionSuggestions.HasDefaultRule(ProjectSerializer.Snapshot(project)));
    }

    [Theory]
    [InlineData(Uninstall + "{0F1E2D3C-4B5A-6978-8796-A5B4C3D2E1F0}", "5.2.0", "product code")]
    [InlineData(Uninstall + "Fabrikam Notes 5.2.0 (x64 en-GB)", "5.2.0", "names the version")]
    [InlineData(Uninstall + "Fabrikam Notes 5.2_is1", "5.2.1", "names the version")]
    [InlineData(Uninstall + "NOTES_25_0", "25.0.0.37", "names the version")]
    [InlineData(Uninstall + "Fabrikam Notes 2024.1", "241.14494.240", "names the version")]
    [InlineData(@"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\FabNotes", "5.2.0", "one user's part")]
    [InlineData(Uninstall + "FabNotes", "Release B", "as text")]
    public void AKeyThatCouldMissTheAppLaterIsNotRecommended(string path, string version, string caution)
    {
        var project = Notes();
        Assert.True(TestedApp.Remember(Report(App(path, version: version)), project));

        Assert.Equal(DetectionKind.UninstallEntry, DetectionSuggestions.Recommended(project));
        Assert.Null(DetectionSuggestions.BetterThanCurrent(project));
        var fill = DetectionSuggestions.Create(project, DetectionKind.Registry);
        Assert.Equal(path, fill.Rule.Path);
        Assert.Contains(caution, fill.Caution);
    }

    [Fact]
    public void AnExeThatInstallsAnMsiGetsItsProductCode()
    {
        const string code = "{0F1E2D3C-4B5A-6978-8796-A5B4C3D2E1F0}";
        var project = Notes();
        var app = App(Uninstall + code);
        app.Msi = true;
        Assert.True(TestedApp.Remember(Report(app), project));

        var fill = DetectionSuggestions.Default(project, project.Files[0])!;
        Assert.Equal((DetectionKind.Msi, code, "5.2.0", true), (fill.Rule.Kind, fill.Rule.ProductCode, fill.Rule.ProductVersion, fill.Rule.CheckProductVersion));
        Assert.Empty(fill.Caution);
    }

    [Fact]
    public void TheAppsOwnEntryIsToldApartFromWhatItBrings()
    {
        var project = Notes();
        var runtime = App(Uninstall + "{11111111-2222-3333-4444-555555555555}", "Microsoft Visual C++ 2015-2022 Redistributable (x64)", "14.51.36231");
        var helper = App(Uninstall + "SyncHelper", "Sync Helper", "1.0.0");
        var part = App(Uninstall + "NotesPart", "Fabrikam Notes Core");
        part.Hidden = true;
        var kept = App(Uninstall + "Kept", "Fabrikam Notes Updater");
        kept.Removed = false;
        var own = App(Uninstall + "FabNotes");
        Assert.Equal(own.Path, TestedApp.Find(Report(runtime, helper, part, kept, own), project)!.Key);

        // Two entries that fit equally well say nothing.
        Assert.Null(TestedApp.Find(Report(own, App(Uninstall + "FabNotes2")), project));
    }

    /// <summary>What Citrix Workspace 26.10.0 adds to Installed apps. The key of the app itself is named after a plug-in.</summary>
    private static TestApp[] CitrixApps() =>
    [
        Citrix("{BE9F3BF9-B69F-43D7-8582-84B9D0E5C851}", "Online Plug-in", "26.10.0.12", hidden: true),
        Citrix("{E1E4318D-2599-4711-B87E-3D5835121964}", "Self-service Plug-in", "26.10.0.19", hidden: true),
        Citrix("{CD0289BD-FE79-4CF1-B7FD-B7B179196F14}", "Citrix Workspace(USB)", "26.10.0.12", hidden: true),
        Citrix("{0989A13B-DE57-4DC9-A0DC-14F4E56F90BE}", "Citrix Workspace Inside", "26.10.0.25", hidden: true),
        Citrix("{2E4AC7B0-3568-40BA-9E8C-463F78808819}", "Citrix Secure Access Endpoint Analysis", "26.7.1.15"),
        Citrix("{9AD8689A-F150-46CC-9B7F-181E35A570C7}", "Citrix Browser Content Redirection Plug-in", "26.10.0.12"),
        Citrix("CitrixOnlinePluginPackWeb", "Citrix Workspace 2610 (x64)", "26.10.0.31"),
    ];

    private static TestApp Citrix(string key, string name, string version, bool hidden = false) => new()
    {
        Key = key, Path = Uninstall + key, Name = name, Version = version, Publisher = "Citrix Systems, Inc.", Msi = key.StartsWith('{'), Hidden = hidden, Removed = true,
    };

    private static PackageProject CitrixWorkspace()
    {
        var project = ProjectFactory.CreateEmpty();
        ProjectFactory.AddInstaller(project, "CitrixWorkspaceApp.exe", new InstallerAnalysis
        {
            Kind = InstallerKind.Exe, Framework = InstallerFramework.CitrixSetup, ProductName = "Citrix Workspace", CompanyName = "Citrix Systems, Inc.",
            ProductVersion = "26.10.0.31", SilentInstallArgs = "/silent",
        }, populateMetadata: true);
        return project;
    }

    [Fact]
    public void CitrixWorkspaceIsFoundAmongItsPlugIns()
    {
        var project = CitrixWorkspace();
        var app = TestedApp.Find(Report(CitrixApps()), project)!;
        Assert.Equal((Uninstall + "CitrixOnlinePluginPackWeb", "Citrix Workspace 2610 (x64)", "26.10.0.31"), (app.Key, app.DisplayName, app.DisplayVersion));

        // Without the app's own entry, no plug-in stands in for it.
        Assert.Null(TestedApp.Find(Report([.. CitrixApps().Where(a => a.Key.StartsWith('{'))]), project));
    }

    [Fact]
    public void AVersionInTheNameDoesNotMakeAComponentFitBetter()
    {
        var project = CitrixWorkspace();
        var helper = Citrix("CitrixHelper", "Citrix Workspace Helper", "26.10.0.31");
        Assert.Equal(Uninstall + "CitrixOnlinePluginPackWeb", TestedApp.Find(Report([helper, .. CitrixApps()]), project)!.Key);
    }

    [Fact]
    public void AKeyTheCatalogueGivesIsTheAppsOwnWhateverItsNameIs()
    {
        var project = Notes();
        var named = App(Uninstall + "NotesHelper");
        var own = App(Uninstall + "FabNotes", "FN Desktop");
        Assert.Equal(named.Path, TestedApp.Find(Report(named, own), project)!.Key);

        project.Files[0].Analysis!.Winget = new WingetFinding { Found = true, Id = "Fabrikam.Notes", ProductCode = "FabNotes" };
        Assert.Equal(own.Path, TestedApp.Find(Report(named, own), project)!.Key);
    }

    [Fact]
    public void TheInstallersVersionDecidesBetweenEntriesWithTheSameName()
    {
        var project = Notes();
        var part = App(Uninstall + "FabNotesCore", version: "1.8.0");
        var own = App(Uninstall + "FabNotes", version: "5.2.0.0");
        Assert.Equal(own.Path, TestedApp.Find(Report(part, own), project)!.Key);
    }

    [Fact]
    public void TheKeyIsKeptWhenOnlyTheUninstallFails()
    {
        var project = Notes();
        var own = App(Uninstall + "FabNotes");
        var plugin = App(Uninstall + "MeetingPlugin", "Contoso Meeting Plugin", "3.1.0");
        own.Removed = plugin.Removed = false;
        Assert.Equal(own.Path, TestedApp.Find(Report(plugin, own), project)!.Key);
        Assert.Null(TestedApp.Find(Report(plugin), project));

        // An uninstall that only removes a helper doesn't make the helper the app.
        plugin.Removed = true;
        Assert.Equal(own.Path, TestedApp.Find(Report(plugin, own), project)!.Key);

        // An app that shows another name is still the only thing the package adds and removes.
        Assert.Equal(plugin.Path, TestedApp.Find(Report(plugin), project)!.Key);
    }

    [Fact]
    public void ALookupKeepsTheKeyATestSawWhenTheCatalogueOnlyKnowsItsName()
    {
        const string path = @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\FabNotes";
        var project = Notes();
        var analysis = project.Files[0].Analysis!;
        analysis.Winget = new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "5.2.0", VersionMatched = true, ProductCode = "FabNotes" };
        TestedApp.Remember(Report(App(path)), project);
        project.Detection.Rules[0] = DetectionSuggestions.BetterThanCurrent(project)!.Rule;
        var fresh = InstallerAnalyzer.Analyze(TestPaths.NsisExe);
        fresh.ProductVersion = fresh.FileVersion = "5.3.1";
        var updated = InstallerUpdate.Preview(project, "NotesSetup-5.3.1.exe", fresh).Updated;

        var untouched = DetectionSuggestions.FilledIn(updated);
        updated.Files[0].Analysis!.Winget = new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "5.3.1", VersionMatched = true, ProductCode = "FabNotes" };
        Assert.Null(DetectionSuggestions.Refill(updated, untouched));
        Assert.Equal((path, "5.3.1"), (updated.Detection.Rules[0].Path, updated.Detection.Rules[0].Value));
    }

    [Fact]
    public void AGuessNoLongerPointsToTheTestOnceItHasRun()
    {
        var project = Notes();
        TestedApp.Remember(Report(App(Uninstall + "FabNotes")), project);
        var fill = DetectionSuggestions.Create(project, DetectionKind.File);
        Assert.True(fill.IsGuess);
        Assert.DoesNotContain("Sandbox", fill.Caution);
    }

    [Fact]
    public void ATestThatCantVouchForTheKeyIsLeftOut()
    {
        var project = Notes();
        var failed = Report(App(Uninstall + "FabNotes"));
        failed.Runs[0].Result = "failed";
        var interactive = Report(App(Uninstall + "FabNotes"));
        interactive.Scenario = "Interactive";
        var running = Report(App(Uninstall + "FabNotes"));
        running.Finished = null;
        var older = Report(App(Uninstall + "FabNotes"));
        older.Apps[0].Path = string.Empty;
        Assert.All([failed, interactive, running, older], r => Assert.False(TestedApp.Remember(r, project)));
        Assert.Null(project.Files[0].Analysis!.InstalledApp);

        // An MSI already says what it adds.
        Assert.False(TestedApp.Remember(Report(App(Uninstall + "FabNotes")), ProjectFactory.CreateFromInstaller(TestPaths.Msi)));
    }

    [Fact]
    public void AFileRuleUsesTheMainProgramTheTestSaw()
    {
        var project = Notes();
        var app = App(Uninstall + "FabNotes");
        app.MainFile = @"C:\Program Files (x86)\Fabrikam\Notes\fabnotes.exe";
        app.MainFileVersion = "5.2.0.417";
        TestedApp.Remember(Report(app), project);

        var fill = DetectionSuggestions.Create(project, DetectionKind.File);
        Assert.Equal((@"%ProgramFiles(x86)%\Fabrikam\Notes", "fabnotes.exe", FileDetectionType.Version, "5.2.0.417"), (fill.Rule.Path, fill.Rule.Item, fill.Rule.FileType, fill.Rule.Value));
        Assert.Empty(fill.Caution);
        Assert.False(fill.IsGuess);
        AssertValid(project, fill.Rule);

        project.Files[0].Analysis!.InstalledApp!.MainFileVersion = "0.0.0.0";
        fill = DetectionSuggestions.Create(project, DetectionKind.File);
        Assert.Equal(FileDetectionType.Exists, fill.Rule.FileType);
        Assert.Contains("finds any version", fill.Caution);
    }

    [Fact]
    public void GuessesForAnExeSayTheSandboxTestCanFindTheRealValues()
    {
        var project = Notes();
        foreach (var kind in new[] { DetectionKind.Registry, DetectionKind.File })
        {
            Assert.Contains("lifecycle test in Windows Sandbox", DetectionSuggestions.Create(project, kind).Caution);
        }

        Assert.DoesNotContain("Sandbox", DetectionSuggestions.Create(ProjectFactory.CreateFromInstaller(TestPaths.Msi), DetectionKind.File).Caution);
    }

    [Fact]
    public void TheRuleFromATestFollowsTheNextInstaller()
    {
        var project = Notes();
        TestedApp.Remember(Report(App(Uninstall + "FabNotes")), project);
        project.Detection.Rules[0] = DetectionSuggestions.BetterThanCurrent(project)!.Rule;
        var fresh = InstallerAnalyzer.Analyze(TestPaths.NsisExe);
        fresh.ProductVersion = fresh.FileVersion = "5.3.1";

        var updated = InstallerUpdate.Preview(project, "NotesSetup-5.3.1.exe", fresh).Updated;
        var rule = Assert.Single(updated.Detection.Rules);
        Assert.Equal((Uninstall + "FabNotes", "5.3.1"), (rule.Path, rule.Value));
        Assert.Null(updated.Files[0].Analysis!.InstalledApp);
    }

    [Fact]
    public void TheSandboxTestFindsTheWholeKeyAndTheMainProgram()
    {
        var ast = Parser.ParseInput(SandboxConfig.RunnerScript, out _, out var errors);
        Assert.Empty(errors);
        var functions = ast.EndBlock.Statements.OfType<FunctionDefinitionAst>().Where(f => f.Name is "Get-UninstallEntries" or "Get-MainProgram").Select(f => f.Extent.Text).ToList();
        Assert.Equal(2, functions.Count);
        var program = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        using var ps = PowerShell.Create(InitialSessionState.CreateDefault2());
        ps.AddScript(string.Join("\n", functions) + "\n" + $$"""
            $ErrorActionPreference = 'Stop'
            function Get-ItemProperty { [pscustomobject]@{ PSPath = 'Microsoft.PowerShell.Core\Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Test\FabNotes'; PSChildName = 'FabNotes'; DisplayName = 'Fabrikam Notes'; DisplayIcon = '"{{program}}",0' } }
            $entry = @(Get-UninstallEntries)[0]
            $entry.key
            $found = Get-MainProgram -Icon $entry.icon
            $found.path
            $found.version
            foreach ($icon in '', '{{program}},-3', 'C:\Program Files\Fabrikam\unins000.exe', 'C:\Program Files\Fabrikam\notes.ico', 'C:\Missing\notes.exe', 'C:\Bad|name.exe') { [System.String](Get-MainProgram -Icon $icon).path }
            """);
        var output = ps.Invoke<string>();
        Assert.Empty(ps.Streams.Error);
        Assert.Equal(@"HKEY_LOCAL_MACHINE\SOFTWARE\Test\FabNotes", output[0]);
        Assert.Equal(program, output[1]);
        Assert.Matches(@"^\d+\.\d+\.\d+\.\d+$", output[2]);
        Assert.Equal(["", program, "", "", "", ""], output.Skip(3));
        Assert.Contains("path = $entry.key", SandboxConfig.RunnerScript);
    }
}
