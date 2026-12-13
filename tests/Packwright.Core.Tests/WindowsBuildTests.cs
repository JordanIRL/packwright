using Packwright.Core.Packaging;
using Xunit;

namespace Packwright.Core.Tests;

public class WindowsBuildTests
{
    [Theory]
    [InlineData("24H2, build 26100.10253", "24H2", 26100, 10253)]
    [InlineData("26H2, build 26300.10253", "26H2", 26300, 10253)]
    [InlineData("build 22631.4890", "", 22631, 4890)]
    [InlineData(" 23H2 , Build 22631.4890", "23H2", 22631, 4890)]
    public void ReadsTheSavedForm(string text, string release, int build, int revision)
    {
        var parsed = WindowsBuild.Parse(text);

        Assert.Equal(new WindowsBuild(release, build, revision), parsed);
        Assert.Equal(parsed, WindowsBuild.Parse(parsed!.ToString()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Microsoft Windows 11 Enterprise 10.0.26100")]
    [InlineData("24H2")]
    public void IgnoresTextWithoutABuild(string text) => Assert.Null(WindowsBuild.Parse(text));

    [Fact]
    public void ExplainsWhyTheSandboxReportsTheBaseRelease()
    {
        var sandbox = new SandboxInfo { Windows = "24H2, build 26100.10253", Host = "26H2, build 26300.10253" };

        var text = sandbox.WindowsText(thisPc: null);

        Assert.StartsWith("This PC runs Windows 11 26H2 (build 26300.10253).", text);
        Assert.Contains("enablement package that turns 24H2 into 26H2, so it reports 24H2 (build 26100.10253)", text);
        Assert.Equal("Windows 11 26H2 (the sandbox reports 24H2, build 26100.10253)", sandbox.WindowsShortText(thisPc: null));
    }

    [Fact]
    public void UsesThisPcWhenTheRunDidNotRecordIt()
    {
        var sandbox = new SandboxInfo { Windows = "24H2, build 26100.10253" };
        var pc = new WindowsBuild("25H2", 26200, 10253);

        Assert.StartsWith("This PC runs Windows 11 25H2", sandbox.WindowsText(pc));
        Assert.Equal("Windows Sandbox reports Windows 11 24H2, build 26100.10253.", sandbox.WindowsText(null));
        Assert.Equal("Windows 11 24H2, build 26100.10253", sandbox.WindowsShortText(null));
    }

    [Fact]
    public void SaysWhenTheSandboxMatchesThePc()
    {
        var sandbox = new SandboxInfo { Windows = "24H2, build 26100.10253", Host = "24H2, build 26100.10253" };

        Assert.Equal("Windows 11 24H2, build 26100.10253, the same as this PC.", sandbox.WindowsText(null));
    }

    [Fact]
    public void DoesNotBlameTheEnablementPackageWhenTheUpdatesDiffer()
    {
        var sandbox = new SandboxInfo { Windows = "24H2, build 26100.10253" };
        var updatedSince = new WindowsBuild("26H2", 26300, 10400);

        var text = sandbox.WindowsText(updatedSince);

        Assert.DoesNotContain("enablement", text);
        Assert.Equal("Windows Sandbox reports Windows 11 24H2, build 26100.10253. This PC runs Windows 11 26H2, build 26300.10400.", text);
        Assert.Equal("Windows 11 24H2, build 26100.10253", sandbox.WindowsShortText(updatedSince));
    }

    [Fact]
    public void KeepsOlderReportTextItCannotRead()
    {
        var report = new TestReport { Windows = "Microsoft Windows 11 Enterprise 10.0.26100" };

        Assert.Equal("Microsoft Windows 11 Enterprise 10.0.26100", report.WindowsText);
        Assert.Equal("Windows Microsoft Windows 11 Enterprise 10.0.26100.", new SandboxInfo { Windows = "Microsoft Windows 11 Enterprise 10.0.26100" }.WindowsText(null));
    }

    [Fact]
    public void SandboxRunsRecordThePcWindows()
    {
        Assert.Contains("[System.String]$HostWindows = ''", SandboxPrep.Script);
        Assert.Contains("host = [System.String]$HostWindows", SandboxPrep.Script);
        Assert.Contains("Initialize-Sandbox -HostWindows ([System.String]$config.hostWindows)", SwitchProbe.Script);
        Assert.Contains("Initialize-Sandbox -HostWindows ([System.String]$config.hostWindows)", SandboxConfig.RunnerScript);
        Assert.Contains("\"hostWindows\"", SandboxConfig.TestConfigJson(new Models.PackageProject()));
    }
}
