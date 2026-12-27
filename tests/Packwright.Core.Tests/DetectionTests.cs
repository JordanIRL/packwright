using System.Diagnostics;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Text;
using System.Text.Json.Nodes;
using Packwright.Core.Analysis;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

public class DetectionTests
{
    private static string Bundle => Path.Combine(TestPaths.Fixtures, "Installers", "ContosoWorkspace-4.2.0-setup.exe");

    private static string Winget(string name) => File.ReadAllText(Path.Combine(TestPaths.Fixtures, "Winget", name));

    [Fact]
    public void AnMsiIsFoundByItsProductCode()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);

        Assert.Equal(DetectionKind.Msi, DetectionSuggestions.Recommended(project));
        var fill = DetectionSuggestions.Create(project, DetectionKind.Msi);
        Assert.True(fill.IsFilled);
        Assert.Equal("{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}", fill.Rule.ProductCode);
        Assert.Equal("2.4.1", fill.Rule.ProductVersion);
        Assert.True(fill.Rule.CheckProductVersion);
        Assert.Equal(ComparisonOperator.GreaterThanOrEqual, fill.Rule.Operator);
        Assert.True(project.Detection.Rules[0].CheckProductVersion);
        var definition = Generation.IntuneArtifacts.AppDefinitionJson(project, "Agent.intunewin", null);
        Assert.Contains("\"productVersionOperator\": \"greaterThanOrEqual\"", definition);
        Assert.Contains("\"productVersion\": \"2.4.1\"", definition);
        Assert.Contains("ContosoAgent-2.4.1-x64.msi", fill.Source);
        Assert.True(DetectionSuggestions.SameTarget(fill.Rule, project.Detection.Rules[0]));
    }

    [Fact]
    public void MissingOrInvalidMsiVersionFallsBackToProductCode()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        foreach (var version in new[] { "", "latest", "1.2.3-beta" })
        {
            project.Files[0].Analysis!.ProductVersion = version;
            var rule = DetectionSuggestions.Create(project, DetectionKind.Msi).Rule;
            Assert.False(rule.CheckProductVersion);
            Assert.True(DetectionSuggestions.IsProductCode(rule.ProductCode));
        }
    }

    [Fact]
    public void EveryMethodIsFilledInForAnMsi()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);

        var entry = DetectionSuggestions.Create(project, DetectionKind.UninstallEntry).Rule;
        Assert.Equal("Contoso Agent*", entry.DisplayName);
        Assert.Equal("2.4.1", entry.MinimumVersion);

        var registry = DetectionSuggestions.Create(project, DetectionKind.Registry).Rule;
        Assert.Equal(DetectionSuggestions.UninstallKey + "{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}", registry.Path);
        Assert.Equal("DisplayVersion", registry.Item);
        Assert.Equal(RegistryDetectionType.Version, registry.RegistryType);
        Assert.Equal("2.4.1", registry.Value);

        var file = DetectionSuggestions.Create(project, DetectionKind.File);
        Assert.Equal(@"%ProgramFiles%\Contoso\Agent", file.Rule.Path);
        Assert.Equal("Agent.exe", file.Rule.Item);
        Assert.Equal(FileDetectionType.Version, file.Rule.FileType);
        Assert.Equal("2.4.1", file.Rule.Value);
        Assert.NotEmpty(file.Caution);

        var script = DetectionSuggestions.Create(project, DetectionKind.Script).Rule;
        Assert.Contains("'Contoso Agent*'", script.Script);
        Assert.Contains("$requiredVersion = '2.4.1'", script.Script);
        Assert.Contains("$installed -ge $required", script.Script);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script.Script));

        foreach (var rule in new[] { entry, registry, file.Rule, script })
        {
            project.Detection.Rules.Clear();
            project.Detection.Rules.Add(rule);
            Assert.DoesNotContain(ProjectValidator.Validate(project), i => i.Area == IssueArea.Detection && i.Severity == IssueSeverity.Error);
        }
    }

    [Fact]
    public void AnExeWithoutAnMsiSaysWhyThereIsNoProductCode()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        project.Files[0].Analysis!.Options = new OptionFinding { CheckedUtc = DateTime.UtcNow };

        Assert.Equal(DetectionKind.UninstallEntry, DetectionSuggestions.Recommended(project));
        var fill = DetectionSuggestions.Create(project, DetectionKind.Msi);
        Assert.False(fill.IsFilled);
        Assert.Equal(string.Empty, fill.Rule.ProductCode);
        Assert.Contains("isn't an MSI", fill.Problem);
        Assert.Contains("Installed apps entry", fill.Problem);
    }

    [Fact]
    public void AnExeNotLookedInsideYetCanBe()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        Assert.True(DetectionSuggestions.CanLookInside(project));
        Assert.Contains("looking inside", DetectionSuggestions.Create(project, DetectionKind.Msi).Problem);
    }

    [Fact]
    public void TheProductCodeOfAnMsiPackedInsideTheInstallerIsUsed()
    {
        var project = ProjectFactory.CreateFromInstaller(Bundle);
        var analysis = project.Files[0].Analysis!;
        InstallerContents.Apply(analysis, InstallerContents.FindOptions(Bundle, analysis));

        var packed = Assert.Single(analysis.Options!.Msis);
        Assert.Equal("ContosoPlugins.msi", packed.File);
        Assert.Equal("Contoso Workspace Plug-ins", packed.ProductName);

        // A packed MSI may be one part of the app, so it never becomes the recommendation on its own.
        Assert.Equal(DetectionKind.UninstallEntry, DetectionSuggestions.Recommended(project));
        var fill = DetectionSuggestions.Create(project, DetectionKind.Msi);
        Assert.True(fill.IsFilled);
        Assert.Equal("{3B6E2F41-8C2D-4A7B-9E15-6D0C4F2A8B91}", fill.Rule.ProductCode);
        Assert.True(fill.Rule.CheckProductVersion);
        Assert.Equal(packed.ProductVersion, fill.Rule.ProductVersion);
        Assert.Equal(ComparisonOperator.GreaterThanOrEqual, fill.Rule.Operator);
        Assert.Contains("packed inside ContosoWorkspace-4.2.0-setup.exe", fill.Source);
        Assert.Contains("one part of the app", fill.Caution);
        Assert.Contains("packed inside", Assert.Single(DetectionSuggestions.MsiCandidates(project)).Source);
    }

    [Fact]
    public void WingetReadsProductCodesAndInstalledAppsEntries()
    {
        var notepad = WingetManifest.Parse(Winget("Notepad++.Notepad++.installer.yaml"));
        var wix = notepad.Installers.First(i => i.InstallerType == "wix");
        Assert.Equal("{A23B657D-838B-4C9B-8F9D-386E50C1A76B}", wix.ProductCode);
        Assert.Equal(string.Empty, wix.Entry?.ProductCode);
        Assert.Contains(notepad.Installers, i => i.ProductCode == "Notepad++");

        var citrix = WingetManifest.Parse(Winget("Citrix.Workspace.installer.yaml"));
        Assert.All(citrix.Installers, i => Assert.Equal("CitrixOnlinePluginPackWeb", i.ProductCode));
    }

    [Fact]
    public void AnExeWingetListsAsAnMsiIsFoundByItsProductCode()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var wasDefault = DetectionSuggestions.HasDefaultRule(project);
        Assert.True(wasDefault);
        WingetCatalog.Apply(project.Files[0].Analysis!, new WingetFinding
        {
            Found = true,
            Id = "Fabrikam.Notes",
            Version = "5.2.0",
            InstallerType = "burn",
            EntryInstallerType = "msi",
            ProductCode = "{0F1E2D3C-4B5A-6978-8796-A5B4C3D2E1F0}",
            DisplayName = "Fabrikam Notes 5.2.0",
        });

        Assert.Equal(DetectionKind.Msi, DetectionSuggestions.Recommended(project));
        var improved = DetectionSuggestions.Improve(project, wasDefault);
        Assert.NotNull(improved);
        var rule = Assert.Single(project.Detection.Rules);
        Assert.Equal(DetectionKind.Msi, rule.Kind);
        Assert.Equal("{0F1E2D3C-4B5A-6978-8796-A5B4C3D2E1F0}", rule.ProductCode);
        Assert.Contains("winget", improved.Source);
        Assert.Equal("Fabrikam Notes*", DetectionSuggestions.Create(project, DetectionKind.UninstallEntry).Rule.DisplayName);
    }

    [Fact]
    public void ARuleSomeoneChangedIsNotReplaced()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        project.Detection.Rules[0].DisplayName = "Fabrikam Notes (Enterprise)*";
        var wasDefault = DetectionSuggestions.HasDefaultRule(project);
        Assert.False(wasDefault);
        WingetCatalog.Apply(project.Files[0].Analysis!, new WingetFinding { Found = true, Id = "Fabrikam.Notes", InstallerType = "msi", ProductCode = "{0F1E2D3C-4B5A-6978-8796-A5B4C3D2E1F0}" });

        Assert.Null(DetectionSuggestions.Improve(project, wasDefault));
        Assert.Equal("Fabrikam Notes (Enterprise)*", Assert.Single(project.Detection.Rules).DisplayName);
    }

    [Fact]
    public void ARegistryRuleUsesTheUninstallKeyWingetNames()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        WingetCatalog.Apply(project.Files[0].Analysis!, new WingetFinding { Found = true, Id = "Fabrikam.Notes", InstallerType = "nullsoft", Silent = "/S", ProductCode = "FabrikamNotes" });

        Assert.Equal(DetectionKind.UninstallEntry, DetectionSuggestions.Recommended(project));
        var rule = DetectionSuggestions.Create(project, DetectionKind.Registry).Rule;
        Assert.Equal(DetectionSuggestions.UninstallKey + "FabrikamNotes", rule.Path);
        Assert.Equal("5.2", rule.Value);
    }

    [Fact]
    public void WhatTheSandboxCheckSawFillsInTheFolderAndName()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        project.Files[0].Analysis!.InstalledApp = new InstalledAppRecord
        {
            Key = "Fabrikam Notes",
            DisplayName = "Fabrikam Notes 5.2.0",
            DisplayVersion = "5.2.0",
            Publisher = "Fabrikam, Inc.",
            InstallLocation = @"C:\Program Files (x86)\Fabrikam\Notes\",
        };

        var file = DetectionSuggestions.Create(project, DetectionKind.File).Rule;
        Assert.Equal(@"%ProgramFiles(x86)%\Fabrikam", file.Path);
        Assert.Equal("Notes", file.Item);
        Assert.False(file.Check32BitOn64System);

        var entry = DetectionSuggestions.Create(project, DetectionKind.UninstallEntry).Rule;
        Assert.Equal("Fabrikam Notes*", entry.DisplayName);
        Assert.Equal("Fabrikam, Inc.", entry.PublisherFilter);

        Assert.Equal(DetectionSuggestions.UninstallKey + "Fabrikam Notes", DetectionSuggestions.Create(project, DetectionKind.Registry).Rule.Path);
    }

    [Fact]
    public void AProjectSavedWithWhatASandboxCheckSawStillOpensAndUsesIt()
    {
        // Earlier versions of Packwright could check switches in Windows Sandbox and saved what the check saw.
        var json = JsonNode.Parse(ProjectSerializer.Serialize(ProjectFactory.CreateFromInstaller(TestPaths.NsisExe)))!;
        var analysis = json["files"]![0]!["analysis"]!.AsObject();
        analysis["switchCandidates"]!.AsArray().Insert(0, JsonNode.Parse(
            """
            { "label": "Tested in Windows Sandbox", "install": "/S", "uninstall": "/S", "confidence": "high", "source": "tested",
              "reason": "Installed and uninstalled without asking anything." }
            """));
        analysis["installedApp"] = JsonNode.Parse(
            """
            { "key": "HKEY_LOCAL_MACHINE\\SOFTWARE\\WOW6432Node\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\Fabrikam Notes",
              "displayName": "Fabrikam Notes 5.2.0", "displayVersion": "5.2.0", "publisher": "Fabrikam, Inc.",
              "installLocation": "C:\\Program Files (x86)\\Fabrikam\\Notes", "windowsInstaller": false, "productCode": "" }
            """);
        var file = Path.Combine(TestPaths.NewTempDirectory(), "Fabrikam Notes" + ProjectSerializer.Extension);
        File.WriteAllText(file, json.ToJsonString());

        var project = ProjectSerializer.Load(file);

        var tested = project.Files[0].Analysis!.SwitchCandidates[0];
        Assert.Equal(SwitchSource.Tested, tested.Source);
        Assert.Equal("/S", tested.Install);
        Assert.Equal("Fabrikam Notes*", DetectionSuggestions.Create(project, DetectionKind.UninstallEntry).Rule.DisplayName);
        Assert.Equal(@"%ProgramFiles(x86)%\Fabrikam", DetectionSuggestions.Create(project, DetectionKind.File).Rule.Path);
        var registry = DetectionSuggestions.Create(project, DetectionKind.Registry).Rule;
        Assert.Equal(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Fabrikam Notes", registry.Path);
        Assert.True(RegistryTarget.For(registry).Is32Bit);

        var saved = ProjectSerializer.Serialize(project);
        Assert.Contains("\"installedApp\"", saved);
        Assert.Contains("\"source\": \"tested\"", saved);
    }

    [Fact]
    public void FileRulesCantUseToolkitVariables()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Detection.Rules.Clear();
        project.Detection.Rules.Add(new DetectionRule { Kind = DetectionKind.File, Path = @"$envProgramFiles\Contoso", Item = "Agent" });

        var issue = Assert.Single(ProjectValidator.Validate(project), i => i.Area == IssueArea.Detection);
        Assert.Equal(IssueSeverity.Error, issue.Severity);
        Assert.Contains("%ProgramFiles%", issue.Message);
    }

    [Fact]
    public void ChangingTheAppDetailsUpdatesWhatWasFilledInFromThem()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var rule = project.Detection.Rules[0];

        project.App.Version = "5.3.0";
        ProjectLinks.Follow(project, nameof(AppInfo.Version), "5.2.0", "5.3.0");
        Assert.Equal("5.3.0", rule.MinimumVersion);

        project.App.Name = "Notes Pro";
        ProjectLinks.Follow(project, nameof(AppInfo.Name), "Notes", "Notes Pro");
        Assert.Equal("Fabrikam Notes Pro*", rule.DisplayName);

        project.App.Architecture = "arm64";
        ProjectLinks.Follow(project, nameof(AppInfo.Architecture), "x64", "arm64");
        Assert.Equal("arm64", project.Detection.Requirements.Architecture);

        // A value someone typed stays as it is.
        rule.MinimumVersion = "5.0";
        ProjectLinks.Follow(project, nameof(AppInfo.Version), "5.3.0", "5.4.0");
        Assert.Equal("5.0", rule.MinimumVersion);
    }

    [Fact]
    public void CompanyPortalDetailsFollowTheApplication()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        Assert.Equal("Contoso", Generation.IntuneArtifacts.Publisher(project));

        project.App.Vendor = "Contoso Ltd";
        project.App.Name = "Notes";
        project.App.Description = "A text editor";
        Assert.Equal("Notes", Generation.IntuneArtifacts.DisplayName(project));
        Assert.Equal("Contoso Ltd", Generation.IntuneArtifacts.Publisher(project));
        Assert.Equal("A text editor", Generation.IntuneArtifacts.Description(project));
        project.App.Description = "";
        Assert.Equal($"Contoso Ltd Notes {project.App.Version}", Generation.IntuneArtifacts.Description(project));
    }

    [Fact]
    public void AddingTheSameInstallerTwiceDoesntRepeatItsSteps()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var file = project.Files[0];
        ProjectFactory.AddDefaultSteps(project, file, file.Analysis!);

        Assert.Single(project.Install.Main);
        Assert.Single(project.Uninstall.Main);
        Assert.Empty(project.Repair.Main);
    }

    [Fact]
    public void AddingAnInstallerToAPackageWithStepsKeepsThem()
    {
        var project = ProjectFactory.CreateEmpty();
        project.Install.Main.Add(Catalog.StepCatalog.Create("exe", new Dictionary<string, string> { ["FilePath"] = "setup.exe", ["ArgumentList"] = "/S" }));

        ProjectFactory.AddInstaller(project, TestPaths.NsisExe, InstallerAnalyzer.Analyze(TestPaths.NsisExe), populateMetadata: true);

        Assert.Equal("setup.exe", Assert.Single(project.Install.Main).Get("FilePath"));
        Assert.Single(project.Uninstall.Main);
    }

    [Fact]
    public void EveryFilledInVersionCheckFindsThisVersionOrLater()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var msi = DetectionSuggestions.Create(project, DetectionKind.Msi).Rule;
        Assert.True(msi.CheckProductVersion);
        Assert.Equal(ComparisonOperator.GreaterThanOrEqual, msi.Operator);

        var entry = DetectionSuggestions.Create(project, DetectionKind.UninstallEntry).Rule;
        Assert.Equal(ComparisonOperator.GreaterThanOrEqual, entry.Operator);
        Assert.NotEmpty(entry.MinimumVersion);

        var registry = DetectionSuggestions.Create(project, DetectionKind.Registry).Rule;
        Assert.Equal(RegistryDetectionType.Version, registry.RegistryType);
        Assert.Equal(ComparisonOperator.GreaterThanOrEqual, registry.Operator);
    }

    [Fact]
    public void ProductCodesFromTheWingetCatalogueCheckItsVersionWithACaution()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        WingetCatalog.Apply(project.Files[0].Analysis!, new WingetFinding
        {
            CheckedUtc = DateTime.UtcNow,
            Found = true,
            Id = "Fabrikam.Notes",
            Version = "5.2.0",
            InstallerType = "msi",
            ProductCode = "{0E5B7F14-2D2B-4F55-9C2A-3B7D2E6A1C08}",
        });

        var fill = DetectionSuggestions.Create(project, DetectionKind.Msi);
        Assert.True(fill.Rule.CheckProductVersion);
        Assert.Equal("5.2", fill.Rule.ProductVersion);
        Assert.Equal(ComparisonOperator.GreaterThanOrEqual, fill.Rule.Operator);
        Assert.Contains("winget catalogue", fill.Caution);
    }

    [Fact]
    public void InstalledAppsScriptsTreatBracketsInNamesAndPublishersLiterally()
    {
        var rule = new DetectionRule
        {
            Kind = DetectionKind.UninstallEntry,
            DisplayName = "Contoso Agent [x64]*",
            PublisherFilter = "Contoso [EU]",
            MinimumVersion = "2.4",
            Operator = ComparisonOperator.GreaterThanOrEqual,
        };
        var project = new PackageProject();
        project.App.Vendor = "Contoso";
        project.App.Name = "Agent [x64]";
        project.App.Version = "2.4";
        var starter = DetectionSuggestions.Create(project, DetectionKind.Script).Rule!.Script;
        Assert.Contains("'Contoso Agent `[x64`]*'", starter);

        foreach (var script in new[] { DetectionScriptGenerator.UninstallEntryScript(rule), starter })
        {
            Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
            Assert.NotEmpty(RunWithInstalledApp(script, "Contoso Agent [x64] 2.4.1", "Contoso [EU]"));

            // As a wildcard character class, [x64] would match this name too.
            Assert.Empty(RunWithInstalledApp(script, "Contoso Agent x 2.4.1", "Contoso [EU]"));
        }
    }

    private static List<string> RunWithInstalledApp(string script, string displayName, string publisher)
    {
        using var ps = PowerShell.Create(InitialSessionState.CreateDefault2());
        ps.AddScript($$"""
            function Get-ItemProperty { [pscustomobject]@{ DisplayName = {{Ps.SingleQuote(displayName)}}; Publisher = {{Ps.SingleQuote(publisher)}}; DisplayVersion = '2.4.1' } }
            """).Invoke();
        ps.Commands.Clear();
        ps.AddScript(script);
        return ps.Invoke().Where(o => o is not null).Select(o => o.ToString()).ToList();
    }

    [Fact]
    public void UninstallEntryDetectionScriptComparesThreePartAndFourPartVersionsConsistently()
    {
        var rule = new DetectionRule
        {
            Kind = DetectionKind.UninstallEntry,
            DisplayName = "Contoso Agent*",
            MinimumVersion = "2.4.1.0",
            Operator = ComparisonOperator.GreaterThanOrEqual,
        };
        var script = DetectionScriptGenerator.UninstallEntryScript(rule);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));

        var fnStart = script.IndexOf("function ConvertTo-DetectionVersion", StringComparison.Ordinal);
        var fnEnd = script.IndexOf("\r\n}", fnStart, StringComparison.Ordinal) + 3;
        var helper = script[fnStart..fnEnd];

        var harness = $$"""
            $ErrorActionPreference = 'Stop'
            {{helper}}
            $a = ConvertTo-DetectionVersion '2.4.1'
            $b = ConvertTo-DetectionVersion '2.4.1.0'
            $c = ConvertTo-DetectionVersion '2'
            $d = ConvertTo-DetectionVersion '2.0.0.0'
            $e = ConvertTo-DetectionVersion '2.4.0'
            $f = ConvertTo-DetectionVersion 'ad 2.4.1'
            $g = ConvertTo-DetectionVersion 'v2.4.1 (x64)'
            $h = ConvertTo-DetectionVersion 'Contoso'
            Write-Output ("{0}|{1}|{2}|{3}|{4}|{5}|{6}" -f ($a -ge $b), ($a -eq $b), ($c -eq $d), ($e -lt $b), ($f -eq $a), ($g -eq $a), ($null -eq $h))
            """;
        var file = Path.Combine(TestPaths.NewTempDirectory(), "check.ps1");
        File.WriteAllText(file, harness, new UTF8Encoding(true));

        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            ArgumentList = { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", file },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEnd().Trim();
        var stderr = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(15_000), "PowerShell check timed out.");
        Assert.True(process.ExitCode == 0, $"PowerShell exited with {process.ExitCode}: {stderr}");
        Assert.Equal("True|True|True|True|True|True|True", stdout);
    }

    [Fact]
    public void SandboxDetectionTestScriptChecksCurrentUserForPerUserMsiInstalls()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var script = DetectionTestGenerator.Script(project);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(script));
        Assert.Contains("[Microsoft.Win32.RegistryHive]::CurrentUser", script);
    }

    [Fact]
    public void ProjectValidatorRejectsInvalidDetectionVersions()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var entry = Assert.Single(project.Detection.Rules);
        entry.MinimumVersion = "not-a-version";
        Assert.Contains(ProjectValidator.Validate(project, checkFilesOnDisk: false, checkGeneratedScript: false),
            i => i.Area == IssueArea.Detection && i.Severity == IssueSeverity.Error && i.Message.Contains("not-a-version"));

        entry.MinimumVersion = "5";
        Assert.DoesNotContain(ProjectValidator.Validate(project, checkFilesOnDisk: false, checkGeneratedScript: false),
            i => i.Area == IssueArea.Detection && i.Severity == IssueSeverity.Error);

        project.Detection.Rules.Clear();
        project.Detection.Rules.Add(new DetectionRule
        {
            Kind = DetectionKind.Msi,
            ProductCode = "{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}",
            CheckProductVersion = true,
            ProductVersion = "1",
        });
        Assert.Contains(ProjectValidator.Validate(project, checkFilesOnDisk: false, checkGeneratedScript: false),
            i => i.Area == IssueArea.Detection && i.Severity == IssueSeverity.Error && i.Message.Contains("MSI version '1'"));
    }
}
