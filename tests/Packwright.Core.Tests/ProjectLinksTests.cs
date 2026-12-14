using Packwright.Core.Models;
using Packwright.Core.Serialization;

namespace Packwright.Core.Tests;

public class ProjectLinksTests
{
    [Fact]
    public void ClearingAndRetypingDetailsKeepsTheGeneratedDetectionAndUninstallNamesTogether()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var rule = Assert.Single(project.Detection.Rules);
        var uninstall = Assert.Single(project.Uninstall.Main);
        var bare = new Step("uninstall-app") { Values = { ["Name"] = "Notes" } };
        project.Uninstall.Main.Add(bare);

        Rename(project, "");
        Assert.Equal("Fabrikam Notes*", rule.DisplayName);
        Rename(project, "N");
        Rename(project, "Notes Pro");
        Assert.Equal("Fabrikam Notes Pro*", rule.DisplayName);
        Assert.Equal("Fabrikam Notes Pro", uninstall.Get("Name"));
        Assert.Equal("Notes Pro", bare.Get("Name"));

        ChangeVendor(project, "");
        Assert.Equal("Notes Pro*", rule.DisplayName);
        Rename(project, "Editor");
        ChangeVendor(project, "C");
        ChangeVendor(project, "Contoso");
        Assert.Equal("Contoso Editor*", rule.DisplayName);
        Assert.Equal("Contoso Editor", uninstall.Get("Name"));
        Assert.Equal("Editor", bare.Get("Name"));
    }

    [Fact]
    public void EditingANameWhileTheApplicationFieldsAreBlankBreaksTheLink()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var rule = Assert.Single(project.Detection.Rules);
        var uninstall = Assert.Single(project.Uninstall.Main);
        var differentName = new DetectionRule { Kind = DetectionKind.UninstallEntry, DisplayName = "Fabrikam Editor*" };
        var differentVendor = new DetectionRule { Kind = DetectionKind.UninstallEntry, DisplayName = "Other Notes*" };
        project.Detection.Rules.Add(differentName);
        project.Detection.Rules.Add(differentVendor);

        ChangeVendor(project, "");
        Rename(project, "");
        rule.DisplayName = "Enterprise app*";
        uninstall.Set("Name", "Enterprise app");
        Rename(project, "Notes Pro");
        ChangeVendor(project, "Contoso");

        Assert.Equal("Enterprise app*", rule.DisplayName);
        Assert.Equal("Enterprise app", uninstall.Get("Name"));
        Assert.Equal("Fabrikam Editor*", differentName.DisplayName);
        Assert.Equal("Other Notes*", differentVendor.DisplayName);
    }

    [Fact]
    public void RetypingTheVersionOnlyRestoresTheFiltersThatFollowedTheOldVersion()
    {
        var project = ProjectFactory.CreateFromInstaller(TestPaths.NsisExe);
        var entry = Assert.Single(project.Detection.Rules);
        var version = project.App.Version;
        var file = new DetectionRule { Kind = DetectionKind.File, FileType = FileDetectionType.Version, Value = version };
        var registry = new DetectionRule { Kind = DetectionKind.Registry, RegistryType = RegistryDetectionType.Version, Value = version };
        var msi = new DetectionRule { Kind = DetectionKind.Msi, CheckProductVersion = true, ProductVersion = version };
        var blank = new DetectionRule { Kind = DetectionKind.UninstallEntry };
        var custom = new DetectionRule { Kind = DetectionKind.UninstallEntry, MinimumVersion = "1.5" };
        project.Detection.Rules = [entry, file, registry, msi, blank, custom];

        ChangeVersion(project, "");
        Assert.Empty(entry.MinimumVersion);
        var reopened = ProjectSerializer.Snapshot(project);
        ChangeVersion(reopened, "8.0");
        Assert.Empty(reopened.Detection.Rules[0].MinimumVersion);
        ChangeVersion(project, "6");
        ChangeVersion(project, "6.1");

        Assert.Equal("6.1", entry.MinimumVersion);
        Assert.Equal("6.1", file.Value);
        Assert.Equal("6.1", registry.Value);
        Assert.Equal("6.1", msi.ProductVersion);
        Assert.Empty(blank.MinimumVersion);
        Assert.Equal("1.5", custom.MinimumVersion);

        ChangeVersion(project, "");
        entry.MinimumVersion = "2.0";
        ChangeVersion(project, "7.0");
        Assert.Equal("2.0", entry.MinimumVersion);
    }

    private static void Rename(PackageProject project, string name)
    {
        var old = project.App.Name;
        project.App.Name = name;
        ProjectLinks.Follow(project, nameof(AppInfo.Name), old, name);
    }

    private static void ChangeVendor(PackageProject project, string vendor)
    {
        var old = project.App.Vendor;
        project.App.Vendor = vendor;
        ProjectLinks.Follow(project, nameof(AppInfo.Vendor), old, vendor);
    }

    private static void ChangeVersion(PackageProject project, string version)
    {
        var old = project.App.Version;
        project.App.Version = version;
        ProjectLinks.Follow(project, nameof(AppInfo.Version), old, version);
    }
}
