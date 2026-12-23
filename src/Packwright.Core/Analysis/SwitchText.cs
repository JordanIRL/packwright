using System.Text.RegularExpressions;
using Packwright.Core.Models;

namespace Packwright.Core.Analysis;

/// <summary>Switches found in text: an installer's built-in usage message, its /? help, or a catalogue entry.</summary>
public sealed record SwitchMentions(IReadOnlyList<string> Switches, IReadOnlyList<string> Lines)
{
    public static readonly SwitchMentions None = new([], []);

    public bool Any => Switches.Count > 0;
}

/// <summary>Finds command-line switches in text, and turns them into a set of silent switches to suggest.</summary>
public static partial class SwitchText
{
    /// <summary>Words that only appear next to a switch when the text is about running without a user interface.</summary>
    private static readonly string[] SilentWords = ["verysilent", "silent", "quiet", "passive", "unattended", "norestart", "noreboot", "suppressmsgboxes"];

    private const int MaxLineLength = 240;
    private const int MaxLines = 24;
    private const int MaxSwitches = 24;

    [GeneratedRegex(@"(?<![\w/\\:.%\-<>])(?:--?|/)[A-Za-z][A-Za-z0-9_]*(?:-[A-Za-z0-9_]+)*-?(?=$|[\s""'=:,;)\]|<>\[{}]|\.(?:\s|$))", RegexOptions.CultureInvariant)]
    private static partial Regex SwitchToken();

    [GeneratedRegex(@"\b(usage|syntax|options|parameters|switches|command[- ]line|help)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UsageWords();

    [GeneratedRegex(@"[\w\-]+\.(exe|msi|msp|cmd|bat)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OtherProgram();

    /// <summary>Finds switches in an installer's embedded strings. Only lines that talk about silent installs count.</summary>
    /// <param name="texts">The installer's bytes decoded as text, for example once as Latin-1 and once as UTF-16.</param>
    /// <param name="ownNames">The installer's own file names, so its usage line isn't mistaken for a call to another program.</param>
    public static SwitchMentions FromBinary(IEnumerable<string> texts, params string[] ownNames)
    {
        var lines = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var text in texts)
        {
            foreach (var word in SilentWords)
            {
                var index = 0;
                while (lines.Count < MaxLines && (index = text.IndexOf(word, index, StringComparison.OrdinalIgnoreCase)) >= 0)
                {
                    var hit = index;
                    index += word.Length;
                    if (!IsSwitchPrefix(text, hit))
                    {
                        continue;
                    }

                    var line = LineAround(text, hit);
                    if (line.Length > 0 && IsAboutThisInstaller(line, ownNames) && seen.Add(line))
                    {
                        lines.Add(line);
                    }
                }
            }
        }

        return Collect(lines);
    }

    /// <summary>Finds switches in help text an installer printed or showed. Every line counts.</summary>
    public static SwitchMentions FromHelp(string text)
    {
        var lines = (text ?? string.Empty).TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && SwitchToken().IsMatch(l))
            .Select(l => l.Length > MaxLineLength ? l[..MaxLineLength] : l)
            .Distinct(StringComparer.Ordinal)
            .Take(60)
            .ToList();
        return Collect(lines);
    }

    private static SwitchMentions Collect(List<string> lines)
    {
        var switches = new List<string>();
        foreach (var line in lines)
        {
            foreach (Match m in SwitchToken().Matches(line))
            {
                var token = m.Value;
                if (token.Length < 2 || switches.Count >= MaxSwitches)
                {
                    continue;
                }

                // NSIS's /S and /s differ, so case only merges switches longer than one letter.
                var duplicate = switches.Any(s => token.Length > 2
                    ? string.Equals(s, token, StringComparison.OrdinalIgnoreCase)
                    : string.Equals(s, token, StringComparison.Ordinal));
                if (!duplicate)
                {
                    switches.Add(token);
                }
            }
        }

        return switches.Count == 0 ? SwitchMentions.None : new SwitchMentions(switches, lines);
    }

    /// <summary>True when the word at <paramref name="index"/> is a switch such as /silent, -silent or --silent.</summary>
    private static bool IsSwitchPrefix(string text, int index)
    {
        if (index == 0 || text[index - 1] is not ('/' or '-'))
        {
            return false;
        }

        var start = index - 1;
        if (text[start] == '-' && start > 0 && text[start - 1] == '-')
        {
            start--;
        }

        return start == 0 || !(char.IsLetterOrDigit(text[start - 1]) || text[start - 1] is '/' or '\\' or ':' or '.' or '%' or '-' or '_');
    }

    private static bool IsPrintable(char c) => c is >= ' ' and <= '~' or '\t';

    private static string LineAround(string text, int index)
    {
        var start = index;
        while (start > 0 && index - start < MaxLineLength && IsPrintable(text[start - 1]))
        {
            start--;
        }

        var end = index;
        while (end < text.Length && end - index < MaxLineLength && IsPrintable(text[end]))
        {
            end++;
        }

        return text[start..end].Trim();
    }

    /// <summary>
    /// Leaves out lines that run something else, such as a bootstrapper calling msiexec /qn for an MSI it carries:
    /// those switches belong to the inner program, not to this installer.
    /// </summary>
    private static bool IsAboutThisInstaller(string line, string[] ownNames)
    {
        if (line.Contains("msiexec", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (UsageWords().IsMatch(line))
        {
            return true;
        }

        foreach (Match m in OtherProgram().Matches(line))
        {
            if (!ownNames.Any(n => !string.IsNullOrWhiteSpace(n) && string.Equals(Path.GetFileName(n), m.Value, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        return !line.Contains("%s", StringComparison.Ordinal) && !line.Contains("{0}", StringComparison.Ordinal) && !line.Contains("%1", StringComparison.Ordinal);
    }

    /// <summary>Order of preference for the switch that makes an installer silent.</summary>
    private static readonly string[] SilentPreference = ["/VERYSILENT", "/silent", "/quiet", "/qn", "--silent", "-silent", "--quiet", "-quiet", "--unattended", "/unattended", "-unattended", "-q", "/q", "/S", "/s", "/passive"];

    /// <summary>Builds a set of silent switches from the switches some text mentions, or null when none of them is silent.</summary>
    public static SwitchCandidate? Suggest(SwitchMentions mentions, SwitchSource source, string reason)
    {
        if (!mentions.Any)
        {
            return null;
        }

        string? Find(string wanted) => mentions.Switches.FirstOrDefault(s => wanted.Length > 2
            ? string.Equals(s, wanted, StringComparison.OrdinalIgnoreCase)
            : string.Equals(s, wanted, StringComparison.Ordinal));

        var silent = SilentPreference.Select(Find).FirstOrDefault(s => s is not null);
        if (silent is null)
        {
            return null;
        }

        var install = new List<string> { silent };
        if (silent.Equals("/VERYSILENT", StringComparison.OrdinalIgnoreCase))
        {
            install.AddRange(new[] { "/SUPPRESSMSGBOXES", "/SP-" }.Select(Find).OfType<string>());
        }

        if ((Find("/norestart") ?? Find("--norestart") ?? Find("-norestart") ?? Find("/noreboot") ?? Find("--noreboot") ?? Find("-noreboot")) is { } noRestart)
        {
            install.Add(noRestart);
        }

        var uninstall = (Find("/uninstall") ?? Find("--uninstall") ?? Find("-uninstall")) is { } remove
            ? $"{string.Join(' ', install)} {remove}"
            : string.Join(' ', install);

        var strong = !silent.Equals("/S", StringComparison.Ordinal) && !silent.Equals("/s", StringComparison.Ordinal)
            && (silent.Length > 3 || silent.Equals("/qn", StringComparison.OrdinalIgnoreCase));
        return new SwitchCandidate
        {
            Label = string.Join(' ', install),
            Install = string.Join(' ', install),
            Uninstall = uninstall,
            Confidence = strong ? Confidence.Medium : Confidence.Low,
            Source = source,
            Reason = reason,
        };
    }

    /// <summary>Writes a short list of switches for a sentence: "/silent, /noreboot and /uninstall".</summary>
    public static string List(IReadOnlyList<string> switches, int max = 8)
    {
        var shown = switches.Take(max).ToList();
        var more = switches.Count - shown.Count;
        if (more > 0)
        {
            return $"{string.Join(", ", shown)} and {more} more";
        }

        return shown.Count switch
        {
            0 => string.Empty,
            1 => shown[0],
            _ => $"{string.Join(", ", shown.Take(shown.Count - 1))} and {shown[^1]}",
        };
    }
}
