using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using OpenMcdf;
using Packwright.Core.Analysis;

namespace Packwright.Core.Tests;

/// <summary>Writes pictures, and the programs and packages that carry them, small enough to keep in the tests.</summary>
internal static class IconWriter
{
    public readonly record struct Colour(byte Red, byte Green, byte Blue, byte Alpha = 255);

    public static readonly Colour Clear = new(0, 0, 0, 0);
    public static readonly Colour White = new(255, 255, 255);
    public static readonly Colour Teal = new(0, 128, 128);
    public static readonly Colour Orange = new(255, 128, 0);

    /// <summary>A filled square on nothing, with a clear edge an eighth of its size.</summary>
    public static Func<int, int, Colour> Square(int size, Colour colour) =>
        (x, y) => Math.Min(Math.Min(x, y), size - 1 - Math.Max(x, y)) < size / 8 ? Clear : colour;

    public static byte[] Png(int size, Colour colour) => Png(size, size, Square(size, colour));

    /// <summary>A PNG of any kind the format has. Palettes hold the colours in the order they appear.</summary>
    public static byte[] Png(int width, int height, Func<int, int, Colour> pixel, int type = 6, int depth = 8, bool interlaced = false)
    {
        var palette = new List<Colour>();
        int Index(Colour c)
        {
            if (!palette.Contains(c))
            {
                palette.Add(c);
            }

            return palette.IndexOf(c);
        }

        int[] Samples(Colour c) => type switch
        {
            0 => [c.Red * ((1 << depth) - 1) / 255],
            2 => [c.Red, c.Green, c.Blue],
            3 => [Index(c)],
            4 => [c.Red, c.Alpha],
            _ => [c.Red, c.Green, c.Blue, c.Alpha],
        };

        using var rows = new MemoryStream();
        (int X, int Y, int StepX, int StepY)[] passes = interlaced
            ? [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)]
            : [(0, 0, 1, 1)];
        foreach (var pass in passes)
        {
            for (var y = pass.Y; y < height && pass.X < width; y += pass.StepY)
            {
                rows.WriteByte(0);
                var (bits, filled) = (0, 0);
                for (var x = pass.X; x < width; x += pass.StepX)
                {
                    foreach (var sample in Samples(pixel(x, y)))
                    {
                        if (depth == 16)
                        {
                            rows.Write([(byte)sample, (byte)sample]);
                            continue;
                        }

                        bits = (bits << depth) | sample;
                        filled += depth;
                        if (filled == 8)
                        {
                            rows.WriteByte((byte)bits);
                            (bits, filled) = (0, 0);
                        }
                    }
                }

                if (filled > 0)
                {
                    rows.WriteByte((byte)(bits << (8 - filled)));
                }
            }
        }

        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(rows.ToArray());
        }

        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        (header[8], header[9], header[12]) = ((byte)depth, (byte)type, interlaced ? (byte)1 : (byte)0);
        return
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. Chunk("IHDR", header), .. Chunk("tEXt", "Comment\0Made for a test"u8.ToArray()),
            .. type == 3 ? Chunk("PLTE", palette.SelectMany(c => new[] { c.Red, c.Green, c.Blue }).ToArray()) : [],
            .. type == 3 ? Chunk("tRNS", palette.Select(c => c.Alpha).ToArray()) : [],

            // Split in two, as large pictures are.
            .. Chunk("IDAT", packed.ToArray()[..10]), .. Chunk("IDAT", packed.ToArray()[10..]), .. Chunk("IEND", []),
        ];
    }

    private static byte[] Chunk(string name, byte[] content)
    {
        var length = new byte[4];
        var crc = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, content.Length);
        byte[] named = [.. Encoding.ASCII.GetBytes(name), .. content];
        BinaryPrimitives.WriteUInt32BigEndian(crc, InnoSetupHeader.Crc32(named));
        return [.. length, .. named, .. crc];
    }

    /// <summary>The bitmap an icon holds for one size: a header, the palette, the rows from the bottom up and the mask.</summary>
    /// <param name="alpha">False leaves the transparency of a 32-bit picture to the mask, as older icons do.</param>
    public static byte[] Bitmap(int size, int depth, Func<int, int, Colour> pixel, bool alpha = true)
    {
        var palette = new List<Colour>();
        using var stream = new MemoryStream();
        using var rows = new MemoryStream();
        using var mask = new MemoryStream();
        for (var y = size - 1; y >= 0; y--)
        {
            var row = new byte[((size * depth) + 31) / 32 * 4];
            var hidden = new byte[(size + 31) / 32 * 4];
            for (var x = 0; x < size; x++)
            {
                var c = pixel(x, y);
                if (c.Alpha == 0)
                {
                    hidden[x / 8] |= (byte)(0x80 >> (x % 8));
                }

                if (depth >= 24)
                {
                    (row[x * depth / 8], row[(x * depth / 8) + 1], row[(x * depth / 8) + 2]) = (c.Blue, c.Green, c.Red);
                    if (depth == 32 && alpha)
                    {
                        row[(x * 4) + 3] = c.Alpha;
                    }

                    continue;
                }

                if (!palette.Contains(c))
                {
                    palette.Add(c);
                }

                row[x * depth / 8] |= (byte)(palette.IndexOf(c) << (8 - depth - (x * depth % 8)));
            }

            rows.Write(row);
            mask.Write(hidden);
        }

        using var writer = new BinaryWriter(stream);
        writer.Write(40);
        writer.Write(size);
        writer.Write(size * 2);
        writer.Write((ushort)1);
        writer.Write((ushort)depth);
        writer.Write(new byte[24]);
        if (depth < 24)
        {
            for (var i = 0; i < 1 << depth; i++)
            {
                var c = i < palette.Count ? palette[i] : Clear;
                writer.Write([c.Blue, c.Green, c.Red, 0]);
            }
        }

        writer.Write(rows.ToArray());
        writer.Write(mask.ToArray());
        return stream.ToArray();
    }

    /// <summary>An .ico file with each picture as it's given, whether a PNG or a bitmap.</summary>
    public static byte[] Ico(params byte[][] pictures)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((ushort)0);
        writer.Write((ushort)1);
        writer.Write((ushort)pictures.Length);
        var offset = 6 + (16 * pictures.Length);
        foreach (var picture in pictures)
        {
            writer.Write(Entry(picture));
            writer.Write(picture.Length);
            writer.Write(offset);
            offset += picture.Length;
        }

        foreach (var picture in pictures)
        {
            writer.Write(picture);
        }

        return stream.ToArray();
    }

    private static byte[] Entry(byte[] picture)
    {
        var size = IconImage.IsPng(picture) ? BinaryPrimitives.ReadInt32BigEndian(picture.AsSpan(16)) : BitConverter.ToInt32(picture, 4);
        return [(byte)size, (byte)size, 0, 0, 1, 0, 32, 0];
    }

    /// <summary>A program with one icon for each group of pictures, in that order.</summary>
    public static byte[] Program(params byte[][][] groups)
    {
        const uint rva = 0x2000;
        const int start = 0x400;
        var pictures = groups.SelectMany(g => g).ToList();
        var lists = new List<byte[]>();
        ushort id = 1;
        foreach (var group in groups)
        {
            using var list = new MemoryStream();
            list.Write([0, 0, 1, 0, (byte)group.Length, 0]);
            foreach (var picture in group)
            {
                list.Write(Entry(picture));
                list.Write(BitConverter.GetBytes(picture.Length));
                list.Write(BitConverter.GetBytes(id++));
            }

            lists.Add(list.ToArray());
        }

        // Three levels of folders: the type, the ID and the language. Each leaf says where its data is.
        var types = new (uint Type, List<byte[]> Items)[] { (3, pictures), (14, lists) };
        var leaves = types.Sum(t => t.Items.Count);
        var folders = 16 + (types.Length * 8) + types.Sum(t => 16 + (t.Items.Count * (8 + 24)));
        var data = folders + (leaves * 16);
        using var section = new MemoryStream();
        using var writer = new BinaryWriter(section);
        void Folder(int count)
        {
            writer.Write(new byte[14]);
            writer.Write((ushort)count);
        }

        Folder(types.Length);
        var at = 16 + (types.Length * 8);
        foreach (var (type, items) in types)
        {
            writer.Write(type);
            writer.Write(0x80000000u | (uint)at);
            at += 16 + (items.Count * (8 + 24));
        }

        var leaf = folders;
        foreach (var (_, items) in types)
        {
            var inner = (int)section.Position + 16 + (items.Count * 8);
            Folder(items.Count);
            for (var i = 0; i < items.Count; i++)
            {
                writer.Write(i + 1);
                writer.Write(0x80000000u | (uint)(inner + (i * 24)));
            }

            foreach (var _ in items)
            {
                Folder(1);
                writer.Write(1033);
                writer.Write(leaf);
                leaf += 16;
            }
        }

        foreach (var item in types.SelectMany(t => t.Items))
        {
            writer.Write(rva + (uint)data);
            writer.Write(item.Length);
            writer.Write(0L);
            data += item.Length;
        }

        foreach (var item in types.SelectMany(t => t.Items))
        {
            writer.Write(item);
        }

        while (section.Length % 0x200 != 0)
        {
            writer.Write((byte)0);
        }

        var header = new byte[start];
        void Put(int offset, uint value) => BitConverter.TryWriteBytes(header.AsSpan(offset), value);
        "MZ"u8.CopyTo(header);
        Put(0x3C, 0x80);
        "PE\0\0"u8.CopyTo(header.AsSpan(0x80));
        BitConverter.TryWriteBytes(header.AsSpan(0x84), (ushort)0x8664);
        BitConverter.TryWriteBytes(header.AsSpan(0x86), (ushort)1);
        BitConverter.TryWriteBytes(header.AsSpan(0x94), (ushort)0xF0);
        BitConverter.TryWriteBytes(header.AsSpan(0x96), (ushort)0x22);
        BitConverter.TryWriteBytes(header.AsSpan(0x98), (ushort)0x20B);
        Put(0x98 + 32, 0x1000);
        Put(0x98 + 36, 0x200);
        Put(0x98 + 56, 0x10000);
        Put(0x98 + 60, start);
        Put(0x98 + 108, 16);
        Put(0x118, rva);
        Put(0x11C, (uint)section.Length);
        ".rsrc"u8.CopyTo(header.AsSpan(0x188));
        Put(0x188 + 8, (uint)section.Length);
        Put(0x188 + 12, rva);
        Put(0x188 + 16, (uint)section.Length);
        Put(0x188 + 20, start);
        return [.. header, .. section.ToArray()];
    }

    /// <summary>A shortcut of an MSI: its name, the picture it names in the Icon table and the key of the file it starts.</summary>
    public sealed record Shortcut(string Name, string Icon = "", string File = "");

    /// <summary>An MSI with an Icon table, shortcuts and files packed in a cabinet.</summary>
    public static byte[] Msi(string productIcon = "", IReadOnlyList<(string Name, byte[] Data)>? icons = null, IReadOnlyList<Shortcut>? shortcuts = null,
        IReadOnlyList<(string Key, byte[] Data)>? files = null, string product = "Contoso Notes")
    {
        shortcuts ??= [];
        files ??= [];
        var strings = new List<string>();
        ushort Id(string text)
        {
            if (text.Length == 0)
            {
                return 0;
            }

            if (!strings.Contains(text))
            {
                strings.Add(text);
            }

            return (ushort)(strings.IndexOf(text) + 1);
        }

        static byte[] Table(params IEnumerable<ushort>[] columns) => columns.SelectMany(c => c.SelectMany(BitConverter.GetBytes)).ToArray();
        (string Table, int Count)[] tables = [("File", 3), ("Component", 6), ("Shortcut", 9)];
        var columns = tables.SelectMany(t => Enumerable.Range(1, t.Count).Select(n => (t.Table, Number: n))).ToList();

        // Every column is a text here, apart from the attributes of a component and the hotkey of a shortcut.
        var schema = Table(
            columns.Select(c => Id(c.Table)),
            columns.Select(c => (ushort)(c.Number ^ 0x8000)),
            columns.Select(_ => Id("Name")),
            columns.Select(c => (ushort)((c is ("Component", 4) or ("Shortcut", 8) ? 2 : 0x0800) ^ 0x8000)));
        (string Name, string Value)[] properties =
        [
            ("ProductName", product), ("ProductVersion", "2.4.1"), ("Manufacturer", "Contoso"), ("ProductCode", "{0B1257AA-9D34-46E7-B27B-07DF8CD5B92C}"),
            ("ALLUSERS", "1"), .. productIcon.Length > 0 ? new[] { ("ARPPRODUCTICON", productIcon) } : [],
        ];
        var streams = new List<(string Name, byte[] Data)>
        {
            ("\u4840_Columns", schema),
            ("\u4840Property", Table(properties.Select(p => Id(p.Name)), properties.Select(p => Id(p.Value)))),
            ("\u4840File", Table(files.Select(f => Id(f.Key)), files.Select(_ => Id("main")), files.Select(f => Id("SHORT~1.EXE|" + f.Key + ".exe")))),
            ("\u4840Component", Table([Id("main")], [0], [0], [0x8000], [0], [files.Count > 0 ? Id(files[0].Key) : (ushort)0])),
            ("\u4840Shortcut", Table(
                shortcuts.Select((_, i) => Id("shortcut" + i)), shortcuts.Select(_ => (ushort)0), shortcuts.Select(s => Id("SHORT|" + s.Name)), shortcuts.Select(_ => Id("main")),
                shortcuts.Select(s => Id(s.File.Length > 0 ? $"[#{s.File}]" : "[INSTALLDIR]readme.txt")), shortcuts.Select(_ => (ushort)0), shortcuts.Select(_ => (ushort)0),
                shortcuts.Select(_ => (ushort)0x8000), shortcuts.Select(s => Id(s.Icon)))),
        };
        streams.AddRange((icons ?? []).Select(i => ("Icon." + i.Name, i.Data)));
        if (files.Count > 0)
        {
            streams.Add(("app.cab", CabWriter.Write(files, CabWriter.Method.MsZip)));
        }

        streams.Add(("\u4840_StringPool", [0xE9, 0xFD, 0, 0, .. strings.SelectMany(s => new[] { (byte)s.Length, (byte)0, (byte)1, (byte)0 })]));
        streams.Add(("\u4840_StringData", Encoding.ASCII.GetBytes(string.Concat(strings))));
        using var stream = new MemoryStream();
        using (var root = RootStorage.Create(stream, OpenMcdf.Version.V3, StorageModeFlags.LeaveOpen))
        {
            foreach (var (name, data) in streams)
            {
                using var s = root.CreateStream(name);
                s.Write(data);
            }
        }

        return stream.ToArray();
    }

    /// <summary>An MSIX package whose manifest names Assets\Tile.png and Assets\Small.png.</summary>
    public static byte[] Msix(string background, params (string Name, byte[] Data)[] files) => Msix(background, string.Empty, files);

    public static byte[] Msix(string background, string description, params (string Name, byte[] Data)[] files) => InstallerWriter.Zip(
    [
        ("AppxManifest.xml", Encoding.UTF8.GetBytes($"""
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10" xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10">
              <Identity Name="Contoso.Notes" Publisher="CN=Contoso" Version="2.4.1.0" ProcessorArchitecture="x64" />
              <Properties><DisplayName>Contoso Notes</DisplayName><PublisherDisplayName>Contoso</PublisherDisplayName><Logo>Assets\Logo.png</Logo></Properties>
              <Applications><Application Id="App"><uap:VisualElements DisplayName="Contoso Notes" Description="{description}" BackgroundColor="{background}" Square150x150Logo="Assets\Tile.png" Square44x44Logo="Assets\Small.png" /></Application></Applications>
            </Package>
            """)),
        .. files,
    ]);
}
