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
        ? Regex.IsMatch(installed, RemovalPlan.WildcardToRegex(step.Get("Name")), RegexOptions.IgnoreCase)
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
        Assert.DoesNotContain(RemovalPlan.For(project).Names, n => Regex.IsMatch("Microsoft .NET SDK 9.0.102 (x64)", n.Pattern, RegexOptions.IgnoreCase));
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
    [InlineData("Contoso Agent 2.4.1-beta Tools", "2.4.1", "Contoso Agent*")]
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
        })
        {
            var project = Project(Analysis(name, version, declared: true));
            project.Files[0].Analysis!.Reader = 1;
            project.Detection.Rules[0].DisplayName = earlier;
            var saved = ProjectSerializer.Deserialize(ProjectSerializer.Serialize(project));
            Assert.True(DetectionSuggestions.HasDefaultRule(saved));

            // The same text in a project this release read is someone's own choice.
            saved.Files[0].Analysis!.Reader = InstallerAnalysis.CurrentReader;
            Assert.False(DetectionSuggestions.HasDefaultRule(saved));
        }
    }
}