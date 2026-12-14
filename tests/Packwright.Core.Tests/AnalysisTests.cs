using Packwright.Core.Analysis;
using Packwright.Core.Models;

namespace Packwright.Core.Tests;

public class AnalysisTests
{
    [Fact]
    public void MsiReaderReadsPropertiesAndSummary()
    {
        var msi = MsiReader.Open(TestPaths.Msi);

        Assert.Equal("{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}", msi.Get("ProductCode"));
        Assert.Equal("{1A2B3C4D-5E6F-4A8B-9C0D-1E2F3A4B5C6D}", msi.Get("UpgradeCode"));
        Assert.Equal("Contoso Agent 2.4.1 (x64)", msi.Get("ProductName"));
        Assert.Equal("2.4.1", msi.Get("ProductVersion"));
        Assert.Equal("Contoso Ltd.", msi.Get("Manufacturer"));
        Assert.Equal("https://contoso.example/agent", msi.Get("ARPURLINFOABOUT"));
        Assert.Equal("x64;1033", msi.Template);
        Assert.Contains("Property", msi.Tables);
    }

    [Fact]
    public void MsiAnalysisDescribesTheInstaller()
    {
        var a = InstallerAnalyzer.Analyze(TestPaths.Msi);

        Assert.Equal(InstallerKind.Msi, a.Kind);
        Assert.Equal("x64", a.Architecture);
        Assert.Equal("EN", a.Language);
        Assert.Equal("2.4.1", a.BestVersion);
        Assert.Equal("Contoso Ltd.", a.BestPublisher);
        Assert.Equal("{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}", a.ProductCode);
    }

    [Fact]
    public void SquirrelDefaultsToTheSignedInUserWithUserDetection()
    {
        var path = Path.Combine(TestPaths.NewTempDirectory(), "NotesSetup.exe");
        File.WriteAllText(path, "SquirrelSetup");
        var project = ProjectFactory.CreateFromInstaller(path);

        Assert.Equal(InstallerFramework.Squirrel, project.Files[0].Analysis!.Framework);
        Assert.Equal("user", project.Intune.InstallExperience);
        Assert.False(project.App.RequireAdmin);
        Assert.Contains("HKCU:", Generation.DetectionScriptGenerator.ForProject(project));
    }

    [Theory]
    [InlineData("arm64", "arm64")]
    [InlineData("x86", "x64")]
    public void NativeArm64InstallersTargetArm64ButX86StubsDoNotLimitThePayload(string stub, string target)
    {
        var project = ProjectFactory.CreateEmpty();
        var analysis = InstallerAnalyzer.Analyze(TestPaths.NsisExe);
        analysis.Architecture = stub;
        ProjectFactory.AddInstaller(project, TestPaths.NsisExe, analysis, populateMetadata: true);
        Assert.Equal(target, project.App.Architecture);
        Assert.Equal(target, project.Detection.Requirements.Architecture);
    }

    [Fact]
    public void NsisInstallerIsRecognised()
    {
        var a = InstallerAnalyzer.Analyze(TestPaths.NsisExe);

        Assert.Equal(InstallerKind.Exe, a.Kind);
        Assert.Equal(InstallerFramework.Nsis, a.Framework);
        Assert.Equal("/S", a.SilentInstallArgs);
        Assert.Equal("Fabrikam Notes", a.BestName);
        Assert.Equal("5.2.0", a.BestVersion);
        Assert.Equal("Fabrikam, Inc.", a.BestPublisher);
    }

    [Fact]
    public void PeInfoReadsVersionResources()
    {
        var pe = PeInfo.TryRead(TestPaths.NsisExe);

        Assert.NotNull(pe);
        Assert.Equal("Fabrikam Notes", pe!.Get("ProductName"));
        Assert.Equal(new Version(5, 2, 0, 0), pe.FileVersion);
        Assert.True(pe.OverlayOffset > 0);
        Assert.False(pe.IsDotNet);
    }

    [Fact]
    public void PeInfoRecognisesManagedAssemblies()
    {
        var pe = PeInfo.TryRead(typeof(PeInfo).Assembly.Location);
        Assert.NotNull(pe);
        Assert.True(pe!.IsDotNet);
    }

    [Fact]
    public void ProjectFromMsiHasStepsDetectionAndMetadata()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.Msi, "Jordan", "Contoso IT");

        Assert.Equal("Contoso", project.App.Vendor);
        Assert.Equal("Agent", project.App.Name);
        Assert.Equal("2.4.1", project.App.Version);
        Assert.Equal("x64", project.App.Architecture);
        Assert.Contains(project.Install.Main, s => s.Type == "msi" && s.Get("FilePath") == "ContosoAgent-2.4.1-x64.msi");
        Assert.Contains(project.Uninstall.Main, s => s.Type == "msi" && s.Get("Action") == "Uninstall");
        var rule = Assert.Single(project.Detection.Rules);
        Assert.Equal(DetectionKind.Msi, rule.Kind);
        Assert.Equal("{6F1D2B3A-4C5D-4E6F-8A9B-0C1D2E3F4A5B}", rule.ProductCode);
    }

    [Fact]
    public void ProjectFromExeUsesSilentSwitchesAndUninstallEntryDetection()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);

        Assert.Equal("Fabrikam", project.App.Vendor);
        Assert.Equal("Notes", project.App.Name);
        var install = Assert.Single(project.Install.Main);
        Assert.Equal("exe", install.Type);
        Assert.Equal("/S", install.Get("ArgumentList"));
        var uninstall = Assert.Single(project.Uninstall.Main);
        Assert.Equal("uninstall-app", uninstall.Type);
        Assert.Equal("Fabrikam Notes", uninstall.Get("Name"));
        var rule = Assert.Single(project.Detection.Rules);
        Assert.Equal(DetectionKind.UninstallEntry, rule.Kind);
        Assert.Equal("Fabrikam Notes*", rule.DisplayName);
    }

    [Theory]
    [InlineData("Contoso Ltd.", "Contoso")]
    [InlineData("Fabrikam, Inc.", "Fabrikam")]
    [InlineData("Northwind Traders GmbH", "Northwind Traders")]
    public void VendorNamesAreCleaned(string input, string expected) => Assert.Equal(expected, ProjectFactory.CleanVendor(input));

    [Theory]
    [InlineData("Contoso Agent 2.4.1 (x64)", "Contoso", "2.4.1", "Agent")]
    [InlineData("Contoso Agent 2.4.1 (x64)", "", "2.4.1", "Contoso Agent")]
    [InlineData("Fabrikam Notes Setup", "Fabrikam", "5.2.0", "Notes")]
    [InlineData("Northwind Viewer v3.1", "", "3.1", "Northwind Viewer")]
    public void ProductNamesAreCleaned(string name, string vendor, string version, string expected) =>
        Assert.Equal(expected, ProjectFactory.CleanProductName(name, vendor, version));
}
