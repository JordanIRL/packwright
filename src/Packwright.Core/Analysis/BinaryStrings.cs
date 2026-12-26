using System.Text;

namespace Packwright.Core.Analysis;

/// <summary>
/// The text a program file carries: the string literals and member names of a .NET assembly, which literals its code compares
/// with which, and the plain strings of native code. Setup engines keep the names of their command-line options in there.
/// </summary>
public sealed class BinaryStrings
{
    /// <summary>.NET string literals, in the order the assembly stores them (roughly the order the code uses them).</summary>
    public List<string> Literals { get; } = [];

    /// <summary>.NET type, field, method and property names.</summary>
    public List<string> Identifiers { get; } = [];

    /// <summary>Runs of literals the code loads one right after another, such as a setting name and the values it's checked against.</summary>
    public List<List<string>> LiteralRuns { get; } = [];

    /// <summary>Strings of native code and data, UTF-16 and single-byte, in file order.</summary>
    public List<string> Native { get; } = [];

    public bool IsDotNet => Literals.Count > 0 || Identifiers.Count > 0;

    public static BinaryStrings Read(ReadOnlySpan<byte> data, int minimumLength = 3)
    {
        var result = new BinaryStrings();
        try
        {
            result.ReadMetadata(data);
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or DecoderFallbackException)
        {
            // Not a well-formed assembly; the plain strings below still apply.
        }

        result.ReadNative(data, minimumLength);
        return result;
    }

    private void ReadNative(ReadOnlySpan<byte> data, int minimumLength)
    {
        var builder = new StringBuilder();
        var all = new List<(int Position, string Text)>();

        // UTF-16: printable characters each followed by a zero byte, ending at a zero character.
        for (var parity = 0; parity < 2; parity++)
        {
            builder.Clear();
            var found = new List<(int Position, string Text)>();
            var start = -1;
            for (var i = parity; i + 1 < data.Length; i += 2)
            {
                var c = data[i];
                if (data[i + 1] == 0 && (c is >= 0x20 and < 0x7F || c is (byte)'\t' or (byte)'\r' or (byte)'\n'))
                {
                    if (builder.Length == 0)
                    {
                        start = i;
                    }

                    builder.Append((char)c);
                    continue;
                }

                if (builder.Length >= minimumLength && c == 0 && data[i + 1] == 0)
                {
                    found.Add((start, builder.ToString()));
                }

                builder.Clear();
            }

            all.AddRange(found);
        }

        // Single-byte strings ending in a zero byte.
        builder.Clear();
        var asciiStart = 0;
        for (var i = 0; i < data.Length; i++)
        {
            var c = data[i];
            if (c is >= 0x20 and < 0x7F || c is (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                if (builder.Length == 0)
                {
                    asciiStart = i;
                }

                builder.Append((char)c);
                continue;
            }

            if (builder.Length >= Math.Max(4, minimumLength) && c == 0)
            {
                all.Add((asciiStart, builder.ToString()));
            }

            builder.Clear();
        }

        Native.AddRange(all.OrderBy(s => s.Position).Select(s => s.Text));
    }

    private void ReadMetadata(ReadOnlySpan<byte> data)
    {
        if (data.Length < 0x40 || data[0] != (byte)'M' || data[1] != (byte)'Z')
        {
            return;
        }

        var pe = BitConverter.ToInt32(data[0x3C..]);
        if (pe <= 0 || (long)pe + 0x18 > data.Length || BitConverter.ToUInt32(data[pe..]) != 0x00004550)
        {
            return;
        }

        var sections = BitConverter.ToUInt16(data[(pe + 6)..]);
        var optionalSize = BitConverter.ToUInt16(data[(pe + 20)..]);
        var optional = pe + 24;
        if ((long)optional + optionalSize > data.Length || optionalSize < 96)
        {
            return;
        }

        var magic = BitConverter.ToUInt16(data[optional..]);
        if (magic is not (0x10B or 0x20B))
        {
            return;
        }

        var numDirsOffset = optional + (magic == 0x20B ? 108 : 92);
        var directories = optional + (magic == 0x20B ? 112 : 96);
        if ((long)directories + 15 * 8 > (long)optional + optionalSize || (long)directories + 15 * 8 > data.Length)
        {
            return;
        }

        var numberOfRvaAndSizes = BitConverter.ToUInt32(data[numDirsOffset..]);
        if (numberOfRvaAndSizes <= 14)
        {
            return;
        }

        var clrRva = BitConverter.ToUInt32(data[(directories + 14 * 8)..]);
        if (clrRva == 0)
        {
            return;
        }

        var sectionTable = optional + optionalSize;
        if ((long)sectionTable + (long)sections * 40 > data.Length)
        {
            return;
        }

        var map = new List<(uint Rva, uint Size, uint Raw, uint RawSize)>();
        for (var i = 0; i < sections; i++)
        {
            var s = sectionTable + i * 40;
            map.Add((BitConverter.ToUInt32(data[(s + 12)..]), BitConverter.ToUInt32(data[(s + 8)..]), BitConverter.ToUInt32(data[(s + 20)..]), BitConverter.ToUInt32(data[(s + 16)..])));
        }

        var dataLength = data.Length;
        int ToOffset(uint rva)
        {
            foreach (var (va, size, raw, rawSize) in map)
            {
                if (rva >= va && rva < (ulong)va + Math.Max(size, rawSize))
                {
                    var delta = rva - va;
                    if (delta >= rawSize)
                    {
                        return -1;
                    }

                    var fileOffset = (long)raw + delta;
                    return fileOffset <= int.MaxValue && fileOffset < dataLength ? (int)fileOffset : -1;
                }
            }

            return -1;
        }

        var clr = ToOffset(clrRva);
        if (clr < 0 || (long)clr + 12 > data.Length)
        {
            return;
        }

        var root = ToOffset(BitConverter.ToUInt32(data[(clr + 8)..]));
        if (root < 0 || (long)root + 20 > data.Length || BitConverter.ToUInt32(data[root..]) != 0x424A5342)
        {
            return;
        }

        var versionLength = BitConverter.ToInt32(data[(root + 12)..]);
        if (versionLength < 0 || versionLength > 1024)
        {
            return;
        }

        var alignedVersion = (versionLength + 3) & ~3;
        if ((long)root + 16 + alignedVersion + 4 > data.Length)
        {
            return;
        }

        var p = root + 16 + alignedVersion + 2;
        var streamCount = BitConverter.ToUInt16(data[p..]);
        p += 2;
        var heaps = new Dictionary<string, (int Offset, int Size)>();
        for (var i = 0; i < streamCount; i++)
        {
            if ((long)p + 9 > data.Length)
            {
                break;
            }

            var offset = BitConverter.ToInt32(data[p..]);
            var size = BitConverter.ToInt32(data[(p + 4)..]);
            p += 8;
            var end = p;
            while (end < data.Length && end - p < 64 && data[end] != 0)
            {
                end++;
            }

            if (end >= data.Length || data[end] != 0)
            {
                break;
            }

            if (offset >= 0 && size >= 0 && (long)root + offset + size <= data.Length)
            {
                heaps[Encoding.ASCII.GetString(data[p..end])] = (root + offset, size);
            }

            p = (end + 4) & ~3;
        }

        if (heaps.TryGetValue("#Strings", out var strings))
        {
            var heap = data.Slice(strings.Offset, strings.Size);
            var start = 1;
            for (var i = 1; i < heap.Length; i++)
            {
                if (heap[i] != 0)
                {
                    continue;
                }

                if (i > start)
                {
                    Identifiers.Add(Encoding.UTF8.GetString(heap[start..i]));
                }

                start = i + 1;
            }
        }

        if (!heaps.TryGetValue("#US", out var us))
        {
            return;
        }

        var userStrings = data.Slice(us.Offset, us.Size);
        var byOffset = new Dictionary<int, string>();
        var q = 1;
        while (q < userStrings.Length)
        {
            var entry = q;
            int b = userStrings[q];
            int length;
            if ((b & 0x80) == 0)
            {
                length = b;
                q += 1;
            }
            else if ((b & 0xC0) == 0x80)
            {
                if (q + 2 > userStrings.Length)
                {
                    break;
                }

                length = ((b & 0x3F) << 8) | userStrings[q + 1];
                q += 2;
            }
            else if ((b & 0xE0) == 0xC0)
            {
                if (q + 4 > userStrings.Length)
                {
                    break;
                }

                length = ((b & 0x1F) << 24) | (userStrings[q + 1] << 16) | (userStrings[q + 2] << 8) | userStrings[q + 3];
                q += 4;
            }
            else
            {
                break;
            }

            if (length > 0 && (long)q + length <= userStrings.Length)
            {
                var text = Encoding.Unicode.GetString(userStrings.Slice(q, (length - 1) & ~1));
                Literals.Add(text);
                byOffset[entry] = text;
            }

            if ((long)q + length > userStrings.Length)
            {
                break;
            }

            q += length;
        }

        // ldstr is 0x72 followed by a token whose top byte is 0x70 and whose rest is a #US offset.
        // Literals loaded within a few instructions of each other are usually compared or stored together.
        var last = -100;
        List<string>? run = null;
        for (var i = 0; i + 4 < data.Length; i++)
        {
            if (data[i] != 0x72 || data[i + 4] != 0x70)
            {
                continue;
            }

            var offset = data[i + 1] | (data[i + 2] << 8) | (data[i + 3] << 16);
            if (!byOffset.TryGetValue(offset, out var text))
            {
                continue;
            }

            if (run is null || i - last > 24)
            {
                run = [];
                LiteralRuns.Add(run);
            }

            run.Add(text);
            last = i;
            i += 4;
        }

        LiteralRuns.RemoveAll(r => r.Count < 2);
    }
}
