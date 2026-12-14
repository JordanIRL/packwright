using System.Globalization;
using System.Text.RegularExpressions;

namespace Packwright.Core.Packaging;

/// <summary>A Windows release and build number as Windows reports them, such as 26H2 and build 26300.10253.</summary>
public sealed partial record WindowsBuild(string Release, int Build, int Revision)
{
    private static readonly Lazy<WindowsBuild?> ThisPcBuild = new(ReadThisPc);

    /// <summary>Windows 11 or Windows 10, from the build number.</summary>
    public string Name => Build >= 22000 ? "Windows 11" : "Windows 10";

    /// <summary>Such as "Windows 11 26H2".</summary>
    public string Title => Release.Length > 0 ? $"{Name} {Release}" : Name;

    public string BuildText => $"{Build}.{Revision}";

    /// <summary>The form Packwright saves, such as "26H2, build 26300.10253".</summary>
    public override string ToString() => Release.Length > 0 ? $"{Release}, build {BuildText}" : $"build {BuildText}";

    /// <summary>Reads text such as "24H2, build 26100.10253", or null when the text has no build number.</summary>
    public static WindowsBuild? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || SavedForm().Match(text) is not { Success: true } match)
        {
            return null;
        }

        return new WindowsBuild(
            match.Groups["release"].Value.Trim(),
            int.Parse(match.Groups["build"].Value, CultureInfo.InvariantCulture),
            int.Parse(match.Groups["revision"].Value, CultureInfo.InvariantCulture));
    }

    /// <summary>The Windows this PC runs, or null when Packwright isn't running on Windows.</summary>
    public static WindowsBuild? ThisPc() => ThisPcBuild.Value;

    private static WindowsBuild? ReadThisPc()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (key is null || !int.TryParse(key.GetValue("CurrentBuild") as string, NumberStyles.Integer, CultureInfo.InvariantCulture, out var build))
            {
                return null;
            }

            var revision = key.GetValue("UBR") is int ubr ? ubr : 0;
            return new WindowsBuild((key.GetValue("DisplayVersion") as string ?? string.Empty).Trim(), build, revision);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Describes the Windows a sandbox run reported next to the Windows of the PC it ran on. Windows Sandbox always
    /// runs the PC's own Windows files and monthly update, but feature releases such as 25H2 and 26H2 come as an
    /// enablement package that the sandbox doesn't get, so the sandbox reports the release they are built on (24H2).
    /// </summary>
    public static string Describe(WindowsBuild sandbox, WindowsBuild? pc)
    {
        if (pc is null)
        {
            return $"Windows Sandbox reports {sandbox.Title}, build {sandbox.BuildText}.";
        }

        if (pc.Build == sandbox.Build)
        {
            return pc.Revision == sandbox.Revision
                ? $"{sandbox.Title}, build {sandbox.BuildText}, the same as this PC."
                : $"Windows Sandbox reports {sandbox.Title}, build {sandbox.BuildText}. This PC now runs build {pc.BuildText}.";
        }

        if (IsEnablementOf(sandbox, pc))
        {
            var from = sandbox.Release.Length > 0 ? sandbox.Release : $"build {sandbox.Build}";
            var to = pc.Release.Length > 0 ? pc.Release : $"build {pc.Build}";
            return $"This PC runs {pc.Title} (build {pc.BuildText}). Windows Sandbox runs the same Windows files and monthly update, "
                + $"but not the enablement package that turns {from} into {to}, so it reports {from} (build {sandbox.BuildText}). "
                + $"Installers behave the same unless they check the Windows version number.";
        }

        return $"Windows Sandbox reports {sandbox.Title}, build {sandbox.BuildText}. This PC runs {pc.Title}, build {pc.BuildText}.";
    }

    /// <summary>Short form for one line, such as "Windows 11 26H2 (the sandbox reports 24H2, build 26100.10253)".</summary>
    public static string DescribeShort(WindowsBuild sandbox, WindowsBuild? pc) =>
        pc is not null && IsEnablementOf(sandbox, pc)
            ? $"{pc.Title} (the sandbox reports {(sandbox.Release.Length > 0 ? sandbox.Release : sandbox.Name)}, build {sandbox.BuildText})"
            : $"{sandbox.Title}, build {sandbox.BuildText}";

    /// <summary>
    /// True when <paramref name="pc"/> is a later feature release turned on by an enablement package over the
    /// Windows that <paramref name="sandbox"/> reports: same monthly update, higher build number, same Windows.
    /// </summary>
    public static bool IsEnablementOf(WindowsBuild sandbox, WindowsBuild pc) =>
        pc.Build > sandbox.Build && pc.Revision == sandbox.Revision && pc.Name == sandbox.Name;

    [GeneratedRegex(@"^\s*(?<release>[^,]*?)\s*,?\s*build\s+(?<build>\d+)\.(?<revision>\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SavedForm();
}
