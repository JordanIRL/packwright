using System.Text.RegularExpressions;

namespace Packwright.Core.Analysis;

/// <summary>Reads the display names of entries in Windows "Installed apps".</summary>
public static partial class InstalledAppNames
{
    /// <summary>
    /// Display names of shared runtimes that installers add as prerequisites. They are never taken for the app itself.
    /// </summary>
    private const string PrerequisitePattern =
        @"^(Microsoft Visual C\+\+ |Microsoft \.NET|Microsoft Windows Desktop Runtime|Microsoft ASP\.NET|Microsoft Edge WebView2|Microsoft Windows App Runtime|Windows App Runtime|Microsoft Visual Studio 20\d\d Tools for Office Runtime|Microsoft Visual Studio Tools for Applications)";

    [GeneratedRegex(PrerequisitePattern, RegexOptions.IgnoreCase)]
    private static partial Regex PrerequisiteRegex();

    /// <summary>True for a shared runtime an installer adds, such as Visual C++ or .NET, rather than the app itself.</summary>
    public static bool IsPrerequisite(string displayName) => PrerequisiteRegex().IsMatch(displayName);

    [GeneratedRegex(@"(?:[\s\-]+\(?\s*(?:[vV]|[vV]ersion\s+)|[\s\-(]+)$")]
    private static partial Regex TrailingVersionPrefix();

    /// <summary>Display name with the version replaced by a wildcard, so detection keeps working after updates.</summary>
    public static string DetectionName(string displayName, string displayVersion) => DetectionName(displayName, displayVersion, keepSeries: true);

    /// <param name="keepSeries">False gives the name earlier releases made, which left the series out.</param>
    internal static string DetectionName(string displayName, string displayVersion, bool keepSeries)
    {
        var name = displayName.Trim();
        if (!string.IsNullOrWhiteSpace(displayVersion))
        {
            var trimmedVersion = displayVersion.Trim();
            var index = FindMatchingVersionIndex(name, trimmedVersion);
            if (index < 0)
            {
                var numeric = trimmedVersion.TrimStart('v', 'V').Split(['-', '+', ' '], 2)[0];
                if (numeric != trimmedVersion && numeric.Length > 0)
                {
                    index = FindMatchingVersionIndex(name, numeric);
                }
            }

            if (index > 0)
            {
                // Python 3.13.17 has the version 3.13.17150.0. Without the series, the name would also find Python 3.14 and the
                // Python Launcher.
                var numeric = trimmedVersion.TrimStart('v', 'V').Split(['-', '+', ' '], 2)[0];
                if (keepSeries && Regex.Match(name[index..], @"^(\d+\.\d+)((?:\.\d+)+)") is { Success: true } own
                    && !(numeric + ".").StartsWith(own.Value + ".", StringComparison.Ordinal)
                    && !(own.Value + ".").StartsWith(numeric + ".", StringComparison.Ordinal))
                {
                    return name[..index] + own.Groups[1].Value + "*";
                }

                var prefix = TrailingVersionPrefix().Replace(name[..index], string.Empty).TrimEnd();
                if (prefix.Length > 0)
                {
                    return prefix + "*";
                }
            }
        }

        return name;
    }

    private static int FindMatchingVersionIndex(string name, string version)
    {
        var parts = version.Split('.');
        var index = FindVersionIndex(name, version);
        if (index < 0 && parts.Length > 3)
        {
            index = FindVersionIndex(name, string.Join('.', parts.Take(3)));
        }

        if (index < 0 && parts.Length >= 2)
        {
            index = FindVersionIndex(name, string.Join('.', parts.Take(2)));
        }

        return index;
    }

    private static int FindVersionIndex(string name, string version)
    {
        if (version.Length == 0)
        {
            return -1;
        }

        var match = Regex.Match(name, $@"(?<![\d.]){Regex.Escape(version)}(?!\d)", RegexOptions.IgnoreCase);
        return match.Success ? match.Index : -1;
    }
}
