namespace Packwright.Core.Packaging;

/// <summary>What a Windows Sandbox run found out about the sandbox before running the package.</summary>
public sealed class SandboxInfo
{
    /// <summary>Windows version and build the sandbox reports, such as "24H2, build 26100.4652".</summary>
    public string Windows { get; set; } = string.Empty;

    /// <summary>
    /// Windows version and build of the PC that ran the sandbox when Packwright wrote the run, such as
    /// "26H2, build 26300.4652". Empty in runs from earlier versions of Packwright.
    /// </summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>The PC's Windows recorded with the run, or else the Windows this PC runs now.</summary>
    private WindowsBuild? PcBuild(WindowsBuild? thisPc) => WindowsBuild.Parse(Host) ?? thisPc;

    /// <summary>Which Windows the sandbox ran, for one line.</summary>
    public string WindowsShortText(WindowsBuild? thisPc) =>
        WindowsBuild.Parse(Windows) is { } sandbox ? WindowsBuild.DescribeShort(sandbox, PcBuild(thisPc)) : Windows;
}
