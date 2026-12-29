using System.Text.RegularExpressions;
using Packwright.Core.Models;

namespace Packwright.Core.Analysis;

/// <summary>
/// Finds the options an installer accepts besides its silent switches: in its usage text, in the code that reads its command line,
/// and in the MSI packages it carries. Also reads and writes those options in an argument string.
/// </summary>
public static partial class InstallerOptions
{
    // ------------------------------------------------------------------ vocabulary

    /// <summary>Switches Packwright already handles as silent, restart, help or uninstall switches.</summary>
    private static readonly HashSet<string> Handled = new(StringComparer.OrdinalIgnoreCase)
    {
        "silent", "verysilent", "quiet", "q", "qn", "qb", "passive", "s", "norestart", "noreboot", "forcerestart", "promptrestart",
        "help", "h", "usage", "uninstall", "x", "remove", "repair", "modify", "extract", "preview", "layout", "log", "l", "install", "i",
        "suppressmsgboxes", "sp", "unattended", "nocancel", "a",
    };

    private static readonly HashSet<string> TrueWords = new(StringComparer.OrdinalIgnoreCase) { "y", "yes", "true", "1", "on", "enable", "enabled" };

    private static readonly HashSet<string> FalseWords = new(StringComparer.OrdinalIgnoreCase) { "n", "no", "false", "0", "off", "disable", "disabled" };

    /// <summary>Words that are values, not option names.</summary>
    private static readonly HashSet<string> ValueWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "y", "n", "yes", "no", "true", "false", "on", "off", "none", "null", "auto", "manual", "disabled", "enabled", "default", "unknown",
        "x86", "x64", "arm64", "amd64", "admin", "user", "users", "machine", "system", "all", "error", "warning", "info", "debug-level",
    };

    /// <summary>Everyday programming words that sit near command-line code without being options.</summary>
    private static readonly HashSet<string> GenericWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "action", "component", "components", "selected", "name", "value", "values", "type", "key", "keys", "string", "success", "failed",
        "result", "error", "data", "file", "path", "mode", "version", "source", "target", "item", "items", "text", "title", "status",
        "state", "banned", "allowed", "enabled", "disabled", "exists", "found", "installed", "running", "current", "previous", "fresh",
        "upgrade", "update", "message", "dialog", "window", "button", "process", "service", "folder", "directory", "registry",
    };

    /// <summary>Placeholders usage texts use to show the format.</summary>
    private static readonly HashSet<string> Placeholders = new(StringComparer.OrdinalIgnoreCase)
    {
        "PROPERTY", "PROPERTY1", "PROPERTY2", "NAME", "VALUE", "KEY", "OPTION", "SWITCH", "PARAM", "PARAMETER",
    };

    /// <summary>Standard Windows Installer properties, which aren't options of the app itself.</summary>
    private static readonly HashSet<string> StandardMsiProperties = new(StringComparer.Ordinal)
    {
        "ALLUSERS", "ADDLOCAL", "ADDSOURCE", "ADDDEFAULT", "ADVERTISE", "REMOVE", "REINSTALL", "REINSTALLMODE", "REBOOT", "REBOOTPROMPT",
        "COMPANYNAME", "USERNAME", "PIDKEY", "INSTALLLEVEL", "LIMITUI", "ROOTDRIVE", "TARGETDIR", "SECURECUSTOMPROPERTIES", "TRANSFORMS",
        "PATCH", "DISABLEADVTSHORTCUTS", "DISABLEROLLBACK", "EXECUTEACTION", "EXECUTEMODE", "FILEADDDEFAULT", "FILEADDLOCAL", "FILEADDSOURCE",
        "INSTALLATIONTYPE", "LOGACTION", "PRIMARYFOLDER", "PROMPTROLLBACKCOST", "SOURCELIST", "TRANSFORMSATSOURCE", "TRANSFORMSSECURE",
        "DEFAULTUIFONT", "ERRORDIALOG", "SHORTFILENAMES", "UPGRADINGPRODUCTCODE", "ACTION", "SOURCEDIR", "SETUPEXEDIR",
    };

    private static readonly string[] StandardMsiPrefixes = ["ARP", "MSI", "VSD", "WIX", "_"];

    private static readonly string[] StandardMsiSuffixes = ["FOUND", "DETECTED", "INSTALLED", "_PRESENT", "EXISTS", "_DIR_SEARCH"];

    /// <summary>Words that stay lower case in a label even when the option name capitalises them.</summary>
    private static readonly HashSet<string> CommonWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "install", "installs", "include", "exclude", "enable", "disable", "skip", "allow", "add", "remove", "start", "use", "show", "hide",
        "create", "launch", "run", "keep", "set", "force", "prevent", "suppress", "plugin", "plug", "in", "on", "of", "for", "the", "to",
        "and", "or", "all", "auto", "update", "updates", "check", "count", "stream", "mode", "service", "services", "server", "client",
        "agent", "desktop", "shortcut", "shortcuts", "icon", "icons", "store", "name", "folder", "dir", "directory", "path", "upgrade",
        "reboot", "restart", "lock", "machine", "users", "user", "standard", "priority", "rollout", "defer", "logon", "credential",
        "capture", "dynamic", "context", "default", "self", "local", "endpoint", "recording", "session", "device", "trust", "browser",
        "engine", "third", "party", "offline", "installer", "debug", "clean", "detect", "telemetry", "language", "url", "app", "apps",
        "protection", "level", "pass", "through", "sign", "single", "support", "feedback", "data", "file", "files", "type", "version",
        "menu", "startup", "login", "first", "time", "setup", "triggered", "updater", "features", "feature", "component",
        "components", "addons", "add-ons", "media", "extension", "extensions", "tray", "notifications", "theme",
        "settings", "setting", "channel", "preview", "stable", "chat", "meeting", "meetings", "video", "audio", "camera", "printer",
        "printing", "proxy", "cache", "log", "logs", "logging", "usage", "help", "report", "reports", "crash", "error", "errors",
        "policy", "policies", "security", "password", "account", "accounts", "connection", "network", "remote", "web", "online",
        "license", "licence", "key", "certificate", "registry", "profile", "profiles", "sync", "backup", "screen", "window",
    };

    private static readonly Dictionary<string, string> WordReplacements = new(StringComparer.OrdinalIgnoreCase)
    {
        ["plugin"] = "plug-in",
        ["plugins"] = "plug-ins",
        ["addons"] = "add-ons",
        ["addon"] = "add-on",
        ["ms"] = "Microsoft",
        ["dir"] = "folder",
        ["installdir"] = "install folder",
        ["addlocal"] = "components to install",
        ["sson"] = "single sign-on",
    };

    /// <summary>Verbs an option name can start with, with how to say yes and no to it.</summary>
    private static readonly Dictionary<string, (string Yes, string No)> Verbs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["install"] = ("Install", "Don't install"),
        ["include"] = ("Include", "Leave out"),
        ["enable"] = ("Turn on", "Turn off"),
        ["add"] = ("Add", "Don't add"),
        ["create"] = ("Create", "Don't create"),
        ["start"] = ("Start", "Don't start"),
        ["launch"] = ("Launch", "Don't launch"),
        ["allow"] = ("Allow", "Don't allow"),
        ["use"] = ("Use", "Don't use"),
        ["show"] = ("Show", "Hide"),
        ["deploy"] = ("Deploy", "Don't deploy"),
        ["register"] = ("Register", "Don't register"),
    };

    private static readonly string[] SetupWordsForSegmenting =
    [
        "install", "include", "exclude", "enable", "disable", "skip", "allow", "start", "clean", "detect", "force", "self", "service",
        "plugin", "teams", "zoom", "webex", "update", "check", "stream", "count", "defer", "auto", "rollout", "priority", "mode", "store",
        "desktop", "shortcut", "app", "protection", "sson", "ceip", "dir", "folder", "client", "name", "agent", "server", "url", "ms",
        "offline", "installer", "debug", "dynamic", "context", "logon", "credential", "capture", "add", "ons", "on", "local", "path",
        "menu", "keep", "user", "users", "settings", "channel", "chat", "meetings", "telemetry", "log", "proxy", "cache", "license",
        "key", "remove", "show", "hide", "create", "icon", "language", "machine", "per", "all", "profile", "sync", "report",
    ];

    // ------------------------------------------------------------------ the installer's usage text

    [GeneratedRegex(@"^[ \t]*(?<p>/|--?)(?<name>[A-Za-z][A-Za-z0-9_\-]*)(?<arg>[ \t]*[=:]?[ \t]*(?:<[^>\r\n]+>|\[[^\]\r\n]+\]))?(?:[ \t]+-[ \t]+|[ \t]{2,}|\t+)(?<desc>\S[^\r\n]*?)[ \t]*(?=\r?$)", RegexOptions.Multiline)]
    private static partial Regex HelpLine();

    [GeneratedRegex(@"(?<![\w""\\/.:])(?<p>/|--?)?(?<name>[A-Za-z][A-Za-z0-9_]*)[ \t]*=[ \t]*(?<val>""[^""\r\n]*""|[^\s""\[\]]+)")]
    private static partial Regex Assignment();

    [GeneratedRegex(@"(?<=\s)(?<p>/|--?)(?<name>[A-Za-z][A-Za-z0-9_]*)(?=\s|$)")]
    private static partial Regex BareSwitch();

    [GeneratedRegex(@"\[\s*(?:defaults?|default\s+is)\s+(?:to\s+|is\s+)?'?(?<d>[^\]']+?)'?\s*\]", RegexOptions.IgnoreCase)]
    private static partial Regex DefaultNote();

    [GeneratedRegex(@"\((?<v>[A-Za-z0-9_.\-]+)\)")]
    private static partial Regex ParenthesisedValue();

    [GeneratedRegex(@"MSI\s+propert", RegexOptions.IgnoreCase)]
    private static partial Regex MsiPropertyMention();

    [GeneratedRegex(@"<WixStdbaOverridableVariable\s+Name=""(?<name>[A-Za-z_][A-Za-z0-9_]*)""")]
    private static partial Regex BurnOverridable();

    /// <summary>True when the text reads like a usage message: at least three lines that each start with a switch and explain it.</summary>
    public static bool LooksLikeHelp(string text) => HelpLine().Matches((text ?? string.Empty).TrimStart('\uFEFF')).Count >= 3;

    /// <summary>The switches a usage message lists at the start of its lines, such as /silent and /noreboot, or none when it isn't one.</summary>
    public static List<string> SwitchesIn(string text)
    {
        var clean = (text ?? string.Empty).TrimStart('\uFEFF');
        return LooksLikeHelp(clean)
            ? HelpLine().Matches(clean).Select(m => m.Groups["p"].Value + m.Groups["name"].Value.TrimEnd('-')).Distinct(StringComparer.Ordinal).ToList()
            : [];
    }

    /// <summary>Reads the options a usage message lists, with their descriptions, values and defaults.</summary>
    public static List<InstallerOption> FromHelp(string text, string origin)
    {
        text = (text ?? string.Empty).TrimStart('\uFEFF');
        var options = new List<InstallerOption>();
        var byName = new Dictionary<string, InstallerOption>(StringComparer.OrdinalIgnoreCase);
        if (!LooksLikeHelp(text))
        {
            return FromBurnData(text, origin);
        }

        foreach (Match m in HelpLine().Matches(text))
        {
            var name = m.Groups["name"].Value.TrimEnd('-');
            if (Handled.Contains(name) || byName.ContainsKey(name) || name.Length < 2)
            {
                continue;
            }

            var description = m.Groups["desc"].Value.Trim();
            var defaultValue = string.Empty;
            if (DefaultNote().Match(description) is { Success: true } note)
            {
                defaultValue = note.Groups["d"].Value.Trim();
                description = description.Remove(note.Index, note.Length).Trim();
            }

            var option = new InstallerOption
            {
                Name = name,
                Prefix = m.Groups["p"].Value,
                Kind = OptionKind.Flag,
                Origin = OptionOrigin.Help,
                Description = Sentence(description),
                Confidence = Confidence.High,
                FoundIn = [origin],
            };

            var choices = ChoicesIn(description);
            if (choices.Count >= 2)
            {
                option.Kind = OptionKind.Value;
                option.Choices = choices;
            }
            else if (m.Groups["arg"].Success)
            {
                var argText = m.Groups["arg"].Value.TrimStart();
                if (argText.StartsWith('=') || argText.StartsWith(':'))
                {
                    option.Kind = OptionKind.Value;
                }
                else
                {
                    // Takes something after a space, such as /extract <folder>: not an install choice Packwright can offer.
                    continue;
                }
            }

            if (defaultValue.Length > 0)
            {
                option.Default = defaultValue;
            }

            byName[name] = option;
            options.Add(option);
        }

        // Example command lines show which options take values, what the values look like and what the defaults are.
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('<'))
            {
                continue;
            }

            var assignments = Assignment().Matches(line).ToList();
            var isExample = line.Contains(".exe", StringComparison.OrdinalIgnoreCase) || assignments.Count >= 2;
            if (!isExample)
            {
                continue;
            }

            foreach (Match bare in BareSwitch().Matches(" " + line))
            {
                var name = bare.Groups["name"].Value;
                if (!Handled.Contains(name) && !byName.ContainsKey(name) && name.Length >= 3 && !Placeholders.Contains(name))
                {
                    var option = new InstallerOption { Name = name, Prefix = bare.Groups["p"].Value, Kind = OptionKind.Flag, Origin = OptionOrigin.Help, Confidence = Confidence.High, FoundIn = [origin] };
                    byName[name] = option;
                    options.Add(option);
                }
            }

            InstallerOption? last = null;
            foreach (var a in assignments)
            {
                var name = a.Groups["name"].Value;
                if (Placeholders.Contains(name) || Handled.Contains(name) || name.Length < 3)
                {
                    continue;
                }

                var value = a.Groups["val"].Value.Trim('"');
                if (!byName.TryGetValue(name, out var option))
                {
                    option = new InstallerOption
                    {
                        Name = name,
                        Prefix = a.Groups["p"].Value,
                        Origin = OptionOrigin.Help,
                        Confidence = Confidence.High,
                        FoundIn = [origin],
                    };
                    byName[name] = option;
                    options.Add(option);
                }

                option.Kind = OptionKind.Value;
                if (option.Prefix.Length == 0 && a.Groups["p"].Value.Length > 0)
                {
                    option.Prefix = a.Groups["p"].Value;
                }

                AddValue(option, value);
                last = option;
            }

            if (last is not null && DefaultNote().Match(line) is { Success: true } d)
            {
                last.Default = d.Groups["d"].Value.Trim();
                AddValue(last, last.Default);
            }
        }

        foreach (var option in options)
        {
            Finish(option);
        }

        return options;
    }

    /// <summary>
    /// Reads the values a description puts in brackets, with the words before each as its meaning:
    /// "Enables automatic update (auto), enables manual update (manual)" gives auto and manual.
    /// </summary>
    private static List<OptionChoice> ChoicesIn(string description)
    {
        var choices = new List<OptionChoice>();
        var from = 0;
        foreach (Match m in ParenthesisedValue().Matches(description))
        {
            var before = description[from..m.Index];
            var orAt = before.LastIndexOf(" or ", StringComparison.Ordinal);
            var start = Math.Max(Math.Max(before.LastIndexOf(',') + 1, before.LastIndexOf(';') + 1), orAt >= 0 ? orAt + 4 : 0);
            var meaning = before[start..].Trim();
            from = m.Index + m.Length;
            var value = m.Groups["v"].Value;
            if (!choices.Any(c => string.Equals(c.Value, value, StringComparison.OrdinalIgnoreCase)))
            {
                choices.Add(new OptionChoice { Value = value, Label = meaning.Length > 0 ? $"{char.ToUpperInvariant(meaning[0])}{meaning[1..]} ({value})" : value });
            }
        }

        // "Enables (true) or disables (false) the Customer Improvement Program (CEIP)": the abbreviation isn't a value.
        if (choices.Count(c => IsBoolean(c.Value)) >= 2)
        {
            choices.RemoveAll(c => !IsBoolean(c.Value));
        }

        // "Gets updates from the stable channel (stable) or the preview channel (preview)": the first meaning carries the
        // verb the others leave out, so it starts after its last linking word, as theirs do.
        var meanings = choices.Select(c => Meaning(c.Label, c.Value).Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToList();
        if (meanings.Count >= 2 && meanings.Skip(1).All(w => w.Length > 0 && w.Length < meanings[0].Length))
        {
            var at = Array.FindLastIndex(meanings[0], w => LinkingWords.Contains(w));
            if (at >= 0 && at < meanings[0].Length - 1)
            {
                meanings[0] = meanings[0][(at + 1)..];
            }
        }

        for (var i = 0; i < choices.Count; i++)
        {
            var words = meanings[i].ToList();
            if (words.Count > 1 && words[0] is "the" or "The" or "a" or "A" or "an" or "An")
            {
                words.RemoveAt(0);
            }

            if (words.Count > 0)
            {
                var meaning = string.Join(' ', words);
                choices[i].Label = $"{char.ToUpperInvariant(meaning[0])}{meaning[1..]} ({choices[i].Value})";
            }
        }

        return choices;
    }

    private static readonly HashSet<string> LinkingWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "from", "to", "in", "into", "on", "as", "with", "using", "use", "be", "either", "for",
    };

    private static string Meaning(string label, string value)
    {
        var suffix = $" ({value})";
        return label.EndsWith(suffix, StringComparison.Ordinal) ? label[..^suffix.Length] : string.Empty;
    }

    /// <summary>A WiX Burn bundle lists the variables it lets the command line set.</summary>
    private static List<InstallerOption> FromBurnData(string text, string origin) =>
        BurnOverridable().Matches(text).Select(m => m.Groups["name"].Value).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(name =>
            {
                var option = new InstallerOption
                {
                    Name = name,
                    Prefix = string.Empty,
                    Kind = OptionKind.Value,
                    Origin = OptionOrigin.Help,
                    Confidence = Confidence.High,
                    Description = "A setting the bundle lets the command line change.",
                    FoundIn = [origin],
                };
                Finish(option);
                return option;
            }).ToList();

    /// <summary>True when the usage text says the installer passes MSI properties on to the packages inside it.</summary>
    public static bool MentionsMsiProperties(string text) => MsiPropertyMention().IsMatch(text);

    private static void AddValue(InstallerOption option, string value)
    {
        var escaped = Generation.Ps.EscapeVariables(value);
        if (value.Length == 0 || option.Choices.Any(c => string.Equals(Generation.Ps.UnescapeVariables(c.Value), value, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        if (IsBoolean(value) || option.Choices.Count > 0)
        {
            option.Choices.Add(new OptionChoice { Value = escaped });
        }
        else if (option.Example.Length == 0)
        {
            option.Example = value;
        }
    }

    // ------------------------------------------------------------------ the setup program's code

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]{2,47}$")]
    private static partial Regex IdentifierShape();

    [GeneratedRegex(@"(?:CommandLine|Commandline|Cmdline|CmdLine)(?:Parameter|Param|Switch|Arg|Argument|Option)s?_(?<n>[A-Za-z][A-Za-z0-9]*(?:_[A-Z0-9]+)*)")]
    private static partial Regex CommandLineMember();

    [GeneratedRegex(@"command[\s_-]*line|cmd[\s_-]*line", RegexOptions.IgnoreCase)]
    private static partial Regex CommandLineContext();

    [GeneratedRegex(@"^(?:Get|Set|Is|Has|On|Try)[A-Z]|(?i:exception|commandline|param|argument|^ctx_|^hkey_|^software$|^system$)", RegexOptions.None)]
    private static partial Regex NotAnOption();

    private sealed class CodeEvidence
    {
        public HashSet<string> Spellings { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Values { get; } = new(StringComparer.Ordinal);

        public HashSet<string> Examples { get; } = new(StringComparer.Ordinal);

        public HashSet<string> NearCommandLine { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> Members { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> Compared { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool AsString { get; set; }

        /// <summary>
        /// Spelt in lower case and in capitals or PascalCase: a parser that lower-cases what it's given, and the property it passes on.
        /// </summary>
        public bool CaseFamily => Spellings.Count >= 2 && Spellings.First().Length >= 6
            && Spellings.Any(s => s.All(c => !char.IsLetter(c) || char.IsLower(c)))
            && Spellings.Any(s => char.IsUpper(s[0]));

        public int Signals => (Compared.Count > 0 ? 1 : 0) + (Members.Count > 0 ? 1 : 0) + (NearCommandLine.Count > 0 ? 1 : 0) + (CaseFamily ? 1 : 0);

        public bool Qualifies => Signals >= 2 || (Members.Count > 0 && AsString);
    }

    /// <summary>
    /// Finds option names in the code that reads the setup's command line: names the code checks against values such as Y and N,
    /// members named after command-line parameters, and names that sit next to the code's command-line messages.
    /// </summary>
    /// <param name="binaries">Program files with their names.</param>
    /// <param name="ownNames">Names of files in the package and of the product, which aren't options.</param>
    public static List<InstallerOption> FromCode(IReadOnlyList<(string File, BinaryStrings Strings)> binaries, IEnumerable<string> ownNames)
    {
        var own = new HashSet<string>(ownNames.Where(n => n.Length > 0), StringComparer.OrdinalIgnoreCase);
        var evidence = new Dictionary<string, CodeEvidence>(StringComparer.OrdinalIgnoreCase);

        CodeEvidence For(string name)
        {
            if (!evidence.TryGetValue(name, out var e))
            {
                e = new CodeEvidence();
                evidence[name] = e;
            }

            return e;
        }

        bool Candidate(string s) => IdentifierShape().IsMatch(s) && !ValueWords.Contains(s) && !Handled.Contains(s) && !own.Contains(s) && !GenericWords.Contains(s)
            && !NotAnOption().IsMatch(s) && s.Any(char.IsLetter) && !s.All(char.IsDigit);

        foreach (var (file, strings) in binaries)
        {
            // Members named after command-line parameters, such as CommandLineParameter_InstallZoomPlugin, also as C++ symbols.
            foreach (var id in strings.Identifiers.Concat(strings.Native))
            {
                foreach (Match m in CommandLineMember().Matches(id))
                {
                    var name = m.Groups["n"].Value;
                    if (Candidate(name))
                    {
                        var e = For(name);
                        e.Members.Add(file);
                        e.Spellings.Add(name);
                    }
                }
            }

            foreach (var run in strings.LiteralRuns)
            {
                for (var i = 0; i + 1 < run.Count; i++)
                {
                    var first = run[i];
                    if (!Candidate(first))
                    {
                        continue;
                    }

                    // A name checked against yes/no words, such as INSTALLMSTEAMSPLUGIN and Y, or ENABLE_SSON and TRUE, 1 and YES.
                    var compared = run.Skip(i + 1).TakeWhile(v => IsBoolean(v) || string.Equals(v, first, StringComparison.Ordinal)).Where(IsBoolean).ToList();
                    if (compared.Count > 0)
                    {
                        var e = For(first);
                        e.Compared.Add(file);
                        e.Spellings.Add(first);
                        foreach (var v in compared.Where(v => Family(v) == Family(compared[0])))
                        {
                            e.Values.Add(v);
                        }
                    }
                    else if (IsAllCaps(first) && IsAllCaps(run[i + 1]) && IdentifierShape().IsMatch(run[i + 1]) && !ValueWords.Contains(run[i + 1]))
                    {
                        // A property set to a value, such as ADDONS and WEBEXVDIPLUGIN. Only an example: lists of names look the same.
                        For(first).Examples.Add(run[i + 1]);
                    }
                }
            }

            MarkNeighbours(strings.Literals, file, Candidate, For);
            MarkNeighbours(strings.Native, file, Candidate, For);
        }

        // Record every spelling each candidate has anywhere, which also shows whether it's used as a string at all.
        foreach (var (_, strings) in binaries)
        {
            foreach (var s in strings.Literals.Concat(strings.Native))
            {
                if (evidence.TryGetValue(s, out var e))
                {
                    e.Spellings.Add(s);
                    e.AsString = true;
                }
            }
        }

        var options = new List<InstallerOption>();
        var shown = evidence.Where(p => p.Value.Qualifies).ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, e) in shown)
        {
            var values = e.Values.ToList();
            var name = BestSpelling(e.Spellings, key);
            var flagOnly = values.Count > 0 && values.All(v => TrueWords.Contains(v)) && !e.Spellings.All(IsAllCaps);
            var option = new InstallerOption
            {
                Name = name,
                Origin = OptionOrigin.Code,
                Confidence = e.Signals >= 3 ? Confidence.Medium : Confidence.Low,
                FoundIn = e.Compared.Concat(e.Members).Concat(e.NearCommandLine).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            };

            var hasCapitals = e.Spellings.Any(s => IsAllCaps(s) && s.Length >= 4);
            if (flagOnly || (values.Count == 0 && !hasCapitals))
            {
                option.Kind = OptionKind.Flag;
                option.Prefix = "/";
            }
            else
            {
                option.Kind = OptionKind.Value;
                if (values.Count == 0)
                {
                    // Spelt in capitals and checked against no yes/no word: a property, written like ADDONS=WebexVDIPlugin.
                    option.Name = e.Spellings.First(s => IsAllCaps(s) && s.Length >= 4);
                }

                option.Prefix = IsAllCaps(option.Name) ? string.Empty : "/";
                foreach (var v in values.OrderBy(v => FalseWords.Contains(v) ? 1 : 0))
                {
                    AddValue(option, v);
                }

                if (option.Choices.Count == 0)
                {
                    option.Example = e.Examples.FirstOrDefault(x => !shown.ContainsKey(x)) ?? string.Empty;
                }
            }

            Finish(option);
            var file = option.FoundIn.FirstOrDefault() ?? "the setup";
            option.Description = option.Choices.Count > 0 && e.Compared.Count > 0
                ? $"{file} checks this option for {Or(option.Choices.Select(c => c.Value))}."
                : $"{file} reads this option from its command line.";
            options.Add(option);
        }

        return options.OrderByDescending(o => o.Confidence).ThenBy(o => o.Label, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void MarkNeighbours(List<string> strings, string file, Func<string, bool> candidate, Func<string, CodeEvidence> evidence)
    {
        const int reach = 3;
        for (var i = 0; i < strings.Count; i++)
        {
            if (strings[i].Length < 12 || !CommandLineContext().IsMatch(strings[i]) || strings[i].Contains('\\'))
            {
                continue;
            }

            for (var j = Math.Max(0, i - reach); j <= Math.Min(strings.Count - 1, i + reach); j++)
            {
                if (j != i && candidate(strings[j]))
                {
                    var e = evidence(strings[j]);
                    e.NearCommandLine.Add(file);
                    e.Spellings.Add(strings[j]);
                }
            }
        }
    }

    /// <summary>Picks the spelling that reads best: InstallMSTeamsPlugin over INSTALLMSTEAMSPLUGIN over installmsteamsplugin.</summary>
    private static string BestSpelling(IEnumerable<string> spellings, string fallback)
    {
        var list = spellings.ToList();
        return list.FirstOrDefault(s => char.IsUpper(s[0]) && s.Any(char.IsLower) && s.Skip(1).Any(char.IsUpper))
            ?? list.FirstOrDefault(s => s.Any(char.IsLower) && s.Any(char.IsUpper))
            ?? list.FirstOrDefault(IsAllCaps)
            ?? list.FirstOrDefault()
            ?? fallback;
    }

    // ------------------------------------------------------------------ MSI packages

    /// <summary>The public properties of an MSI package that aren't standard Windows Installer ones, with their defaults.</summary>
    public static List<InstallerOption> FromMsi(string msiName, IReadOnlyDictionary<string, string> properties)
    {
        var options = new List<InstallerOption>();
        foreach (var (name, value) in properties.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (!IsAllCaps(name) || name.Length < 3 || StandardMsiProperties.Contains(name)
                || StandardMsiPrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal))
                || StandardMsiSuffixes.Any(s => name.EndsWith(s, StringComparison.Ordinal)))
            {
                continue;
            }

            var option = new InstallerOption
            {
                Name = name,
                Prefix = string.Empty,
                Kind = OptionKind.Value,
                Origin = OptionOrigin.Msi,
                Default = value,
                Confidence = Confidence.Medium,
                FoundIn = [msiName],
                Description = value.Length > 0 ? $"A setting of {msiName}, which is {value} unless you change it." : $"A setting of {msiName}, empty unless you set it.",
            };

            if (IsBoolean(value))
            {
                AddValue(option, value);
            }
            else if (value.Length > 0)
            {
                option.Example = value;
            }

            Finish(option);
            options.Add(option);
        }

        return options;
    }

    // ------------------------------------------------------------------ putting it together

    /// <summary>Combines what each source found: the usage text leads, the code and MSI packages add values, defaults and places.</summary>
    public static List<InstallerOption> Merge(IEnumerable<InstallerOption> help, IEnumerable<InstallerOption> code, IEnumerable<InstallerOption> msi)
    {
        var result = new List<InstallerOption>();
        var byName = new Dictionary<string, InstallerOption>(StringComparer.OrdinalIgnoreCase);
        foreach (var option in help.Concat(code).Concat(msi))
        {
            if (!byName.TryGetValue(option.Name, out var existing))
            {
                byName[option.Name] = option;
                result.Add(option);
                continue;
            }

            foreach (var place in option.FoundIn.Where(p => !existing.FoundIn.Contains(p, StringComparer.OrdinalIgnoreCase)))
            {
                existing.FoundIn.Add(place);
            }

            if (existing.Default.Length == 0 && option.Default.Length > 0)
            {
                existing.Default = option.Default;
            }

            // The help may list an option without its values; code that compares it with Y and N shows it takes one.
            if (existing.Choices.Count == 0 && option.Choices.Count > 0 && (existing.Kind == OptionKind.Value || option.Origin == OptionOrigin.Code))
            {
                existing.Kind = OptionKind.Value;
                existing.Choices = option.Choices;
            }

            if (existing.Example.Length == 0)
            {
                existing.Example = option.Example;
            }

            if (existing.Origin == OptionOrigin.Code && option.Origin == OptionOrigin.Msi)
            {
                existing.Confidence = Confidence.Medium;
            }

            Finish(existing);
        }

        // A weak code match can enrich a documented option but should not be offered on its own.
        result.RemoveAll(o => o.IsUnconfirmedCodeOption);
        return result;
    }

    /// <summary>Fills in the label, the meaning of each choice and the opposite of a yes or no value.</summary>
    private static void Finish(InstallerOption option)
    {
        var words = Words(option.Name);
        var verb = words.Count > 1 && Verbs.TryGetValue(words[0], out var v) ? v : default;
        var trailingEnable = words.Count > 1 && words[^1].ToLowerInvariant() is "enable" or "enabled";
        if (trailingEnable)
        {
            verb = Verbs["enable"];
        }

        // A yes/no option names what it switches; its choices say Install or Don't install. A flag keeps its verb: Include SSON.
        var yesNo = option.Kind == OptionKind.Value && option.Choices.Count > 0 && option.Choices.All(c => IsBoolean(c.Value));
        var labelWords = yesNo && verb != default ? trailingEnable ? words[..^1] : words[1..] : words;
        option.Label = Label(labelWords, option.Name);

        if (yesNo)
        {
            var primaryFamily = Family(option.Choices[0].Value);
            option.Choices = option.Choices
                .Where(c => Family(c.Value) == primaryFamily)
                .ToList();

            var sample = option.Choices[0].Value;
            if (!option.Choices.Any(c => TrueWords.Contains(c.Value)))
            {
                option.Choices.Insert(0, new OptionChoice { Value = Opposite(sample) });
            }

            if (!option.Choices.Any(c => FalseWords.Contains(c.Value)))
            {
                option.Choices.Add(new OptionChoice { Value = Opposite(sample) });
            }

            option.Choices = option.Choices
                .OrderBy(c => FalseWords.Contains(c.Value) ? 1 : 0)
                .ToList();
            foreach (var choice in option.Choices)
            {
                var meaning = TrueWords.Contains(choice.Value) ? verb != default ? verb.Yes : "Yes" : verb != default ? verb.No : "No";
                choice.Label = string.Equals(meaning, choice.Value, StringComparison.OrdinalIgnoreCase) ? meaning : $"{meaning} ({choice.Value})";
            }

            return;
        }

        foreach (var choice in option.Choices.Where(c => c.Label.Length == 0))
        {
            choice.Label = Generation.Ps.UnescapeVariables(choice.Value);
        }
    }

    private static string Opposite(string value) => value.ToLowerInvariant() switch
    {
        "y" => value == "y" ? "n" : "N",
        "n" => value == "n" ? "y" : "Y",
        "yes" => CaseLike(value, "no"),
        "no" => CaseLike(value, "yes"),
        "true" => CaseLike(value, "false"),
        "false" => CaseLike(value, "true"),
        "1" => "0",
        "0" => "1",
        "on" => CaseLike(value, "off"),
        "off" => CaseLike(value, "on"),
        "enable" => CaseLike(value, "disable"),
        "disable" => CaseLike(value, "enable"),
        "enabled" => CaseLike(value, "disabled"),
        "disabled" => CaseLike(value, "enabled"),
        _ => value,
    };

    private static string CaseLike(string sample, string word) =>
        sample.All(c => !char.IsLetter(c) || char.IsUpper(c)) ? word.ToUpperInvariant()
        : char.IsUpper(sample[0]) ? char.ToUpperInvariant(word[0]) + word[1..]
        : word;

    /// <summary>Which pair of yes/no words a value belongs to, so Y isn't offered alongside FALSE.</summary>
    private static string Family(string value) => value.ToLowerInvariant() switch
    {
        "y" or "n" => "yn",
        "yes" or "no" => "yesno",
        "true" or "false" => "truefalse",
        "1" or "0" => "10",
        "on" or "off" => "onoff",
        _ => "enable",
    };

    private static bool IsBoolean(string value) => TrueWords.Contains(value) || FalseWords.Contains(value);

    private static bool IsAllCaps(string s) => s.Any(char.IsLetter) && !s.Any(char.IsLower);

    private static string Or(IEnumerable<string> values)
    {
        var list = values.ToList();
        return list.Count switch
        {
            0 => "a value",
            1 => list[0],
            _ => string.Join(", ", list.Take(list.Count - 1)) + " or " + list[^1],
        };
    }

    private static string Sentence(string text)
    {
        text = text.Trim().TrimStart('-').Trim();
        if (text.Length == 0)
        {
            return text;
        }

        text = char.ToUpperInvariant(text[0]) + text[1..];
        return text.EndsWith('.') ? text : text + ".";
    }

    // ------------------------------------------------------------------ plain-language labels

    [GeneratedRegex(@"[A-Z]+(?=[A-Z][a-z])|[A-Z]?[a-z]+|[A-Z]+|\d+")]
    private static partial Regex WordPattern();

    /// <summary>Splits an option name into words: InstallMSTeamsPlugin becomes Install, MS, Teams, Plugin.</summary>
    public static List<string> Words(string name)
    {
        var words = new List<string>();
        foreach (var part in name.Split(['_', '-', '.'], StringSplitOptions.RemoveEmptyEntries))
        {
            if ((part.All(char.IsLower) || part.All(c => char.IsUpper(c) || char.IsDigit(c))) && part.Length > 8)
            {
                var pieces = Segment(part.ToLowerInvariant());
                words.AddRange(part.All(char.IsLower) ? pieces : pieces.Select(p => p.ToUpperInvariant()));
                continue;
            }

            words.AddRange(WordPattern().Matches(part).Select(m => m.Value));
        }

        for (var i = 0; i + 1 < words.Count; i++)
        {
            if (string.Equals(words[i], "add", StringComparison.OrdinalIgnoreCase) && string.Equals(words[i + 1], "ons", StringComparison.OrdinalIgnoreCase))
            {
                words[i] = "addons";
                words.RemoveAt(i + 1);
            }
        }

        return words;
    }

    /// <summary>Splits a run of lower-case letters such as installzoomplugin into words Packwright knows.</summary>
    private static List<string> Segment(string text)
    {
        var best = new List<string>?[text.Length + 1];
        best[0] = [];
        for (var i = 0; i < text.Length; i++)
        {
            if (best[i] is not { } so)
            {
                continue;
            }

            foreach (var word in SetupWordsForSegmenting)
            {
                if (string.CompareOrdinal(text, i, word, 0, word.Length) == 0 && i + word.Length <= text.Length)
                {
                    var next = so.Append(word).ToList();
                    if (best[i + word.Length] is not { } existing || existing.Count > next.Count)
                    {
                        best[i + word.Length] = next;
                    }
                }
            }
        }

        return best[text.Length] ?? [text];
    }

    private static string Label(IReadOnlyList<string> words, string name)
    {
        if (words.Count == 0)
        {
            return name;
        }

        var allCaps = IsAllCaps(name);
        var parts = new List<string>();
        foreach (var word in words)
        {
            var text = WordReplacements.TryGetValue(word, out var replaced) ? replaced
                : CommonWords.Contains(word) ? word.ToLowerInvariant()
                : allCaps && word.Length <= 4 && word.All(char.IsLetter) ? word
                : allCaps ? word.ToLowerInvariant()
                : word;
            parts.Add(text);
        }

        var label = string.Join(' ', parts);
        return char.ToUpperInvariant(label[0]) + label[1..];
    }

    // ------------------------------------------------------------------ reading and writing argument strings

    /// <summary>The option as it goes on the command line with <paramref name="value"/>.</summary>
    public static string Token(InstallerOption option, string value)
    {
        if (option.Kind == OptionKind.Flag)
        {
            return option.Prefix + option.Name;
        }

        var inner = value.Trim('"');
        if (inner.Length == 0 || inner.Any(char.IsWhiteSpace))
        {
            // A trailing backslash before the closing quote escapes the quote in CommandLineToArgvW.
            var safe = inner.Length > 3 && inner.EndsWith('\\') ? inner.TrimEnd('\\') : inner;
            if (safe.EndsWith('\\'))
            {
                safe += "\\";
            }

            return $"{option.Prefix}{option.Name}=\"{safe}\"";
        }

        return $"{option.Prefix}{option.Name}={inner}";
    }

    /// <summary>The value the arguments give the option, "on" for a flag that's present, or null when they don't mention it.</summary>
    public static string? CurrentValue(string arguments, InstallerOption option)
    {
        foreach (var text in SplitArgumentTokens(arguments ?? string.Empty))
        {
            if (TryMatchOptionToken(text, option, out var value))
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>Sets the option in the arguments, replacing any value they already give it, or removes it when <paramref name="value"/> is null or empty.</summary>
    public static string Apply(string arguments, InstallerOption option, string? value)
    {
        var input = arguments ?? string.Empty;
        var kept = new List<string>();
        foreach (var text in SplitArgumentTokens(input))
        {
            if (!TryMatchOptionToken(text, option, out _))
            {
                kept.Add(text);
            }
        }

        var without = string.Join(' ', kept);
        if (string.IsNullOrEmpty(value))
        {
            return without;
        }

        var token = Token(option, value);
        return without.Length == 0 ? token : $"{without} {token}";
    }

    private static List<string> SplitArgumentTokens(string arguments)
    {
        var tokens = new List<string>();
        var i = 0;
        var n = arguments.Length;
        while (i < n)
        {
            while (i < n && char.IsWhiteSpace(arguments[i]))
            {
                i++;
            }

            if (i >= n)
            {
                break;
            }

            var start = i;
            var inQuotes = false;
            while (i < n)
            {
                var c = arguments[i];
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                    i++;
                    continue;
                }

                if (!inQuotes && char.IsWhiteSpace(c))
                {
                    // Keep "NAME = value" or "NAME= value" together as one option token.
                    var peek = i;
                    while (peek < n && (arguments[peek] is ' ' or '\t'))
                    {
                        peek++;
                    }

                    var endedWithSep = i > start && arguments[i - 1] is '=' or ':';
                    var nextIsSep = peek < n && arguments[peek] is '=' or ':';
                    if (endedWithSep && peek < n && !StartsSwitch(arguments, peek))
                    {
                        i = peek;
                        continue;
                    }

                    if (nextIsSep)
                    {
                        var valStart = peek + 1;
                        while (valStart < n && (arguments[valStart] is ' ' or '\t'))
                        {
                            valStart++;
                        }

                        if (valStart < n && !StartsSwitch(arguments, valStart))
                        {
                            i = valStart;
                            continue;
                        }

                        i = peek + 1;
                        break;
                    }

                    break;
                }

                i++;
            }

            tokens.Add(arguments[start..i]);
        }

        return tokens;

        static bool StartsSwitch(string s, int index) =>
            s[index] == '/' || (s[index] == '-' && index + 1 < s.Length && !char.IsAsciiDigit(s[index + 1]));
    }

    private static bool TryMatchOptionToken(string token, InstallerOption option, out string value)
    {
        value = string.Empty;
        if (token.Length == 0 || token[0] == '"')
        {
            return false;
        }

        // Find the first '=' or ':' outside quotes.
        var sep = -1;
        var inQuotes = false;
        for (var i = 0; i < token.Length; i++)
        {
            if (token[i] == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (!inQuotes && token[i] is '=' or ':')
            {
                sep = i;
                break;
            }
        }

        var rawKey = (sep >= 0 ? token[..sep] : token).Trim();
        var hasPrefix = false;
        string name;
        if (rawKey.StartsWith("--", StringComparison.Ordinal))
        {
            hasPrefix = true;
            name = rawKey[2..];
        }
        else if (rawKey.Length > 0 && rawKey[0] is '/' or '-')
        {
            hasPrefix = true;
            name = rawKey[1..];
        }
        else
        {
            name = rawKey;
        }

        if (!string.Equals(name, option.Name, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (option.Kind == OptionKind.Flag)
        {
            if (option.Prefix.Length > 0 && !hasPrefix)
            {
                return false;
            }

            if (sep >= 0)
            {
                value = token[(sep + 1)..].Trim().Trim('"');
                return true;
            }

            value = "on";
            return true;
        }

        // OptionKind.Value requires an explicit = or : assignment (with or without prefix, e.g. InstallZoomPlugin=N or /InstallZoomPlugin=N).
        if (sep < 0)
        {
            return false;
        }

        value = token[(sep + 1)..].Trim().Trim('"');
        return true;
    }

    /// <summary>Joins a list of names in a sentence: a, b and c.</summary>
    public static string List(IEnumerable<string> items)
    {
        var list = items.ToList();
        return list.Count switch
        {
            0 => string.Empty,
            1 => list[0],
            _ => string.Join(", ", list.Take(list.Count - 1)) + " and " + list[^1],
        };
    }
}
