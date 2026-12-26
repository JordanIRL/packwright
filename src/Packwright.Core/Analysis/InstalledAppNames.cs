using System.Text.RegularExpressions;
using Packwright.Core.Models;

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

    /// <summary>.NET installs each series, such as 8.0 and 9.0, beside the others. Apps that need one don't run with another.</summary>
    [GeneratedRegex(@"^Microsoft (?:\.NET|ASP\.NET Core|Windows Desktop Runtime)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DotNet();

    [GeneratedRegex(@"^Microsoft Visual C\+\+ .*Redistributable", RegexOptions.IgnoreCase)]
    private static partial Regex VisualC();

    [GeneratedRegex(@"(?<![\d.])(?<series>\d+\.\d+)(?:\.\d+)*(?!\d)")]
    private static partial Regex FirstVersion();

    public static bool IsDotNet(string displayName) => DotNet().IsMatch(displayName.Trim());

    /// <summary>
    /// True for a shared runtime that stays beside its other copies: the x86 one beside the x64 one, and each .NET series.
    /// Other apps use those copies, so a name for one of them has to say which it is.
    /// </summary>
    public static bool StaysBesideOthers(string displayName) => IsDotNet(displayName) || VisualC().IsMatch(displayName.Trim());

    /// <summary>The series of a .NET runtime, such as 8.0. Empty for any other app, and when nothing says which it is.</summary>
    internal static string DotNetSeries(string displayName, string version)
    {
        if (!IsDotNet(displayName))
        {
            return string.Empty;
        }

        // The SDK's own version is numbered differently from the one in its name, so the name goes first.
        var named = FirstVersion().Match(displayName) is { Success: true } inName ? inName : FirstVersion().Match(version ?? string.Empty);
        return named.Groups["series"].Value;
    }

    [GeneratedRegex(@"(?:[\s\-]+\(?\s*(?:[vV]|[vV]ersion\s+)|[\s\-(]+)$")]
    private static partial Regex TrailingVersionPrefix();

    /// <summary>Display name with the version replaced by a wildcard, so detection keeps working after updates.</summary>
    public static string DetectionName(string displayName, string displayVersion) => DetectionName(displayName, displayVersion, InstallerAnalysis.CurrentReader);

    /// <param name="reader">The <see cref="InstallerAnalysis.Reader"/> of the release whose name this is, to recognise what an earlier one filled in.</param>
    internal static string DetectionName(string displayName, string displayVersion, int reader)
    {
        var name = displayName.Trim();
        if (reader >= 2 && DotNetSeries(name, displayVersion) is { Length: > 0 } dotNet)
        {
            // Microsoft Windows Desktop Runtime - 8.0* (x64)*. An SDK isn't replaced by the next one of its series either.
            return FirstVersion().Match(name) is not { Success: true } own ? $"{name}* {dotNet}*"
                : name.Contains(" SDK ", StringComparison.OrdinalIgnoreCase) ? name + "*"
                : $"{name[..own.Index]}{dotNet}*{name[(own.Index + own.Length)..].TrimEnd()}".TrimEnd('*') + "*";
        }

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
                if (reader >= 1 && Regex.Match(name[index..], @"^(\d+\.\d+)((?:\.\d+)+)") is { Success: true } own
                    && !(numeric + ".").StartsWith(own.Value + ".", StringComparison.Ordinal)
                    && !(own.Value + ".").StartsWith(numeric + ".", StringComparison.Ordinal))
                {
                    return name[..index] + own.Groups[1].Value + "*";
                }

                var prefix = TrailingVersionPrefix().Replace(name[..index], string.Empty).TrimEnd();
                if (prefix.Length > 0)
                {
                    return reader >= 2 && WordsAfterVersion(name[index..]) is { Length: > 0 } words ? $"{name[..index]}*{words}*" : prefix + "*";
                }
            }
        }

        return name;
    }

    /// <summary>
    /// The words after the version when they say which app it is, as in "Contoso 2.4 Tools". "Contoso*" would find any app of
    /// that publisher. A language, a kind of processor, a build or a word such as LTS can change with the next version.
    /// </summary>
    private static string WordsAfterVersion(string text)
    {
        var after = FirstVersion().Replace(text, string.Empty, 1).TrimEnd();
        if (!after.StartsWith(' '))
        {
            return string.Empty;
        }

        var words = Regex.Split(BracketsAndLanguages().Replace(after, " "), @"[\s\-]+").Where(w => w.Length > 0).ToList();
        return words.Count > 0 && words.All(w => w.Any(char.IsLetter) && !w.Any(char.IsDigit) && !ReleaseWords.Contains(w)) ? after : string.Empty;
    }

    private static readonly HashSet<string> ReleaseWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "alpha", "beta", "build", "ce", "community", "esr", "final", "hotfix", "lts", "ltsr", "nightly", "patch", "preview", "prerelease", "rc", "release", "rev", "revision", "stable", "update",
    };

    [GeneratedRegex(@"\([^()]*\)|\[[^\[\]]*\]|(?<=\s)[a-z]{2,3}-[A-Z]{2,4}(?=\s|$)")]
    private static partial Regex BracketsAndLanguages();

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
