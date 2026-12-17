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
        var remaining = new Dictionary<string, string>(patches, StringComparer.OrdinalIgnoreCase);
        var lines = content.Replace("\r\n", "\n").Split('\n').ToList();
        var stack = new List<string>();
        var signatureStart = lines.FindIndex(l => l.TrimStart().StartsWith("# SIG # Begin signature block", StringComparison.Ordinal));
        var changed = false;
        var inBlockComment = false;

        for (var i = 0; i < lines.Count; i++)
        {
            if (signatureStart >= 0 && i >= signatureStart)
            {
                break;
            }

            var line = lines[i];
            var trimmed = line.Trim();
            if (inBlockComment)
            {
                inBlockComment = !trimmed.Contains("#>", StringComparison.Ordinal);
                continue;
            }

            if (trimmed.StartsWith("<#", StringComparison.Ordinal))
            {
                inBlockComment = !trimmed.Contains("#>", StringComparison.Ordinal);
                continue;
            }

            if (trimmed.StartsWith('#') || trimmed.Length == 0)
            {
                continue;
            }

            var m = Assignment().Match(line);
            if (m.Success)
            {
                var key = m.Groups["key"].Value;
                var value = StripComment(m.Groups["value"].Value.Trim());
                if (value.StartsWith("@{", StringComparison.Ordinal) && !value.EndsWith('}'))
                {
                    stack.Add(key);
                    continue;
                }

                var path = string.Join('.', stack.Skip(1).Append(key));
                if (remaining.Remove(path, out var replacement))
                {
                    lines[i] = $"{m.Groups["indent"].Value}{key} = {replacement}";
                    changed = true;
                }

                continue;
            }

            if (StripComment(trimmed) == "@{")
            {
                stack.Add("<root>");
                continue;
            }

            if (trimmed.StartsWith('}') && stack.Count > 0)
            {
                stack.RemoveAt(stack.Count - 1);
            }
        }

        notFound = [.. remaining.Keys];
        if (changed && signatureStart >= 0)
        {
            // The Authenticode signature no longer matches; drop it so the file can be re-signed cleanly.
            lines = lines.Take(signatureStart).ToList();
            while (lines.Count > 0 && lines[^1].Trim().Length == 0)
            {
                lines.RemoveAt(lines.Count - 1);
            }

            lines.Add(string.Empty);
        }

        return string.Join("\r\n", lines);
    }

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

        if (!string.IsNullOrWhiteSpace(t.LogPath))
        {
            p["Toolkit.LogPath"] = Ps.SingleQuote(t.LogPath.Trim());
        }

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

    /// <summary>Returns the accent colour as an unquoted 0xAARRGGBB literal, or null when not set or invalid.</summary>
    public static string? NormalizeAccent(string value)
    {
        var v = value.Trim().TrimStart('#');
        if (v.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            v = v[2..];
        }

        if (v.Length == 6)
        {
            v = "FF" + v;
        }

        return v.Length == 8 && uint.TryParse(v, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _) ? "0x" + v.ToUpperInvariant() : null;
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

    /// <summary>Reads a file, applies patches and writes it back as UTF-8 with BOM (Windows PowerShell 5.1 friendly).</summary>
    public static List<string> PatchFile(string path, IReadOnlyDictionary<string, string> patches)
    {
        if (patches.Count == 0 || !File.Exists(path))
        {
            return [.. patches.Keys];
        }

        var text = File.ReadAllText(path);
        var patched = Apply(text, patches, out var notFound);
        File.WriteAllText(path, patched, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return notFound;
    }

    private static string StripComment(string value)
    {
        var inSingle = false;
        var inDouble = false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (inSingle)
            {
                if (c == '\'')
                {
                    if (i + 1 < value.Length && value[i + 1] == '\'')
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
                if (c == '`' && i + 1 < value.Length)
                {
                    i++;
                }
                else if (c == '"')
                {
                    inDouble = false;
                }
            }
            else if (c == '\'')
            {
                inSingle = true;
            }
            else if (c == '"')
            {
                inDouble = true;
            }
            else if (c == '#')
            {
                return value[..i].TrimEnd();
            }
        }

        return value;
    }
}
