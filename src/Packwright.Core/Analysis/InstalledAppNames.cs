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

    /// <summary>Display name with the version replaced by a wildcard, so detection keeps working after updates.</summary>
    public static string DetectionName(string displayName, string displayVersion)
    {
        var name = displayName.Trim();
        if (!string.IsNullOrWhiteSpace(displayVersion))
        {
            var index = name.IndexOf(displayVersion.Trim(), StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                var shortVersion = string.Join('.', displayVersion.Split('.').Take(2));
                index = shortVersion.Contains('.') ? name.IndexOf(shortVersion, StringComparison.OrdinalIgnoreCase) : -1;
            }

            if (index > 0)
            {
                return name[..index].TrimEnd(' ', '-', 'v', 'V', '(') + "*";
            }
        }

        return name;
    }
}
