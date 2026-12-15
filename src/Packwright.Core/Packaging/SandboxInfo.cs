using System.Text.Json.Serialization;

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

    public string User { get; set; } = string.Empty;
    public bool IsSandbox { get; set; }
    public bool IsAdmin { get; set; }

    /// <summary>TurnedOff, TurnedOffNotRefreshed, AlreadyOff, NotPresent, NotSandbox or "Failed: reason".</summary>
    public string SmartAppControl { get; set; } = string.Empty;

    /// <summary>TurnedOff, Excluded, AlreadyOff, NotPresent or "Failed: reason": Microsoft Defender's scanning of new files.</summary>
    public string RealtimeScanning { get; set; } = string.Empty;

    /// <summary>Seconds it took to copy the package from the PC into the sandbox, or null when it ran from the PC's folder.</summary>
    public double? PackageCopySeconds { get; set; }

    public bool MsiLogging { get; set; }

    /// <summary>Reachable or "NotReachable: reason".</summary>
    public string Internet { get; set; } = string.Empty;

    /// <summary>Version of the Edge WebView2 Runtime in the sandbox, or empty when it isn't there.</summary>
    public string WebView2 { get; set; } = string.Empty;

    public SandboxSelfTest? SelfTest { get; set; }
}

/// <summary>The small package installed and removed to check that the sandbox can install apps.</summary>
public sealed class SandboxSelfTest
{
    /// <summary>Passed, Slow, Failed, TimedOut, NotRegistered or Missing.</summary>
    public string Outcome { get; set; } = string.Empty;

    public double? InstallSeconds { get; set; }
    public double? UninstallSeconds { get; set; }
    public int? ExitCode { get; set; }
    public string Detail { get; set; } = string.Empty;

    [JsonIgnore] public bool Works => Outcome is "Passed" or "Slow";
}
