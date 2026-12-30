using System.Text.RegularExpressions;

namespace Packwright.Core.Analysis;

/// <summary>Whether one version is a later release than another.</summary>
internal enum Later
{
    No,

    /// <summary>The numbers don't settle it, or nothing says what the word after them means.</summary>
    Perhaps,

    Yes,
}

/// <summary>
/// A version as the catalogue writes it, read to tell people what is newer. It says so when a version can be read in two ways,
/// so it isn't meant for sorting versions where any order will do.
/// </summary>
internal sealed partial class ReleaseNumber : IComparable<ReleaseNumber>
{
    private static readonly HashSet<string> PreReleaseWords =
    [
        "alpha", "beta", "preview", "prerelease", "pre", "rc", "cr", "dev", "nightly", "canary", "insider", "insiders", "snapshot", "unstable", "ctp", "eap",
    ];

    /// <summary>Words that say no more than that it's a release: 2.5.0-stable is 2.5.0.</summary>
    private static readonly HashSet<string> ReleaseWords = ["stable", "release", "final", "ga", "rtm", "lts"];

    private readonly string[] _numbers;
    private readonly string[] _builds;
    private readonly string[] _suffix;
    private readonly string[] _words;
    private readonly string[] _metadata;

    public ReleaseNumber(string text)
    {
        Text = text;
        var parts = Shape().Match(text.Trim().ToLowerInvariant());
        _numbers = parts.Groups["numbers"].Value.Split('.', StringSplitOptions.RemoveEmptyEntries);
        _metadata = Tokens(parts.Groups["metadata"].Value);
        var suffix = Tokens(parts.Groups["suffix"].Value);
        var words = suffix.Where(IsWord).ToArray();
        IsPreRelease = words.Concat(_metadata).Any(PreReleaseWords.Contains) || (words is ["a" or "b"] && AlphaOrBeta().IsMatch(parts.Groups["suffix"].Value));

        // A number after the dash, as in 15.4-1, is another build of the release.
        _builds = [.. suffix.Where(t => !ReleaseWords.Contains(t) || IsPreRelease).TakeWhile(t => !IsWord(t))];
        _suffix = [.. suffix.Where(t => !ReleaseWords.Contains(t) || IsPreRelease).Skip(_builds.Length)];
        _words = [.. _suffix.Where(IsWord)];
    }

    public string Text { get; }

    /// <summary>True for 2.5.0-beta.1 and 3.13.0rc1.</summary>
    public bool IsPreRelease { get; }

    /// <summary>True for 1.10a: one letter counts releases as a number would.</summary>
    private bool IsLettered => _suffix is [{ Length: 1 }];

    /// <summary>Whether this is a later release than <paramref name="other"/>. A pre-release only is when the other is one too.</summary>
    public Later IsAfter(ReleaseNumber other)
    {
        if (IsPreRelease && !other.IsPreRelease)
        {
            return Later.No;
        }

        if (_numbers.Length == 0 || other._numbers.Length == 0)
        {
            return string.Equals(Text.Trim(), other.Text.Trim(), StringComparison.OrdinalIgnoreCase) ? Later.No : Later.Perhaps;
        }

        // 15.4-1 can be the first build of 15.4, or another way to write 15.4.1.
        var asBuild = CompareNumbers(other);
        var asNumber = Compare([.. _numbers, .. _builds], [.. other._numbers, .. other._builds]);
        if (asBuild != 0 || asNumber != 0)
        {
            return asBuild <= 0 && asNumber <= 0 ? Later.No
                : asBuild <= 0 || asNumber <= 0 ? Later.Perhaps
                : _words.Length == 0 || IsPreRelease || IsLettered || _words.SequenceEqual(other._words) ? Later.Yes
                : Later.Perhaps;
        }

        if (_words.SequenceEqual(other._words))
        {
            return Compare(NumbersIn(_suffix), NumbersIn(other._suffix)) switch
            {
                > 0 => Later.Yes,
                < 0 => Later.No,

                // What follows a plus sign isn't meant to count, but some publishers put a build number there. A commit's ID
                // has other letters each time.
                _ => Compare(NumbersIn(_metadata), NumbersIn(other._metadata)) > 0 && Labels(_metadata).SequenceEqual(Labels(other._metadata)) ? Later.Perhaps : Later.No,
            };
        }

        if (IsLettered && other.IsLettered)
        {
            return string.CompareOrdinal(_suffix[0], other._suffix[0]) > 0 ? Later.Yes : Later.No;
        }

        if (other.IsPreRelease)
        {
            return IsPreRelease ? CompareTo(other) > 0 ? Later.Perhaps : Later.No
                : _words.Length == 0 ? Later.Yes : Later.Perhaps;
        }

        // 3.3c comes after 3.3, but 3.3a and 3.3b can also be its alpha and beta.
        return IsLettered && other._words.Length == 0 && _suffix[0] is not ("a" or "b") ? Later.Yes
            : other.IsLettered && _words.Length == 0 && other._suffix[0] is not ("a" or "b") ? Later.No
            : Later.Perhaps;
    }

    /// <summary>The likeliest order, to choose the newest of several. <see cref="IsAfter"/> says whether it's certain.</summary>
    public int CompareTo(ReleaseNumber? other)
    {
        if (other is null)
        {
            return 1;
        }

        var order = CompareNumbers(other);
        order = order != 0 ? order : other.IsPreRelease.CompareTo(IsPreRelease);
        order = order != 0 ? order : string.CompareOrdinal(string.Join('.', _words), string.Join('.', other._words));
        order = order != 0 ? order : Compare(NumbersIn(_suffix), NumbersIn(other._suffix));
        return order != 0 ? order : Compare(NumbersIn(_metadata), NumbersIn(other._metadata));
    }

    private int CompareNumbers(ReleaseNumber other) => Compare(_numbers, other._numbers) is var order and not 0 ? order : Compare(_builds, other._builds);

    /// <summary>Compares part by part as numbers of any length. A part that isn't there is 0.</summary>
    private static int Compare(string[] a, string[] b)
    {
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var (x, y) = ((i < a.Length ? a[i] : string.Empty).TrimStart('0'), (i < b.Length ? b[i] : string.Empty).TrimStart('0'));
            var order = x.Length != y.Length ? x.Length.CompareTo(y.Length) : string.CompareOrdinal(x, y);
            if (order != 0)
            {
                return order;
            }
        }

        return 0;
    }

    private static string[] Tokens(string text) => [.. Token().Matches(text).Select(m => m.Value)];

    private static string[] NumbersIn(string[] tokens) => [.. tokens.Where(t => !IsWord(t))];

    /// <summary>The words that say more than that it's a release.</summary>
    private static string[] Labels(string[] tokens) => [.. tokens.Where(t => IsWord(t) && !ReleaseWords.Contains(t))];

    private static bool IsWord(string token) => !char.IsAsciiDigit(token[0]);

    [GeneratedRegex(@"^v?(?<numbers>[0-9]+(?:\.[0-9]+)*)?(?<suffix>[^+]*)(?:\+(?<metadata>.*))?$", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex Shape();

    /// <summary>The a1 of 3.13.0a1.</summary>
    [GeneratedRegex("[ab][0-9]", RegexOptions.CultureInvariant)]
    private static partial Regex AlphaOrBeta();

    [GeneratedRegex("[0-9]+|[a-z]+", RegexOptions.CultureInvariant)]
    private static partial Regex Token();
}