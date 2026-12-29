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
    public static bool IsPrerequisite(string? displayName) => !string.IsNullOrWhiteSpace(displayName) && PrerequisiteRegex().IsMatch(displayName);

    /// <summary>.NET installs each series, such as 8.0 and 9.0, beside the others. Apps that need one don't run with another.</summary>
    [GeneratedRegex(@"^Microsoft (?:\.NET|ASP\.NET Core|Windows Desktop Runtime)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DotNet();

    [GeneratedRegex(@"^Microsoft Visual C\+\+ .*Redistributable", RegexOptions.IgnoreCase)]
    private static partial Regex VisualC();

    [GeneratedRegex(@"(?<![\d.])(?<series>\d+\.\d+)(?:\.\d+)*(?!\d)")]
    private static partial Regex FirstVersion();

    public static bool IsDotNet(string? displayName) => !string.IsNullOrWhiteSpace(displayName) && DotNet().IsMatch(displayName.Trim());

    /// <summary>
    /// True for a shared runtime that stays beside its other copies: the x86 one beside the x64 one, and each .NET series.
    /// Other apps use those copies, so a name for one of them has to say which it is.
    /// </summary>
    public static bool StaysBesideOthers(string? displayName) =>
        !string.IsNullOrWhiteSpace(displayName) && (IsDotNet(displayName) || VisualC().IsMatch(displayName.Trim()));

    /// <summary>The series of a .NET runtime, such as 8.0. Empty for any other app, and when nothing says which it is.</summary>
    internal static string DotNetSeries(string? displayName, string? version)
    {
        if (!IsDotNet(displayName))
        {
            return string.Empty;
        }

        // The SDK's own version is numbered differently from the one in its name, so the name goes first.
        var named = FirstVersion().Match(displayName!) is { Success: true } inName ? inName : FirstVersion().Match(version ?? string.Empty);
        return named.Groups["series"].Value;
    }

    [GeneratedRegex(@"(?:[\s\-]+\(?\s*(?:[vV]|[vV]ersion\s+)|[\s\-(]+)$")]
    private static partial Regex TrailingVersionPrefix();

    /// <summary>Display name with the version replaced by a wildcard, so detection keeps working after updates.</summary>
    public static string DetectionName(string? displayName, string? displayVersion) => DetectionName(displayName, displayVersion, InstallerAnalysis.CurrentReader);

    /// <param name="reader">The <see cref="InstallerAnalysis.Reader"/> of the release whose name this is, to recognise what an earlier one filled in.</param>
    internal static string DetectionName(string? displayName, string? displayVersion, int reader)
    {
        var name = (displayName ?? string.Empty).Trim();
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
                    && !(own.Value + ".").StartsWith(numeric + ".", StringComparison.Ordinal)

                    // A letter or build after the same number, as in 1.1.1w, is still the version in the name.
                    && !(reader >= 3 && Regex.IsMatch(numeric, $@"^{Regex.Escape(own.Value)}(?!\d)")))
                {
                    return name[..index] + own.Groups[1].Value + "*";
                }

                var prefix = TrailingVersionPrefix().Replace(name[..index], string.Empty).TrimEnd();
                if (prefix.Length > 0)
                {
                    return reader >= 2 && WordsAfterVersion(name[index..], reader) is { Length: > 0 } words ? $"{name[..index]}*{words}*" : prefix + "*";
                }
            }
        }

        return name;
    }

    /// <summary>
    /// The words after the version when they say which app it is, as in "Contoso 2.4 Tools". "Contoso*" would find any app of
    /// that publisher. Empty for only a language, a kind of processor, a build or a word such as LTS.
    /// </summary>
    private static string WordsAfterVersion(string text, int reader)
    {
        var after = (reader >= 3 ? LeadingVersion() : FirstVersion()).Replace(text, string.Empty, 1).TrimEnd();
        if (!after.StartsWith(' '))
        {
            return string.Empty;
        }

        var bare = BracketsAndLanguages().Replace(reader >= 3 ? ReleaseName().Replace(after, " ") : after, " ");
        var words = Regex.Split(bare, @"[\s\-]+").Where(w => w.Length > 0).ToList();
        return words.Count == 0 || !words.All(w => w.Any(char.IsLetter) && !w.Any(char.IsDigit) && !ReleaseWords.Contains(w)) ? string.Empty
            : reader >= 3 ? WithoutRelease(after).TrimEnd(' ', '*') : after;
    }

    /// <summary>
    /// Text after a version with a wildcard for what the next version changes: a build in brackets, or the name of a release,
    /// as in 3.34.12 'Prizren'. Anything else in brackets can be another copy of the app: an edition, a language, a kind of
    /// processor, or the Java 17 of "Azul Zulu JDK 17.44.15 (17.0.8)".
    /// </summary>
    internal static string WithoutRelease(string text) => ReleaseName().Replace(
        Brackets().Replace(text, m => Date().IsMatch(m.Value) || Regex.Split(m.Value, @"[^\p{L}]+").Any(ReleaseWords.Contains) ? "*" : m.Value), "*");

    /// <summary>The version part of a name the toolkit looks for. "Contoso * Tools" would find Contoso Agent Tools too.</summary>
    internal const string VersionWildcard = "[0-9]*";

    /// <summary>A regular expression for a version in a name: 2.4.1, R5, 1.1.1w, 2.4.1_3, 2.4-beta.2 or 10.0 SP1.</summary>
    internal const string VersionText = @"[A-Za-z]?\d+(?:\.\d+)*[0-9A-Za-z]*(?:[+_-][0-9A-Za-z.\-]+)?(?:\s+(?:SP|CU|R)\d+)?";

    /// <summary>A regular expression for what <see cref="WithoutRelease"/> leaves out at the end of a name.</summary>
    internal static readonly string ReleaseText = $@"(?:\s*(?:\((?:{Processor}|\d{{4}}-\d\d-\d\d|(?:[^()]*[^()A-Za-z])?(?:{string.Join('|', ReleaseWordList)})(?:[^()A-Za-z][^()]*)?)\)|['""\u2018\u201C][^'""\u2019\u201D]+['""\u2019\u201D]))*";

    private const string Processor = @"(?:x64|x86|amd64|arm64|(?:32|64)[ -]bit)(?:[\s,]+(?:x64|x86|amd64|arm64))?";

    /// <summary>A name with wildcards as people read it: "Contoso Tools" for "Contoso [0-9]* Tools*".</summary>
    internal static string WithoutWildcards(string name) => Regex.Replace(name, @"\s*(?:\[0-9\])?\*", string.Empty).Trim();

    /// <summary>A name that fits one with wildcards: "Contoso 0 Tools" for "Contoso [0-9]* Tools*" and "Contoso * Tools*".</summary>
    internal static string Sample(string name) =>
        Regex.Replace(name.Replace(VersionWildcard, "0", StringComparison.Ordinal), @"(?<=\s)\*(?=\s)", "0").Replace("*", string.Empty, StringComparison.Ordinal).Trim();

    private static readonly HashSet<string> ReleaseWords = new(ReleaseWordList, StringComparer.OrdinalIgnoreCase);

    private static string[] ReleaseWordList =>
    [
        "alpha", "beta", "build", "ce", "community", "esr", "final", "hotfix", "lts", "ltsr", "nightly", "patch", "preview", "prerelease", "rc", "release", "rev", "revision", "stable", "update",
    ];

    [GeneratedRegex("^" + VersionText)]
    private static partial Regex LeadingVersion();

    [GeneratedRegex(@"\([^()]*\)|\[[^\[\]]*\]|(?<=\s)[a-z]{2,3}-[A-Z]{2,4}(?=\s|$)")]
    private static partial Regex BracketsAndLanguages();

    [GeneratedRegex(@"\([^()]*\)")]
    private static partial Regex Brackets();

    /// <summary>The name of a release in quotes, as in QGIS 3.34.12 'Prizren'.</summary>
    [GeneratedRegex(@"(?<=\s)['""\u2018\u201C][^'""\u2019\u201D]+['""\u2019\u201D](?=\s|$)")]
    private static partial Regex ReleaseName();

    [GeneratedRegex(@"^\(\d{4}-\d\d-\d\d\)$")]
    private static partial Regex Date();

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
