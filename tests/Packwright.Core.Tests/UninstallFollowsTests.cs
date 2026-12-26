using Packwright.App.ViewModels;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

/// <summary>The uninstall step follows a new reading of the installer, or another release of the app, until someone changes it.</summary>
public class UninstallFollowsTests
{
    private const string Wait = "WaitUntilRemoved";

    private static InstallerAnalysis Exe(string name, string version, string file = "setup.exe", InstallerFramework framework = InstallerFramework.WixBurn, string uninstall = "/uninstall /quiet",
        int reader = InstallerAnalysis.CurrentReader, DeclaredEntry? entry = null, string type = "") => new()
    {
        Kind = InstallerKind.Exe, Framework = framework, FileName = file, FileSize = 1000, ProductName = name, ProductVersion = version, Architecture = "x64", Manufacturer = "Contoso", CompanyName = "Contoso",
        SilentInstallArgs = "/quiet", SilentUninstallArgs = uninstall, Reader = reader, Entry = entry, KnownUninstallType = type,
        SwitchCandidates = [new SwitchCandidate { Install = "/quiet", Uninstall = uninstall, Source = SwitchSource.Framework }],
    };

    private static PackageProject Create(InstallerAnalysis analysis)
    {
        var project = ProjectFactory.CreateEmpty();
        ProjectFactory.AddInstaller(project, @"C:\Installers\" + analysis.FileName, analysis, populateMetadata: true);
        return project;
    }

    /// <summary>A project from before Packwright read installers' own entries: the name the file gives itself, and nothing else.</summary>
    private static PackageProject Earlier(InstallerAnalysis analysis)
    {
        analysis.Reader = 0;
        analysis.Entry = null;
        var project = Create(analysis);
        project.Uninstall.Main.Clear();
        project.Uninstall.Main.Add(StepCatalog.Create("uninstall-app", new Dictionary<string, string>
        {
            ["Name"] = ProjectFactory.EarlierProductName(analysis.EarlierName, analysis.EarlierVersion),
            ["ApplicationType"] = analysis.KnownUninstallType == "MSI" ? "MSI" : "EXE",
            ["ArgumentList"] = analysis.KnownUninstallType == "MSI" ? string.Empty : analysis.SilentUninstallArgs,
        }));
        return ProjectSerializer.Deserialize(ProjectSerializer.Serialize(project));
    }

    private static InstallerUpdate Update(PackageProject project, InstallerAnalysis fresh) => InstallerUpdate.Preview(project, @"C:\Installers\" + fresh.FileName, fresh);

    [Theory]
    [InlineData("Microsoft Windows Desktop Runtime - 8.0.11 (x64)", "8.0.11.34221", "Microsoft Windows Desktop Runtime - 8.0.12 (x64)", "8.0.12.34302", "Microsoft Windows Desktop Runtime - 8.0* (x64)*", "Wildcard")]
    [InlineData("Microsoft Visual C++ 2015-2022 Redistributable (x64) - 14.42.34433", "14.42.34433.0", "Microsoft Visual C++ 2015-2022 Redistributable (x64) - 14.44.35211", "14.44.35211.0", "Microsoft Visual C++ 2015-2022 Redistributable (x64)", "")]
    [InlineData("Contoso Script 3.13.17 (64-bit)", "3.13.17150.0", "Contoso Script 3.13.18 (64-bit)", "3.13.18150.0", "Contoso Script 3.13", "")]
    public void AnUpdateOfAnEarlierProjectUninstallsTheNewVersion(string name, string version, string nextName, string nextVersion, string expected, string match)
    {
        var project = Earlier(Exe(name, version));
        project.Uninstall.Main[0].Note = "Ask the service desk first";
        var update = Update(project, Exe(nextName, nextVersion, "setup-2.exe", entry: new DeclaredEntry { DisplayName = nextName, DisplayVersion = nextVersion, Source = "its manifest" }));

        var step = Assert.Single(update.Updated.Uninstall.Main);
        Assert.Equal((expected, match, "/uninstall /quiet", true, "Ask the service desk first"), (step.Get("Name"), step.Get("NameMatch"), step.Get("ArgumentList"), step.GetBool(Wait), step.Note));
        Assert.DoesNotContain(update.Warnings, w => w.Contains("names the old version", StringComparison.Ordinal));
        Assert.NotEqual(expected, project.Uninstall.Main[0].Get("Name"));
    }

    [Fact]
    public void AnotherSeriesOfARuntimeIsUninstalledUnderItsOwnName()
    {
        var project = Create(Exe("Microsoft .NET Runtime - 8.0.12 (x64)", "8.0.12.34302"));
        var update = Update(project, Exe("Microsoft .NET Runtime - 9.0.1 (x64)", "9.0.1.34313", "setup-9.exe"));
        Assert.Equal("Microsoft .NET Runtime - 9.0* (x64)*", update.Updated.Uninstall.Main[0].Get("Name"));
        Assert.Contains(update.Warnings, w => w.StartsWith("Check that this is the same app.", StringComparison.Ordinal));
    }

    [Fact]
    public void AStepSomeoneChangedStaysAndIsPointedOutWhenItNamesTheOldVersion()
    {
        var project = Create(Exe("Contoso Agent 2.4.1", "2.4.1"));
        project.Uninstall.Main[0].Set("Name", "Contoso Agent 2.4.1 for kiosks");
        var update = Update(project, Exe("Contoso Agent 2.5.0", "2.5.0", "setup-2.exe"));
        Assert.Equal("Contoso Agent 2.4.1 for kiosks", update.Updated.Uninstall.Main[0].Get("Name"));
        Assert.Contains(update.Warnings, w => w.Contains("still looks for Contoso Agent 2.4.1 for kiosks, which names the old version", StringComparison.Ordinal));

        project.Uninstall.Main[0].Set("Name", "Contoso Agent for kiosks");
        Assert.DoesNotContain(Update(project, Exe("Contoso Agent 2.5.0", "2.5.0", "setup-2.exe")).Warnings, w => w.Contains("names the old version", StringComparison.Ordinal));
    }

    [Fact]
    public void AnUpdateKeepsTheSwitchesAndAWaitThatIsTurnedOff()
    {
        var project = Create(Exe("Contoso Agent 2.4.1", "2.4.1"));
        project.Uninstall.Main[0].Set("ArgumentList", "/uninstall /quiet /keepdata");
        project.Uninstall.Main[0].Set(Wait, "false");
        var step = Update(project, Exe("Contoso Agent 2.5.0", "2.5.0", "setup-2.exe", uninstall: "/x /s")).Updated.Uninstall.Main[0];
        Assert.Equal(("Contoso Agent", "/uninstall /quiet /keepdata", "false"), (step.Get("Name"), step.Get("ArgumentList"), step.Get(Wait)));
    }

    [Fact]
    public void ABundleThatRegistersForItsAccountIsUninstalledWithItsOwnInstaller()
    {
        DeclaredEntry Entry(string name) => new() { Key = "{9b3415f5-afcc-46ea-9954-a8000df10f86}", DisplayName = name, RegistersForAccount = true };
        var project = Earlier(Exe("Contoso Script 3.13.17 (64-bit)", "3.13.17150.0"));
        project.Uninstall.Main[0].Condition = new StepCondition { Kind = ConditionKind.OnAcPower };
        var fresh = Exe("Contoso Script 3.13.18 (64-bit)", "3.13.18150.0", "script-2.exe", entry: Entry("Contoso Script 3.13.18 (64-bit)"));
        var step = Assert.Single(Update(project, fresh).Updated.Uninstall.Main);
        Assert.Equal(("exe", "script-2.exe", "/uninstall /quiet", ConditionKind.OnAcPower), (step.Type, step.Get("FilePath"), step.Get("ArgumentList"), step.Condition.Kind));

        // There's no installer to run on a device that only gets a remediation.
        var remediation = Earlier(Exe("Contoso Script 3.13.17 (64-bit)", "3.13.17150.0"));
        remediation.RemediationOnly = true;
        var file = remediation.Files[0];
        var (untouched, old) = (UninstallDefaults.FindUntouched(remediation, file.Analysis!)!, file.Analysis!);
        file.Analysis = fresh;
        UninstallDefaults.Follow(remediation, untouched, file, old, keepSwitches: false);
        Assert.Equal("uninstall-app", remediation.Uninstall.Main[0].Type);
    }

    [Fact]
    public void AnAppThatTurnsOutToBeAnMsiIsRemovedByItsProductCode()
    {
        const string code = "{AC76BA86-1033-FF00-7760-BC15014EA700}";
        var project = Earlier(Exe("Contoso Self Extractor", "1.0.0.0", framework: InstallerFramework.Generic, uninstall: "/S"));
        var fresh = Exe("Contoso Reader", "26.3.22210", "reader-2.exe", InstallerFramework.AdobeSelfExtractor, uninstall: "", type: "MSI",
            entry: new DeclaredEntry { Key = code, DisplayName = "Contoso Reader", WindowsInstaller = true });
        var step = Assert.Single(Update(project, fresh).Updated.Uninstall.Main);
        Assert.Equal((code, "", "MSI", "", false), (step.Get("ProductCode"), step.Get("Name"), step.Get("ApplicationType"), step.Get("ArgumentList"), step.Has(Wait)));
    }

    [Fact]
    public void ADellPackageGetsItsExitCodesWhenItsRecognised()
    {
        var project = Earlier(Exe("Contoso Command", "5.4", framework: InstallerFramework.Generic));
        var updated = Update(project, Exe("Contoso Command", "5.5", "setup-2.exe", InstallerFramework.DellUpdatePackage)).Updated;
        Assert.Equal("1641, 3010, 2, 6", updated.App.RebootExitCodes);
        Assert.Contains(updated.Intune.ReturnCodes, r => r is { Code: 2, Type: "softReboot" });

        // Once it's known, taking them out is someone's choice.
        updated.Intune.ReturnCodes.Remove(updated.Intune.ReturnCodes.Single(r => r.Code == 6));
        updated.App.RebootExitCodes = "1641, 3010, 2";
        updated = Update(updated, Exe("Contoso Command", "5.6", "setup-3.exe", InstallerFramework.DellUpdatePackage)).Updated;
        Assert.Equal("1641, 3010, 2", updated.App.RebootExitCodes);
        Assert.DoesNotContain(updated.Intune.ReturnCodes, r => r.Code == 6);
    }

    [Fact]
    public void ANewerInstallerIsNotCalledOlderBecauseTheVersionIsReadDifferently()
    {
        const string older = "This installer is older than the current one.";
        var old = Exe("Contoso Pad", "8.991");
        old.FileVersion = "8.991";
        var fresh = Exe("Contoso Pad", "8.9.9.2", "setup-2.exe");
        Assert.DoesNotContain(older, Update(Earlier(old), fresh).Warnings);

        fresh.FileVersion = "8.98";
        Assert.Contains(older, Update(Earlier(old), fresh).Warnings);
        Assert.Contains(older, Update(Create(Exe("Contoso Pad", "2.4.1")), Exe("Contoso Pad", "2.4.0", "setup-2.exe")).Warnings);
    }

    [Fact]
    public async Task ReadingTheInstallerAgainBringsAnEarlierProjectUpToDate()
    {
        using var app = new AppHarness();
        var project = await app.CreateAsync(TestPaths.NsisExe);
        var fresh = ProjectSerializer.Snapshot(project);

        // The earlier release took the name and version of the setup program for the app's.
        var old = project.Files[0].Analysis!;
        (old.Reader, old.Entry, old.ProductName, old.ProductVersion) = (0, null, "Fabrikam Setup Module", "18.05");
        project.App.Version = "18.05";
        project.Uninstall.Main[0] = StepCatalog.Create("uninstall-app", new Dictionary<string, string> { ["Name"] = "Fabrikam Setup Module", ["ApplicationType"] = "EXE", ["ArgumentList"] = fresh.Uninstall.Main[0].Get("ArgumentList") });
        project.Detection.Rules[0] = new DetectionRule { Kind = DetectionKind.UninstallEntry, DisplayName = "Fabrikam Setup Module*", PublisherFilter = fresh.Detection.Rules[0].PublisherFilter, MinimumVersion = "18.05", Operator = ComparisonOperator.GreaterThanOrEqual };
        app.Vm.RefreshSession(force: true);
        app.Vm.GoToSection("overview");

        // One button for everything that follows the file, rather than one for each part.
        var overview = Assert.IsType<OverviewPageViewModel>(app.Vm.CurrentPage);
        var item = Assert.Single(overview.AttentionIssues, i => i.Issue.Fix is not null);
        Assert.Equal("Read again", item.ActionLabel);
        overview.GoToIssueCommand.Execute(item);
        for (var i = 0; i < 200 && project.Files[0].Analysis == old; i++)
        {
            await Task.Delay(25);
        }

        app.Vm.RefreshSession(force: true);
        Assert.Equal(fresh.App.Version, project.App.Version);
        foreach (var field in new[] { "Name", "NameMatch", "ApplicationType", "ArgumentList", Wait })
        {
            Assert.Equal(fresh.Uninstall.Main[0].Get(field), project.Uninstall.Main[0].Get(field));
        }

        Assert.True(DetectionSuggestions.SameRule(fresh.Detection.Rules[0], project.Detection.Rules[0]));
        Assert.DoesNotContain(app.Vm.Session!.Issues, i => i.Fix is not null);
        Assert.Contains("updated the uninstall step and detection", app.Vm.Toast, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadingItAgainKeepsWhatSomeoneChanged()
    {
        using var app = new AppHarness();
        var project = await app.CreateAsync(TestPaths.NsisExe);
        var old = project.Files[0].Analysis!;
        old.Reader = 0;
        project.App.Version = "5.2 kiosk";
        project.Uninstall.Main[0].Set("Name", "Fabrikam Notes for kiosks");
        project.Detection.Rules[0].DisplayName = "Fabrikam Notes for kiosks*";
        app.Vm.GoToSection("installer");
        await Assert.IsType<InstallerHubViewModel>(app.Vm.CurrentPage).Installer.ReadInstallerAgainCommand.ExecuteAsync(null);

        Assert.NotSame(old, project.Files[0].Analysis);
        Assert.Equal(("5.2 kiosk", "Fabrikam Notes for kiosks", "Fabrikam Notes for kiosks*"), (project.App.Version, project.Uninstall.Main[0].Get("Name"), project.Detection.Rules[0].DisplayName));
        Assert.Equal("Read FabrikamNotes-5.2.0-setup.exe again.", app.Vm.Toast);
    }

    [Fact]
    public void SwitchesThatWaitForSomeoneAreReplacedOnlyWhenTheyreTheOldDefault()
    {
        var analysis = Exe("AnyDesk", "9.8.6", framework: InstallerFramework.Generic);
        KnownInstallers.Apply(analysis);
        var project = Create(analysis);
        ValidationIssue? Issue() => ProjectValidator.Validate(project, checkFilesOnDisk: false).SingleOrDefault(i => i.Fix is not null);
        Assert.Null(Issue());

        var step = project.Uninstall.Main[0];
        step.Set("ArgumentList", "--remove");
        var issue = Issue()!;
        Assert.Contains("waits for someone to close a window", issue.Message, StringComparison.Ordinal);
        issue.Fix!.Apply(project, issue.Step);
        Assert.Equal("--silent --remove", step.Get("ArgumentList"));
        step.Set("ArgumentList", "--remove --custom");
        Assert.Null(Issue());
    }

    [Fact]
    public void AnInstallerForOnePersonIsNotLeftToRunAsSystem()
    {
        var project = Create(Exe("Contoso Toys", "1.2", entry: new DeclaredEntry { DisplayName = "Contoso Toys", Scope = DeclaredEntry.User }));
        ValidationIssue? Issue() => ProjectValidator.Validate(project, checkFilesOnDisk: false).SingleOrDefault(i => i.Fix is not null);
        project.Intune.InstallExperience = "system";
        project.App.RequireAdmin = true;
        var issue = Issue()!;
        Assert.StartsWith("setup.exe only installs for the person who runs it.", issue.Message, StringComparison.Ordinal);
        issue.Fix!.Apply(project, issue.Step);
        Assert.Equal(("user", false), (project.Intune.InstallExperience, project.App.RequireAdmin));
        Assert.Null(Issue());

        // Some take a switch that installs for everyone.
        project.Intune.InstallExperience = "system";
        project.Install.Main[0].Set("ArgumentList", "/quiet /ALLUSERS");
        Assert.Null(Issue());
    }

    [Theory]
    [InlineData("/S /currentuser", InstallerFramework.Nsis, "/S /allusers")]
    [InlineData("/S", InstallerFramework.ElectronNsis, "/S /allusers")]
    [InlineData("/S", InstallerFramework.Nsis, null)]
    [InlineData("/S /allusers", InstallerFramework.ElectronNsis, null)]
    [InlineData("/S /D=C:\\Apps", InstallerFramework.ElectronNsis, null)]
    public void SwitchesForOnePersonAreChangedInASystemPackage(string arguments, InstallerFramework framework, string? expected)
    {
        var analysis = Exe("Contoso Chat", "1.2", framework: framework);
        if (framework == InstallerFramework.ElectronNsis)
        {
            analysis.SwitchCandidates[0].Install = "/S /allusers";
        }

        var project = Create(analysis);
        project.Install.Main[0].Set("ArgumentList", arguments);
        var issue = ProjectValidator.Validate(project, checkFilesOnDisk: false).SingleOrDefault(i => i.Fix is not null);
        Assert.Equal(expected is not null, issue is not null);
        issue?.Fix!.Apply(project, issue.Step);
        Assert.Equal(expected ?? arguments, project.Install.Main[0].Get("ArgumentList"));

        project.Install.Main[0].Set("ArgumentList", arguments);
        project.Intune.InstallExperience = "user";
        Assert.DoesNotContain(ProjectValidator.Validate(project, checkFilesOnDisk: false), i => i.Fix is not null);
    }

    [Fact]
    public void AnOldXamppIsRepairedBeforeItsUninstallerRuns()
    {
        var analysis = Exe("XAMPP", "8.2.12", framework: InstallerFramework.InstallBuilder);
        analysis.CompanyName = "Apache Friends";
        KnownInstallers.Apply(analysis);
        var project = Create(analysis);
        const string repair = "@@BITROCK_INSTALLDIR@@";
        Assert.Equal(2, ScriptGenerator.Generate(project).Split(repair).Length - 1);

        project.Upgrade.Older = OlderVersionAction.Remove;
        var script = ScriptGenerator.Generate(project);
        Assert.Equal(3, script.Split(repair).Length - 1);
        Assert.True(script.IndexOf(repair, StringComparison.Ordinal) < script.IndexOf("Remove-PackwrightUpgradeApp -Application", StringComparison.Ordinal));
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));

        // A remediation has no steps of its own to run them.
        var remediation = ProjectFactory.CreateForRemoval();
        ProjectFactory.PopulateRemovalFromInstaller(remediation, @"C:\Installers\setup.exe", analysis);
        Assert.Empty(remediation.Install.Post.Concat(remediation.Uninstall.Pre));

        // As a package, it gets them.
        remediation.RemediationOnly = false;
        ProjectFactory.AddRepairs(remediation, remediation.Files[0]);
        Assert.Equal((1, 1), (remediation.Install.Post.Count, remediation.Uninstall.Pre.Count));
    }

    [Fact]
    public void AnOlderDetectionScriptIsWrittenAgainWhenTheInstallerIsRead()
    {
        var project = Create(Exe("AnyDesk", "9.8.6"));
        project.Detection.Rules[0] = DetectionSuggestions.Create(project, DetectionKind.Script).Rule;
        var rule = project.Detection.Rules[0];
        var current = rule.Script;
        var untouched = DetectionSuggestions.FilledIn(project);
        Assert.Null(DetectionSuggestions.Refill(project, untouched));

        // These are the lines that skip the text before a version. An earlier release didn't write them.
        rule.Script = string.Join("\n", current.ReplaceLineEndings("\n").Split('\n').Where(l => !l.Contains(@"^[^0-9]+(?=[0-9]+\.[0-9])", StringComparison.Ordinal)));
        Assert.NotEqual(current, rule.Script);
        Assert.True(DetectionSuggestions.IsFilledIn(project, rule));
        Assert.NotNull(DetectionSuggestions.Refill(project, DetectionSuggestions.FilledIn(project)));
        Assert.Equal(current, rule.Script);
    }

    /// <summary>What Read again does with the uninstall step, without a file to read.</summary>
    private static Step ReadAgain(PackageProject project, InstallerAnalysis fresh)
    {
        var file = project.Files[0];
        var old = file.Analysis!;
        var step = UninstallDefaults.FindUntouched(project, old)!;
        file.Analysis = fresh;
        UninstallDefaults.Follow(project, step, file, old, old.KeepSwitches);
        return project.Uninstall.Main[0];
    }

    private static InstallerAnalysis Xampp()
    {
        var analysis = Exe("XAMPP", "8.2.12", framework: InstallerFramework.InstallBuilder);
        analysis.CompanyName = "Apache Friends";
        KnownInstallers.Apply(analysis);
        return analysis;
    }

    private static (int AfterInstall, int BeforeUninstall) Repairs(PackageProject project) => (project.Install.Post.Count, project.Uninstall.Pre.Count);

    [Fact]
    public void ReadingItAgainOnlyReplacesTheSwitchesPackwrightChose()
    {
        PackageProject Project() => Create(Exe("Contoso Agent", "2.4.1", uninstall: "/x", reader: 1));
        var fresh = Exe("Contoso Agent", "2.4.1");
        Assert.Equal("/uninstall /quiet", ReadAgain(Project(), fresh).Get("ArgumentList"));

        var typed = Project();
        typed.Uninstall.Main[0].Set("ArgumentList", "/x /keepdata");
        Assert.Equal("/x /keepdata", ReadAgain(typed, fresh).Get("ArgumentList"));

        // Another suggestion is a choice too, with the uninstall switches that go with it.
        var chosen = Project();
        var other = new SwitchCandidate { Install = "/VERYSILENT", Uninstall = "/VERYSILENT", Source = SwitchSource.Common };
        chosen.Files[0].Analysis!.SwitchCandidates.Add(other);
        InstallerSwitches.Use(chosen, chosen.Files[0], other);
        Assert.Equal("/VERYSILENT", ReadAgain(chosen, fresh).Get("ArgumentList"));

        // So is one that happens to have the first suggestion's uninstall switches.
        other.Uninstall = "/x";
        InstallerSwitches.Use(chosen, chosen.Files[0], other);
        chosen.Files[0].Analysis = Exe("Contoso Agent", "2.4.1", uninstall: "/x", reader: 1);
        Assert.Equal("/x", ReadAgain(chosen, fresh).Get("ArgumentList"));
    }

    [Fact]
    public async Task ASuggestionSomeoneChoseSurvivesReadAgainInTheApp()
    {
        using var app = new AppHarness();
        var installer = Path.Combine(app.Work, "ContosoSetup.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), installer);
        var project = await app.CreateAsync(installer);
        var page = Assert.IsType<InstallerHubViewModel>(app.Vm.CurrentPage).Installer;
        page.UseCandidateCommand.Execute(page.Candidates.First(c => c.Candidate.Install.Contains("VERYSILENT", StringComparison.Ordinal)));
        var (install, uninstall) = (project.Install.Main[0].Get("ArgumentList"), project.Uninstall.Main[0].Get("ArgumentList"));
        Assert.Contains("VERYSILENT", uninstall, StringComparison.Ordinal);

        project.Files[0].Analysis!.Reader = 1;
        page.StopChecks();
        await page.ReadInstallerAgainCommand.ExecuteAsync(null);
        Assert.Equal(InstallerAnalysis.CurrentReader, project.Files[0].Analysis!.Reader);
        Assert.Equal((install, uninstall), (project.Install.Main[0].Get("ArgumentList"), project.Uninstall.Main[0].Get("ArgumentList")));
    }

    [Fact]
    public async Task SwitchesAnUpdateKeptStayWhenTheInstallerIsReadAgain()
    {
        var update = Update(Create(Exe("Contoso Agent 2.4.1", "2.4.1")), Exe("Contoso Agent 2.5.0", "2.5.0", "setup-2.exe", uninstall: "/x /s"));
        Assert.Equal("/uninstall /quiet", update.Updated.Uninstall.Main[0].Get("ArgumentList"));

        using var app = new AppHarness();
        var project = await app.CreateAsync(TestPaths.NsisExe);
        var old = project.Files[0].Analysis!;
        (old.Reader, old.KeepSwitches) = (1, true);
        old.SwitchCandidates[0].Uninstall = "/S /old";
        project.Uninstall.Main[0].Set("ArgumentList", "/S /old");
        app.Vm.GoToSection("installer");
        await Assert.IsType<InstallerHubViewModel>(app.Vm.CurrentPage).Installer.ReadInstallerAgainCommand.ExecuteAsync(null);
        Assert.NotSame(old, project.Files[0].Analysis);
        Assert.Equal("/S /old", project.Uninstall.Main[0].Get("ArgumentList"));
    }

    [Fact]
    public void AnUninstallThatBecomesAnotherStepKeepsItsSwitchesAndExitCodes()
    {
        const string arguments = @"/uninstall /quiet /log ""C:\Windows\Logs\script.log""";
        var project = Earlier(Exe("Contoso Script 3.13.17 (64-bit)", "3.13.17150.0"));
        foreach (var (field, value) in new[] { ("ArgumentList", arguments), ("SuccessExitCodes", "0, 1605"), ("IgnoreExitCodes", "1618") })
        {
            project.Uninstall.Main[0].Set(field, value);
        }

        var fresh = Exe("Contoso Script 3.13.18 (64-bit)", "3.13.18150.0", "script-2.exe", entry: new DeclaredEntry { DisplayName = "Contoso Script 3.13.18 (64-bit)", RegistersForAccount = true });
        var more = ProjectSerializer.Snapshot(project);
        more.Uninstall.Main[0].Set("AdditionalArgumentList", "/norestart");
        Assert.Equal(arguments + " /norestart", Update(more, fresh).Updated.Uninstall.Main[0].Get("ArgumentList"));
        var updated = Update(project, fresh).Updated.Uninstall.Main[0];
        foreach (var step in new[] { updated, ReadAgain(project, fresh) })
        {
            Assert.Equal(("exe", "setup.exe", arguments, "0, 1605", "1618"), (step.Type, step == updated ? "setup.exe" : step.Get("FilePath"), step.Get("ArgumentList"), step.Get("SuccessExitCodes"), step.Get("IgnoreExitCodes")));
        }
    }

    [Fact]
    public void AStepIsOnlyUntouchedWhenEverythingThatFindsTheAppIs()
    {
        void Changed(PackageProject project, string field, string value)
        {
            Assert.NotNull(UninstallDefaults.FindUntouched(project, project.Files[0].Analysis!));
            project.Uninstall.Main[0].Set(field, value);
            Assert.Null(UninstallDefaults.FindUntouched(project, project.Files[0].Analysis!));
        }

        Changed(Create(Exe("Contoso Agent 2.4.1", "2.4.1")), "FilterScript", "$_.DisplayVersion -like '2.4*'");
        Changed(Create(Exe("Contoso Agent 2.4.1", "2.4.1")), "NameMatch", "Exact");
        Changed(Create(Exe("Contoso Agent 2.4.1", "2.4.1")), "ApplicationType", "All");
        Changed(Create(Exe("Contoso Reader", "1.0", type: "MSI", entry: new DeclaredEntry { Key = "{AC76BA86-1033-FF00-7760-BC15014EA700}", DisplayName = "Contoso Reader", WindowsInstaller = true })),
            "ProductCode", "{11111111-2222-3333-4444-555555555555}");
    }

    [Fact]
    public void AStepThatWaitsForWhatItStartsGetsNoSecondWait()
    {
        var project = Create(Exe("Contoso Agent 2.4.1", "2.4.1"));
        project.Uninstall.Main[0].Set(Wait, null);
        project.Uninstall.Main[0].Set("WaitForChildProcesses", "true");
        Assert.False(Update(project, Exe("Contoso Agent 2.5.0", "2.5.0", "setup-2.exe")).Updated.Uninstall.Main[0].Has(Wait));
    }

    [Fact]
    public void AnUpdateSaysThatTheUninstallChangesAndWhenItNamesTheOldVersion()
    {
        Assert.Equal(1, Update(Create(Exe("Contoso Script 3.13.17 (64-bit)", "3.13.17150.0")), Exe("Contoso Script 3.14.2 (64-bit)", "3.14.2150.0")).StepsChanged);

        var project = Create(Exe("Contoso Agent 2.4.1", "2.4.1.7"));
        project.Uninstall.Main[0].Set("Name", "Contoso Agent 2.4.1 for kiosks");
        bool Warns(string name, string version) => Update(project, Exe(name, version, "setup-2.exe")).Warnings.Any(w => w.Contains("names the old version", StringComparison.Ordinal));
        Assert.True(Warns("Contoso Agent 2.5.0", "2.5.0.1"));
        Assert.False(Warns("Contoso Agent 2.4.1", "2.4.1.9"));
    }

    [Fact]
    public void WarningsOnlyShowForWhatRunsAndCanBeRead()
    {
        // Without the file there's nothing to read again, so the step's own warning stays.
        var missing = Create(Exe("Contoso Agent", "2.4.1", reader: 1));
        missing.Uninstall.Main[0].Set(Wait, null);
        Assert.Equal("Turn on", Assert.Single(ProjectValidator.Validate(missing), i => i.Fix is not null).Fix!.Label);

        var analysis = Exe("AnyDesk", "9.8.6", framework: InstallerFramework.Generic);
        KnownInstallers.Apply(analysis);
        var off = Create(analysis);
        off.Uninstall.Main[0].Set("ArgumentList", "--remove");
        off.Uninstall.Main[0].Enabled = false;
        Assert.DoesNotContain(ProjectValidator.Validate(off, checkFilesOnDisk: false), i => i.Fix is not null);

        var forOne = Create(Exe("Contoso Toys", "1.2", entry: new DeclaredEntry { DisplayName = "Contoso Toys", Scope = DeclaredEntry.User }));
        forOne.Install.Main[0].Enabled = false;
        Assert.DoesNotContain(ProjectValidator.Validate(forOne, checkFilesOnDisk: false), i => i.Fix is not null);
    }

    [Fact]
    public async Task TheButtonGoesByTheSwitchesAsTheyAreNow()
    {
        using var app = new AppHarness();
        var project = await app.CreateAsync(TestPaths.NsisExe);
        var install = project.Install.Main[0];
        install.Set("ArgumentList", "/S /currentuser");
        app.Vm.RefreshSession(force: true);
        var flow = app.OpenFlow(DeploymentType.Install);
        flow.Select(install);
        var field = flow.SelectedStep!.Fields.Single(f => f.Definition.Name == "ArgumentList");
        Assert.True(flow.SelectedStep.HasFix);

        // Typed after the last check, and not lost.
        field.Value = @"/S /currentuser /D=C:\Apps\Notes";
        flow.FixProblemCommand.Execute(null);
        Assert.Equal(@"/S /allusers /D=C:\Apps\Notes", install.Get("ArgumentList"));

        // Solved by hand, so there's nothing left to change.
        install.Set("ArgumentList", "/S /currentuser");
        app.Vm.RefreshSession(force: true);
        field.Value = @"/S /allusers /LOG=C:\x.log";
        flow.FixProblemCommand.Execute(null);
        Assert.Equal(@"/S /allusers /LOG=C:\x.log", install.Get("ArgumentList"));
    }

    [Fact]
    public async Task ADetectionScriptStillFollowsTheVersionAfterReadAgain()
    {
        using var app = new AppHarness();
        await app.CreateAsync(TestPaths.NsisExe);
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var old = project.Files[0].Analysis!;
        old.Winget = new WingetFinding { CheckedUtc = DateTime.UtcNow };
        (old.Reader, old.Entry, old.ProductName, old.ProductVersion) = (0, null, "Fabrikam Setup Module", "18.05");
        project.App.Version = "18.05";
        project.Detection.Rules[0] = DetectionSuggestions.Create(project, DetectionKind.Script).Rule;
        project = ProjectSerializer.Deserialize(ProjectSerializer.Serialize(project));
        app.Vm.OpenSession(project, null);
        app.Vm.GoToSection("installer");
        var page = Assert.IsType<InstallerHubViewModel>(app.Vm.CurrentPage).Installer;
        page.StopChecks();
        await page.ReadInstallerAgainCommand.ExecuteAsync(null);
        Assert.Contains("$requiredVersion = '5.2.0'", project.Detection.Rules[0].Script, StringComparison.Ordinal);

        project.App.Version = "19.1.0";
        Assert.Contains("$requiredVersion = '19.1.0'", project.Detection.Rules[0].Script, StringComparison.Ordinal);
    }

    [Fact]
    public void AnElectronInstallerForEveryoneIsLeftAlone()
    {
        PackageProject Electron(string framework, string scope, string known = "")
        {
            var analysis = Exe("Contoso Chat", "1.2", framework: InstallerFramework.ElectronNsis, uninstall: "/S", entry: scope.Length == 0 ? null : new DeclaredEntry { DisplayName = "Contoso Chat", Scope = scope });
            analysis.SwitchCandidates = [new SwitchCandidate { Install = framework, Uninstall = "/S", Source = SwitchSource.Framework }];
            analysis.KnownApp = known;
            var project = Create(analysis);
            project.Intune.InstallExperience = "system";
            project.Install.Main[0].Set("ArgumentList", "/S");
            return project;
        }

        bool Warns(PackageProject project) => ProjectValidator.Validate(project, checkFilesOnDisk: false).Any(i => i.Fix is not null);
        Assert.True(Warns(Electron("/S /allusers", "")));
        Assert.False(Warns(Electron("/S", "")));
        Assert.False(Warns(Electron("/S /allusers", DeclaredEntry.Machine)));
        Assert.False(Warns(Electron("/S /allusers", "", known: "NordPass")));

        // The list of known apps and the winget catalogue can take the place of the suggestion that says it takes both.
        Assert.True(Warns(Electron("/S /allusers", "", known: "Bitwarden")));
        var confirmed = Electron("/S /allusers", "");
        confirmed.Files[0].Analysis!.SwitchCandidates[0].Source = SwitchSource.Winget;
        Assert.True(Warns(confirmed));
    }

    [Fact]
    public void RepairsGoWithThePackageAndNeverIntoARemediation()
    {
        var remediation = ProjectFactory.CreateForRemoval();
        ProjectFactory.PopulateRemovalFromInstaller(remediation, @"C:\Installers\setup.exe", Xampp());
        ProjectFactory.AddRepairs(remediation, remediation.Files[0]);
        Assert.Equal((0, 0), Repairs(remediation));

        // Another installer read into the same project doesn't need them.
        var package = Create(Xampp());
        Assert.Equal((1, 1), Repairs(package));
        package.RemediationOnly = true;
        ProjectFactory.PopulateRemovalFromInstaller(package, @"C:\Installers\setup.exe", Exe("Contoso Agent", "2.4.1"));
        Assert.Equal((0, 0), Repairs(package));

        // Uninstalling only an app that XAMPP replaces doesn't run XAMPP's uninstaller.
        var replaces = Create(Xampp());
        replaces.Upgrade.LegacyApps.Add(new LegacyApp { Name = "Contoso Server", Publisher = "Contoso" });
        var script = ScriptGenerator.Generate(replaces);
        Assert.Contains("Remove-PackwrightUpgradeApp -Application", script, StringComparison.Ordinal);
        Assert.Equal(2, script.Split("@@BITROCK_INSTALLDIR@@").Length - 1);
    }

    [Fact]
    public void ARemediationMadeStraightFromTheInstallerHasNoRepairs()
    {
        // The fixture's version details, with names of the same length.
        using var folder = TestPaths.Temp();
        var path = Path.Combine(folder, "xampp.exe");
        static byte[] Utf16(string text) => System.Text.Encoding.Unicode.GetBytes(text);
        var bytes = File.ReadAllBytes(TestPaths.NsisExe);
        foreach (var (from, to) in new[] { ("Fabrikam Notes", "XAMPP         "), ("Fabrikam, Inc.", "Apache Friends") })
        {
            for (int at; (at = bytes.AsSpan().IndexOf(Utf16(from))) >= 0;)
            {
                Utf16(to).CopyTo(bytes, at);
            }
        }

        File.WriteAllBytes(path, bytes);
        Assert.Equal((1, 1), Repairs(ProjectFactory.CreateFromInstaller(path)));
        Assert.Equal((0, 0), Repairs(ProjectFactory.CreateForRemovalFromInstaller(path)));
    }

    [Fact]
    public void EveryWayToMakeAPackageAddsTheRepairs()
    {
        static InstallerAnalysis Checked()
        {
            var analysis = Xampp();
            analysis.Winget = new WingetFinding { CheckedUtc = DateTime.UtcNow };
            return analysis;
        }

        using var app = new AppHarness();
        var remediation = ProjectFactory.CreateForRemoval();
        ProjectFactory.PopulateRemovalFromInstaller(remediation, @"C:\Installers\setup.exe", Checked());
        app.Vm.OpenSession(remediation, null);
        app.Vm.ConvertToPackageCommand.Execute(null);
        Assert.False(remediation.RemediationOnly);
        Assert.Equal((1, 1), Repairs(remediation));

        var empty = ProjectFactory.CreateEmpty();
        empty.Files.Add(new PackageFile { SourcePath = @"C:\Installers\setup.exe", Folder = PackageFolder.Files, Analysis = Checked() });
        app.Vm.OpenSession(empty, null);
        app.Vm.GoToSection("files");
        var files = Assert.IsType<InstallerHubViewModel>(app.Vm.CurrentPage).Files;
        files.UseAsMainInstallerCommand.Execute(files.Files[0]);
        Assert.Equal((1, 1), Repairs(empty));
    }
}