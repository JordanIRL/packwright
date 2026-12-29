using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Packwright.Core.Generation;
using Packwright.Core.Import;
using Packwright.Core.Models;

namespace Packwright.Core.Packaging;

/// <summary>
/// Changes individual values in the toolkit's config.psd1 and strings.psd1 while keeping their comments
/// and layout. Keys are addressed by their dotted path, for example "UI.DialogStyle".
/// </summary>
public static partial class Psd1Patcher
{
    [GeneratedRegex(@"^(?<indent>\s*)(?<key>[A-Za-z_][\w-]*)\s*=\s*(?<value>.*)$")]
    private static partial Regex Assignment();

    /// <summary>Applies the patches. Values must already be PowerShell literals.</summary>
    public static string Apply(string content, IReadOnlyDictionary<string, string> patches, out List<string> notFound)
    {
        var original = content;
        var hasBom = content.StartsWith('\uFEFF');
        if (hasBom)
        {
            content = content[1..];
        }

        var lineEnding = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n"
            : content.Contains('\n') ? "\n"
            : content.Contains('\r') ? "\r"
            : "\r\n";
        var remaining = new Dictionary<string, string>(patches, StringComparer.OrdinalIgnoreCase);
        var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var stack = new List<string>();
        var signatureStart = Array.FindIndex(lines, l => l.TrimStart().StartsWith("# SIG # Begin signature block", StringComparison.Ordinal));
        var limit = signatureStart >= 0 ? signatureStart : lines.Length;
        var output = new List<string>(lines.Length);
        var changed = false;
        var inBlockComment = false;

        for (var i = 0; i < limit; i++)
        {
            var line = lines[i];
            var code = StripComments(line, ref inBlockComment);
            var trimmed = code.Trim();
            if (trimmed.Length == 0)
            {
                output.Add(line);
                continue;
            }

            var m = Assignment().Match(code);
            if (m.Success)
            {
                var key = m.Groups["key"].Value;
                var value = m.Groups["value"].Value.Trim();
                if (value.StartsWith("@{", StringComparison.Ordinal) && !value.EndsWith('}'))
                {
                    stack.Add(key);
                    output.Add(line);
                    continue;
                }

                if (value.Length == 0 && TryFindNextHashtableBrace(lines, i + 1, limit, inBlockComment, out var braceLine, out var braceEndInBlock))
                {
                    stack.Add(key);
                    for (var j = i; j <= braceLine; j++)
                    {
                        output.Add(lines[j]);
                    }

                    inBlockComment = braceEndInBlock;
                    i = braceLine;
                    continue;
                }

                var eqIndex = code.IndexOf('=', m.Groups["key"].Index + m.Groups["key"].Length);
                var rawValue = eqIndex >= 0 ? line[(eqIndex + 1)..] : m.Groups["value"].Value;
                var endLine = FindValueEndLine(lines, i, rawValue, limit, out var endInBlock, out var closingTail, out var closingBraces);
                inBlockComment = endInBlock;
                var path = string.Join('.', stack.Skip(1).Append(key));
                if (remaining.Remove(path, out var replacement))
                {
                    var prefix = line[..m.Groups["key"].Index];
                    var replacementLines = replacement.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                    if (closingTail.Length > 0)
                    {
                        replacementLines[^1] += " " + closingTail;
                    }

                    output.Add($"{prefix}{key} = {replacementLines[0]}");
                    for (var r = 1; r < replacementLines.Length; r++)
                    {
                        output.Add(replacementLines[r]);
                    }

                    changed = true;
                    inBlockComment = closingTail.Length > 0 && endInBlock;
                }
                else
                {
                    for (var j = i; j <= endLine; j++)
                    {
                        output.Add(lines[j]);
                    }
                }

                for (var pop = 0; pop < closingBraces && stack.Count > 0; pop++)
                {
                    stack.RemoveAt(stack.Count - 1);
                }

                i = endLine;
                continue;
            }

            if (trimmed == "@{")
            {
                stack.Add("<root>");
                output.Add(line);
                continue;
            }

            if (trimmed.StartsWith('}') && stack.Count > 0)
            {
                foreach (var ch in trimmed)
                {
                    if (ch == '}' && stack.Count > 0)
                    {
                        stack.RemoveAt(stack.Count - 1);
                    }
                    else if (!char.IsWhiteSpace(ch) && ch != ';')
                    {
                        break;
                    }
                }
            }

            output.Add(line);
        }

        notFound = [.. remaining.Keys];
        if (!changed)
        {
            return original;
        }

        if (signatureStart >= 0)
        {
            // The Authenticode signature no longer matches; drop it so the file can be re-signed cleanly.
            while (output.Count > 0 && output[^1].Trim().Length == 0)
            {
                output.RemoveAt(output.Count - 1);
            }

            output.Add(string.Empty);
        }

        return (hasBom ? "\uFEFF" : string.Empty) + string.Join(lineEnding, output);
    }

    private static int FindValueEndLine(string[] lines, int startLine, string initialValue, int limit,
        out bool endInBlockComment, out string closingTail, out int closingBraces)
    {
        var inBlock = false;
        var inSingle = false;
        var inDouble = false;
        var started = false;
        var parenDepth = 0;
        var braceDepth = 0;
        var lastTokenChar = '\0';
        var currentLine = startLine;
        var segment = initialValue;
        closingTail = string.Empty;
        closingBraces = 0;

        while (true)
        {
            if (!started && !inBlock)
            {
                var trimmed = segment.Trim();
                if (trimmed.Length >= 2 && trimmed[0] == '@' && (IsSingleQuoteChar(trimmed[1]) || IsDoubleQuoteChar(trimmed[1])))
                {
                    var isSingleHere = IsSingleQuoteChar(trimmed[1]);
                    endInBlockComment = false;
                    for (var lineIndex = currentLine + 1; lineIndex < limit; lineIndex++)
                    {
                        var candidate = lines[lineIndex];
                        if (candidate.Length >= 2 && candidate[1] == '@'
                            && (isSingleHere ? IsSingleQuoteChar(candidate[0]) : IsDoubleQuoteChar(candidate[0])))
                        {
                            return lineIndex;
                        }
                    }

                    return limit - 1;
                }
            }

            for (var i = 0; i < segment.Length; i++)
            {
                var c = segment[i];
                if (inBlock)
                {
                    if (c == '#' && i + 1 < segment.Length && segment[i + 1] == '>')
                    {
                        inBlock = false;
                        i++;
                    }
                }
                else if (inSingle)
                {
                    started = true;
                    lastTokenChar = '\'';
                    if (IsSingleQuoteChar(c))
                    {
                        if (i + 1 < segment.Length && IsSingleQuoteChar(segment[i + 1]))
                        {
                            i++;
                        }
                        else
                        {
                            inSingle = false;
                        }
                    }
                }
                else if (inDouble)
                {
                    started = true;
                    lastTokenChar = '"';
                    if (c == '`' && i + 1 < segment.Length)
                    {
                        i++;
                    }
                    else if (IsDoubleQuoteChar(c))
                    {
                        if (i + 1 < segment.Length && IsDoubleQuoteChar(segment[i + 1]))
                        {
                            i++;
                        }
                        else
                        {
                            inDouble = false;
                        }
                    }
                }
                else if (c == '<' && i + 1 < segment.Length && segment[i + 1] == '#')
                {
                    inBlock = true;
                    i++;
                }
                else if (c == '#')
                {
                    break;
                }
                else if (IsSingleQuoteChar(c))
                {
                    inSingle = true;
                    started = true;
                    lastTokenChar = '\'';
                }
                else if (IsDoubleQuoteChar(c))
                {
                    inDouble = true;
                    started = true;
                    lastTokenChar = '"';
                }
                else if (c == '(')
                {
                    parenDepth++;
                    started = true;
                    lastTokenChar = '(';
                }
                else if (c == ')' && parenDepth > 0)
                {
                    parenDepth--;
                    started = true;
                    lastTokenChar = ')';
                }
                else if (c == '{')
                {
                    braceDepth++;
                    started = true;
                    lastTokenChar = '{';
                }
                else if (c == '}')
                {
                    if (braceDepth > 0)
                    {
                        braceDepth--;
                        started = true;
                        lastTokenChar = '}';
                    }
                    else
                    {
                        closingTail = segment[i..].TrimEnd();
                        closingBraces = CountClosingBraces(segment[i..], out inBlock);
                        endInBlockComment = inBlock;
                        return currentLine;
                    }
                }
                else if (!char.IsWhiteSpace(c))
                {
                    started = true;
                    lastTokenChar = c;
                }
            }

            var continues = !started || inBlock || inSingle || inDouble || parenDepth > 0 || braceDepth > 0 || lastTokenChar is ',' or '`';
            if (!continues || currentLine + 1 >= limit)
            {
                endInBlockComment = inBlock;
                return currentLine;
            }

            if (lastTokenChar == '`')
            {
                lastTokenChar = '\0';
            }

            currentLine++;
            segment = lines[currentLine];
        }
    }

    private static int CountClosingBraces(string tail, out bool endInBlockComment)
    {
        var count = 0;
        var inBlock = false;
        for (var i = 0; i < tail.Length; i++)
        {
            var c = tail[i];
            if (inBlock)
            {
                if (c == '#' && i + 1 < tail.Length && tail[i + 1] == '>')
                {
                    inBlock = false;
                    i++;
                }
            }
            else if (c == '<' && i + 1 < tail.Length && tail[i + 1] == '#')
            {
                inBlock = true;
                i++;
            }
            else if (c == '#')
            {
                break;
            }
            else if (c == '}')
            {
                count++;
            }
        }

        endInBlockComment = inBlock;
        return count;
    }

    private static bool IsSingleQuoteChar(char c) => c is '\'' or '‘' or '’' or '‚' or '‛';

    private static bool IsDoubleQuoteChar(char c) => c is '"' or '“' or '”' or '„';

    /// <summary>The config.psd1 values a project overrides.</summary>
    public static Dictionary<string, string> ConfigPatches(ToolkitOptions t, IReadOnlyDictionary<string, string>? assetNames = null)
    {
        var p = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(t.CompanyName))
        {
            p["Toolkit.CompanyName"] = Ps.SingleQuote(t.CompanyName.Trim());
        }

        if (!string.IsNullOrWhiteSpace(t.DialogStyle))
        {
            p["UI.DialogStyle"] = Ps.SingleQuote(t.DialogStyle);
        }

        if (NormalizeAccent(t.FluentAccentColor) is { } accent)
        {
            p["UI.FluentAccentColor"] = accent;
        }

        p["Toolkit.LogPath"] = Ps.SingleQuote(t.EffectiveLogPath);

        if (!string.IsNullOrWhiteSpace(t.LogPathNoAdminRights))
        {
            p["Toolkit.LogPathNoAdminRights"] = Ps.SingleQuote(t.LogPathNoAdminRights.Trim());
        }

        if (t.LogToHierarchy)
        {
            p["Toolkit.LogToHierarchy"] = "$true";
        }
        else if (t.LogToSubfolder)
        {
            p["Toolkit.LogToSubfolder"] = "$true";
        }

        if (t.CompressLogs)
        {
            p["Toolkit.CompressLogs"] = "$true";
        }

        if (t.LogDebugMessage)
        {
            p["Toolkit.LogDebugMessage"] = "$true";
        }

        if (string.Equals(t.LogStyle, "Legacy", StringComparison.OrdinalIgnoreCase))
        {
            p["Toolkit.LogStyle"] = "'Legacy'";
        }

        if (t.LogAppend == false)
        {
            p["Toolkit.LogAppend"] = "$false";
        }

        if (t.LogMaxHistory is > 0)
        {
            p["Toolkit.LogMaxHistory"] = t.LogMaxHistory.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (t.LogMaxSizeMB is > 0)
        {
            p["Toolkit.LogMaxSize"] = t.LogMaxSizeMB.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (string.Equals(t.FileCopyMode, "Robocopy", StringComparison.OrdinalIgnoreCase))
        {
            p["Toolkit.FileCopyMode"] = "'Robocopy'";
        }

        if (!string.IsNullOrWhiteSpace(t.MsiInstallParams))
        {
            p["MSI.InstallParams"] = Ps.SingleQuote(t.MsiInstallParams.Trim());
        }

        if (!string.IsNullOrWhiteSpace(t.MsiSilentParams))
        {
            p["MSI.SilentParams"] = Ps.SingleQuote(t.MsiSilentParams.Trim());
        }

        if (!string.IsNullOrWhiteSpace(t.MsiUninstallParams))
        {
            p["MSI.UninstallParams"] = Ps.SingleQuote(t.MsiUninstallParams.Trim());
        }

        if (!string.IsNullOrWhiteSpace(t.MsiLoggingOptions))
        {
            p["MSI.LoggingOptions"] = Ps.SingleQuote(t.MsiLoggingOptions.Trim());
        }

        if (!string.IsNullOrWhiteSpace(t.MsiLogPath))
        {
            p["MSI.LogPath"] = Ps.SingleQuote(t.MsiLogPath.Trim());
        }

        if (!string.IsNullOrWhiteSpace(t.MsiLogPathNoAdminRights))
        {
            p["MSI.LogPathNoAdminRights"] = Ps.SingleQuote(t.MsiLogPathNoAdminRights.Trim());
        }

        if (t.MsiMutexWaitTimeSeconds is > 0)
        {
            p["MSI.MutexWaitTime"] = t.MsiMutexWaitTimeSeconds.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrWhiteSpace(t.CachePath))
        {
            p["Toolkit.CachePath"] = Ps.SingleQuote(t.CachePath.Trim());
        }

        if (!string.IsNullOrWhiteSpace(t.TempPath))
        {
            p["Toolkit.TempPath"] = Ps.SingleQuote(t.TempPath.Trim());
        }

        if (!string.IsNullOrWhiteSpace(t.TempPathNoAdminRights))
        {
            p["Toolkit.TempPathNoAdminRights"] = Ps.SingleQuote(t.TempPathNoAdminRights.Trim());
        }

        if (!string.IsNullOrWhiteSpace(t.RegPath))
        {
            p["Toolkit.RegPath"] = Ps.SingleQuote(t.RegPath.Trim());
        }

        if (!string.IsNullOrWhiteSpace(t.RegPathNoAdminRights))
        {
            p["Toolkit.RegPathNoAdminRights"] = Ps.SingleQuote(t.RegPathNoAdminRights.Trim());
        }

        if (!string.IsNullOrWhiteSpace(t.LanguageOverride))
        {
            p["UI.LanguageOverride"] = Ps.SingleQuote(t.LanguageOverride.Trim());
        }

        if (!t.BalloonNotifications)
        {
            p["UI.BalloonNotifications"] = "$false";
        }

        if (t.DialogTimeoutSeconds is > 0)
        {
            p["UI.DefaultTimeout"] = t.DialogTimeoutSeconds.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (t.DefaultExitCode.HasValue)
        {
            p["UI.DefaultExitCode"] = t.DefaultExitCode.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (t.DeferExitCode.HasValue)
        {
            p["UI.DeferExitCode"] = t.DeferExitCode.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (t.PromptToSaveTimeoutSeconds is > 0)
        {
            p["UI.PromptToSaveTimeout"] = t.PromptToSaveTimeoutSeconds.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (t.PromptPersistIntervalSeconds is > 0)
        {
            p["UI.DefaultPromptPersistInterval"] = t.PromptPersistIntervalSeconds.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (t.RestartPromptPersistIntervalSeconds is > 0)
        {
            p["UI.RestartPromptPersistInterval"] = t.RestartPromptPersistIntervalSeconds.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (assetNames is not null)
        {
            foreach (var (key, file) in assetNames)
            {
                p[$"Assets.{key}"] = Ps.SingleQuote($"..\\Assets\\{file}");
            }
        }

        return p;
    }

    /// <summary>Optional config.psd1 overrides present in newer toolkit versions (for example 4.2+ dark-mode accent colour, taskbar icon and hierarchy retention).</summary>
    public static Dictionary<string, string> OptionalConfigPatches(ToolkitOptions t, IReadOnlyDictionary<string, string>? optionalAssetNames = null)
    {
        var p = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if ((NormalizeAccent(t.FluentAccentColorDark) ?? NormalizeAccent(t.FluentAccentColor)) is { } darkAccent)
        {
            p["UI.FluentAccentColorDark"] = darkAccent;
        }

        if (t.PathsBasedOnSystemContext)
        {
            p["Toolkit.PathsBasedOnSystemContext"] = "$true";
        }

        if (t.LogMaxHierarchy is > 0)
        {
            p["Toolkit.LogMaxHierarchy"] = t.LogMaxHierarchy.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrWhiteSpace(t.CachePathNoAdminRights))
        {
            p["Toolkit.CachePathNoAdminRights"] = Ps.SingleQuote(t.CachePathNoAdminRights.Trim());
        }

        if (optionalAssetNames is not null)
        {
            foreach (var (key, file) in optionalAssetNames)
            {
                p[$"Assets.{key}"] = Ps.SingleQuote($"..\\Assets\\{file}");
            }
        }

        return p;
    }

    /// <summary>True when <paramref name="value"/> is a valid #RRGGBB, #AARRGGBB, 0xRRGGBB or 0xAARRGGBB hex colour.</summary>
    public static bool IsValidAccentColor(string? value) => NormalizeAccent(value ?? string.Empty) is not null;

    /// <summary>Returns the accent colour as an unquoted 0xAARRGGBB literal, or null when not set or invalid.</summary>
    public static string? NormalizeAccent(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var v = value.Trim();
        string hex;
        if (v.StartsWith('#'))
        {
            hex = v[1..];
        }
        else if (v.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            hex = v[2..];
        }
        else
        {
            return null;
        }

        if (hex.Length == 6)
        {
            hex = "FF" + hex;
        }

        // The value goes into config.psd1 without quotes, so nothing but digits may pass.
        return hex.Length == 8 && hex.All(char.IsAsciiHexDigit)
            ? "0x" + hex.ToUpperInvariant()
            : null;
    }

    private static readonly string[] SubtitleSections =
    [
        "BlockExecutionText.Subtitle",
        "InstallationPrompt.Subtitle",
        "ProgressPrompt.Subtitle",
        "RestartPrompt.Subtitle",
        "CloseAppsPrompt.Fluent.Subtitle",
    ];

    private const string CompanyToken = @"{Toolkit\CompanyName}";
    private const string DefaultSubtitlePrefix = CompanyToken + " - ";

    /// <summary>The subtitle shown beneath the title in every Fluent dialog, with the version and optional organisation.</summary>
    public static string DialogSubtitle(string? companyName, string? version, DeploymentType type, bool useConfigToken = false)
    {
        var company = (companyName ?? string.Empty).Trim();
        var ver = (version ?? string.Empty).Trim();
        var parts = new List<string>(3);
        if (company.Length > 0)
        {
            parts.Add(useConfigToken ? CompanyToken : company);
        }

        if (ver.Length > 0)
        {
            parts.Add($"Version {ver}");
        }

        var action = (type, parts.Count == 0) switch
        {
            (DeploymentType.Install, true) => "App installation",
            (DeploymentType.Repair, true) => "App repair",
            (DeploymentType.Uninstall, true) => "App uninstall",
            (DeploymentType.Install, false) => "Installation",
            (DeploymentType.Repair, false) => "Repair",
            _ => "Uninstall",
        };
        parts.Add(action);
        return string.Join(" · ", parts);
    }

    public static string DefaultProgressMessage(DeploymentType type) => type switch
    {
        DeploymentType.Install => "Installing…",
        DeploymentType.Repair => "Repairing…",
        _ => "Uninstalling…",
    };

    public const string DefaultProgressDetail = "This window closes automatically when finished.";

    public const string DefaultWelcomeCloseMessage = "Save your work before continuing. These apps will close automatically.";

    public static string DefaultWelcomeNoProcessesMessage(DeploymentType type) => type switch
    {
        DeploymentType.Install => "Select Install to begin.",
        DeploymentType.Repair => "Select Repair to begin.",
        _ => "Select Uninstall to begin.",
    };

    public static string DefaultRestartMessage(DeploymentType type) => type switch
    {
        DeploymentType.Install => "Restart your computer to finish installing.",
        DeploymentType.Repair => "Restart your computer to finish the repair.",
        _ => "Restart your computer to finish uninstalling.",
    };

    public static string DefaultBlockExecutionMessage(DeploymentType type) => type switch
    {
        DeploymentType.Install => "This app is temporarily unavailable while the installation finishes.",
        DeploymentType.Repair => "This app is temporarily unavailable while the repair finishes.",
        _ => "This app is temporarily unavailable while the uninstall finishes.",
    };

    public static Dictionary<string, string> StringsPatches(UserExperience ux)
    {
        var p = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(ux.WelcomeCustomMessage))
        {
            p["CloseAppsPrompt.CustomMessage"] = Ps.DataString(ux.WelcomeCustomMessage.Trim());
        }

        return p;
    }

    /// <summary>The strings.psd1 values a built package writes for clean titles, subtitles and concise prompts.</summary>
    public static Dictionary<string, string> StringsPatches(PackageProject project)
    {
        var p = StringsPatches(project.Experience);
        var wording = project.Experience.Wording;

        foreach (var type in Enum.GetValues<DeploymentType>())
        {
            var key = type.ToString();
            var subtitle = Ps.DataString(DialogSubtitle(project.Toolkit.CompanyName, project.App.Version, type, useConfigToken: true));
            foreach (var section in SubtitleSections)
            {
                p[$"{section}.{key}"] = subtitle;
            }

            p[$"ProgressPrompt.Message.{key}"] = Ps.DataString(DefaultProgressMessage(type));
            p[$"ProgressPrompt.MessageDetail.{key}"] = Ps.DataString(DefaultProgressDetail);
            p[$"CloseAppsPrompt.Fluent.DialogMessage.{key}"] = Ps.DataString(
                string.IsNullOrWhiteSpace(wording.WelcomeCloseMessage) ? DefaultWelcomeCloseMessage : wording.WelcomeCloseMessage.Trim());
            p[$"CloseAppsPrompt.Fluent.DialogMessageNoProcesses.{key}"] = Ps.DataString(
                string.IsNullOrWhiteSpace(wording.WelcomeNoProcessesMessage) ? DefaultWelcomeNoProcessesMessage(type) : wording.WelcomeNoProcessesMessage.Trim());
            p[$"RestartPrompt.Message.{key}"] = Ps.DataString(
                string.IsNullOrWhiteSpace(wording.RestartMessage) ? DefaultRestartMessage(type) : wording.RestartMessage.Trim());
            p[$"BlockExecutionText.Message.{key}"] = Ps.DataString(
                string.IsNullOrWhiteSpace(wording.BlockExecutionMessage) ? DefaultBlockExecutionMessage(type) : wording.BlockExecutionMessage.Trim());
        }

        return p;
    }

    /// <summary>Updates subtitles and any explicit custom welcome/wording overrides in a localized strings.psd1.</summary>
    public static Dictionary<string, string> LocalizedStringsPatches(string content, PackageProject project)
    {
        var p = LocalizedSubtitlePatches(content, project);
        foreach (var (key, value) in StringsPatches(project.Experience))
        {
            p[key] = value;
        }

        var wording = project.Experience.Wording;
        if (wording.HasAnyOverride)
        {
            foreach (var type in Enum.GetValues<DeploymentType>())
            {
                var key = type.ToString();
                if (!string.IsNullOrWhiteSpace(wording.WelcomeCloseMessage))
                {
                    p[$"CloseAppsPrompt.Fluent.DialogMessage.{key}"] = Ps.DataString(wording.WelcomeCloseMessage.Trim());
                }

                if (!string.IsNullOrWhiteSpace(wording.WelcomeNoProcessesMessage))
                {
                    p[$"CloseAppsPrompt.Fluent.DialogMessageNoProcesses.{key}"] = Ps.DataString(wording.WelcomeNoProcessesMessage.Trim());
                }

                if (!string.IsNullOrWhiteSpace(wording.RestartMessage))
                {
                    p[$"RestartPrompt.Message.{key}"] = Ps.DataString(wording.RestartMessage.Trim());
                }

                if (!string.IsNullOrWhiteSpace(wording.BlockExecutionMessage))
                {
                    p[$"BlockExecutionText.Message.{key}"] = Ps.DataString(wording.BlockExecutionMessage.Trim());
                }
            }
        }

        return p;
    }

    /// <summary>Updates the subtitles in a localized strings.psd1 while keeping its translated deployment text.</summary>
    public static Dictionary<string, string> LocalizedSubtitlePatches(string content, PackageProject project)
    {
        var p = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var data = Psd1Reader.Read(content);
        var hasCompany = !string.IsNullOrWhiteSpace(project.Toolkit.CompanyName);
        var version = project.App.Version.Trim();

        foreach (var section in SubtitleSections)
        {
            foreach (var type in Enum.GetValues<DeploymentType>())
            {
                var path = $"{section}.{type}";
                var existing = Psd1Reader.GetString(data, path);
                if (existing is null || !existing.StartsWith(DefaultSubtitlePrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                var action = existing[DefaultSubtitlePrefix.Length..].Trim();
                if (action.Length == 0)
                {
                    continue;
                }

                var parts = new List<string>(3);
                if (hasCompany)
                {
                    parts.Add(CompanyToken);
                }

                if (version.Length > 0)
                {
                    parts.Add(version);
                }

                parts.Add(action);
                p[path] = Ps.DataString(string.Join(" · ", parts));
            }
        }

        return p;
    }

    /// <summary>True when at least one key in <paramref name="patches"/> exists in <paramref name="content"/>.</summary>
    internal static bool HasMatchingPatch(string content, IReadOnlyDictionary<string, string> patches)
    {
        if (patches.Count == 0)
        {
            return false;
        }

        _ = Apply(content, patches, out var notFound);
        return notFound.Count < patches.Count;
    }

    /// <summary>Reads a file, applies patches and writes it back as UTF-8 with BOM (Windows PowerShell 5.1 friendly).</summary>
    public static List<string> PatchFile(string path, IReadOnlyDictionary<string, string> patches)
    {
        if (patches.Count == 0 || !File.Exists(path))
        {
            return [.. patches.Keys];
        }

        var text = File.ReadAllText(path);
        var patched = Apply(text, patches, out var notFound);
        if (notFound.Count == patches.Count)
        {
            return notFound;
        }

        var existing = new FileInfo(path);
        if (existing.Exists && (existing.Attributes & FileAttributes.ReparsePoint) == 0 && (existing.Attributes & FileAttributes.ReadOnly) != 0)
        {
            existing.Attributes &= ~FileAttributes.ReadOnly;
        }

        File.WriteAllText(path, patched, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return notFound;
    }

    private static bool TryFindNextHashtableBrace(string[] lines, int start, int limit, bool initialInBlock, out int braceLine, out bool endInBlock)
    {
        var inBlock = initialInBlock;
        for (var i = start; i < limit; i++)
        {
            var clean = StripComments(lines[i], ref inBlock).Trim();
            if (clean.Length == 0)
            {
                continue;
            }

            if (clean.StartsWith("@{", StringComparison.Ordinal) && !clean.EndsWith('}'))
            {
                braceLine = i;
                endInBlock = inBlock;
                return true;
            }

            break;
        }

        braceLine = -1;
        endInBlock = initialInBlock;
        return false;
    }

    /// <summary>Replaces block comments with spaces (keeping column positions) and trims any trailing line comment.</summary>
    private static string StripComments(string line, ref bool inBlockComment)
    {
        var sb = new StringBuilder(line.Length);
        var inSingle = false;
        var inDouble = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (inBlockComment)
            {
                if (c == '#' && i + 1 < line.Length && line[i + 1] == '>')
                {
                    inBlockComment = false;
                    sb.Append("  ");
                    i++;
                }
                else
                {
                    sb.Append(' ');
                }
            }
            else if (inSingle)
            {
                sb.Append(c);
                if (IsSingleQuoteChar(c))
                {
                    if (i + 1 < line.Length && IsSingleQuoteChar(line[i + 1]))
                    {
                        sb.Append(line[i + 1]);
                        i++;
                    }
                    else
                    {
                        inSingle = false;
                    }
                }
            }
            else if (inDouble)
            {
                sb.Append(c);
                if (c == '`' && i + 1 < line.Length)
                {
                    sb.Append(line[i + 1]);
                    i++;
                }
                else if (IsDoubleQuoteChar(c))
                {
                    if (i + 1 < line.Length && IsDoubleQuoteChar(line[i + 1]))
                    {
                        sb.Append(line[i + 1]);
                        i++;
                    }
                    else
                    {
                        inDouble = false;
                    }
                }
            }
            else if (c == '<' && i + 1 < line.Length && line[i + 1] == '#')
            {
                inBlockComment = true;
                sb.Append("  ");
                i++;
            }
            else if (c == '#')
            {
                break;
            }
            else
            {
                if (IsSingleQuoteChar(c))
                {
                    inSingle = true;
                }
                else if (IsDoubleQuoteChar(c))
                {
                    inDouble = true;
                }

                sb.Append(c);
            }
        }

        return sb.ToString().TrimEnd();
    }
}
