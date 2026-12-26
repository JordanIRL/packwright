using System.Text.RegularExpressions;
using Packwright.Core.Analysis;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.Core.Tests;

/// <summary>
/// Shared runtimes stay on a PC side by side, and other apps need the copies a package doesn't bring. None of what
/// Packwright fills in may find, uninstall or count one of those.
/// </summary>
public class SharedRuntimeTests
{
    private const string Desktop8 = "Microsoft Windows Desktop Runtime - 8.0.12 (x64)";

    /// <summary>What a PC can have beside the package's own runtime.</summary>
    private static readonly string[] Others =
    [
        "Microsoft Windows Desktop Runtime - 6.0.36 (x64)", "Microsoft Windows Desktop Runtime - 8.0.12 (x86)", "Microsoft Windows Desktop Runtime - 9.0.1 (x64)",
        "Microsoft Windows Desktop Runtime - 10.0.1 (x64)", "Microsoft .NET Runtime - 6.0.36 (x64)", "Microsoft .NET Runtime - 9.0.1 (x64)",
        "Microsoft ASP.NET Core 6.0.36 - Shared Framework (x64)", "Microsoft ASP.NET Core 9.0.1 - Shared Framework (x64)", "Microsoft .NET 6.0.36 - Windows Server Hosting",
        "Microsoft .NET SDK 9.0.102 (x64)", "Microsoft Visual C++ 2015-2022 Redistributable (x86) - 14.42.34433", "Microsoft Visual C++ 2013 Redistributable (x64) - 12.0.40664",
        "Contoso Agent 2.4.1",
    ];

    private static InstallerAnalysis Analysis(string name, string version, bool declared) => new()
    {
        Kind = InstallerKind.Exe, Framework = InstallerFramework.WixBurn, FileName = "runtime.exe", ProductName = name, ProductVersion = version,
        Manufacturer = "Microsoft Corporation", SilentUninstallArgs = "/uninstall /quiet /norestart", Reader = InstallerAnalysis.CurrentReader,
        Entry = declared ? new DeclaredEntry { DisplayName = name, DisplayVersion = version, Publisher = "Microsoft Corporation", Source = "its manifest" } : null,
    };

    private static PackageProject Project(InstallerAnalysis analysis)
    {
        KnownInstallers.Apply(analysis);
        var project = ProjectFactory.CreateEmpty();
        ProjectFactory.AddInstaller(project, @"C:\Installers\" + analysis.FileName, analysis, populateMetadata: true);
        return project;
    }

    /// <summary>What the toolkit's Get-ADTApplication finds for the step: the name anywhere, or as a wildcard.</summary>
    private static bool Uninstalls(Step step, string installed) => step.Get("NameMatch") == "Wildcard"
        ? new System.Management.Automation.WildcardPattern(step.Get("Name"), System.Management.Automation.WildcardOptions.IgnoreCase).IsMatch(installed)
        : installed.Contains(step.Get("Name"), StringComparison.OrdinalIgnoreCase);

    private static bool Detects(DetectionRule rule, string installed) => Regex.IsMatch(installed, RemovalPlan.WildcardToRegex(rule.DisplayName), RegexOptions.IgnoreCase);

    public static TheoryData<string, string, string, string> Runtimes => new()
    {
        { Desktop8, "8.0.12.34302", "Microsoft Windows Desktop Runtime - 8.0.17 (x64)", "Microsoft Windows Desktop Runtime - 8.0" },
        { "Microsoft Windows Desktop Runtime 8.0.12 (x64)", "8.0.12.34302", "Microsoft Windows Desktop Runtime 8.0.17 (x64)", "Microsoft Windows Desktop Runtime 8.0" },
        { "Microsoft .NET Runtime - 8.0.12 (x64)", "8.0.12.34302", "Microsoft .NET Runtime - 8.0.17 (x64)", ".NET Runtime - 8.0" },
        { "Microsoft ASP.NET Core 8.0.12 - Shared Framework (x64)", "8.0.12.24603", "Microsoft ASP.NET Core 8.0.17 - Shared Framework (x64)", "ASP.NET Core 8.0 - Shared Framework" },
        { "Microsoft .NET 8.0.12 - Windows Server Hosting", "8.0.12.24603", "Microsoft .NET 8.0.17 - Windows Server Hosting", ".NET 8.0 - Windows Server Hosting" },
        { "Microsoft Visual C++ 2015-2022 Redistributable (x64) - 14.42.34433", "14.42.34433.0", "Microsoft Visual C++ 2015-2022 Redistributable (x64) - 14.44.35211", "Visual C++ 2015-2022 Redistributable" },
    };

    [Theory]
    [MemberData(nameof(Runtimes))]
    public void ARuntimePackageOnlyFindsItsOwnSeriesAndKindOfProcessor(string name, string version, string next, string title)
    {
        foreach (var declared in new[] { true, false })
        {
            var project = Project(Analysis(name, version, declared));
            Assert.Equal(title, project.App.Name);
            var step = Assert.Single(project.Uninstall.Main);
            var rule = Assert.Single(project.Detection.Rules);
            project.Upgrade.Older = OlderVersionAction.Remove;
            var upgrade = UpgradePlan.For(project).App;
            var removal = RemovalPlan.For(project);
            Assert.True(upgrade.CanIdentify);

            // The next patch replaces this one, so both count as the same runtime.
            foreach (var own in new[] { name, next })
            {
                Assert.True(Uninstalls(step, own), $"{step.Get("Name")} doesn't uninstall {own}");
                Assert.True(Detects(rule, own), $"{rule.DisplayName} doesn't find {own}");
                Assert.True(upgrade.Matches(own, "Microsoft Corporation"), $"{upgrade.NamePattern} doesn't match {own}");
                Assert.Contains(removal.Names, n => Regex.IsMatch(own, n.Pattern, RegexOptions.IgnoreCase));
            }

            foreach (var other in Others)
            {
                Assert.False(Uninstalls(step, other), $"{step.Get("Name")} uninstalls {other}");
                Assert.False(Detects(rule, other), $"{rule.DisplayName} finds {other}");
                Assert.False(upgrade.Matches(other, "Microsoft Corporation"), $"{upgrade.NamePattern} matches {other}");
                Assert.DoesNotContain(removal.Names, n => Regex.IsMatch(other, n.Pattern, RegexOptions.IgnoreCase));
            }

            Assert.All(removal.Names, n => Assert.Equal("/uninstall /quiet /norestart", n.Arguments));
            Assert.DoesNotContain(ProjectValidator.Validate(project, checkFilesOnDisk: false), i => i.Severity == IssueSeverity.Error);
        }
    }

    [Fact]
    public void AnSdkIsOnlyTheOneItsNameSays()
    {
        // Its version is numbered in another way than its name, and 8.0.1 and 8.0.4 releases are installed side by side.
        var project = Project(Analysis("Microsoft .NET SDK 8.0.404 (x64)", "8.4.424.53007", declared: true));
        Assert.Equal(("Microsoft .NET SDK 8.0.404 (x64)", ""), (project.Uninstall.Main[0].Get("Name"), project.Uninstall.Main[0].Get("NameMatch")));
        Assert.Equal("Microsoft .NET SDK 8.0.404 (x64)*", project.Detection.Rules[0].DisplayName);
        project.Upgrade.Older = OlderVersionAction.Remove;
        foreach (var other in new[] { "Microsoft .NET SDK 9.0.102 (x64)", "Microsoft .NET SDK 8.0.112 (x64)", "Microsoft .NET SDK 8.0.404 (x86)" })
        {
            Assert.DoesNotContain(RemovalPlan.For(project).Names, n => Regex.IsMatch(other, n.Pattern, RegexOptions.IgnoreCase));
            Assert.False(UpgradePlan.For(project).App.Matches(other, "Microsoft Corporation"));
        }

        Assert.True(UpgradePlan.For(project).App.Matches("Microsoft .NET SDK 8.0.401 (x64)", "Microsoft Corporation"));
    }

    [Fact]
    public void ARuntimeWhoseNameLeavesOutItsVersionStillKeepsToItsSeries()
    {
        var project = Project(Analysis("Microsoft .NET Runtime", "8.0.12.34302", declared: false));
        Assert.False(Uninstalls(project.Uninstall.Main[0], "Microsoft .NET Runtime - 9.0.1 (x64)"));
        Assert.True(Uninstalls(project.Uninstall.Main[0], "Microsoft .NET Runtime - 8.0.12 (x64)"));
        Assert.False(Detects(project.Detection.Rules[0], "Microsoft .NET Runtime - 9.0.1 (x64)"));
        Assert.True(Detects(project.Detection.Rules[0], "Microsoft .NET Runtime - 8.0.12 (x64)"));
    }

    [Theory]
    [InlineData("Contoso 2.4 Tools", "2.4.0", "Contoso * Tools*")]
    [InlineData("Contoso 2.4.1 Agent Console (x64)", "2.4.1", "Contoso * Agent Console (x64)*")]
    [InlineData("Contoso Agent 2.4.1 LTS", "2.4.1", "Contoso Agent*")]
    [InlineData("Contoso Agent 2.4.1 build 77", "2.4.1", "Contoso Agent*")]
    [InlineData("Contoso Agent 2.4.1 en-US", "2.4.1", "Contoso Agent*")]
    [InlineData("Contoso Agent 2.4.1 (x64 en-US)", "2.4.1", "Contoso Agent*")]
    [InlineData("Contoso Agent 2.4.1-beta Tools", "2.4.1", "Contoso Agent * Tools*")]
    [InlineData("Contoso 1.1.1w Light (64-bit)", "1.1.1w", "Contoso * Light (64-bit)*")]
    [InlineData("Contoso Studio 2.4 Pack (German)", "2.4", "Contoso Studio * Pack (German)*")]
    [InlineData("Contoso Agent 2.4.1 Console (build 77)", "2.4.1", "Contoso Agent * Console*")]
    [InlineData("Contoso Agent 2.4.1 Console (x64 en-US)", "2.4.1", "Contoso Agent * Console (x64 en-US)*")]
    [InlineData("Contoso Maps 3.34.12 'Prizren'", "3.34.12", "Contoso Maps*")]
    public void WordsAfterTheVersionStayWhenTheySayWhichAppItIs(string name, string version, string expected)
    {
        Assert.Equal(expected, InstalledAppNames.DetectionName(name, version));
        var rule = new DetectionRule { DisplayName = expected };
        Assert.True(Detects(rule, name));
        if (expected.Contains("* ", StringComparison.Ordinal))
        {
            Assert.False(Detects(rule, "Contoso Drive 9.9"));
        }
    }

    [Fact]
    public void ARuleAnEarlierReleaseFilledInIsStillKnownAsItsOwn()
    {
        foreach (var (name, version, earlier) in new[]
        {
            (Desktop8, "8.0.12.34302", "Microsoft Windows Desktop Runtime*"),
            ("Contoso 2.4 Tools", "2.4.0", "Contoso*"),
            ("", "", ""),
        })
        {
            // The last one had only the name in the file to go by.
            var project = name.Length > 0 ? Project(Analysis(name, version, declared: true)) : Project(Analysis(Desktop8, "8.0.12.34302", declared: false));
            project.Files[0].Analysis!.Reader = 1;
            project.Detection.Rules[0].DisplayName = earlier.Length > 0 ? earlier : "Microsoft Windows Desktop Runtime*";
            var saved = ProjectSerializer.Deserialize(ProjectSerializer.Serialize(project));
            Assert.True(DetectionSuggestions.HasDefaultRule(saved));

            // The same text in a project this release read is someone's own choice.
            saved.Files[0].Analysis!.Reader = InstallerAnalysis.CurrentReader;
            Assert.False(DetectionSuggestions.HasDefaultRule(saved));
        }
    }

    [Theory]
    [InlineData("Microsoft Visual C++ 2008 Redistributable - x64 9.0.30729.6161", "9.0.30729.6161", "Microsoft Visual C++ 2008 Redistributable - x86 9.0.30729.6161")]
    [InlineData("Microsoft Visual C++ 2013 Redistributable (x64) - 12.0.40664", "12.0.40664.0", "Microsoft Visual C++ 2013 Redistributable (x86) - 12.0.40664")]
    [InlineData("Microsoft Visual C++ v14 Redistributable (x64) - 14.50.35719", "14.50.35719.0", "Microsoft Visual C++ v14 Redistributable (x86) - 14.50.35719")]
    public void EveryVisualCIsFoundByItsOwnName(string name, string version, string other)
    {
        foreach (var match in new[] { "", "Exact", "Contains", "Wildcard", "Detection" })
        {
            var pattern = RemovalPlan.ProductPattern("Microsoft", name, match, version);
            Assert.Matches(pattern, name);
            Assert.DoesNotMatch(pattern, other);
        }

        var project = Project(Analysis(name, version, declared: true));
        Assert.True(Uninstalls(project.Uninstall.Main[0], name));
        Assert.False(Uninstalls(project.Uninstall.Main[0], other));
    }

    [Theory]
    [InlineData("Contoso Agent 2.4 for Windows", "Contoso Agent 2.3 for Windows", "Contoso Agent Manager 1.0 for Windows")]
    [InlineData("Contoso 2.4 Tools", "Contoso 2.3.1 Tools", "Contoso Agent Tools")]
    [InlineData("Contoso v2.4 Tools", "Contoso v2.3 Tools", "Contoso Viewer Tools")]
    [InlineData("Contoso 2.4 Tools (x64)", "Contoso 2.3 Tools (x64)", "Contoso 2.4 Toolset (x64)")]
    public void OnlyAVersionFitsTheGapInAName(string name, string older, string other)
    {
        foreach (var declared in new[] { true, false })
        {
            var project = Project(Analysis(name, "2.4.0", declared));
            project.Upgrade.Older = OlderVersionAction.Remove;
            var step = project.Uninstall.Main[0];
            var upgrade = UpgradePlan.For(project).App;
            var removal = RemovalPlan.For(project);
            foreach (var own in new[] { name, older })
            {
                Assert.True(Uninstalls(step, own), $"{step.Get("Name")} doesn't uninstall {own}");
                Assert.True(upgrade.Matches(own, "Microsoft Corporation"), $"{upgrade.NamePattern} doesn't match {own}");
                Assert.Contains(removal.Names, n => Regex.IsMatch(own, n.Pattern, RegexOptions.IgnoreCase));
            }

            Assert.True(Detects(project.Detection.Rules[0], name));
            Assert.False(Uninstalls(step, other), $"{step.Get("Name")} uninstalls {other}");
            Assert.False(upgrade.Matches(other, "Microsoft Corporation"), $"{upgrade.NamePattern} matches {other}");
            Assert.DoesNotContain(removal.Names, n => Regex.IsMatch(other, n.Pattern, RegexOptions.IgnoreCase));
            Assert.All(removal.Names, n => Assert.Equal("/uninstall /quiet /norestart", n.Arguments));
            Assert.DoesNotContain('*', upgrade.Label);
            Assert.DoesNotContain('[', upgrade.Label);
        }
    }

    /// <summary>Names as Installed apps shows them, with their version, the next one, and a copy that isn't the same app.</summary>
    public static TheoryData<string, string, string, string> Names => new()
    {
        { "Contoso Agent 2.4.1", "2.4.1", "Contoso Agent 2.5.0", "Contoso Agent Manager 2.4.1" },
        { "Contoso 1.1.1w Light (64-bit)", "1.1.1w", "Contoso 1.1.1x Light (64-bit)", "Contoso 1.1.1w (64-bit)" },
        { "Contoso 2.4b Studio Tools", "2.4b", "Contoso 2.5 Studio Tools", "Contoso Agent Studio Tools" },
        { "Contoso 2.4.1_3 Studio", "2.4.1_3", "Contoso 2.4.2 Studio", "Contoso Agent Studio" },
        { "Contoso 10.0 SP1 Tools", "10.0", "Contoso 10.0 SP1 Tools", "Contoso Agent Tools" },
        { "Contoso R5 Tools", "R5", "Contoso R6 Tools", "Contoso Remote Tools" },
        { "Contoso v2.4 Tools", "2.4", "Contoso v2.5 Tools", "Contoso Viewer Tools" },
        { "Contoso Agent 2.4.1 Console (build 77)", "2.4.1", "Contoso Agent 2.4.2 Console (build 81)", "Contoso Agent Web Console (build 77)" },
        { "Contoso Agent 2.4.1 Console (beta)", "2.4.1", "Contoso Agent 2.4.2 Console", "Contoso Agent Web Console" },
        { "Contoso Maps 3.34.12 'Prizren'", "3.34.12", "Contoso Maps 3.40.1 'Bratislava'", "Contoso Maps Server 3.34.12" },
        { "Contoso JDK 17.44.15 (17.0.8), 64-bit", "17.44.15", "Contoso JDK 17.44.16 (17.0.8), 64-bit", "Contoso JDK 21.38.21 (21.0.5), 64-bit" },
        { "Contoso Image 7.1.1 Studio (64-bit) (2026-11-17)", "7.1.1", "Contoso Image 7.1.2 Studio (64-bit) (2026-12-08)", "Contoso Image 7.1.1 Studio (32-bit) (2026-11-17)" },
        { "Contoso 2.4 Studio (German)", "2.4", "Contoso 2.5 Studio (German)", "Contoso 2.3 Studio (French)" },
        { "Contoso 2.4 Studio (Enterprise)", "2.4", "Contoso 2.5 Studio (Enterprise)", "Contoso 2.3 Studio (Community)" },
        { "Contoso Office 24.8 Help Pack (German)", "24.8", "Contoso Office 25.2 Help Pack (German)", "Contoso Office 24.8 Help Pack (French)" },
        { "Contoso Browser (x64 en-US) 133.0", "133.0", "Contoso Browser (x64 en-US) 134.0", "Contoso Mail (x64 en-US) 133.0" },
    };

    [Theory]
    [MemberData(nameof(Names))]
    public void EverythingFilledInFindsTheNameItWasMadeFrom(string name, string version, string next, string other)
    {
        foreach (var declared in new[] { true, false })
        {
            var project = Project(Analysis(name, version, declared));
            project.Upgrade.Older = OlderVersionAction.Remove;
            var (step, rule) = (project.Uninstall.Main[0], project.Detection.Rules[0]);
            var upgrade = UpgradePlan.For(project).App;
            var removal = RemovalPlan.For(project);
            foreach (var own in new[] { name, next })
            {
                Assert.True(Uninstalls(step, own), $"{step.Get("Name")} doesn't uninstall {own}");
                Assert.True(Detects(rule, own), $"{rule.DisplayName} doesn't find {own}");
                Assert.True(upgrade.Matches(own, "Microsoft Corporation"), $"{upgrade.NamePattern} doesn't match {own}");
                Assert.Contains(removal.Names, n => Regex.IsMatch(own, n.Pattern, RegexOptions.IgnoreCase));
            }

            // What uninstalls by itself on a device may never take another app. A name without words after its version finds
            // what contains it, as the toolkit does.
            Assert.False(upgrade.Matches(other, "Microsoft Corporation"), $"{upgrade.NamePattern} matches {other}");
            Assert.DoesNotContain(removal.Names, n => Regex.IsMatch(other, n.Pattern, RegexOptions.IgnoreCase));
            if (step.Get("NameMatch") == "Wildcard" && step.Get("Name").Contains("* ", StringComparison.Ordinal))
            {
                Assert.False(Uninstalls(step, other), $"{step.Get("Name")} uninstalls {other}");
            }

            // The remediation runs the switches the package's uninstall uses.
            Assert.Contains(removal.Names, n => Regex.IsMatch(name, n.Pattern, RegexOptions.IgnoreCase) && n.Arguments == "/uninstall /quiet /norestart");
        }
    }

    [Theory]
    [InlineData("Contoso 2.4 Tools", "2.4", "Contoso * Tools*", "Contoso * Tools*")]
    [InlineData("Contoso Agent 2.4.1 Console (build 77)", "2.4.1", "Contoso Agent * Console (build 77)*", "Contoso Agent * Console (build 77)*")]
    [InlineData("Contoso Maps 3.34.12 'Prizren'", "3.34.12", "Contoso Maps * 'Prizren'*", "Contoso Maps * 'Prizren'*")]
    public void WhatTheReleaseBeforeThisOneFilledInStillFollows(string name, string version, string step, string rule)
    {
        foreach (var declared in new[] { true, false })
        {
            var project = Project(Analysis(name, version, declared));
            var analysis = project.Files[0].Analysis!;
            analysis.Reader = 2;
            project.Uninstall.Main[0].Set("Name", step);
            project.Uninstall.Main[0].Set("NameMatch", "Wildcard");
            project.Detection.Rules[0].DisplayName = rule;
            Assert.Same(project.Uninstall.Main[0], UninstallDefaults.FindUntouched(project, analysis));
            Assert.True(DetectionSuggestions.HasDefaultRule(project));
        }
    }

    [Theory]
    [InlineData("Contoso Paint 2.10.36-1", "2.10.36", "Contoso Paint 2.10.34-2", "Contoso Paint Tools 2.10.34")]
    [InlineData("Contoso SSL 1.1.1w (64-bit)", "1.1.1w", "Contoso SSL 1.1.1u (64-bit)", "Contoso SSL 1.1.1u (32-bit)")]
    [InlineData("Contoso JDK with Hotspot 17.0.9+9 (x64)", "17.0.9.9", "Contoso JDK with Hotspot 17.0.8+7 (x64)", "Contoso JDK with Hotspot 11.0.21+9 (x64)")]
    [InlineData("Contoso Language amd64 lang1.23.4", "1.23.4", "Contoso Language amd64 lang1.22.0", "Contoso Language arm64 lang1.22.0")]
    [InlineData("Contoso Browser 115.9.1 ESR (x64 de)", "115.9.1", "Contoso Browser 115.8.0 ESR (x64 de)", "Contoso Mail 115.8.0 ESR (x64 de)")]
    public void AnUpgradeFindsTheOlderCopyWhateverItsVersionLooksLike(string name, string version, string older, string other)
    {
        foreach (var declared in new[] { true, false })
        {
            var project = Project(Analysis(name, version, declared));
            project.Upgrade.Older = OlderVersionAction.Remove;
            var rule = UpgradePlan.For(project).App;
            Assert.True(rule.Matches(name, "Microsoft Corporation"), rule.NamePattern);
            Assert.True(rule.Matches(older, "Microsoft Corporation"), rule.NamePattern);
            Assert.False(rule.Matches(other, "Microsoft Corporation"), rule.NamePattern);
            Assert.Empty(ScriptAnalyzer.SyntaxErrors(ScriptGenerator.Generate(project)));
        }
    }

    [Fact]
    public void FirefoxIsFoundInEveryLanguage()
    {
        // Its installer only calls itself Firefox. Installed apps shows the language too, and not every one has a country.
        var analysis = new InstallerAnalysis
        {
            Kind = InstallerKind.Exe, Framework = InstallerFramework.SevenZipSfx, FileName = "Firefox Setup 133.0.exe", ProductName = "Firefox", ProductVersion = "133.0",
            CompanyName = "Mozilla", Reader = InstallerAnalysis.CurrentReader,
        };
        var project = Project(analysis);
        project.Upgrade.Older = OlderVersionAction.Remove;
        var (upgrade, removal) = (UpgradePlan.For(project).App, RemovalPlan.For(project));
        foreach (var name in new[] { "Mozilla Firefox (x64 en-US)", "Mozilla Firefox (x64 de)", "Mozilla Firefox (x86 fr)", "Mozilla Firefox ESR (x64 sv-SE)", "Mozilla Firefox 128.5.0 ESR (x64 nl)" })
        {
            Assert.True(upgrade.Matches(name, "Mozilla"), name);
            Assert.True(removal.Names.Any(n => Regex.IsMatch(name, n.Pattern, RegexOptions.IgnoreCase)), name);
        }

        foreach (var name in new[] { "Mozilla Thunderbird (x64 de)", "Mozilla Firefox Developer Edition (x64 de)", "Mozilla Firefox (x64 kiosk)" })
        {
            Assert.False(upgrade.Matches(name, "Mozilla"), name);
            Assert.DoesNotContain(removal.Names, n => Regex.IsMatch(name, n.Pattern, RegexOptions.IgnoreCase));
        }
    }
}