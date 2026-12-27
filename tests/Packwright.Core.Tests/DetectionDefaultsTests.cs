using System.Diagnostics;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Packwright.Core.Analysis;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

/// <summary>The detection rules Packwright fills in before anyone changes them.</summary>
public class DetectionDefaultsTests
{
    private const string OldCode = "{0F1E2D3C-4B5A-6978-8796-A5B4C3D2E1F0}";
    private const string UserUninstall = @"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\";

    private static InstallerAnalysis ExeAnalysis(string version, InstallerFramework framework = InstallerFramework.Nsis) => new()
    {
        Kind = InstallerKind.Exe,
        Framework = framework,
        FileName = "NotesSetup.exe",
        FileSize = 100,
        Architecture = "x86",
        ProductName = "Fabrikam Notes",
        ProductVersion = version,
        Manufacturer = "Fabrikam, Inc.",
    };

    private static PackageProject Exe(string version = "5.2.0", InstallerFramework framework = InstallerFramework.Nsis, bool perUser = false)
    {
        var project = ProjectFactory.CreateEmpty();
        project.Intune.InstallExperience = perUser ? "user" : "system";
        ProjectFactory.AddInstaller(project, "NotesSetup.exe", ExeAnalysis(version, framework), populateMetadata: true);
        return project;
    }

    private static WingetFinding Msi(string version, bool matched) => new()
    {
        Found = true, Id = "Fabrikam.Notes", Version = version, VersionMatched = matched,
        InstallerType = "msi", ProductCode = OldCode, DisplayName = "Fabrikam Notes",
    };

    private static void AssertValid(PackageProject project, DetectionRule rule)
    {
        project.Detection.Rules = [rule];
        Assert.DoesNotContain(ProjectValidator.Validate(project), i => i.Area == IssueArea.Detection && i.Severity == IssueSeverity.Error);
    }

    // ------------------------------------------------------------------ files

    [Fact]
    public void AnEmptyProductCodeAsksForOne()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        var rule = new DetectionRule { Kind = DetectionKind.Msi };
        project.Detection.Rules = [rule];
        Assert.Contains(ProjectValidator.Validate(project), i => i.Area == IssueArea.Detection && i.Message == "Enter the app's MSI product code.");

        rule.ProductCode = "abc";
        Assert.Contains(ProjectValidator.Validate(project), i => i.Area == IssueArea.Detection && i.Message == "'abc' isn't a valid MSI product code.");
    }

    [Fact]
    public void AFileRuleComparesTheVersionOfTheAppsMainFile()
    {
        var project = Exe("5.2.0");
        var fill = DetectionSuggestions.Create(project, DetectionKind.File);

        Assert.Equal(@"%ProgramFiles%\Fabrikam\Notes", fill.Rule.Path);
        Assert.Equal("Notes.exe", fill.Rule.Item);
        Assert.Equal(FileDetectionType.Version, fill.Rule.FileType);
        Assert.Equal(ComparisonOperator.GreaterThanOrEqual, fill.Rule.Operator);
        Assert.Equal("5.2", fill.Rule.Value);
        Assert.Contains("guesses", fill.Caution);
        AssertValid(project, fill.Rule);
    }

    [Fact]
    public void AFileRuleWithoutAVersionSaysItFindsAnyVersion()
    {
        var project = Exe(string.Empty);
        var fill = DetectionSuggestions.Create(project, DetectionKind.File);

        Assert.Equal(FileDetectionType.Exists, fill.Rule.FileType);
        Assert.Contains("any version", fill.Caution);
        AssertValid(project, fill.Rule);
    }

    [Theory]
    [InlineData(InstallerFramework.InnoSetup, @"C:\Users\%username%\AppData\Local\Programs\Notes")]
    [InlineData(InstallerFramework.Squirrel, @"C:\Users\%username%\AppData\Local\Notes")]
    public void AFileRuleForOneUserNamesTheSignedInUsersFolder(InstallerFramework framework, string folder)
    {
        var project = Exe(framework: framework, perUser: true);
        var fill = DetectionSuggestions.Create(project, DetectionKind.File);

        Assert.Equal(folder, fill.Rule.Path);
        Assert.Contains("user's profile", fill.Caution);
        AssertValid(project, fill.Rule);
    }

    [Fact]
    public void AFileRuleForA32BitMsiLooksInTheX86Folder()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Files[0].Analysis!.Architecture = "x86";
        project.Intune.InstallExperience = "user";

        Assert.Equal(@"%ProgramFiles(x86)%\Contoso\Agent", DetectionSuggestions.Create(project, DetectionKind.File).Rule.Path);
    }

    [Theory]
    [InlineData("Notes", "Notes", @"%ProgramFiles%\Notes", "Notes.exe")]
    [InlineData("Fabrikam: EU", "Notes / $Pro 100%", @"%ProgramFiles%\Fabrikam EU\Notes  Pro 100", "Notes  Pro 100.exe")]
    [InlineData("", "???", @"%ProgramFiles%\App", "App.exe")]
    public void AFileRuleOnlyUsesNamesWindowsAccepts(string vendor, string name, string folder, string item)
    {
        var project = Exe();
        project.App.Vendor = vendor;
        project.App.Name = name;
        var rule = DetectionSuggestions.Create(project, DetectionKind.File).Rule;

        Assert.Equal(folder, rule.Path);
        Assert.Equal(item, rule.Item);
        AssertValid(project, rule);
    }

    [Fact]
    public void AFolderRuleSavedByAnEarlierVersionStillSaysItIsAGuess()
    {
        var project = Exe();
        var rule = new DetectionRule { Kind = DetectionKind.File, Path = @"%ProgramFiles%\Fabrikam", Item = "Notes" };

        Assert.Contains("guess", DetectionSuggestions.Explain(project, rule)!.Caution);
        rule.Item = "Notes.exe";
        Assert.Null(DetectionSuggestions.Explain(project, rule));
    }

    // ------------------------------------------------------------------ registry

    [Theory]
    [InlineData(InstallerFramework.Nsis, false, DetectionSuggestions.UninstallKey + "Fabrikam Notes")]
    [InlineData(InstallerFramework.InnoSetup, false, DetectionSuggestions.UninstallKey + "Fabrikam Notes_is1")]
    [InlineData(InstallerFramework.InnoSetup, true, UserUninstall + "Fabrikam Notes_is1")]
    public void ARegistryRuleForAnExeComparesTheVersionInInstalledApps(InstallerFramework framework, bool perUser, string path)
    {
        var project = Exe("5.2.1", framework, perUser);
        var fill = DetectionSuggestions.Create(project, DetectionKind.Registry);

        Assert.Equal(path, fill.Rule.Path);
        Assert.Equal("DisplayVersion", fill.Rule.Item);
        Assert.Equal(RegistryDetectionType.Version, fill.Rule.RegistryType);
        Assert.Equal(ComparisonOperator.GreaterThanOrEqual, fill.Rule.Operator);
        Assert.Equal("5.2.1", fill.Rule.Value);
        Assert.Contains("guess", fill.Caution);
        Assert.Equal(!perUser, fill.Caution.Contains("32-bit registry"));
        Assert.Equal(perUser, fill.Caution.Contains("signed-in user"));
        AssertValid(project, fill.Rule);
    }

    [Theory]
    [InlineData(InstallerFramework.WixBurn)]
    [InlineData(InstallerFramework.InstallShield)]
    [InlineData(InstallerFramework.ElectronNsis)]
    [InlineData(InstallerFramework.Generic)]
    public void ARegistryRuleDoesNotInventAnUninstallKeyForInstallersThatNameItWithACode(InstallerFramework framework)
    {
        var project = Exe(framework: framework);
        var fill = DetectionSuggestions.Create(project, DetectionKind.Registry);

        Assert.Equal(@"HKEY_LOCAL_MACHINE\SOFTWARE\Fabrikam\Notes", fill.Rule.Path);
        Assert.Equal(RegistryDetectionType.Exists, fill.Rule.RegistryType);
        Assert.Contains("any version", fill.Caution);
        AssertValid(project, fill.Rule);
    }

    [Fact]
    public void ARegistryRuleLeavesOutAWingetKeyThatBelongsToAnotherVersion()
    {
        var project = Exe();
        var analysis = project.Files[0].Analysis!;
        analysis.Winget = Msi("5.1.0", matched: false);
        Assert.DoesNotContain(OldCode, DetectionSuggestions.Create(project, DetectionKind.Registry).Rule.Path);

        analysis.Winget.ProductCode = "FabrikamNotes_5.1.0";
        Assert.DoesNotContain("5.1.0", DetectionSuggestions.Create(project, DetectionKind.Registry).Rule.Path);

        analysis.Winget.ProductCode = "FabrikamNotes";
        Assert.Equal(DetectionSuggestions.UninstallKey + "FabrikamNotes", DetectionSuggestions.Create(project, DetectionKind.Registry).Rule.Path);
    }

    [Fact]
    public void AVersionWithZerosAtItsEndStillFindsTheAppWindowsListsWithoutThem()
    {
        // .NET and Intune treat 3.0.24 as older than 3.0.24.0.
        var project = Exe("3.0.24.0");
        var registry = DetectionSuggestions.Create(project, DetectionKind.Registry).Rule;
        var file = DetectionSuggestions.Create(project, DetectionKind.File).Rule;
        Assert.Equal("3.0.24", registry.Value);
        Assert.Equal("3.0.24", file.Value);
        Assert.Equal("2.0", DetectionRules.WithoutTrailingZeros("2.0.0.0"));
        Assert.Equal("1.10", DetectionRules.WithoutTrailingZeros("1.10"));
        Assert.Equal("2026 R2.0", DetectionRules.WithoutTrailingZeros("2026 R2.0"));

        project.Detection.Rules = [registry, file];
        project.App.Version = "3.0.25.0";
        ProjectLinks.Follow(project, nameof(AppInfo.Version), "3.0.24.0", "3.0.25.0");
        Assert.Equal("3.0.25", registry.Value);
        Assert.Equal("3.0.25", file.Value);
    }

    // ------------------------------------------------------------------ the winget catalogue

    [Fact]
    public void AProductCodeForAnotherVersionIsNotTheDefault()
    {
        var project = Exe("5.2.0");
        var wasDefault = DetectionSuggestions.HasDefaultRule(project);
        project.Files[0].Analysis!.Winget = Msi("5.1.0", matched: false);

        Assert.Equal(DetectionKind.UninstallEntry, DetectionSuggestions.Recommended(project));
        Assert.Null(DetectionSuggestions.Improve(project, wasDefault));

        // Someone who still chooses the MSI method is told, and the other version's number isn't checked.
        var fill = DetectionSuggestions.Create(project, DetectionKind.Msi);
        Assert.Equal(OldCode, fill.Rule.ProductCode);
        Assert.False(fill.Rule.CheckProductVersion);
        Assert.Equal("5.2.0", fill.Rule.ProductVersion);
        Assert.Contains("5.1.0", fill.Caution);
        AssertValid(project, fill.Rule);
    }

    [Fact]
    public void ASavedProductCodeForAnotherVersionIsReplacedByTheNextLookup()
    {
        // Packwright 1.2 made this the default.
        var project = Exe("5.2.0");
        var analysis = project.Files[0].Analysis!;
        analysis.Winget = Msi("5.1.0", matched: false);
        project.Detection.Rules =
        [
            new() { Kind = DetectionKind.Msi, ProductCode = OldCode, ProductVersion = "5.1.0", CheckProductVersion = true, Operator = ComparisonOperator.GreaterThanOrEqual },
        ];

        var wasDefault = DetectionSuggestions.HasDefaultRule(project);
        Assert.True(wasDefault);
        Assert.NotNull(DetectionSuggestions.Improve(project, wasDefault));
        Assert.Equal(DetectionKind.UninstallEntry, Assert.Single(project.Detection.Rules).Kind);
    }

    [Fact]
    public void TheProductCodeOfTheAppComesBeforeOneOfAnotherMsiInThePackage()
    {
        var project = Exe("5.2.0");
        project.Files.Add(new PackageFile
        {
            SourcePath = "Prerequisite.msi",
            Analysis = new InstallerAnalysis { Kind = InstallerKind.Msi, ProductName = "Contoso Driver", ProductVersion = "1.0.0", ProductCode = "{11111111-2222-3333-4444-555555555555}" },
        });
        var analysis = project.Files[0].Analysis!;
        var prerequisite = Assert.Single(DetectionSuggestions.MsiCandidates(project));
        Assert.Contains("Prerequisite.msi", prerequisite.Caution);

        analysis.Winget = Msi("5.2.0", matched: true);
        Assert.Equal([OldCode, prerequisite.ProductCode], DetectionSuggestions.MsiCandidates(project).Select(c => c.ProductCode));

        analysis.Winget = Msi("5.1.0", matched: false);
        analysis.Options = new OptionFinding { Msis = [new PackedMsi { File = "Notes.msi", ProductName = "Fabrikam Notes", ProductVersion = "5.2.0", ProductCode = "{99999999-2222-3333-4444-555555555555}" }] };
        var candidates = DetectionSuggestions.MsiCandidates(project);
        Assert.Equal(["Fabrikam Notes", "Contoso Driver", "Fabrikam Notes"], candidates.Select(c => c.ProductName));
        Assert.Contains("packed inside", candidates[0].Source);
        Assert.True(candidates[2].IsOtherVersion);
    }

    [Fact]
    public void TheCatalogueSaysWhichVersionInstalledAppsShows()
    {
        var manifest = WingetManifest.Parse(
            """
            PackageIdentifier: Fabrikam.Notes
            PackageVersion: 5.2.0
            InstallerType: nullsoft
            Installers:
            - Architecture: x64
              InstallerUrl: https://example.com/setup.exe
              InstallerSha256: 0000000000000000000000000000000000000000000000000000000000000000
              AppsAndFeaturesEntries:
              - DisplayName: Fabrikam Notes
                DisplayVersion: 5.2.0.417
            ManifestType: installer
            ManifestVersion: 1.6.0
            """);
        Assert.Equal("5.2.0.417", Assert.Single(manifest.Installers).Entry!.DisplayVersion);

        // The name is the same, but the version isn't, so the untouched rule is still improved.
        var project = Exe("5.2.0");
        var wasDefault = DetectionSuggestions.HasDefaultRule(project);
        project.Files[0].Analysis!.Winget = new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "5.2.0", VersionMatched = true, DisplayName = "Fabrikam Notes", DisplayVersion = "5.2.0.417" };

        Assert.NotNull(DetectionSuggestions.Improve(project, wasDefault));
        var rule = Assert.Single(project.Detection.Rules);
        Assert.Equal("Fabrikam Notes*", rule.DisplayName);
        Assert.Equal("5.2.0.417", rule.MinimumVersion);
        Assert.Equal("5.2.0.417", DetectionSuggestions.Create(project, DetectionKind.Registry).Rule.Value);
        Assert.True(DetectionSuggestions.HasDefaultRule(project));
        Assert.Null(DetectionSuggestions.Improve(project, wasDefault: true));
    }

    [Fact]
    public void AVersionThatIsOnlyTextIsLeftOutWithACaution()
    {
        var project = Exe("5.2.0");
        project.Files[0].Analysis!.Winget = new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "5.2.0", VersionMatched = true, ProductCode = "FabrikamNotes", DisplayName = "Fabrikam Notes", DisplayVersion = "Release B" };

        var entry = DetectionSuggestions.Create(project, DetectionKind.UninstallEntry);
        Assert.Empty(entry.Rule.MinimumVersion);
        Assert.Contains("Release B", entry.Caution);

        var registry = DetectionSuggestions.Create(project, DetectionKind.Registry);
        Assert.Equal(RegistryDetectionType.String, registry.Rule.RegistryType);
        Assert.Equal("Release B", registry.Rule.Value);
        Assert.Contains("won't find a later one", registry.Caution);
        AssertValid(project, registry.Rule);
        AssertValid(project, entry.Rule);
    }

    // ------------------------------------------------------------------ updating the installer

    [Fact]
    public void ARuleWithTheCataloguesVersionMovesOnWithTheNextInstaller()
    {
        var project = Exe("5.2.0");
        project.Files[0].Analysis!.Winget = new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "5.2.0", VersionMatched = true, DisplayName = "Fabrikam Notes (User)", DisplayVersion = "5.2.0.417" };
        Assert.NotNull(DetectionSuggestions.Improve(project, wasDefault: true));

        var update = InstallerUpdate.Preview(project, "NotesSetup-5.3.0.exe", ExeAnalysis("5.3.0"));
        var rule = Assert.Single(update.Updated.Detection.Rules);
        Assert.Equal("5.3.0", rule.MinimumVersion);
        Assert.Equal("Fabrikam Notes*", rule.DisplayName);
        Assert.Equal(1, update.RulesChanged);
        Assert.Contains(update.Warnings, w => w.Contains("winget catalogue"));

        // It's still the default, so the lookup that follows an update can improve it.
        var wasDefault = DetectionSuggestions.HasDefaultRule(update.Updated);
        update.Updated.Files[0].Analysis!.Winget = new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "5.3.0", VersionMatched = true, DisplayName = "Fabrikam Notes (User)", DisplayVersion = "5.3.0.12" };
        Assert.NotNull(DetectionSuggestions.Improve(update.Updated, wasDefault));
        Assert.Equal("5.3.0.12", update.Updated.Detection.Rules[0].MinimumVersion);
    }

    [Fact]
    public void FilledInRulesFollowANewInstallerAndEditedOnesOnlyTheirVersion()
    {
        var project = Exe("5.2.0.0");
        var script = DetectionSuggestions.Create(project, DetectionKind.Script).Rule;
        project.Detection.Rules = [script];
        var update = InstallerUpdate.Preview(project, "Next.exe", ExeAnalysis("5.3.0.0"));
        Assert.Contains("$requiredVersion = '5.3.0.0'", update.Updated.Detection.Rules[0].Script);
        Assert.DoesNotContain(update.Warnings, w => w.Contains("custom detection script"));

        script.Script += "# mine";
        update = InstallerUpdate.Preview(project, "Next.exe", ExeAnalysis("5.3.0.0"));
        Assert.Equal(script.Script, update.Updated.Detection.Rules[0].Script);
        Assert.Contains(update.Warnings, w => w.Contains("custom detection script"));

        var file = DetectionSuggestions.Create(project, DetectionKind.File).Rule;
        var registry = DetectionSuggestions.Create(project, DetectionKind.Registry).Rule;
        file.Path = @"D:\Apps\Notes";
        project.Detection.Rules = [file, registry];
        var rules = InstallerUpdate.Preview(project, "Next.exe", ExeAnalysis("5.3.0.0")).Updated.Detection.Rules;
        Assert.Equal(@"D:\Apps\Notes", rules[0].Path);
        Assert.Equal("5.3", rules[0].Value);
        Assert.Equal(registry.Path, rules[1].Path);
        Assert.Equal("5.3", rules[1].Value);
    }

    [Fact]
    public void ARegistryKeyNamedAfterTheAppIsKeptWhenTheInstallerIsUpdated()
    {
        var project = Exe("5.2.0");
        project.Files[0].Analysis!.Winget = new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "5.2.0", VersionMatched = true, ProductCode = "FabNotes", DisplayVersion = "5.2.0.417" };
        project.Detection.Rules = [DetectionSuggestions.Create(project, DetectionKind.Registry).Rule];

        var rule = Assert.Single(InstallerUpdate.Preview(project, "Next.exe", ExeAnalysis("5.3.1")).Updated.Detection.Rules);
        Assert.Equal(DetectionSuggestions.UninstallKey + "FabNotes", rule.Path);
        Assert.Equal("5.3.1", rule.Value);
    }

    [Fact]
    public void AnInstalledAppsRuleForAnMsiKeepsToTheMsisVersion()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.App.Version = "2026.1";
        var rule = DetectionSuggestions.Create(project, DetectionKind.UninstallEntry).Rule;
        Assert.Equal("2.4.1", rule.MinimumVersion);

        foreach (var name in new[] { rule.DisplayName, "Contoso Agent (EU)*" })
        {
            rule.DisplayName = name;
            project.Detection.Rules = [rule];
            var fresh = InstallerAnalyzer.Analyze(TestPaths.Msi);
            fresh.ProductName = "Contoso Agent 2.5.0";
            fresh.ProductVersion = "2.5.0";
            var updated = Assert.Single(InstallerUpdate.Preview(project, TestPaths.Msi, fresh).Updated.Detection.Rules);
            Assert.Equal("2.5.0", updated.MinimumVersion);
            Assert.Equal(name, updated.DisplayName);
        }
    }

    [Fact]
    public void ARuleFromASandboxCheckKeepsItsNameAndFollowsTheVersion()
    {
        var project = Exe("5.2.0.100");
        project.Files[0].Analysis!.InstalledApp = new InstalledAppRecord { Key = "FabNotes", DisplayName = "Fabrikam Notes Desktop", DisplayVersion = "5.2" };
        project.Detection.Rules = [DetectionSuggestions.Create(project, DetectionKind.UninstallEntry).Rule];
        Assert.Equal("5.2", project.Detection.Rules[0].MinimumVersion);

        var rule = Assert.Single(InstallerUpdate.Preview(project, "Next.exe", ExeAnalysis("5.3.0.7")).Updated.Detection.Rules);
        Assert.Equal("Fabrikam Notes Desktop*", rule.DisplayName);

        // The app showed 5.2 for 5.2.0.100, so it probably shows 5.3 now.
        Assert.Equal("5.3", rule.MinimumVersion);
    }

    [Fact]
    public void AVersionSetByHandIsKeptWithAWarningWhenTheInstallerIsUpdated()
    {
        var project = Exe("5.2.0");
        var rule = DetectionSuggestions.Create(project, DetectionKind.UninstallEntry).Rule;
        rule.MinimumVersion = "4.0";
        project.Detection.Rules = [rule];

        var update = InstallerUpdate.Preview(project, "Next.exe", ExeAnalysis("5.3.0"));
        Assert.Equal("4.0", Assert.Single(update.Updated.Detection.Rules).MinimumVersion);
        Assert.Contains(update.Warnings, w => w.Contains("stayed the same"));
    }

    [Fact]
    public void AnEditedRuleStillFollowsTheVersionInstalledAppsShowed()
    {
        var project = Exe("5.2.0");
        project.Files[0].Analysis!.Winget = new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "5.2.0", VersionMatched = true, ProductCode = "FabNotes", DisplayName = "Fabrikam Notes", DisplayVersion = "5.2.0.417" };
        var entry = DetectionSuggestions.Create(project, DetectionKind.UninstallEntry).Rule;
        entry.PublisherFilter = "Fabrikam*";
        var registry = DetectionSuggestions.Create(project, DetectionKind.Registry).Rule;
        registry.Path = DetectionSuggestions.UninstallKey + "FabNotesEU";
        project.Detection.Rules = [entry, registry];

        var update = InstallerUpdate.Preview(project, "Next.exe", ExeAnalysis("5.3.0"));
        Assert.Equal("5.3.0", update.Updated.Detection.Rules[0].MinimumVersion);
        Assert.Equal("Fabrikam*", update.Updated.Detection.Rules[0].PublisherFilter);
        Assert.Equal("5.3", update.Updated.Detection.Rules[1].Value);
        Assert.DoesNotContain(update.Warnings, w => w.Contains("stayed the same"));
    }

    [Fact]
    public void ARegistryKeyThatNamesTheVersionNamesTheNewOneAfterAnUpdate()
    {
        var project = Exe("5.2.0");
        project.Files[0].Analysis!.Winget = new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "5.2.0", VersionMatched = true, ProductCode = "Fabrikam Notes 5.2.0 (x64 en-GB)" };
        project.Detection.Rules = [DetectionSuggestions.Create(project, DetectionKind.Registry).Rule];

        var update = InstallerUpdate.Preview(project, "Next.exe", ExeAnalysis("5.3.0"));
        Assert.Equal(DetectionSuggestions.UninstallKey + "Fabrikam Notes 5.3.0 (x64 en-GB)", Assert.Single(update.Updated.Detection.Rules).Path);
        Assert.Contains(update.Warnings, w => w.Contains("named the old version"));
    }

    [Fact]
    public void ARegistryValueKeepsItsTextAroundTheNewVersion()
    {
        var project = Exe("5.2");
        project.Files[0].Analysis!.InstalledApp = new InstalledAppRecord { Key = "FabNotes", DisplayName = "Fabrikam Notes", DisplayVersion = "v5.2 (x64)" };
        var rule = DetectionSuggestions.Create(project, DetectionKind.Registry).Rule;
        Assert.Equal(RegistryDetectionType.String, rule.RegistryType);
        project.Detection.Rules = [rule];

        Assert.Equal("v5.3 (x64)", Assert.Single(InstallerUpdate.Preview(project, "Next.exe", ExeAnalysis("5.3")).Updated.Detection.Rules).Value);
    }

    [Fact]
    public void AnUpdateSaysWhenAScriptGoesBackToAGuessedName()
    {
        var project = Exe("5.2.0");
        project.Files[0].Analysis!.Winget = new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "5.2.0", VersionMatched = true, DisplayName = "FabNotes Desktop" };
        project.Detection.Rules = [DetectionSuggestions.Create(project, DetectionKind.Script).Rule];

        var update = InstallerUpdate.Preview(project, "Next.exe", ExeAnalysis("5.3.0"));
        Assert.Contains("Fabrikam Notes", Assert.Single(update.Updated.Detection.Rules).Script);
        Assert.Contains(update.Warnings, w => w.Contains("Detection will look for Fabrikam Notes*"));
    }

    [Fact]
    public void AVersionNumberedDifferentlyInInstalledAppsStaysWithAWarning()
    {
        // The EXE says 2026.1, and Installed apps shows 16.0.1 for it.
        var project = Exe("2026.1");
        project.Files[0].Analysis!.Winget = new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "2026.1", VersionMatched = true, ProductCode = "FabNotes", DisplayName = "Fabrikam Notes", DisplayVersion = "16.0.1" };
        var entry = DetectionSuggestions.Create(project, DetectionKind.UninstallEntry).Rule;
        entry.PublisherFilter = "Fabrikam*";
        var registry = DetectionSuggestions.Create(project, DetectionKind.Registry).Rule;
        project.Detection.Rules = [entry, registry];

        var update = InstallerUpdate.Preview(project, "Next.exe", ExeAnalysis("2026.2"));
        Assert.Equal("16.0.1", update.Updated.Detection.Rules[0].MinimumVersion);
        Assert.Equal("16.0.1", update.Updated.Detection.Rules[1].Value);
        Assert.Equal(2, update.Warnings.Count(w => w.Contains("stayed the same")));

        // The registry rule kept its key untouched, so the lookup that follows gives it the right version.
        var untouched = DetectionSuggestions.FilledIn(update.Updated);
        update.Updated.Files[0].Analysis!.Winget = new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "2026.2", VersionMatched = true, ProductCode = "FabNotes", DisplayVersion = "16.0.2" };
        Assert.NotNull(DetectionSuggestions.Refill(update.Updated, untouched));
        Assert.Equal("16.0.2", update.Updated.Detection.Rules[1].Value);
    }

    [Fact]
    public void AKeyKeptByAnUpdateIsntReplacedByAGuess()
    {
        var project = Exe("5.2.0");
        project.Files[0].Analysis!.Winget = new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "5.2.0", VersionMatched = true, ProductCode = "FabNotes" };
        project.Detection.Rules = [DetectionSuggestions.Create(project, DetectionKind.Registry).Rule];
        var updated = InstallerUpdate.Preview(project, "Next.exe", ExeAnalysis("5.3.0")).Updated;

        var untouched = DetectionSuggestions.FilledIn(updated);
        updated.Files[0].Analysis!.Winget = new WingetFinding { Found = false, Problem = "No entry." };
        Assert.Null(DetectionSuggestions.Refill(updated, untouched));
        Assert.EndsWith(@"\FabNotes", Assert.Single(updated.Detection.Rules).Path);
    }

    [Fact]
    public void AStubNumberedLowerThanTheAppNeverLowersTheVersion()
    {
        var project = Exe("1.0.0.1");
        project.Files[0].Analysis!.Winget = new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "5.2.0", ExactFile = true, VersionMatched = true, DisplayName = "Fabrikam Notes" };
        var rule = DetectionSuggestions.Create(project, DetectionKind.UninstallEntry).Rule;
        Assert.Equal("5.2.0", rule.MinimumVersion);
        rule.PublisherFilter = "Fabrikam*";
        project.Detection.Rules = [rule];

        Assert.Equal("5.2.0", Assert.Single(InstallerUpdate.Preview(project, "Next.exe", ExeAnalysis("1.0.0.2")).Updated.Detection.Rules).MinimumVersion);
    }

    [Fact]
    public void AProductCodeInAnExesRegistryKeyIsFlaggedWhenTheInstallerIsUpdated()
    {
        var project = Exe("5.2.0");
        project.Files[0].Analysis!.Winget = Msi("5.2.0", matched: true);

        // Packwright 1.2 left the zero on. Nobody changed this rule, so it's filled in again.
        project.Detection.Rules = [new() { Kind = DetectionKind.Registry, Path = DetectionSuggestions.UninstallKey + OldCode, Item = "DisplayVersion", RegistryType = RegistryDetectionType.Version, Value = "5.2.0" }];
        var update = InstallerUpdate.Preview(project, "Next.exe", ExeAnalysis("5.3.0"));
        Assert.DoesNotContain(OldCode, Assert.Single(update.Updated.Detection.Rules).Path);
        Assert.Contains(update.Warnings, w => w.Contains("until the winget catalogue is checked"));

        project.Detection.Rules[0].Operator = ComparisonOperator.Equal;
        update = InstallerUpdate.Preview(project, "Next.exe", ExeAnalysis("5.3.0"));
        Assert.Contains(OldCode, Assert.Single(update.Updated.Detection.Rules).Path);
        Assert.Contains(update.Warnings, w => w.Contains(OldCode) && w.Contains("usually changes"));
    }

    [Fact]
    public void ASandboxKeyThatNamesTheVersionNamesTheNewOne()
    {
        var project = Exe("5.2.0");
        project.Files[0].Analysis!.InstalledApp = new InstalledAppRecord { Key = "Fabrikam Notes 5.2.0 (x64 en-GB)", DisplayName = "Fabrikam Notes", DisplayVersion = "5.2.0" };
        project.Detection.Rules = [DetectionSuggestions.Create(project, DetectionKind.Registry).Rule];

        var update = InstallerUpdate.Preview(project, "Next.exe", ExeAnalysis("5.3.0"));
        var rule = Assert.Single(update.Updated.Detection.Rules);
        Assert.EndsWith(@"\Fabrikam Notes 5.3.0 (x64 en-GB)", rule.Path);
        Assert.Equal("5.3", rule.Value);
        Assert.Contains(update.Warnings, w => w.Contains("named the old version"));
    }

    [Fact]
    public void ARegistryRuleForAOneNumberVersionStillChecksItAfterAnUpdate()
    {
        var project = Exe("139");
        project.Files[0].Analysis!.Winget = new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "139", VersionMatched = true, ProductCode = "FabNotes", DisplayVersion = "139" };
        project.Detection.Rules = [DetectionSuggestions.Create(project, DetectionKind.Registry).Rule];

        var rule = Assert.Single(InstallerUpdate.Preview(project, "Next.exe", ExeAnalysis("140")).Updated.Detection.Rules);
        Assert.Equal((RegistryDetectionType.String, "140"), (rule.RegistryType, rule.Value));
    }

    [Theory]
    [InlineData("5.13.5.12053", "5.13.5 (12053)", "5.14.0.13000", null)]
    [InlineData("5.2.0", "Release B", "5.3.0", null)]
    [InlineData("5.2.0", "Version 5.2.0", "5.3.0", "Version 5.3.0")]
    [InlineData("5.2.0", "5.2.0 64-bit", "5.3.0", "5.3.0 64-bit")]
    public void VersionTextOnlyFollowsWhenNothingElseInItCanChange(string version, string shown, string next, string? expected)
    {
        var project = Exe(version);
        project.Files[0].Analysis!.InstalledApp = new InstalledAppRecord { Key = "FabNotes", DisplayName = "Fabrikam Notes", DisplayVersion = shown };
        project.Detection.Rules = [DetectionSuggestions.Create(project, DetectionKind.Registry).Rule];

        var update = InstallerUpdate.Preview(project, "Next.exe", ExeAnalysis(next));
        Assert.Equal(expected ?? shown, Assert.Single(update.Updated.Detection.Rules).Value);
        Assert.Contains(update.Warnings, w => w.Contains(expected is null ? "stayed the same" : "version text " + expected));
    }

    [Fact]
    public void AnUpdatedMsiDoesntPromiseACatalogueCheck()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Detection.Rules = [DetectionSuggestions.Create(project, DetectionKind.UninstallEntry).Rule];
        var fresh = InstallerAnalyzer.Analyze(TestPaths.Msi);
        fresh.ProductName = "Contoso Agent Plus";
        fresh.ProductVersion = "2.5.0";

        var update = InstallerUpdate.Preview(project, TestPaths.Msi, fresh);
        Assert.Contains(update.Warnings, w => w.Contains("Detection will look for Contoso Agent Plus*, the name in the new installer"));
        Assert.DoesNotContain(update.Warnings, w => w.Contains("catalogue"));
    }

    [Fact]
    public void AFileRuleFollowsTheAppsVersionWhateverInstalledAppsShows()
    {
        var msi = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        msi.Detection.Rules.Add(new() { Kind = DetectionKind.File, Path = @"%ProgramFiles%\Contoso\Agent", Item = "agent64.exe", FileType = FileDetectionType.Version, Value = "2.4.1" });
        var fresh = InstallerAnalyzer.Analyze(TestPaths.Msi);
        fresh.ProductVersion = "2.5.1";
        Assert.Equal("2.5.1", InstallerUpdate.Preview(msi, TestPaths.Msi, fresh).Updated.Detection.Rules[1].Value);

        var exe = Exe("5.2.0");
        exe.Files[0].Analysis!.InstalledApp = new InstalledAppRecord { DisplayName = "Fabrikam Notes", DisplayVersion = "5.2.0", MainFile = @"C:\Program Files\Fabrikam\Notes 5.2.0\fabnotes.exe", MainFileVersion = "5.2.0.0" };
        var fill = DetectionSuggestions.Create(exe, DetectionKind.File);
        Assert.Contains("folder names the version", fill.Caution);
        exe.Detection.Rules = [fill.Rule];
        var update = InstallerUpdate.Preview(exe, "Next.exe", ExeAnalysis("5.3.1"));
        Assert.Equal("5.3.1", Assert.Single(update.Updated.Detection.Rules).Value);
        Assert.Contains(update.Warnings, w => w.Contains("Notes 5.2.0") && w.Contains("names a version"));
    }

    [Theory]
    [InlineData(DetectionKind.UninstallEntry)]
    [InlineData(DetectionKind.Script)]
    public void ACustomAppVersionNeverReplacesTheOneInstalledAppsShows(DetectionKind kind)
    {
        var project = Exe("5.2.0");
        project.Files[0].Analysis!.Winget = new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "5.2.0", VersionMatched = true, DisplayName = "Fabrikam Notes", DisplayVersion = "5.2.0.417" };
        project.App.Version = "2026.1";
        project.Detection.Rules = [DetectionSuggestions.Create(project, kind).Rule];

        var updated = InstallerUpdate.Preview(project, "Next.exe", ExeAnalysis("5.3.0")).Updated;
        var rule = Assert.Single(updated.Detection.Rules);
        Assert.Equal("5.3.0", kind == DetectionKind.Script ? Regex.Match(rule.Script, @"\$requiredVersion = '([^']*)'").Groups[1].Value : rule.MinimumVersion);

        // The next lookup can still say exactly what the new one shows, and one that finds nothing changes nothing.
        var untouched = DetectionSuggestions.FilledIn(updated);
        updated.Files[0].Analysis!.Winget = new WingetFinding { Found = false, Problem = "No entry." };
        Assert.Null(DetectionSuggestions.Refill(updated, untouched));
        updated.Files[0].Analysis!.Winget = new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "5.3.0", VersionMatched = true, DisplayName = "Fabrikam Notes", DisplayVersion = "5.3.0.12" };
        Assert.NotNull(DetectionSuggestions.Refill(updated, untouched));
        Assert.Contains("5.3.0.12", kind == DetectionKind.Script ? updated.Detection.Rules[0].Script : updated.Detection.Rules[0].MinimumVersion);
    }

    [Fact]
    public void AnUntouchedScriptKeepsTheNameASandboxCheckSaw()
    {
        var project = Exe("5.2.0");
        project.Files[0].Analysis!.InstalledApp = new InstalledAppRecord { DisplayName = "FabNotes Desktop", DisplayVersion = "5.2.0", Publisher = "Fabrikam" };
        project.Detection.Rules = [DetectionSuggestions.Create(project, DetectionKind.Script).Rule];

        var update = InstallerUpdate.Preview(project, "Next.exe", ExeAnalysis("5.3.0"));
        var script = Assert.Single(update.Updated.Detection.Rules).Script;
        Assert.Contains("'FabNotes Desktop*'", script);
        Assert.Contains("$requiredVersion = '5.3.0'", script);
        Assert.DoesNotContain(update.Warnings, w => w.Contains("Detection will look for") || w.Contains("custom detection script"));
    }

    [Fact]
    public void AnExactVersionThatIsOnlyAnEstimateSaysToCheckIt()
    {
        var project = Exe("5.2.0");
        project.Files[0].Analysis!.InstalledApp = new InstalledAppRecord { Key = DetectionSuggestions.UninstallKey + "FabNotes", DisplayName = "Fabrikam Notes", DisplayVersion = "5.2.0.417" };
        var rule = DetectionSuggestions.Create(project, DetectionKind.Registry).Rule;
        project.Detection.Rules = [rule];
        Assert.DoesNotContain(InstallerUpdate.Preview(project, "Next.exe", ExeAnalysis("5.3.0")).Warnings, w => w.Contains("Installed apps showed"));

        rule.Operator = ComparisonOperator.Equal;
        Assert.Contains(InstallerUpdate.Preview(project, "Next.exe", ExeAnalysis("5.3.0")).Warnings, w => w.Contains("Installed apps showed 5.2.0.417"));
    }

    // ------------------------------------------------------------------ keeping in step

    [Theory]
    [InlineData("paste")]
    [InlineData("backspace")]
    [InlineData("select all")]
    [InlineData("clear")]
    public void ARuleEndsUpTheSameHoweverTheVersionIsTyped(string how)
    {
        const string from = "2.4.1", to = "2.6.3";
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Detection.Rules = [.. new[] { DetectionKind.Msi, DetectionKind.UninstallEntry, DetectionKind.File, DetectionKind.Registry }.Select(k => DetectionSuggestions.Create(project, k).Rule)];
        var own = DetectionSuggestions.Create(project, DetectionKind.Registry).Rule;
        own.Path += "Own";
        project.Detection.Rules.Add(own);
        string[] steps = how switch
        {
            "paste" => [to],
            "backspace" => ["2.4.", "2.4", "2.", "2.6", "2.6.", to],
            "select all" => ["2", "2.", "2.6", "2.6.", to],
            _ => ["", "2", "2.", "2.6", "2.6.", to],
        };
        var before = from;
        foreach (var after in steps)
        {
            project.App.Version = after;
            ProjectLinks.Follow(project, nameof(AppInfo.Version), before, after);
            before = after;
        }

        Assert.Equal([to, to, to, to, to], project.Detection.Rules.Select(r => r.Kind switch { DetectionKind.Msi => r.ProductVersion, DetectionKind.UninstallEntry => r.MinimumVersion, _ => r.Value }));
        Assert.All(project.Detection.Rules, r => AssertValid(project, r));
    }

    [Fact]
    public void AVersionEmptiedOnPurposeStaysEmptyWhenTheAppsVersionIsRetyped()
    {
        var project = Exe(string.Empty);
        project.App.Version = "5.2.0";
        var rule = DetectionSuggestions.Create(project, DetectionKind.UninstallEntry).Rule;
        Assert.Equal("5.2.0", rule.MinimumVersion);
        rule.MinimumVersion = string.Empty;
        project.Detection.Rules = [rule];
        var before = "5.2.0";
        foreach (var after in new[] { "", "v", "v6", "v6.0" })
        {
            project.App.Version = after;
            ProjectLinks.Follow(project, nameof(AppInfo.Version), before, after);
            before = after;
        }

        Assert.Empty(rule.MinimumVersion);
    }

    [Fact]
    public void GuessedFoldersKeysAndScriptsFollowTheAppsDetailsAndKeepTheirCaution()
    {
        var project = Exe("5.2.0", InstallerFramework.Generic);
        var file = DetectionSuggestions.Create(project, DetectionKind.File).Rule;
        var registry = DetectionSuggestions.Create(project, DetectionKind.Registry).Rule;
        var script = DetectionSuggestions.Create(project, DetectionKind.Script).Rule;
        var own = new DetectionRule { Kind = DetectionKind.File, Path = @"%ProgramFiles%\Fabrikam\Notes", Item = "fabnotes64.exe" };
        file.Operator = ComparisonOperator.GreaterThan;
        project.Detection.Rules = [file, registry, script, own];
        void Change(string property, string before, string after, Action set)
        {
            set();
            ProjectLinks.Follow(project, property, before, after);
        }

        Change(nameof(AppInfo.Name), "Notes", "", () => project.App.Name = "");
        Change(nameof(AppInfo.Name), "", "Notes Pro", () => project.App.Name = "Notes Pro");
        Change(nameof(AppInfo.Vendor), "Fabrikam", "Contoso", () => project.App.Vendor = "Contoso");
        Assert.Equal((@"%ProgramFiles%\Contoso\Notes Pro", "Notes Pro.exe"), (file.Path, file.Item));
        Assert.Equal(ComparisonOperator.GreaterThan, file.Operator);
        Assert.Equal(@"HKEY_LOCAL_MACHINE\SOFTWARE\Contoso\Notes Pro", registry.Path);
        Assert.Equal((@"%ProgramFiles%\Fabrikam\Notes", "fabnotes64.exe"), (own.Path, own.Item));

        Change(nameof(IntuneSettings.InstallExperience), "system", "user", () => project.Intune.InstallExperience = "user");
        Assert.StartsWith(@"C:\Users\%username%\", file.Path);
        Assert.Equal(@"HKEY_CURRENT_USER\SOFTWARE\Contoso\Notes Pro", registry.Path);
        Assert.Contains("HKCU:", script.Script);
        Assert.Contains("guesses", DetectionSuggestions.Explain(project, file)!.Caution);
        Assert.Contains("guess", DetectionSuggestions.Explain(project, registry)!.Caution);

        Change(nameof(AppInfo.Version), "5.2.0", "6.0.0", () => project.App.Version = "6.0.0");
        Assert.Contains("$requiredVersion = '6.0.0", script.Script);
        Assert.NotNull(DetectionSuggestions.Explain(project, script));

        script.Script += "\r\n# mine";
        Change(nameof(AppInfo.Version), "6.0.0", "7.0.0", () => project.App.Version = "7.0.0");
        Assert.DoesNotContain("7.0.0", script.Script);
    }

    [Fact]
    public void ARegistryGuessSavedByAnEarlierVersionStillSaysItIsAGuess()
    {
        var project = Exe();
        var rule = new DetectionRule { Kind = DetectionKind.Registry, Path = @"HKEY_LOCAL_MACHINE\SOFTWARE\Fabrikam\Notes" };

        Assert.Contains("guess", DetectionSuggestions.Explain(project, rule)!.Caution);
        rule.Path += "2";
        Assert.Null(DetectionSuggestions.Explain(project, rule));
    }

    [Fact]
    public void ACatalogueVersionForAProductCodeLeavesOutZerosAtItsEnd()
    {
        var project = Exe("3.0.24.0");
        project.Files[0].Analysis!.Winget = Msi("3.0.24.0", matched: true);
        var rule = DetectionSuggestions.Default(project, project.Files[0])!.Rule;
        Assert.Equal((DetectionKind.Msi, "3.0.24", true), (rule.Kind, rule.ProductVersion, rule.CheckProductVersion));

        project.Detection.Rules = [rule];
        project.App.Version = "3.0.25.0";
        ProjectLinks.Follow(project, nameof(AppInfo.Version), "3.0.24.0", "3.0.25.0");
        Assert.Equal("3.0.25", rule.ProductVersion);
    }

    [Theory]
    [InlineData("1.2.3.4.5", "1.2.3.4", "1.2.3.4 or later")]
    [InlineData("99999999999.1", "", "finds any version")]
    public void AnAppVersionIntuneCantCompareStillGivesAValidRule(string version, string minimum, string note)
    {
        var project = Exe(version);
        var entry = DetectionSuggestions.Create(project, DetectionKind.UninstallEntry);
        Assert.Equal(minimum, entry.Rule.MinimumVersion);
        Assert.Contains(note, entry.Caution);

        foreach (var kind in new[] { DetectionKind.UninstallEntry, DetectionKind.File, DetectionKind.Registry, DetectionKind.Script })
        {
            var fill = DetectionSuggestions.Create(project, kind);
            AssertValid(project, fill.Rule);
            Assert.Contains(version, fill.Caution);
            Assert.DoesNotContain("There's no version", fill.Caution);
        }
    }

    [Fact]
    public void AVersionInstalledAppsNumbersDifferentlyIsLeftOutForAnotherRelease()
    {
        var project = Exe("2026.2");
        project.Files[0].Analysis!.Winget = new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "2026.1", ProductCode = "FabNotes", DisplayVersion = "16.0.1" };
        foreach (var kind in new[] { DetectionKind.UninstallEntry, DetectionKind.Registry })
        {
            var fill = DetectionSuggestions.Create(project, kind);
            Assert.True(DetectionSuggestions.FindsAnyVersion(fill.Rule));
            Assert.Contains("16.0.1 for version 2026.1", fill.Caution);
        }

        // A shorter number for the same version still says how the next one looks.
        project.Files[0].Analysis!.Winget!.DisplayVersion = "2026";
        Assert.Equal("2026", DetectionSuggestions.Create(project, DetectionKind.UninstallEntry).Rule.MinimumVersion);
    }

    [Fact]
    public void AProductCodeThatFindsAnyVersionSaysSo()
    {
        var project = Exe("5.2.0");
        var analysis = project.Files[0].Analysis!;
        analysis.Winget = Msi("5.1.0", matched: false);
        Assert.Contains("finds any version", DetectionSuggestions.Create(project, DetectionKind.Msi).Caution);

        analysis.Winget = Msi("5.2.0", matched: true);
        var fill = DetectionSuggestions.Create(project, DetectionKind.Msi);
        Assert.DoesNotContain("finds any version", fill.Caution);

        fill.Rule.Operator = ComparisonOperator.Equal;
        Assert.Contains("only finds this exact version", DetectionSuggestions.Explain(project, fill.Rule)!.Caution);
    }

    [Fact]
    public void FillingInAgainKeepsAProductCodeSomeonePicked()
    {
        const string part = "{99999999-2222-3333-4444-555555555555}";
        var project = Exe("5.2.0");
        project.Files[0].Analysis!.Options = new OptionFinding
        {
            Msis =
            [
                new PackedMsi { File = "Notes.msi", ProductName = "Fabrikam Notes", ProductVersion = "5.2.0", ProductCode = OldCode },
                new PackedMsi { File = "Core.msi", ProductName = "Fabrikam Core Services", ProductVersion = "5.2.0", ProductCode = part },
            ],
        };
        var rule = new DetectionRule { Kind = DetectionKind.Msi, ProductCode = part };
        var again = DetectionSuggestions.FillAgain(project, rule).Rule;
        Assert.Equal((part, true), (again.ProductCode, again.CheckProductVersion));
        rule.ProductCode = string.Empty;
        Assert.Equal(OldCode, DetectionSuggestions.FillAgain(project, rule).Rule.ProductCode);
    }

    [Fact]
    public void ZerosReturnToAVersionThatHasToMatchExactly()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        project.Files[0].Analysis!.ProductVersion = project.App.Version = "2.4.0";
        var rule = DetectionSuggestions.Create(project, DetectionKind.Registry).Rule;
        Assert.Equal("2.4", rule.Value);

        rule.Operator = ComparisonOperator.Equal;
        DetectionSuggestions.FitVersion(project, rule);
        Assert.Equal("2.4.0", rule.Value);
        rule.Operator = ComparisonOperator.GreaterThanOrEqual;
        DetectionSuggestions.FitVersion(project, rule);
        Assert.Equal("2.4", rule.Value);

        rule.Operator = ComparisonOperator.Equal;
        rule.Value = "2.0";
        DetectionSuggestions.FitVersion(project, rule);
        Assert.Equal("2.0", rule.Value);
    }

    [Fact]
    public void CopyingARuleTakesEveryDetail()
    {
        var source = new DetectionRule();
        foreach (var property in typeof(DetectionRule).GetProperties().Where(p => p.CanWrite))
        {
            property.SetValue(source, Different(property.PropertyType));
        }

        var copy = new DetectionRule();
        copy.CopyFrom(source);
        Assert.All(typeof(DetectionRule).GetProperties().Where(p => p.CanWrite), p => Assert.Equal(p.GetValue(source), p.GetValue(copy)));

        static object Different(Type type) => type == typeof(string) ? "changed" : type == typeof(bool) ? true : type == typeof(Guid?) ? Guid.NewGuid() : Enum.GetValues(type).GetValue(1)!;
    }

    [Theory]
    [InlineData("v5.2 (x64)", "5.2")]
    [InlineData("5.13.5 (12053)", "5.13.5")]
    public void AnInstalledAppsRuleLooksForTheVersionItsScriptReads(string shown, string version)
    {
        var project = Exe("5.2.0.100");
        project.Files[0].Analysis!.InstalledApp = new InstalledAppRecord { DisplayName = "Fabrikam Notes", DisplayVersion = shown };
        var fill = DetectionSuggestions.Create(project, DetectionKind.UninstallEntry);

        Assert.Equal(version, fill.Rule.MinimumVersion);
        Assert.Contains(shown, fill.Caution);
        AssertValid(project, fill.Rule);
        Assert.Contains("Detected", Run(DetectionScriptGenerator.UninstallEntryScript(fill.Rule), "Fabrikam Notes", shown));
    }

    [Fact]
    public void RulesFilledInBeforeTheAppHadAVersionCheckTheOneSomeoneTypes()
    {
        var project = Exe(string.Empty);
        var entry = DetectionSuggestions.Create(project, DetectionKind.UninstallEntry).Rule;
        var file = DetectionSuggestions.Create(project, DetectionKind.File).Rule;
        var registry = DetectionSuggestions.Create(project, DetectionKind.Registry).Rule;
        var own = new DetectionRule { Kind = DetectionKind.UninstallEntry, DisplayName = "Something else*" };
        project.Detection.Rules = [entry, file, registry, own];
        Assert.Empty(entry.MinimumVersion);
        Assert.Equal(FileDetectionType.Exists, file.FileType);

        const string typed = "5.2.0";
        for (var i = 1; i <= typed.Length; i++)
        {
            project.App.Version = typed[..i];
            ProjectLinks.Follow(project, nameof(AppInfo.Version), typed[..(i - 1)], typed[..i]);
        }

        Assert.Equal("5.2.0", entry.MinimumVersion);
        Assert.Equal((FileDetectionType.Version, "5.2"), (file.FileType, file.Value));
        Assert.Equal((RegistryDetectionType.Version, "5.2", "DisplayVersion"), (registry.RegistryType, registry.Value, registry.Item));
        Assert.Empty(own.MinimumVersion);
        Assert.All(project.Detection.Rules.Take(3), r => AssertValid(project, r));
    }

    [Fact]
    public void WhatPackwrightSaysAboutARuleMatchesTheRule()
    {
        var project = Exe("5.2.0");
        var file = DetectionSuggestions.Create(project, DetectionKind.File).Rule;
        Assert.Contains("version can also differ", DetectionSuggestions.Explain(project, file)!.Caution);

        file.FileType = FileDetectionType.Exists;
        var changed = DetectionSuggestions.Explain(project, file)!;
        Assert.Contains("guesses", changed.Caution);
        Assert.Contains("finds any version", changed.Caution);
        Assert.DoesNotContain("differ", changed.Caution);

        var registry = DetectionSuggestions.Create(project, DetectionKind.Registry).Rule;
        registry.RegistryMarkerId = Guid.NewGuid();
        Assert.Null(DetectionSuggestions.Explain(project, registry));
    }

    [Fact]
    public void ARegistryRuleForAnMsiInstalledByTheUserSaysWhereItsEntryMayBe()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi);
        Assert.Empty(DetectionSuggestions.Create(project, DetectionKind.Registry).Caution);

        project.Intune.InstallExperience = "user";
        Assert.Contains("HKEY_CURRENT_USER", DetectionSuggestions.Create(project, DetectionKind.Registry).Caution);
    }

    [Fact]
    public void AnEntrySeenForOneUserSaysToInstallAsTheSignedInUser()
    {
        var project = Exe("5.2.0");
        project.Files[0].Analysis!.InstalledApp = new InstalledAppRecord { Key = UserUninstall + "FabNotes", DisplayName = "Fabrikam Notes", DisplayVersion = "5.2.0" };
        Assert.Contains("change Install as", DetectionSuggestions.Create(project, DetectionKind.Registry).Caution);

        project.Intune.InstallExperience = "user";
        Assert.DoesNotContain("change Install as", DetectionSuggestions.Create(project, DetectionKind.Registry).Caution);
    }

    [Fact]
    public void ALookupImprovesAnUntouchedRuleOfTheMethodSomeoneChose()
    {
        var project = Exe("5.2.0");
        var registry = DetectionSuggestions.Create(project, DetectionKind.Registry).Rule;
        var file = DetectionSuggestions.Create(project, DetectionKind.File).Rule;
        file.Item = "fabnotes64.exe";
        project.Detection.Rules = [registry, file];
        var untouched = DetectionSuggestions.FilledIn(project);
        Assert.Same(registry, Assert.Single(untouched));

        project.Files[0].Analysis!.Winget = new WingetFinding { Found = true, Id = "Fabrikam.Notes", Version = "5.2.0", VersionMatched = true, ProductCode = "FabNotes" };
        Assert.True(DetectionSuggestions.Refill(project, untouched)!.FromCatalogue);
        Assert.EndsWith(@"\FabNotes", project.Detection.Rules[0].Path);
        Assert.Same(file, project.Detection.Rules[1]);
        Assert.Null(DetectionSuggestions.Refill(project, DetectionSuggestions.FilledIn(project)));
    }

    // ------------------------------------------------------------------ scripts

    [Fact]
    public void AScriptForAnUnnamedAppDoesNotFindEveryApp()
    {
        var fill = DetectionSuggestions.Create(ProjectFactory.CreateEmpty(), DetectionKind.Script);
        Assert.Contains("'App name*'", fill.Rule.Script);
        Assert.Contains("Replace App name", fill.Caution);
        Assert.Empty(ScriptAnalyzer.SyntaxErrors(fill.Rule.Script));
        Assert.DoesNotContain("Detected", Run(fill.Rule.Script, "Contoso Agent", "9.9"));
    }

    [Fact]
    public void AStartingScriptUsesTheSameCheckAsInstalledAppsEntry()
    {
        var project = Exe("5.2.0", perUser: true);
        var entry = DetectionSuggestions.Create(project, DetectionKind.UninstallEntry).Rule;
        var script = DetectionSuggestions.Create(project, DetectionKind.Script).Rule.Script;

        Assert.Equal(DetectionScriptGenerator.UninstallEntryScript(entry, includeUserHive: true), script);
        Assert.Contains("Detected", Run(script, "Fabrikam Notes", "5.2.0"));
        Assert.Contains("Detected", Run(script, "Fabrikam Notes", "5.10.0"));
        Assert.DoesNotContain("Detected", Run(script, "Fabrikam Notes", "5.1.9"));
    }

    [Theory]
    [InlineData("5.2", "5.2")]
    [InlineData("v5.2 (x64)", "5.2")]
    [InlineData("5.13.5 (12053)", "5.13.5")]
    [InlineData("2026 R2", "2026")]
    [InlineData("ad 9.8.6", "9.8.6")]
    [InlineData("R2", "")]
    [InlineData("...", "")]
    [InlineData("99999999999.1", "")]
    public void PackwrightKnowsWhichVersionsItsScriptsCanRead(string text, string version)
    {
        Assert.Equal(version, DetectionScriptGenerator.ReadVersion(text));
        string Script(string minimum) => DetectionScriptGenerator.UninstallEntryScript(new DetectionRule { Kind = DetectionKind.UninstallEntry, DisplayName = "Notes", MinimumVersion = minimum });
        Assert.Equal(version.Length > 0, Run(Script("0"), "Notes", text).Contains("Detected", StringComparison.Ordinal));
        if (version.Length > 0)
        {
            Assert.Contains("Detected", Run(Script(version), "Notes", text));
        }
    }

    private static string Run(string script, string displayName, string displayVersion)
    {
        using var ps = PowerShell.Create(InitialSessionState.CreateDefault2());
        ps.AddScript($$"""
            function Get-ItemProperty { [pscustomobject]@{ DisplayName = {{Ps.SingleQuote(displayName)}}; Publisher = ''; DisplayVersion = {{Ps.SingleQuote(displayVersion)}} } }
            """).Invoke();
        ps.Commands.Clear();
        ps.AddScript(script);
        return string.Join('\n', ps.Invoke().Where(o => o is not null));
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegSetValueExW(IntPtr key, string name, int reserved, int type, byte[] data, int size);

    [Fact]
    public async Task ADamagedValueInAnotherAppsEntryDoesNotHideTheApp()
    {
        // Some installers write an eight-byte REG_DWORD, which stops Windows PowerShell reading all values of every entry.
        var root = @"Software\PackwrightTests_" + Guid.NewGuid().ToString("N");
        try
        {
            using (var app = Registry.CurrentUser.CreateSubKey(root + @"\App"))
            {
                app.SetValue("DisplayName", "Contoso Agent");
                app.SetValue("DisplayVersion", "2.4.1");
            }

            using (var damaged = Registry.CurrentUser.CreateSubKey(root + @"\Damaged"))
            {
                damaged.SetValue("DisplayName", "Other app");
                Assert.Equal(0, RegSetValueExW(damaged.Handle.DangerousGetHandle(), "NoModify", 0, 4, new byte[8], 8));
            }

            var rule = new DetectionRule { Kind = DetectionKind.UninstallEntry, DisplayName = "Contoso Agent*", MinimumVersion = "2.4" };
            var script = DetectionScriptGenerator.UninstallEntryScript(rule).Replace(@"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*", $@"HKCU:\{root}\*");
            Assert.Contains(root, script);
            var file = Path.Combine(TestPaths.NewTempDirectory(), "Detection.ps1");
            File.WriteAllText(file, script, new UTF8Encoding(true));
            using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
            {
                ArgumentList = { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", file },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            var error = process.StandardError.ReadToEndAsync();
            var output = await process.StandardOutput.ReadToEndAsync();
            Assert.True(process.WaitForExit(30_000), "Windows PowerShell timed out.");

            // Intune needs exit code 0, something on STDOUT and nothing on STDERR.
            Assert.Equal(0, process.ExitCode);
            Assert.Contains("Detected Contoso Agent 2.4.1", output);
            Assert.Empty(await error);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(root, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void ProjectsKeepTheCataloguesInstalledAppsVersion()
    {
        var project = Exe();
        project.Files[0].Analysis!.Winget = new WingetFinding { Found = true, DisplayVersion = "5.2.0.417" };
        Assert.Equal("5.2.0.417", ProjectSerializer.Snapshot(project).Files[0].Analysis!.Winget!.DisplayVersion);
    }
}
