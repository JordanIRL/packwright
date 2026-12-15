using Packwright.Core.Models;

namespace Packwright.Core.Analysis;

/// <summary>Keeps an installer's suggested switches in order of how much each source can be trusted.</summary>
public static class SwitchSuggestions
{
    /// <summary>Lower comes first: a tested or recorded set beats one inferred from the installer type or its text.</summary>
    public static int Rank(SwitchCandidate c) => c.Source switch
    {
        SwitchSource.Tested => 0,
        SwitchSource.KnownApp => 1,
        SwitchSource.Winget when c.Confidence == Confidence.High => 2,
        SwitchSource.Framework when c.Confidence == Confidence.High => 3,
        SwitchSource.InstallerHelp or SwitchSource.PackedHelp => 4,
        SwitchSource.Winget or SwitchSource.Framework => 5,
        SwitchSource.InstallerText => 6,
        _ => 7,
    };

    /// <summary>
    /// Adds a suggestion in its place. When the same switches are already suggested, the existing entry
    /// is credited instead, so each set of switches appears once with every source that agrees.
    /// </summary>
    public static void Add(InstallerAnalysis analysis, SwitchCandidate candidate, string agreement)
    {
        var existing = analysis.SwitchCandidates.FirstOrDefault(c => Same(c.Install, candidate.Install));
        if (existing is null)
        {
            analysis.SwitchCandidates.Add(candidate);
        }
        else if (Rank(candidate) < Rank(existing))
        {
            var wasKnownApp = existing.Source == SwitchSource.KnownApp;
            // The better source leads. A common guess adds nothing once a real source names the same switches.
            existing.Reason = existing.Source == SwitchSource.Common || string.IsNullOrWhiteSpace(existing.Reason)
                ? candidate.Reason
                : $"{candidate.Reason} {existing.Reason}";
            existing.Source = candidate.Source;
            existing.Label = candidate.Label;
            existing.Confidence = (Confidence)Math.Max((int)existing.Confidence, (int)candidate.Confidence);
            if (!string.IsNullOrWhiteSpace(candidate.Uninstall) && !wasKnownApp)
            {
                existing.Uninstall = candidate.Uninstall;
            }
        }
        else
        {
            if (!existing.Reason.Contains(agreement, StringComparison.Ordinal))
            {
                existing.Reason = string.IsNullOrWhiteSpace(existing.Reason) ? agreement : $"{existing.Reason} {agreement}";
            }

            if (candidate.Confidence > existing.Confidence)
            {
                existing.Confidence = candidate.Confidence;
            }
        }

        Order(analysis);
    }

    /// <summary>Sorts the suggestions and makes the first one the installer's suggested switches.</summary>
    public static void Order(InstallerAnalysis analysis)
    {
        var ordered = analysis.SwitchCandidates.Select((c, i) => (c, i)).OrderBy(x => Rank(x.c)).ThenBy(x => x.i).Select(x => x.c).ToList();
        analysis.SwitchCandidates.Clear();
        analysis.SwitchCandidates.AddRange(ordered);
        if (ordered.FirstOrDefault() is { } best)
        {
            analysis.SilentInstallArgs = best.Install;
            analysis.SilentUninstallArgs = best.Uninstall;
            if (best.Confidence > analysis.Confidence)
            {
                analysis.Confidence = best.Confidence;
            }
        }
    }

    /// <summary>True when two sets of switches are the same, in any order. Single-letter switches keep their case, as NSIS's /S does.</summary>
    public static bool Same(string a, string b) => Normalise(a).SequenceEqual(Normalise(b), StringComparer.Ordinal);

    private static IEnumerable<string> Normalise(string s) => (s ?? string.Empty)
        .Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Select(t => t.Length > 2 ? t.ToUpperInvariant() : t)
        .Order(StringComparer.Ordinal);
}
