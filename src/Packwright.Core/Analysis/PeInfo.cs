using System.Diagnostics;
using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Text;

namespace Packwright.Core.Analysis;

/// <summary>Version resource and header information read from a Windows executable.</summary>
public sealed class PeInfo
{
    private const uint VersionResourceType = 16;
    private const uint ManifestResourceType = 24;
    private const uint MaxResourceBytes = 4 * 1024 * 1024;
    private const int MaxDirectoryEntries = 4096;
    private const int MaxResourceLeaves = 64;
    private const int MaxIconBytes = 16 * 1024 * 1024;

    public string Machine { get; private set; } = string.Empty;

    public IReadOnlyList<string> SectionNames { get; private set; } = [];

    public Dictionary<string, string> VersionStrings { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Version? FileVersion { get; private set; }

    public Version? ProductVersion { get; private set; }

    /// <summary>Embedded application manifest, if present.</summary>
    public string Manifest { get; private set; } = string.Empty;

    /// <summary>Offset of data appended after the last section (installer payloads usually live here).</summary>
    public long OverlayOffset { get; private set; }

    public string Get(string key) => VersionStrings.TryGetValue(key, out var v) ? v.Trim() : string.Empty;

    /// <summary>Architecture in PSADT/Intune terms: x86, x64 or arm64.</summary>
    public string Architecture => Machine switch
    {
        "Amd64" => "x64",
        "I386" => "x86",
        "Arm64" => "arm64",
        _ => string.Empty,
    };

    public static PeInfo? TryRead(string path)
    {
        try
        {
            PeInfo? info;
            using (var fs = File.OpenRead(path))
            {
                info = Read(fs);
            }

            if (info is not null && info.VersionStrings.Count == 0)
            {
                info.PopulateFromFileVersionInfo(path);
            }

            return info;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static PeInfo? Read(Stream stream)
    {
        try
        {
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            var headers = pe.PEHeaders;
            if (headers.PEHeader is null)
            {
                return null;
            }

            var info = new PeInfo
            {
                Machine = headers.CoffHeader.Machine.ToString(),
                SectionNames = headers.SectionHeaders.Select(s => s.Name).ToList(),
                OverlayOffset = headers.SectionHeaders.Length == 0
                    ? 0
                    : headers.SectionHeaders.Max(s => (long)(uint)s.PointerToRawData + (uint)s.SizeOfRawData),
            };

            var resDir = headers.PEHeader.ResourceTableDirectory;
            if (resDir.RelativeVirtualAddress == 0 || resDir.Size == 0 || !stream.CanSeek)
            {
                return info;
            }

            var resBaseRva = (uint)resDir.RelativeVirtualAddress;

            try
            {
                // Walk only the resource directory nodes and leaf payloads for RT_VERSION and RT_MANIFEST,
                // so installers with multi-hundred-MB payloads in .rsrc never read the whole section into RAM.
                foreach (var leaf in FindResourceLeaves(stream, headers, resBaseRva, VersionResourceType))
                {
                    if (ReadResourceData(stream, headers, resBaseRva, leaf.DataEntryOffset) is { } version)
                    {
                        info.ParseVersionInfo(version);
                    }
                }

                foreach (var leaf in FindResourceLeaves(stream, headers, resBaseRva, ManifestResourceType))
                {
                    if (ReadResourceData(stream, headers, resBaseRva, leaf.DataEntryOffset) is { } manifest)
                    {
                        info.Manifest = DecodeManifest(manifest);
                        break;
                    }
                }
            }
            catch (Exception)
            {
                // Damaged resources only mean less metadata.
            }

            return info;
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Where the resource of a named type is in the file, such as DATA or ADOBE_SFX_INI, and its size. Null when there's none.
    /// The biggest one counts when there are several.
    /// </summary>
    internal static (long Offset, long Size)? FindResource(Stream stream, string type, string? name = null)
    {
        try
        {
            // The reader takes the current position as the start of the file.
            stream.Position = 0;
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            var headers = pe.PEHeaders;
            var baseRva = (uint)(headers.PEHeader?.ResourceTableDirectory.RelativeVirtualAddress ?? 0);
            if (baseRva == 0)
            {
                return null;
            }

            uint? Child(uint directory, string wanted)
            {
                foreach (var (label, child) in Children(stream, headers, baseRva, directory))
                {
                    if (string.Equals(label, wanted, StringComparison.OrdinalIgnoreCase))
                    {
                        return child;
                    }
                }

                return null;
            }

            if (Child(0, type) is not { } target || (target & 0x80000000u) == 0)
            {
                return null;
            }

            var depth = 1;
            if (name is not null)
            {
                if (Child(target & 0x7FFFFFFFu, name) is not { } named)
                {
                    return null;
                }

                target = named;
                depth = 2;
            }

            var leaves = new List<(uint LangId, uint DataEntryOffset)>();
            if ((target & 0x80000000u) == 0)
            {
                leaves.Add((0, target));
            }
            else
            {
                CollectLeaves(stream, headers, baseRva, target & 0x7FFFFFFFu, depth, leaves, [0]);
            }

            (long Offset, long Size)? best = null;
            foreach (var leaf in leaves)
            {
                if (TryRvaToOffset(headers, stream.Length, (ulong)baseRva + leaf.DataEntryOffset, out var entryAt, out _) && ReadExact(stream, entryAt, 8) is { } entry
                    && TryRvaToOffset(headers, stream.Length, BitConverter.ToUInt32(entry), out var dataAt, out var dataAvailable)
                    && BitConverter.ToUInt32(entry, 4) is > 0 and var size && size <= dataAvailable && size > (best?.Size ?? 0))
                {
                    best = (dataAt, size);
                }
            }

            return best;
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>
    /// The icon Windows shows for a program, which is its first one, put together as the contents of an .ico file. Null when it
    /// has none.
    /// </summary>
    internal static byte[]? ReadIcon(Stream stream)
    {
        const string iconType = "#3";
        const string groupType = "#14";
        try
        {
            // The reader takes the current position as the start of the file.
            stream.Position = 0;
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            var headers = pe.PEHeaders;
            var baseRva = (uint)(headers.PEHeader?.ResourceTableDirectory.RelativeVirtualAddress ?? 0);
            if (baseRva == 0)
            {
                return null;
            }

            byte[]? Data(uint target)
            {
                var leaves = new List<(uint LangId, uint DataEntryOffset)>();
                if ((target & 0x80000000u) == 0)
                {
                    leaves.Add((0, target));
                }
                else
                {
                    CollectLeaves(stream, headers, baseRva, target & 0x7FFFFFFFu, 2, leaves, [0]);
                }

                return leaves.Count == 0 ? null : ReadResourceData(stream, headers, baseRva, leaves.MinBy(l => LanguagePriority(l.LangId)).DataEntryOffset);
            }

            List<(string Label, uint Target)> OfType(string type) =>
                Children(stream, headers, baseRva, 0).FirstOrDefault(c => c.Label == type) is { Label: not null } found && (found.Target & 0x80000000u) != 0
                    ? Children(stream, headers, baseRva, found.Target & 0x7FFFFFFFu).ToList()
                    : [];

            var groups = OfType(groupType);
            if (groups.Count == 0)
            {
                return null;
            }

            // The group lists its pictures as an .ico file does, but with the ID of each instead of where it starts.
            var icons = new Dictionary<string, uint>(StringComparer.Ordinal);
            foreach (var (label, target) in OfType(iconType))
            {
                icons.TryAdd(label, target);
            }

            foreach (var group in groups)
            {
                if (Data(group.Target) is not { Length: >= 6 } list
                    || BitConverter.ToUInt16(list, 0) != 0
                    || BitConverter.ToUInt16(list, 2) != 1)
                {
                    continue;
                }

                var pictures = new List<(byte[] Entry, byte[] Data)>();
                var total = 0;
                var count = Math.Min(Math.Min((int)BitConverter.ToUInt16(list, 4), MaxResourceLeaves), (list.Length - 6) / 14);
                for (var i = 0; i < count; i++)
                {
                    var entry = list.AsSpan(6 + (i * 14), 14);
                    if (icons.TryGetValue("#" + BitConverter.ToUInt16(entry[12..]).ToString(CultureInfo.InvariantCulture), out var target)
                        && Data(target) is { } data
                        && total + data.Length <= MaxIconBytes)
                    {
                        total += data.Length;
                        pictures.Add((entry[..8].ToArray(), data));
                    }
                }

                if (pictures.Count == 0)
                {
                    continue;
                }

                using var ico = new MemoryStream();
                using var writer = new BinaryWriter(ico);
                writer.Write((ushort)0);
                writer.Write((ushort)1);
                writer.Write((ushort)pictures.Count);
                var offset = 6 + (pictures.Count * 16);
                foreach (var (entry, data) in pictures)
                {
                    writer.Write(entry);
                    writer.Write(data.Length);
                    writer.Write(offset);
                    offset += data.Length;
                }

                pictures.ForEach(p => writer.Write(p.Data));
                return ico.ToArray();
            }

            return null;
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>What a folder of the resources holds: a name, or # and an ID, and where it is. The highest bit is set for another folder.</summary>
    private static IEnumerable<(string Label, uint Target)> Children(Stream stream, PEHeaders headers, uint baseRva, uint directory)
    {
        if (!TryRvaToOffset(headers, stream.Length, (ulong)baseRva + directory, out var at, out var available) || ReadExact(stream, at, 16) is not { } header)
        {
            yield break;
        }

        var count = (int)Math.Min(BitConverter.ToUInt16(header, 12) + BitConverter.ToUInt16(header, 14), Math.Min(MaxDirectoryEntries, (available - 16) / 8));
        if (ReadExact(stream, at + 16, count * 8) is not { } entries)
        {
            yield break;
        }

        for (var i = 0; i < count; i++)
        {
            var id = BitConverter.ToUInt32(entries, i * 8);
            var label = (id & 0x80000000u) == 0 ? "#" + id.ToString(CultureInfo.InvariantCulture)
                : TryRvaToOffset(headers, stream.Length, (ulong)baseRva + (id & 0x7FFFFFFFu), out var nameAt, out _) && ReadExact(stream, nameAt, 2) is { } length
                    && ReadExact(stream, nameAt + 2, BitConverter.ToUInt16(length) * 2) is { } text ? Encoding.Unicode.GetString(text) : string.Empty;
            yield return (label, BitConverter.ToUInt32(entries, (i * 8) + 4));
        }
    }

    private static bool TryRvaToOffset(PEHeaders headers, long streamLength, ulong rva, out long fileOffset, out long available)
    {
        foreach (var s in headers.SectionHeaders)
        {
            var va = (ulong)(uint)s.VirtualAddress;
            var rawSize = (ulong)(uint)s.SizeOfRawData;
            var virtSize = (ulong)(uint)s.VirtualSize;
            var span = Math.Max(virtSize, rawSize);
            if (rva >= va && rva < va + span)
            {
                var delta = rva - va;
                if (delta >= rawSize)
                {
                    break;
                }

                var rawStart = (long)(uint)s.PointerToRawData;
                var pos = rawStart + (long)delta;
                if (pos < 0 || pos >= streamLength)
                {
                    break;
                }

                var sectionEnd = Math.Min(rawStart + (long)rawSize, streamLength);
                fileOffset = pos;
                available = sectionEnd - pos;
                return available > 0;
            }
        }

        fileOffset = 0;
        available = 0;
        return false;
    }

    private static byte[]? ReadExact(Stream stream, long offset, int count)
    {
        if (offset < 0 || count <= 0 || offset > stream.Length - count)
        {
            return null;
        }

        var buffer = new byte[count];
        stream.Position = offset;
        var read = stream.ReadAtLeast(buffer, count, throwOnEndOfStream: false);
        return read == count ? buffer : null;
    }

    private static List<(uint LangId, uint DataEntryOffset)> FindResourceLeaves(Stream stream, PEHeaders headers, uint resBaseRva, uint typeId)
    {
        if (!TryRvaToOffset(headers, stream.Length, resBaseRva, out var rootOffset, out var rootAvail) || rootAvail < 16)
        {
            return [];
        }

        var header = ReadExact(stream, rootOffset, 16);
        if (header is null)
        {
            return [];
        }

        var named = BitConverter.ToUInt16(header, 12);
        var ids = BitConverter.ToUInt16(header, 14);
        var idsByteOffset = 16L + (named * 8L);
        if (ids == 0 || idsByteOffset >= rootAvail)
        {
            return [];
        }

        var count = (int)Math.Min(ids, Math.Min(MaxDirectoryEntries, (rootAvail - idsByteOffset) / 8));
        if (count <= 0)
        {
            return [];
        }

        var entries = ReadExact(stream, rootOffset + idsByteOffset, count * 8);
        if (entries is null)
        {
            return [];
        }

        var leaves = new List<(uint LangId, uint DataEntryOffset)>();
        var visited = new HashSet<uint> { 0 };
        for (var i = 0; i < count; i++)
        {
            var id = BitConverter.ToUInt32(entries, i * 8);
            var target = BitConverter.ToUInt32(entries, (i * 8) + 4);
            if (id == typeId && (target & 0x80000000u) != 0)
            {
                CollectLeaves(stream, headers, resBaseRva, target & 0x7FFFFFFFu, 1, leaves, visited);
                break;
            }
        }

        return leaves.OrderBy(l => LanguagePriority(l.LangId)).ToList();
    }

    private static void CollectLeaves(Stream stream, PEHeaders headers, uint resBaseRva, uint dirOffset, int depth,
        List<(uint LangId, uint DataEntryOffset)> leaves, HashSet<uint> visited)
    {
        if (depth > 3 || leaves.Count >= MaxResourceLeaves || !visited.Add(dirOffset))
        {
            return;
        }

        if (!TryRvaToOffset(headers, stream.Length, (ulong)resBaseRva + dirOffset, out var offset, out var avail) || avail < 16)
        {
            return;
        }

        var header = ReadExact(stream, offset, 16);
        if (header is null)
        {
            return;
        }

        var total = BitConverter.ToUInt16(header, 12) + BitConverter.ToUInt16(header, 14);
        var count = (int)Math.Min(total, Math.Min(MaxDirectoryEntries, (avail - 16) / 8));
        if (count <= 0)
        {
            return;
        }

        var entries = ReadExact(stream, offset + 16, count * 8);
        if (entries is null)
        {
            return;
        }

        for (var i = 0; i < count && leaves.Count < MaxResourceLeaves; i++)
        {
            var nameOrId = BitConverter.ToUInt32(entries, i * 8);
            var target = BitConverter.ToUInt32(entries, (i * 8) + 4);
            if ((target & 0x80000000u) != 0)
            {
                CollectLeaves(stream, headers, resBaseRva, target & 0x7FFFFFFFu, depth + 1, leaves, visited);
            }
            else
            {
                var langId = (nameOrId & 0x80000000u) == 0 ? nameOrId : uint.MaxValue;
                leaves.Add((langId, target));
            }
        }
    }

    private static byte[]? ReadResourceData(Stream stream, PEHeaders headers, uint resBaseRva, uint dataEntryOffset)
    {
        if (!TryRvaToOffset(headers, stream.Length, (ulong)resBaseRva + dataEntryOffset, out var entryOffset, out var entryAvail) || entryAvail < 8)
        {
            return null;
        }

        var entry = ReadExact(stream, entryOffset, 8);
        if (entry is null)
        {
            return null;
        }

        var dataRva = BitConverter.ToUInt32(entry, 0);
        var size = BitConverter.ToUInt32(entry, 4);
        if (size == 0 || size > MaxResourceBytes)
        {
            return null;
        }

        if (!TryRvaToOffset(headers, stream.Length, dataRva, out var dataOffset, out var dataAvail) || size > (ulong)dataAvail)
        {
            return null;
        }

        return ReadExact(stream, dataOffset, (int)size);
    }

    private void PopulateFromFileVersionInfo(string path)
    {
        try
        {
            var fvi = FileVersionInfo.GetVersionInfo(path);
            void Set(string key, string? value)
            {
                if (!string.IsNullOrWhiteSpace(value)
                    && (!VersionStrings.TryGetValue(key, out var existing) || string.IsNullOrWhiteSpace(existing)))
                {
                    VersionStrings[key] = value.Trim();
                }
            }

            Set("ProductName", fvi.ProductName);
            Set("FileDescription", fvi.FileDescription);
            Set("CompanyName", fvi.CompanyName);
            Set("FileVersion", fvi.FileVersion);
            Set("ProductVersion", fvi.ProductVersion);
            Set("OriginalFilename", fvi.OriginalFilename);
            Set("InternalName", fvi.InternalName);
            Set("Comments", fvi.Comments);
            if (fvi.FileMajorPart != 0 || fvi.FileMinorPart != 0 || fvi.FileBuildPart != 0 || fvi.FilePrivatePart != 0)
            {
                var candidate = new Version(fvi.FileMajorPart, fvi.FileMinorPart, fvi.FileBuildPart, fvi.FilePrivatePart);
                if (FileVersion is null || IsZeroVersion(FileVersion))
                {
                    FileVersion = candidate;
                }
            }

            if (fvi.ProductMajorPart != 0 || fvi.ProductMinorPart != 0 || fvi.ProductBuildPart != 0 || fvi.ProductPrivatePart != 0)
            {
                var candidate = new Version(fvi.ProductMajorPart, fvi.ProductMinorPart, fvi.ProductBuildPart, fvi.ProductPrivatePart);
                if (ProductVersion is null || IsZeroVersion(ProductVersion))
                {
                    ProductVersion = candidate;
                }
            }
        }
        catch (Exception)
        {
            // Damaged or inaccessible file only means less metadata.
        }
    }

    private void ParseVersionInfo(byte[] data)
    {
        // VS_VERSIONINFO: wLength, wValueLength, wType, "VS_VERSION_INFO", padding, VS_FIXEDFILEINFO, children.
        var (key, valueStart, valueLength, childrenStart, end) = ReadHeader(data, 0, isText: false);
        if (key != "VS_VERSION_INFO")
        {
            return;
        }

        if (valueLength >= 52 && valueStart + 52 <= data.Length && BitConverter.ToUInt32(data, valueStart) == 0xFEEF04BD)
        {
            var fileVersion = ToVersion(BitConverter.ToUInt32(data, valueStart + 8), BitConverter.ToUInt32(data, valueStart + 12));
            var productVersion = ToVersion(BitConverter.ToUInt32(data, valueStart + 16), BitConverter.ToUInt32(data, valueStart + 20));
            if (FileVersion is null || (IsZeroVersion(FileVersion) && !IsZeroVersion(fileVersion)))
            {
                FileVersion = fileVersion;
            }

            if (ProductVersion is null || (IsZeroVersion(ProductVersion) && !IsZeroVersion(productVersion)))
            {
                ProductVersion = productVersion;
            }
        }

        var pos = childrenStart;
        while (pos < end)
        {
            var child = ReadHeader(data, pos, isText: false);
            if (child.Key == "StringFileInfo")
            {
                var tables = new List<(string Key, int ChildrenStart, int End)>();
                var tablePos = child.ChildrenStart;
                while (tablePos < child.End)
                {
                    var table = ReadHeader(data, tablePos, isText: false);
                    tables.Add((table.Key, table.ChildrenStart, table.End));
                    if (table.End <= tablePos)
                    {
                        break;
                    }

                    tablePos = Align(table.End);
                }

                foreach (var table in tables.OrderBy(t => StringTablePriority(t.Key)))
                {
                    var strPos = table.ChildrenStart;
                    while (strPos < table.End)
                    {
                        var str = ReadHeader(data, strPos, isText: true);
                        var maxBytes = Math.Min(str.ValueLength * 2, Math.Max(0, str.End - str.ValueStart)) & ~1;
                        if (maxBytes > 0 && str.Key.Length > 0)
                        {
                            var text = Encoding.Unicode.GetString(data, str.ValueStart, maxBytes).Split('\0')[0];
                            if (!string.IsNullOrWhiteSpace(text)
                                && (!VersionStrings.TryGetValue(str.Key, out var existing) || string.IsNullOrWhiteSpace(existing)))
                            {
                                VersionStrings[str.Key] = text;
                            }
                        }

                        if (str.End <= strPos)
                        {
                            break;
                        }

                        strPos = Align(str.End);
                    }
                }
            }

            if (child.End <= pos)
            {
                break;
            }

            pos = Align(child.End);
        }
    }

    private static int LanguagePriority(uint langId)
    {
        if (langId == 0x0409)
        {
            return 0;
        }

        if (langId != uint.MaxValue && (langId & 0x3FFu) == 0x09u)
        {
            return 1;
        }

        return langId == 0 ? 2 : 3;
    }

    private static int StringTablePriority(string key) =>
        key.Length >= 4 && uint.TryParse(key.AsSpan(0, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var langId)
            ? LanguagePriority(langId)
            : 3;

    internal static bool IsZeroVersion(Version version) =>
        version.Major == 0 && version.Minor == 0 && version.Build <= 0 && version.Revision <= 0;

    private static string DecodeManifest(byte[] manifest)
    {
        string text;
        if (manifest.Length >= 2 && manifest[0] == 0xFF && manifest[1] == 0xFE)
        {
            text = Encoding.Unicode.GetString(manifest, 2, (manifest.Length - 2) & ~1);
        }
        else if (manifest.Length >= 2 && manifest[0] == 0xFE && manifest[1] == 0xFF)
        {
            text = Encoding.BigEndianUnicode.GetString(manifest, 2, (manifest.Length - 2) & ~1);
        }
        else if (manifest.Length >= 4 && manifest[0] != 0 && manifest[1] == 0 && manifest[2] != 0 && manifest[3] == 0)
        {
            text = Encoding.Unicode.GetString(manifest, 0, manifest.Length & ~1);
        }
        else
        {
            text = Encoding.UTF8.GetString(manifest);
        }

        return text.Trim('\0', '\uFEFF', ' ', '\r', '\n');
    }

    private static (string Key, int ValueStart, int ValueLength, int ChildrenStart, int End) ReadHeader(byte[] data, int pos, bool isText)
    {
        if (pos + 6 > data.Length)
        {
            return (string.Empty, pos, 0, data.Length, data.Length);
        }

        var length = BitConverter.ToUInt16(data, pos);
        if (length < 6)
        {
            return (string.Empty, pos, 0, pos, pos);
        }

        var valueLength = BitConverter.ToUInt16(data, pos + 2);
        var end = Math.Min(pos + length, data.Length);
        var keyStart = pos + 6;
        var keyEnd = keyStart;
        while (keyEnd + 1 < end && (data[keyEnd] != 0 || data[keyEnd + 1] != 0))
        {
            keyEnd += 2;
        }

        var key = Encoding.Unicode.GetString(data, keyStart, keyEnd - keyStart);
        var valueStart = Align(Math.Min(keyEnd + 2, end));
        var valueBytes = isText ? valueLength * 2 : valueLength;
        var childrenStart = Align(valueStart + valueBytes);
        return (key, Math.Min(valueStart, end), valueLength, Math.Min(childrenStart, end), end);
    }

    private static int Align(int value) => (value + 3) & ~3;

    private static Version ToVersion(uint ms, uint ls) => new((int)(ms >> 16), (int)(ms & 0xFFFF), (int)(ls >> 16), (int)(ls & 0xFFFF));
}
