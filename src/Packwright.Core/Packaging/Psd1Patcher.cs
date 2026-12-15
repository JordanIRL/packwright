using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Packwright.Core.Generation;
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

        if (t.LogToSubfolder)
        {
            p["Toolkit.LogToSubfolder"] = "$true";
        }

        if (t.CompressLogs)
        {
            p["Toolkit.CompressLogs"] = "$true";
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

        if (assetNames is not null)
        {
            foreach (var (key, file) in assetNames)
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

    public static Dictionary<string, string> StringsPatches(UserExperience ux)
    {
        var p = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(ux.WelcomeCustomMessage))
        {
            p["CloseAppsPrompt.CustomMessage"] = Ps.DataString(ux.WelcomeCustomMessage.Trim());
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
