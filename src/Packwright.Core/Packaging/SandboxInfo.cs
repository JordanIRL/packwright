using System.Globalization;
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

    /// <summary>Which Windows the sandbox ran, next to the Windows of the PC, in a sentence or three.</summary>
    public string WindowsText(WindowsBuild? thisPc) =>
        WindowsBuild.Parse(Windows) is { } sandbox ? WindowsBuild.Describe(sandbox, PcBuild(thisPc))
        : Windows.Length > 0 ? $"Windows {Windows}."
        : string.Empty;

    /// <summary>Which Windows the sandbox ran, for one line.</summary>
    public string WindowsShortText(WindowsBuild? thisPc) =>
        WindowsBuild.Parse(Windows) is { } sandbox ? WindowsBuild.DescribeShort(sandbox, PcBuild(thisPc)) : Windows;

    public string User { get; set; } = string.Empty;
    public bool IsSandbox { get; set; }
    public bool IsAdmin { get; set; }

    /// <summary>TurnedOff, TurnedOffNotRefreshed, AlreadyOff, NotPresent, NotSandbox or "Failed: reason".</summary>
    public string SmartAppControl { get; set; } = string.Empty;

    public bool MsiLogging { get; set; }

    /// <summary>Reachable or "NotReachable: reason".</summary>
    public string Internet { get; set; } = string.Empty;

    /// <summary>Version of the Edge WebView2 Runtime in the sandbox, or empty when it isn't there.</summary>
    public string WebView2 { get; set; } = string.Empty;

    public SandboxSelfTest? SelfTest { get; set; }

    [JsonIgnore] public bool InternetReachable => Internet == "Reachable";

    [JsonIgnore] public bool SlowCheckStillOn => SmartAppControl.StartsWith("Failed", StringComparison.Ordinal);

    /// <summary>Things about the sandbox that can make installers fail or wait, in plain language.</summary>
    [JsonIgnore]
    public IEnumerable<string> Warnings
    {
        get
        {
            if (SlowCheckStillOn)
            {
                yield return "Packwright couldn't turn off the Smart App Control check, so each Windows Installer package may wait several minutes.";
            }

            if (!string.IsNullOrEmpty(Internet) && !InternetReachable)
            {
                yield return "The sandbox couldn't reach the internet. Installers that download prerequisites, such as WebView2 or .NET, will fail or wait.";
            }

            if (IsSandbox && !IsAdmin)
            {
                yield return "The script wasn't running as an administrator, so installs for all users may fail.";
            }
        }
    }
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

    [JsonIgnore]
    public string Text => Outcome switch
    {
        "Passed" => $"A test package installed in {Duration(InstallSeconds ?? 0)} and was removed in {Duration(UninstallSeconds ?? 0)}.",
        "Slow" => $"A test package took {Duration(InstallSeconds ?? 0)} to install, so every package will be slow in this sandbox.",
        "Failed" when !string.IsNullOrWhiteSpace(Detail) => $"A test package couldn't be installed: {Detail}",
        "Failed" => $"A test package failed to install with exit code {ExitCodeText(ExitCode)}.",
        "TimedOut" => "A test package didn't finish installing in 10 minutes.",
        "NotRegistered" => "A test package installed but didn't appear in Installed apps.",
        _ => string.Empty,
    };

    /// <summary>A length of time as people say it: seconds under two minutes, then minutes.</summary>
    internal static string Duration(double seconds) => seconds < 120
        ? $"{Math.Max(0, Math.Round(seconds)):0} s"
        : $"{Math.Round(seconds / 60):0} min";

    /// <summary>An exit code with what it means, for the codes installers commonly end with.</summary>
    internal static string ExitCodeText(int? code) => code switch
    {
        null => "unknown",
        1602 or 1223 => $"{code}, cancelled",
        1603 => "1603, a fatal error during installation",
        1618 => "1618, another installation was in progress",
        unchecked((int)0xE0434352) => "0xE0434352, a .NET error",
        unchecked((int)0xC0000005) => "0xC0000005, an access violation",
        < 0 => $"0x{unchecked((uint)code.Value):X8}",
        _ => code.Value.ToString(CultureInfo.InvariantCulture),
    };
}
