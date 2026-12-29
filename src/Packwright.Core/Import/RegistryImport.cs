using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Packwright.Core.Models;

namespace Packwright.Core.Import;

public sealed record RegistryEntry(string Key, string Name, string Type, string Value)
{
    public bool User => Key.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase);

    public Step ToStep(bool allUsers, bool cleanup = false)
    {
        var step = new Step((cleanup ? "remove-reg" : "set-reg") + (User && allUsers ? "-allusers" : ""));
        step.Set("LiteralPath", Key);
        step.Set("Name", Name);
        step.Set("LiteralData", "true");
        if (!cleanup)
        {
            step.Set("Type", Type);
            step.Set("Value", Value);
        }
        return step;
    }
}

/// <summary>Reads registry exports as data. Never calls reg.exe or accesses the host registry.</summary>
public static class RegistryImport
{
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);
    private const string OlderHeader = "REGEDIT4";

    public static IReadOnlyList<RegistryEntry> Read(string path)
    {
        if (new FileInfo(path).Length > 2 * 1024 * 1024) throw new FormatException("Choose a registry export under 2 MB.");
        return Parse(TextFiles.Read(path));
    }

    public static IReadOnlyList<RegistryEntry> Parse(string text)
    {
        using var reader = new StringReader(text.TrimStart('\uFEFF'));
        var header = reader.ReadLine()?.Trim();
        if (header is not ("Windows Registry Editor Version 5.00" or OlderHeader))
            throw new FormatException("Choose a Windows Registry Editor export (.reg).");

        // The older format holds text in the PC's code page, also where it's written as bytes.
        var encoding = header == OlderHeader ? TextFiles.Ansi : Utf16;
        var entries = new List<RegistryEntry>();
        var key = "";
        int number = 1;
        while (reader.ReadLine() is { } raw)
        {
            number++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(';')) continue;
            try
            {
                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    if (line.StartsWith("[-")) throw new FormatException("Key deletion is not imported.");
                    var pieces = line[1..^1].Split('\\', 2);
                    var subkey = pieces.Length == 2 ? pieces[1].TrimEnd('\\') : string.Empty;
                    if (pieces.Length != 2 || string.IsNullOrWhiteSpace(subkey) || subkey.StartsWith('\\')
                        || subkey.Contains("\\\\", StringComparison.Ordinal) || subkey.Contains('\0'))
                        throw new FormatException("Expected a registry subkey.");
                    key = (pieces[0].ToUpperInvariant() switch
                    {
                        "HKEY_LOCAL_MACHINE" or "HKLM" => "HKLM",
                        "HKEY_CURRENT_USER" or "HKCU" => "HKCU",
                        "HKEY_CLASSES_ROOT" or "HKCR" => "HKCR",
                        "HKEY_USERS" or "HKU" => "HKU",
                        "HKEY_CURRENT_CONFIG" or "HKCC" => "HKCC",
                        _ => throw new FormatException("Unknown registry hive."),
                    }) + "\\" + subkey;
                    continue;
                }

                if (key.Length == 0) throw new FormatException("Expected a registry key before the value.");
                var offset = 0;
                var isDefault = line.StartsWith('@');
                if (isDefault) offset++;
                var name = isDefault ? "(Default)" : Quoted(line, ref offset);
                if (string.IsNullOrWhiteSpace(name) || name.Contains('\0')
                    || !isDefault && name.Equals("(Default)", StringComparison.OrdinalIgnoreCase))
                    throw new FormatException("Ambiguous registry value name.");
                var tail = line[offset..].TrimStart();
                if (!tail.StartsWith('=')) throw new FormatException("Expected '=' after the name.");
                var data = tail[1..].TrimStart();
                if (data.StartsWith('"'))
                {
                    // Text with line breaks goes on until the closing quote.
                    var lead = raw.Length - raw.TrimStart().Length;
                    var eq = raw.IndexOf('=', lead + offset);
                    var quote = raw.IndexOf('"', eq + 1);
                    var first = raw[quote..];
                    var joined = new StringBuilder(first);
                    var escaped = false;
                    var closed = ScanQuotedTail(first, 1, ref escaped);
                    while (!closed && reader.ReadLine() is { } next)
                    {
                        number++;
                        if (joined.Length + 1 + next.Length > 65536)
                        {
                            throw new FormatException("This value is too large to edit as a step.");
                        }

                        joined.Append('\n').Append(next);
                        closed = ScanQuotedTail(next, 0, ref escaped);
                    }

                    data = joined.ToString().TrimEnd();
                }
                else if (data.EndsWith('\\'))
                {
                    var joined = new StringBuilder();
                    while (data.EndsWith('\\'))
                    {
                        if (joined.Length + data.Length - 1 > 65536)
                        {
                            throw new FormatException("This value is too large to edit as a step.");
                        }

                        joined.Append(data[..^1]);
                        number++;
                        data = reader.ReadLine()?.Trim() ?? throw new FormatException("Unfinished value.");
                    }

                    if (joined.Length + data.Length > 65536)
                    {
                        throw new FormatException("This value is too large to edit as a step.");
                    }

                    data = joined.Append(data).ToString();
                }
                if (data.Length > 65536) throw new FormatException("This value is too large to edit as a step.");
                var (type, value) = Decode(data, encoding);
                if (entries.Count >= 500) throw new FormatException("Import up to 500 values at a time.");
                entries.Add(new(key, name, type, value));
            }
            catch (Exception ex) when (ex is FormatException or DecoderFallbackException or OverflowException)
            {
                throw new FormatException($"Line {number}: {ex.Message}", ex);
            }
        }
        if (entries.Count == 0) throw new FormatException("No values found. Empty keys are skipped.");
        return entries;
    }

    private static bool ScanQuotedTail(string text, int startIndex, ref bool escaped)
    {
        for (var i = startIndex; i < text.Length; i++)
        {
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (text[i] == '"') return true;
            if (text[i] == '\\') escaped = true;
        }

        // A trailing backslash escapes the '\n' appended before the next line, matching IsClosed.
        if (escaped)
        {
            escaped = false;
        }

        return false;
    }

    private static string Quoted(string text, ref int i)
    {
        if (i >= text.Length || text[i++] != '"') throw new FormatException("Expected a quoted string.");
        var result = new StringBuilder();
        for (; i < text.Length; i++)
        {
            if (text[i] == '"') { i++; return result.ToString(); }
            if (text[i] == '\\' && (++i >= text.Length || text[i] is not ('\\' or '"')))
                throw new FormatException("Invalid escape sequence.");
            result.Append(text[i]);
        }
        throw new FormatException("Unterminated string.");
    }

    private static (string Type, string Value) Decode(string data, Encoding encoding)
    {
        if (data == "-") throw new FormatException("Value deletion is not imported.");
        if (data.StartsWith('"'))
        {
            var offset = 0;
            var value = Quoted(data, ref offset);
            if (offset != data.Length || value.Contains('\0')) throw new FormatException("Invalid string.");
            return ("String", value);
        }
        var parts = data.Split(':', 2);
        if (parts.Length != 2) throw new FormatException("Unknown value format.");
        var kind = parts[0].ToLowerInvariant();
        if (kind == "dword")
            return ("DWord", int.Parse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
        var bytes = parts[1].Split(',', parts[1].Length == 0 ? StringSplitOptions.RemoveEmptyEntries : StringSplitOptions.None).Select(b => byte.Parse(b, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToArray();
        switch (kind)
        {
            case "hex":
            case "hex(3)":
                return ("Binary", BitConverter.ToString(bytes).Replace('-', ','));
            case "hex(0)":
                return ("None", BitConverter.ToString(bytes).Replace('-', ','));
            case "hex(4)" when bytes.Length == 4:
                return ("DWord", BinaryPrimitives.ReadInt32LittleEndian(bytes).ToString(CultureInfo.InvariantCulture));
            case "hex(b)" when bytes.Length == 8:
                return ("QWord", BinaryPrimitives.ReadInt64LittleEndian(bytes).ToString(CultureInfo.InvariantCulture));
            case "hex(1)" or "hex(2)" or "hex(7)":
                var multi = kind == "hex(7)";
                if (bytes.Length == 0) return (multi ? "MultiString" : kind == "hex(2)" ? "ExpandString" : "String", string.Empty);
                var text = encoding.GetString(bytes);
                if (!text.EndsWith('\0'))
                    throw new FormatException("Unterminated string.");

                // A list without anything in it only has the null that ends it.
                text = text[..^(multi && text.EndsWith("\0\0", StringComparison.Ordinal) ? 2 : 1)];
                if ((!multi && text.Contains('\0')) || (multi && text.IndexOfAny(['\r', '\n']) >= 0))
                    throw new FormatException("Cannot represent this string as an editable value.");
                return (multi ? "MultiString" : kind == "hex(2)" ? "ExpandString" : "String", text.Replace('\0', '\n'));
            default:
                throw new FormatException("Unsupported type or invalid data length.");
        }
    }
}
