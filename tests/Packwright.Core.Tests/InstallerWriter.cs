using System.IO.Compression;
using System.Text;
using Packwright.Core.Analysis;
using SharpCompress.Compressors.LZMA;

namespace Packwright.Core.Tests;

/// <summary>Writes the parts of installers Packwright reads, small enough to keep in the tests.</summary>
internal static class InstallerWriter
{
    /// <summary>A string of an NSIS script: \u0001 and a number stand for a text of the language table, \u0003 and a number for a variable.</summary>
    public sealed record NsisValue(uint Root, string Key, string Name, string Data);

    public enum Packing
    {
        Stored,
        Deflate,
        SolidDeflate,
        Lzma,
        SolidLzma,
    }

    /// <summary>An NSIS installer's data: a compiled script that writes registry values. It starts at <paramref name="offset"/>.</summary>
    public static byte[] Nsis(IReadOnlyList<NsisValue> values, Packing packing, IReadOnlyList<string>? strings = null, IReadOnlyList<(ushort Language, string[] Texts)>? languages = null,
        bool unicode = true, int offset = 512)
    {
        languages ??= [(1033, ["Contoso Setup"])];
        var text = new List<byte>(unicode ? [0, 0] : [0]);
        int Add(string value)
        {
            var at = text.Count / (unicode ? 2 : 1);
            foreach (var c in value + "\0")
            {
                if (unicode)
                {
                    text.AddRange(BitConverter.GetBytes((ushort)c));
                }
                else
                {
                    text.Add((byte)c);
                }
            }

            return at;
        }

        var entries = new MemoryStream();
        using (var w = new BinaryWriter(entries, Encoding.ASCII, leaveOpen: true))
        {
            foreach (var value in values)
            {
                // WriteRegStr. Data that is only #2 is the third text of the language table itself.
                w.Write(51);
                w.Write(value.Root);
                w.Write(Add(value.Key));
                w.Write(Add(value.Name));
                w.Write(value.Data.StartsWith('#') ? -int.Parse(value.Data[1..]) - 1 : Add(value.Data));
                w.Write(1);
                w.Write(1);
            }
        }

        foreach (var s in strings ?? [])
        {
            Add(s);
        }

        var tableSize = 10 + (4 * languages.Max(l => l.Texts.Length));
        var tables = new MemoryStream();
        foreach (var (language, texts) in languages)
        {
            var table = new byte[tableSize];
            BitConverter.GetBytes(language).CopyTo(table, 0);
            for (var i = 0; i < texts.Length; i++)
            {
                BitConverter.GetBytes(Add(texts[i])).CopyTo(table, 10 + (i * 4));
            }

            tables.Write(table);
        }

        const int start = 300;
        var stringsAt = start + (int)entries.Length;
        var tablesAt = stringsAt + text.Count;
        var end = tablesAt + (int)tables.Length;
        var header = new byte[end];
        void Block(int index, int at, int count)
        {
            BitConverter.GetBytes(at).CopyTo(header, 4 + (index * 8));
            BitConverter.GetBytes(count).CopyTo(header, 8 + (index * 8));
        }

        Block(2, start, values.Count);
        Block(3, stringsAt, 0);
        Block(4, tablesAt, languages.Count);
        Block(5, end, 0);
        entries.ToArray().CopyTo(header, start);
        text.CopyTo(header, stringsAt);
        tables.ToArray().CopyTo(header, tablesAt);

        byte[] withLength = [.. BitConverter.GetBytes(header.Length), .. header, .. Encoding.ASCII.GetBytes("the files the installer carries come after its script")];
        byte[] Sized(byte[] packed) => [.. BitConverter.GetBytes((uint)packed.Length | 0x80000000u), .. packed];
        var data = packing switch
        {
            Packing.Stored => withLength,
            Packing.Deflate => Sized(Deflate(header)),
            Packing.SolidDeflate => Deflate(withLength),
            Packing.Lzma => Sized(Lzma(header)),
            _ => Lzma(withLength),
        };
        return
        [
            .. new byte[offset], .. BitConverter.GetBytes(0), .. BitConverter.GetBytes(0xDEADBEEF), .. "NullsoftInst"u8,
            .. BitConverter.GetBytes(header.Length), .. BitConverter.GetBytes(data.Length + 28), .. data, .. new byte[64],
        ];
    }

    /// <summary>An Inno Setup installer's data: the marker, then a block with the texts that start its script.</summary>
    public static byte[] Inno(string version, IReadOnlyList<string> texts, bool compressed = true, bool newLayout = false)
    {
        using var script = new MemoryStream();
        foreach (var text in texts)
        {
            var bytes = Encoding.Unicode.GetBytes(text);
            script.Write(BitConverter.GetBytes(bytes.Length));
            script.Write(bytes);
        }

        var content = compressed ? Lzma(script.ToArray()) : script.ToArray();
        using var chunks = new MemoryStream();
        foreach (var chunk in content.Chunk(4096))
        {
            chunks.Write(BitConverter.GetBytes(InnoSetupHeader.Crc32(chunk)));
            chunks.Write(chunk);
        }

        byte[] size = newLayout ? BitConverter.GetBytes(chunks.Length) : BitConverter.GetBytes((uint)chunks.Length);
        byte[] head = [.. size, compressed ? (byte)1 : (byte)0];
        byte[] Marker(string text) => [.. Encoding.ASCII.GetBytes(text.PadRight(64, '\0'))];
        return
        [
            // The setup program has the text too, followed by something else.
            .. new byte[100], .. Marker($"Inno Setup Setup Data ({version})"), .. Marker("Inno Setup Messages (6.5.0) (u)"), .. new byte[3000],
            .. Marker($"Inno Setup Setup Data ({version})"), .. newLayout ? new byte[53] : [],
            .. BitConverter.GetBytes(InnoSetupHeader.Crc32(head)), .. head, .. chunks.ToArray(), .. new byte[200],
        ];
    }

    /// <summary>The texts at the start of an Inno Setup script, in their order.</summary>
    public static string[] InnoTexts(string name, string nameWithVersion, string id, string publisher, string version, string folder, string uninstallName = "")
    {
        var texts = Enumerable.Repeat(string.Empty, 30).ToArray();
        (texts[0], texts[1], texts[2], texts[4], texts[9], texts[10], texts[14]) = (name, nameWithVersion, id, publisher, version, folder, uninstallName);
        (texts[24], texts[25]) = ("yes", "yes");
        return texts;
    }

    /// <summary>The zip Squirrel's setup program carries: an updater and the app's NuGet package.</summary>
    public static byte[] Squirrel(string nuspec)
    {
        var package = Zip(("Contoso.nuspec", Encoding.UTF8.GetBytes(nuspec)), ("lib/net45/Contoso.exe", new byte[5000]));
        return Zip(("Update.exe", new byte[2000]), ("Contoso-2.4.1-full.nupkg", package), ("RELEASES", "hash Contoso-2.4.1-full.nupkg 5000"u8.ToArray()));
    }

    public static byte[] Zip(params (string Name, byte[] Data)[] files)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, data) in files)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(data);
            }
        }

        return stream.ToArray();
    }

    /// <summary>A 7-Zip archive that stores its files, after the settings of a self-extractor.</summary>
    public static byte[] SelfExtractor(string settings, params (string Name, byte[] Data)[] files)
    {
        static byte[] Number(long value) => value < 0x80 ? [(byte)value] : value < 0x4000 ? [(byte)(0x80 | (value >> 8)), (byte)value]
            : [0xE0, (byte)value, (byte)(value >> 8), (byte)(value >> 16)];
        var packed = files.SelectMany(f => f.Data).ToArray();
        byte[] names = [0, .. files.SelectMany(f => Encoding.Unicode.GetBytes(f.Name + "\0"))];
        byte[] header =
        [
            1, 4,
            6, 0, 1, 9, .. Number(packed.Length), 0,
            7, 11, 1, 0, 1, 1, 0, 12, .. Number(packed.Length), 0,
            8, 13, .. Number(files.Length), 9, .. files.SkipLast(1).SelectMany(f => Number(f.Data.Length)),
            10, 1, .. files.SelectMany(f => BitConverter.GetBytes(InnoSetupHeader.Crc32(f.Data))), 0,
            0,
            5, .. Number(files.Length), 17, .. Number(names.Length), .. names, 0,
            0,
        ];
        byte[] start = [.. BitConverter.GetBytes((long)packed.Length), .. BitConverter.GetBytes((long)header.Length), .. BitConverter.GetBytes(InnoSetupHeader.Crc32(header))];
        return
        [
            .. new byte[256], .. Encoding.UTF8.GetBytes($";!@Install@!UTF-8!\r\n{settings}\r\n;!@InstallEnd@!\r\n"),
            0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0, 4, .. BitConverter.GetBytes(InnoSetupHeader.Crc32(start)), .. start, .. packed, .. header,
        ];
    }

    private static byte[] Deflate(byte[] data)
    {
        using var packed = new MemoryStream();
        using (var deflate = new DeflateStream(packed, CompressionLevel.Optimal, leaveOpen: true))
        {
            deflate.Write(data);
        }

        return packed.ToArray();
    }

    private static byte[] Lzma(byte[] data)
    {
        using var packed = new MemoryStream();
        byte[] properties;
        using (var lzma = new LzmaStream(new LzmaEncoderProperties(true), false, packed))
        {
            lzma.Write(data);
            properties = lzma.Properties;
        }

        return [.. properties, .. packed.ToArray()];
    }
}
