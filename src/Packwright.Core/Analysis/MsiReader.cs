using System.Text;
using OpenMcdf;

namespace Packwright.Core.Analysis;

/// <summary>
/// Reads the Property table and summary information of a Windows Installer database directly from the
/// compound file, without msi.dll.
/// </summary>
public sealed class MsiReader
{
    static MsiReader() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public Dictionary<string, string> Properties { get; } = new(StringComparer.Ordinal);

    public Dictionary<int, object> SummaryInformation { get; } = [];

    public List<string> ShortcutPrograms { get; } = [];

    /// <summary>
    /// The package's shortcuts: the name, the picture in the Icon table when it has its own, and the key in the File table of the
    /// program it starts. The last two can be empty.
    /// </summary>
    internal List<(string Name, string Icon, string File)> Shortcuts { get; } = [];

    /// <summary>The streams of the Icon table by the name of the picture. Names are case-sensitive, as in Windows Installer.</summary>
    private readonly Dictionary<string, string> _icons = new(StringComparer.Ordinal);

    /// <summary>The streams that don't belong to a table, which is where a package keeps its cabinets.</summary>
    private readonly List<string> _packed = [];

    /// <summary>What a patch (.msp) says about itself, such as DisplayName, ManufacturerName and TargetProductName.</summary>
    public Dictionary<string, string> PatchMetadata { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string? Template => SummaryInformation.TryGetValue(7, out var v) ? v as string : null;

    public string? PackageCode => SummaryInformation.TryGetValue(9, out var v) ? v as string : null;

    public string? Subject => SummaryInformation.TryGetValue(3, out var v) ? v as string : null;

    public string? Author => SummaryInformation.TryGetValue(4, out var v) ? v as string : null;

    public string? Comments => SummaryInformation.TryGetValue(6, out var v) ? v as string : null;

    public string Get(string property) => Properties.TryGetValue(property, out var v) ? v : string.Empty;

    public static MsiReader Open(string path)
    {
        using var fs = File.OpenRead(path);
        return Open(fs);
    }

    public static MsiReader Open(Stream stream)
    {
        var reader = new MsiReader();
        using var root = RootStorage.Open(stream, StorageModeFlags.LeaveOpen);

        var streams = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in root.EnumerateEntries())
        {
            if (entry.Type != EntryType.Stream)
            {
                continue;
            }

            var decoded = DecodeStreamName(entry.Name, out var isTable);
            if (isTable)
            {
                streams[decoded] = entry.Name;
            }
            else
            {
                streams["~" + decoded] = entry.Name;
                if (decoded.StartsWith(IconPrefix, StringComparison.Ordinal))
                {
                    reader._icons[decoded[IconPrefix.Length..]] = entry.Name;
                }
                else if (!decoded.StartsWith("Binary.", StringComparison.Ordinal) && !decoded.StartsWith('\u0005'))
                {
                    reader._packed.Add(entry.Name);
                }
            }
        }

        if (streams.TryGetValue("_StringPool", out var poolName) && streams.TryGetValue("_StringData", out var dataName))
        {
            var pool = ReadAll(root, poolName);
            var data = ReadAll(root, dataName);
            var (strings, longRefs) = LoadStringTable(pool, data);
            if (streams.ContainsKey("Shortcut") && streams.ContainsKey("_Columns"))
            {
                try
                {
                    reader.ShortcutPrograms.AddRange(ReadShortcutPrograms(root, streams, strings, longRefs ? 3 : 2, reader));
                }
                catch (Exception)
                {
                    // Optional shortcut metadata must never prevent reading the installer properties.
                }
            }

            if (streams.TryGetValue("MsiPatchMetadata", out var metadataName))
            {
                // Three columns of text: the company that defined a property, its name and its value.
                var table = ReadAll(root, metadataName);
                var refSize = longRefs ? 3 : 2;
                var rows = table.Length / (3 * refSize);
                string At(int column, int row) => ReadRef(table, ((column * rows) + row) * refSize, refSize) is var id && id < strings.Count ? strings[id] ?? string.Empty : string.Empty;
                for (var r = 0; r < rows; r++)
                {
                    if (At(0, r).Length == 0 && At(1, r) is { Length: > 0 } key)
                    {
                        reader.PatchMetadata[key] = At(2, r);
                    }
                }
            }

            if (streams.TryGetValue("Property", out var propName))
            {
                var table = ReadAll(root, propName);
                var refSize = longRefs ? 3 : 2;
                var rows = table.Length / (2 * refSize);
                for (var r = 0; r < rows; r++)
                {
                    var keyId = ReadRef(table, r * refSize, refSize);
                    var valueId = ReadRef(table, (rows * refSize) + (r * refSize), refSize);
                    var key = keyId < strings.Count ? strings[keyId] : null;
                    if (!string.IsNullOrEmpty(key))
                    {
                        reader.Properties[key] = valueId < strings.Count ? strings[valueId] ?? string.Empty : string.Empty;
                    }
                }
            }
        }

        if (streams.TryGetValue("~\u0005SummaryInformation", out var summaryName))
        {
            try
            {
                ParseSummaryInformation(ReadAll(root, summaryName), reader.SummaryInformation);
            }
            catch (Exception)
            {
                // Summary information is optional; a malformed stream should not stop analysis.
            }
        }

        return reader;
    }

    private const string IconPrefix = "Icon.";
    private const long MaxIconBytes = 32L << 20;

    /// <summary>A picture of the Icon table, which is an .ico file or a program with icons in it. Null when it isn't there.</summary>
    internal byte[]? ReadIcon(Stream stream, string name)
    {
        // An exact match first. Some authoring tools change the case of one side, so another case is the fallback.
        if (!_icons.TryGetValue(name, out var entry))
        {
            entry = _icons.FirstOrDefault(i => string.Equals(i.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
            if (entry is null)
            {
                return null;
            }
        }

        stream.Position = 0;
        using var root = RootStorage.Open(stream, StorageModeFlags.LeaveOpen);
        using var icon = root.OpenStream(entry);
        if (icon.Length is <= 0 or > MaxIconBytes)
        {
            return null;
        }

        var data = new byte[icon.Length];
        icon.ReadExactly(data);
        return data;
    }

    /// <summary>
    /// A file of the package, by its key in the File table. Null when it isn't packed inside, is larger than
    /// <paramref name="maxSize"/>, or needs more than <paramref name="maxUnpacked"/> bytes unpacked to reach it.
    /// </summary>
    internal byte[]? ReadFile(Stream stream, string key, long maxSize, long maxUnpacked)
    {
        stream.Position = 0;
        using var root = RootStorage.Open(stream, StorageModeFlags.LeaveOpen);
        foreach (var name in _packed)
        {
            using var packed = root.OpenStream(name);
            if (Cabinet.TryOpen(packed, 0) is not { } cabinet
                || (cabinet.Files.FirstOrDefault(f => string.Equals(f.Name, key, StringComparison.Ordinal))
                    ?? cabinet.Files.FirstOrDefault(f => string.Equals(f.Name, key, StringComparison.OrdinalIgnoreCase))) is not { } file)
            {
                continue;
            }

            byte[]? data = null;
            if (file.Size > 0 && file.Size <= maxSize && file.Offset + file.Size <= maxUnpacked)
            {
                cabinet.Extract(f => f == file, _ => new MemoryStream(), (_, s) => data = ((MemoryStream)s).ToArray());
            }

            return data;
        }

        return null;
    }

    // MSI streams are column-major. Use the actual schema for optional columns and long string references.
    private static IEnumerable<string> ReadShortcutPrograms(RootStorage root, Dictionary<string, string> streams,
        List<string?> strings, int size, MsiReader reader)
    {
        string Lookup(int id) => id < strings.Count ? strings[id] ?? "" : "";
        var schema = ReadAll(root, streams["_Columns"]);
        int count = schema.Length / (size * 2 + 4);
        var widths = new Dictionary<string, SortedDictionary<int, int>>();
        for (var i = 0; i < count; i++)
        {
            var table = Lookup(ReadRef(schema, i * size, size));
            if (table is not ("Shortcut" or "Component" or "File")) continue;
            var index = ReadRef(schema, count * size + i * 2, 2) ^ 0x8000;
            var type = ReadRef(schema, count * (size * 2 + 2) + i * 2, 2) ^ 0x8000;
            if (!widths.TryGetValue(table, out var columns)) widths[table] = columns = [];
            columns[index] = (type & 0x800) != 0 ? size : type & 0xff;
        }

        IEnumerable<(string, string)> Pairs(string table, int first, int second)
        {
            if (!streams.TryGetValue(table, out var stream) || !widths.TryGetValue(table, out var columns)
                || columns.Count <= second || columns.Values.Any(w => w is < 2 or > 4)) yield break;
            var colWidths = columns.Values.ToList();
            if (colWidths[first] != size || colWidths[second] != size) yield break;
            var data = ReadAll(root, stream);
            var stride = colWidths.Sum();
            if (data.Length % stride != 0) yield break;
            var rows = data.Length / stride;
            var a = colWidths.Take(first).Sum() * rows;
            var b = colWidths.Take(second).Sum() * rows;
            for (int i = 0; i < rows; i++)
                yield return (Lookup(ReadRef(data, a + i * size, size)), Lookup(ReadRef(data, b + i * size, size)));
        }

        var names = Pairs("Shortcut", 2, 3).Select(p => p.Item1.Split('|')[^1]).ToList();
        var icons = Pairs("Shortcut", 2, 8).Select(p => p.Item2).ToList();

        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in Pairs("File", 0, 2))
            if (k.Length > 0) files[k] = v.Split('|')[^1];
        var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in files)
            keys.TryAdd(v, k);
        var components = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in Pairs("Component", 0, 5))
            if (k.Length > 0) components[k] = v;
        var row = -1;
        foreach (var (component, target) in Pairs("Shortcut", 3, 4))
        {
            row++;
            // Advertised shortcuts target a feature and launch the component's key file.
            var id = (target.StartsWith("[#", StringComparison.Ordinal) || target.StartsWith("[!", StringComparison.Ordinal)) && target.EndsWith(']') ? target[2..^1]
                : target.Length > 0 && !target.Contains('[') ? components.GetValueOrDefault(component) : null;
            var program = id != null ? files.GetValueOrDefault(id) : target[(target.LastIndexOf(']') + 1)..].Split('\\', '/')[^1];
            var isProgram = program?.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == true;
            reader.Shortcuts.Add((names.ElementAtOrDefault(row) ?? "", icons.ElementAtOrDefault(row) ?? "", isProgram ? id ?? keys.GetValueOrDefault(program!) ?? "" : ""));
            if (isProgram)
                yield return program!;
        }
    }

    private static int ReadRef(byte[] table, int offset, int size)
    {
        if (offset < 0 || offset > table.Length - size)
        {
            return 0;
        }

        var value = table[offset] | (table[offset + 1] << 8);
        if (size == 3)
        {
            value |= table[offset + 2] << 16;
        }

        return value;
    }

    private static byte[] ReadAll(RootStorage root, string name)
    {
        using var s = root.OpenStream(name);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>Loads the shared string table. Index 0 is the null string.</summary>
    internal static (List<string?> Strings, bool LongRefs) LoadStringTable(byte[] pool, byte[] data)
    {
        var words = new ushort[pool.Length / 2];
        Buffer.BlockCopy(pool, 0, words, 0, words.Length * 2);
        var strings = new List<string?> { null };
        if (words.Length < 2)
        {
            return (strings, false);
        }

        var codepage = words[0] | ((words[1] & ~0x8000) << 16);
        var longRefs = (words[1] & 0x8000) != 0;
        var encoding = GetEncoding(codepage);

        var count = words.Length / 2;
        var offset = 0;
        var i = 1;
        while (i < count)
        {
            var len = (int)words[i * 2];
            var refs = words[(i * 2) + 1];
            if (len == 0 && refs == 0)
            {
                strings.Add(string.Empty);
                i++;
                continue;
            }

            if (len == 0)
            {
                // Strings over 64 KB: the next entry holds the 32-bit length (low word, then high word).
                if ((i * 2) + 3 >= words.Length)
                {
                    break;
                }

                var longLen = ((long)words[(i * 2) + 3] << 16) + words[(i * 2) + 2];
                if (longLen > int.MaxValue || offset + longLen > data.Length)
                {
                    break;
                }

                len = (int)longLen;
                // Extended (>64 KB) entries consume two 4-byte _StringPool records (i += 2), while Windows Installer string IDs still advance by 1.
                strings.Add(encoding.GetString(data, offset, len));
                offset += len;
                i += 2;
                continue;
            }

            if (offset + (long)len > data.Length)
            {
                break;
            }

            strings.Add(encoding.GetString(data, offset, len));
            offset += len;
            i += 1;
        }

        return (strings, longRefs);
    }

    private static Encoding GetEncoding(int codepage)
    {
        if (codepage is 0)
        {
            return Encoding.GetEncoding(1252);
        }

        try
        {
            return Encoding.GetEncoding(codepage);
        }
        catch (Exception)
        {
            return Encoding.GetEncoding(1252);
        }
    }

    /// <summary>Decodes an MSI stream name. Table streams start with U+4840.</summary>
    public static string DecodeStreamName(string name, out bool isTable)
    {
        isTable = false;
        var sb = new StringBuilder();
        var start = 0;
        if (name.Length > 0 && name[0] == '䡀')
        {
            isTable = true;
            start = 1;
        }

        for (var i = start; i < name.Length; i++)
        {
            int ch = name[i];
            if (ch is >= 0x3800 and < 0x4840)
            {
                if (ch >= 0x4800)
                {
                    sb.Append(MimeToUtf(ch - 0x4800));
                }
                else
                {
                    ch -= 0x3800;
                    sb.Append(MimeToUtf(ch & 0x3f));
                    sb.Append(MimeToUtf((ch >> 6) & 0x3f));
                }
            }
            else
            {
                sb.Append((char)ch);
            }
        }

        return sb.ToString();
    }

    private static char MimeToUtf(int x) => x switch
    {
        < 10 => (char)('0' + x),
        < 36 => (char)('A' + x - 10),
        < 62 => (char)('a' + x - 36),
        62 => '.',
        _ => '_',
    };

    /// <summary>Parses an OLE property set stream (\u0005SummaryInformation).</summary>
    internal static void ParseSummaryInformation(byte[] bytes, Dictionary<int, object> target)
    {
        if (bytes.Length < 48 || BitConverter.ToUInt16(bytes, 0) != 0xFFFE)
        {
            return;
        }

        var sectionOffset = (int)BitConverter.ToUInt32(bytes, 44);
        if (sectionOffset < 0 || sectionOffset + 8L > bytes.Length)
        {
            return;
        }

        var count = (int)BitConverter.ToUInt32(bytes, sectionOffset + 4);
        if (count < 0)
        {
            return;
        }

        var encoding = Encoding.GetEncoding(1252);

        // First pass: find the codepage (PID 1) so strings decode correctly.
        for (var i = 0; i < count; i++)
        {
            var idPos = sectionOffset + 8L + (i * 8L);
            if (idPos + 8 > bytes.Length)
            {
                return;
            }

            var pid = (int)BitConverter.ToUInt32(bytes, (int)idPos);
            var pos = sectionOffset + (long)BitConverter.ToUInt32(bytes, (int)idPos + 4);
            if (pid == 1 && pos >= 0 && pos + 6 <= bytes.Length && BitConverter.ToUInt32(bytes, (int)pos) == 2)
            {
                var cp = BitConverter.ToUInt16(bytes, (int)pos + 4);
                try
                {
                    encoding = cp == 0 ? encoding : Encoding.GetEncoding(cp == 0xFDE9 ? 65001 : cp);
                }
                catch (Exception)
                {
                    // Keep 1252.
                }
            }
        }

        for (var i = 0; i < count; i++)
        {
            var idPos = sectionOffset + 8 + (i * 8);
            var pid = (int)BitConverter.ToUInt32(bytes, idPos);
            var pos = sectionOffset + (long)BitConverter.ToUInt32(bytes, idPos + 4);
            if (pos < 0 || pos + 8 > bytes.Length)
            {
                continue;
            }

            var p = (int)pos;
            var type = BitConverter.ToUInt32(bytes, p);
            switch (type)
            {
                case 2: // VT_I2
                    target[pid] = (int)BitConverter.ToInt16(bytes, p + 4);
                    break;
                case 3: // VT_I4
                    target[pid] = BitConverter.ToInt32(bytes, p + 4);
                    break;
                case 30: // VT_LPSTR
                    var len = BitConverter.ToUInt32(bytes, p + 4);
                    if (len > 0 && len <= int.MaxValue && pos + 8 + len <= bytes.Length)
                    {
                        target[pid] = TrimAtNull(encoding.GetString(bytes, p + 8, (int)len));
                    }

                    break;
                case 31: // VT_LPWSTR
                    var wlen = (long)BitConverter.ToUInt32(bytes, p + 4) * 2;
                    if (wlen > 0 && wlen <= int.MaxValue && pos + 8 + wlen <= bytes.Length)
                    {
                        target[pid] = TrimAtNull(Encoding.Unicode.GetString(bytes, p + 8, (int)wlen));
                    }

                    break;
                case 64: // VT_FILETIME
                    if (pos + 12 <= bytes.Length)
                    {
                        var ft = BitConverter.ToInt64(bytes, p + 4);
                        if (ft > 0)
                        {
                            try
                            {
                                target[pid] = DateTime.FromFileTimeUtc(ft);
                            }
                            catch (ArgumentOutOfRangeException)
                            {
                                // Ignore invalid timestamps.
                            }
                        }
                    }

                    break;
            }
        }
    }

    private static string TrimAtNull(string text) => text.IndexOf('\0') is >= 0 and var nul ? text[..nul] : text;
}
