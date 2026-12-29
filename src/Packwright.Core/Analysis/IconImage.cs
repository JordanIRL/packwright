using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Packwright.Core.Analysis;

/// <summary>
/// A picture from an installer, as red, green, blue and alpha bytes. Reads the .ico and PNG images programs and packages
/// carry, and writes the PNG a package uses. Every size in them is checked, as anyone can have made the file.
/// </summary>
internal sealed class IconImage
{
    /// <summary>The largest icon a package needs. Bigger pictures are scaled down to it.</summary>
    public const int MaxSize = 256;

    /// <summary>Smaller pictures are only a smudge in Company Portal.</summary>
    public const int MinSize = 32;

    private const int MaxSourceSize = 2048;
    private const int MaxFrames = 64;

    /// <summary>An icon's own pictures are up to 256 pixels, and a few tools go further.</summary>
    private const int MaxFrameSize = 1024;

    /// <summary>How many of an icon's pictures are tried. More than one is only needed when the largest is damaged.</summary>
    private const int MaxAttempts = 4;
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private IconImage(int width, int height, byte[] pixels)
    {
        Width = width;
        Height = height;
        Pixels = pixels;
    }

    public int Width { get; }

    public int Height { get; }

    public byte[] Pixels { get; }

    /// <summary>Identifies the picture itself, however it was packed.</summary>
    public string Hash
    {
        get
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(BitConverter.GetBytes(Width));
            hash.AppendData(BitConverter.GetBytes(Height));
            hash.AppendData(Pixels);
            return Convert.ToHexString(hash.GetHashAndReset(), 0, 8);
        }
    }

    public static bool IsPng(ReadOnlySpan<byte> data) => data.StartsWith(PngSignature);

    /// <summary>The largest picture of an .ico file that can be read. Null when there's none worth showing.</summary>
    public static IconImage? FromIcon(ReadOnlySpan<byte> icon)
    {
        if (icon.Length < 6 || BinaryPrimitives.ReadUInt16LittleEndian(icon) != 0 || BinaryPrimitives.ReadUInt16LittleEndian(icon[2..]) != 1)
        {
            return null;
        }

        var count = Math.Min(Math.Min((int)BinaryPrimitives.ReadUInt16LittleEndian(icon[4..]), MaxFrames), (icon.Length - 6) / 16);
        var frames = new List<(int Offset, int Length, int Size, int Depth)>();
        for (var i = 0; i < count; i++)
        {
            var entry = icon.Slice(6 + (i * 16), 16);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]);
            if (length < 24 || offset > icon.Length || length > icon.Length - offset)
            {
                continue;
            }

            // The list says 0 for 256 and is often wrong, so the picture's own header counts.
            var frame = icon.Slice((int)offset, (int)length);
            var (width, height, depth) = IsPng(frame)
                ? (BinaryPrimitives.ReadInt32BigEndian(frame[16..]), BinaryPrimitives.ReadInt32BigEndian(frame[20..]), 32)
                : (BinaryPrimitives.ReadInt32LittleEndian(frame[4..]), BinaryPrimitives.ReadInt32LittleEndian(frame[8..]) / 2, BinaryPrimitives.ReadUInt16LittleEndian(frame[14..]));
            if (width is >= MinSize and <= MaxFrameSize && height is >= MinSize and <= MaxFrameSize)
            {
                frames.Add(((int)offset, (int)length, Math.Min(width, height), depth));
            }
        }

        foreach (var (offset, length, _, _) in frames.DistinctBy(f => f.Offset).OrderByDescending(f => f.Size).ThenByDescending(f => f.Depth).Take(MaxAttempts))
        {
            var frame = icon.Slice(offset, length);
            if ((IsPng(frame) ? FromPng(frame) : FromBitmap(frame)) is { IsBlank: false } image)
            {
                return image;
            }
        }

        return null;
    }

    /// <summary>Reads a PNG. Null when it's damaged or too large.</summary>
    public static IconImage? FromPng(ReadOnlySpan<byte> png)
    {
        try
        {
            return ReadPng(png);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            return null;
        }
    }

    private static IconImage? FromBitmap(ReadOnlySpan<byte> bitmap)
    {
        try
        {
            return ReadBitmap(bitmap);
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>True when nothing of the picture shows.</summary>
    public bool IsBlank
    {
        get
        {
            for (var i = 3; i < Pixels.Length; i += 4)
            {
                if (Pixels[i] > 8)
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>True for a white symbol on nothing, which can't be seen on a white page.</summary>
    public bool NeedsBackground
    {
        get
        {
            long seen = 0, white = 0;
            for (var i = 0; i < Pixels.Length; i += 4)
            {
                if (Pixels[i + 3] > 32)
                {
                    seen++;
                    if (Pixels[i] > 224 && Pixels[i + 1] > 224 && Pixels[i + 2] > 224)
                    {
                        white++;
                    }
                }
            }

            return seen > 0 && seen < (long)Width * Height * 95 / 100 && white >= seen * 95 / 100;
        }
    }

    /// <summary>The picture without the empty space around it, kept square and in the middle.</summary>
    public IconImage WithoutMargins()
    {
        int left = Width, top = Height, right = -1, bottom = -1;
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                if (Pixels[(((y * Width) + x) * 4) + 3] > 8)
                {
                    left = Math.Min(left, x);
                    right = Math.Max(right, x);
                    top = Math.Min(top, y);
                    bottom = y;
                }
            }
        }

        if (right < 0 || (left == 0 && top == 0 && right == Width - 1 && bottom == Height - 1))
        {
            return this;
        }

        var (width, height) = (right - left + 1, bottom - top + 1);
        var size = Math.Max(width, height);
        var pixels = new byte[size * size * 4];
        for (var y = 0; y < height; y++)
        {
            Pixels.AsSpan((((top + y) * Width) + left) * 4, width * 4)
                .CopyTo(pixels.AsSpan(((((size - height) / 2) + y) * size + ((size - width) / 2)) * 4));
        }

        return new IconImage(size, size, pixels);
    }

    /// <summary>The picture on a square of one colour, with some room around it.</summary>
    public IconImage OnBackground(byte red, byte green, byte blue)
    {
        var margin = Math.Max(Width, Height) / 4;
        var size = Math.Max(Width, Height) + (margin * 2);
        var pixels = new byte[size * size * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = (red, green, blue, 255);
        }

        var (left, top) = ((size - Width) / 2, (size - Height) / 2);
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var from = ((y * Width) + x) * 4;
                var to = (((top + y) * size) + left + x) * 4;
                var alpha = Pixels[from + 3];
                for (var c = 0; c < 3; c++)
                {
                    pixels[to + c] = (byte)(((Pixels[from + c] * alpha) + (pixels[to + c] * (255 - alpha)) + 127) / 255);
                }
            }
        }

        return new IconImage(size, size, pixels);
    }

    /// <summary>The picture scaled down to fit <see cref="MaxSize"/>. Each new pixel is the average of the ones it covers.</summary>
    public IconImage Fit()
    {
        if (Width <= MaxSize && Height <= MaxSize)
        {
            return this;
        }

        var scale = Math.Max(Width, Height) / (double)MaxSize;
        var (width, height) = (Math.Max(1, (int)Math.Round(Width / scale)), Math.Max(1, (int)Math.Round(Height / scale)));
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            var (y0, y1) = ((double)y * Height / height, (double)(y + 1) * Height / height);
            for (var x = 0; x < width; x++)
            {
                var (x0, x1) = ((double)x * Width / width, (double)(x + 1) * Width / width);
                double red = 0, green = 0, blue = 0, alpha = 0, area = 0;
                for (var sy = (int)y0; sy < Math.Min(Height, (int)Math.Ceiling(y1)); sy++)
                {
                    var tall = Math.Min(y1, sy + 1) - Math.Max(y0, sy);
                    for (var sx = (int)x0; sx < Math.Min(Width, (int)Math.Ceiling(x1)); sx++)
                    {
                        var weight = tall * (Math.Min(x1, sx + 1) - Math.Max(x0, sx));
                        var from = ((sy * Width) + sx) * 4;
                        var opaque = weight * Pixels[from + 3];
                        red += Pixels[from] * opaque;
                        green += Pixels[from + 1] * opaque;
                        blue += Pixels[from + 2] * opaque;
                        alpha += opaque;
                        area += weight;
                    }
                }

                if (alpha > 0)
                {
                    var to = ((y * width) + x) * 4;
                    pixels[to] = Round(red / alpha);
                    pixels[to + 1] = Round(green / alpha);
                    pixels[to + 2] = Round(blue / alpha);
                    pixels[to + 3] = Round(alpha / area);
                }
            }
        }

        return new IconImage(width, height, pixels);

        static byte Round(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);
    }

    // ------------------------------------------------------------------ bitmaps in icons

    /// <summary>
    /// Reads the bitmap of an icon: a header, the colours, the picture from the bottom up and one bit for each pixel that
    /// says whether it's see-through.
    /// </summary>
    private static IconImage? ReadBitmap(ReadOnlySpan<byte> data)
    {
        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(data);
        var width = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
        var height = BinaryPrimitives.ReadInt32LittleEndian(data[8..]) / 2;
        var depth = BinaryPrimitives.ReadUInt16LittleEndian(data[14..]);
        var compression = BinaryPrimitives.ReadInt32LittleEndian(data[16..]);
        if (headerSize is < 40 or > 124 || width is <= 0 or > MaxSourceSize || height is <= 0 or > MaxSourceSize || compression != 0 || depth is not (1 or 4 or 8 or 24 or 32))
        {
            return null;
        }

        var used = BinaryPrimitives.ReadInt32LittleEndian(data[32..]);
        var colours = depth > 8 ? 0 : used is > 0 and <= 256 ? used : 1 << depth;
        var palette = data.Slice(headerSize, colours * 4);
        var stride = ((width * depth) + 31) / 32 * 4;
        var picture = data.Slice(headerSize + palette.Length, stride * height);
        var maskStride = (width + 31) / 32 * 4;
        var mask = data[(headerSize + palette.Length + picture.Length)..];
        var hasMask = mask.Length >= maskStride * height;

        var pixels = new byte[width * height * 4];
        var hasAlpha = false;
        for (var y = 0; y < height; y++)
        {
            var row = picture.Slice((height - 1 - y) * stride, stride);
            for (var x = 0; x < width; x++)
            {
                var to = ((y * width) + x) * 4;
                var colour = depth switch
                {
                    32 => row.Slice(x * 4, 4),
                    24 => row.Slice(x * 3, 3),
                    _ => Colour(palette, (row[x * depth / 8] >> (8 - depth - (x * depth % 8))) & ((1 << depth) - 1)),
                };
                (pixels[to], pixels[to + 1], pixels[to + 2]) = (colour[2], colour[1], colour[0]);
                pixels[to + 3] = depth == 32 ? colour[3] : (byte)255;
                hasAlpha |= depth == 32 && colour[3] != 0;
            }
        }

        // A 32-bit picture without any transparency of its own uses the mask as well.
        if (!hasAlpha)
        {
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var hidden = hasMask && (mask[((height - 1 - y) * maskStride) + (x / 8)] & (0x80 >> (x % 8))) != 0;
                    pixels[(((y * width) + x) * 4) + 3] = hidden ? (byte)0 : (byte)255;
                }
            }
        }

        return new IconImage(width, height, pixels);

        static ReadOnlySpan<byte> Colour(ReadOnlySpan<byte> palette, int index) =>
            (index * 4) + 4 <= palette.Length ? palette.Slice(index * 4, 4) : [0, 0, 0, 0];
    }

    // ------------------------------------------------------------------ PNG

    private static readonly (int X, int Y, int StepX, int StepY)[] InterlacedPasses =
        [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)];

    private static IconImage? ReadPng(ReadOnlySpan<byte> png)
    {
        if (!IsPng(png) || png.Length < 33 || !png.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            return null;
        }

        var width = BinaryPrimitives.ReadInt32BigEndian(png[16..]);
        var height = BinaryPrimitives.ReadInt32BigEndian(png[20..]);
        var (depth, type, interlace) = (png[24], png[25], png[28]);
        var channels = type switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
        var valid = type switch
        {
            0 => depth is 1 or 2 or 4 or 8 or 16,
            3 => depth is 1 or 2 or 4 or 8,
            _ => channels > 0 && depth is 8 or 16,
        };
        if (width is <= 0 or > MaxSourceSize || height is <= 0 or > MaxSourceSize || !valid || channels == 0 || png[26] != 0 || png[27] != 0 || interlace > 1)
        {
            return null;
        }

        byte[] palette = [], transparent = [];
        using var packed = new MemoryStream();
        for (var at = 8; at + 12 <= png.Length;)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(png[at..]);
            var name = png.Slice(at + 4, 4);
            if (length > png.Length - at - 12)
            {
                return null;
            }

            var content = png.Slice(at + 8, (int)length);
            if (name.SequenceEqual("PLTE"u8))
            {
                palette = content.ToArray();
            }
            else if (name.SequenceEqual("tRNS"u8))
            {
                transparent = content.ToArray();
            }
            else if (name.SequenceEqual("IDAT"u8))
            {
                packed.Write(content);
            }
            else if (name.SequenceEqual("IEND"u8))
            {
                break;
            }

            at += (int)length + 12;
        }

        packed.Position = 0;
        using var unpacked = new ZLibStream(packed, CompressionMode.Decompress);
        var pixels = new byte[width * height * 4];
        var bits = channels * depth;
        var distance = Math.Max(1, bits / 8);
        foreach (var (startX, startY, stepX, stepY) in interlace == 1 ? InterlacedPasses : [(0, 0, 1, 1)])
        {
            var columns = (width - startX + stepX - 1) / stepX;
            var rows = (height - startY + stepY - 1) / stepY;
            if (columns <= 0 || rows <= 0)
            {
                continue;
            }

            var stride = ((columns * bits) + 7) / 8;
            var (row, above) = (new byte[stride + 1], new byte[stride + 1]);
            for (var y = 0; y < rows; y++)
            {
                unpacked.ReadExactly(row);
                Unfilter(row, above, distance);
                for (var x = 0; x < columns; x++)
                {
                    var to = ((((startY + (y * stepY)) * width) + startX + (x * stepX)) * 4);
                    ReadPixel(row.AsSpan(1), x, depth, type, channels, palette, transparent, pixels.AsSpan(to, 4));
                }

                (row, above) = (above, row);
            }
        }

        return new IconImage(width, height, pixels);
    }

    private static void ReadPixel(ReadOnlySpan<byte> row, int x, int depth, int type, int channels, byte[] palette, byte[] transparent, Span<byte> pixel)
    {
        if (type == 3)
        {
            var index = Sample(row, x, depth);
            palette.AsSpan(index * 3, 3).CopyTo(pixel);
            pixel[3] = index < transparent.Length ? transparent[index] : (byte)255;
            return;
        }

        // One colour can stand for see-through in a picture without transparency of its own.
        var hidden = transparent.Length >= channels * 2 && type is 0 or 2;
        Span<byte> values = stackalloc byte[4];
        for (var c = 0; c < channels; c++)
        {
            var sample = Sample(row, (x * channels) + c, depth);
            values[c] = depth switch
            {
                16 => (byte)(sample >> 8),
                8 => (byte)sample,
                _ => (byte)(sample * 255 / ((1 << depth) - 1)),
            };
            hidden = hidden && transparent.Length >= channels * 2 && sample == BinaryPrimitives.ReadUInt16BigEndian(transparent.AsSpan(c * 2));
        }

        (pixel[0], pixel[1], pixel[2]) = type is 0 or 4 ? (values[0], values[0], values[0]) : (values[0], values[1], values[2]);
        pixel[3] = type switch { 4 => values[1], 6 => values[3], _ => hidden ? (byte)0 : (byte)255 };
    }

    private static int Sample(ReadOnlySpan<byte> row, int index, int depth) => depth switch
    {
        16 => BinaryPrimitives.ReadUInt16BigEndian(row[(index * 2)..]),
        8 => row[index],
        _ => (row[index * depth / 8] >> (8 - depth - (index * depth % 8))) & ((1 << depth) - 1),
    };

    /// <summary>Undoes the filter named in the first byte of a row, which stored each byte as a difference from its neighbours.</summary>
    private static void Unfilter(byte[] row, byte[] above, int distance)
    {
        if (row[0] > 4)
        {
            throw new InvalidDataException("The PNG has a filter that doesn't exist.");
        }

        for (var i = 1; i < row.Length; i++)
        {
            row[i] += Predict(row[0], i > distance ? row[i - distance] : 0, above[i], i > distance ? above[i - distance] : 0);
        }
    }

    private static byte Predict(int filter, int left, int above, int corner)
    {
        switch (filter)
        {
            case 1:
                return (byte)left;
            case 2:
                return (byte)above;
            case 3:
                return (byte)((left + above) / 2);
            case 4:
                var guess = left + above - corner;
                var (a, b, c) = (Math.Abs(guess - left), Math.Abs(guess - above), Math.Abs(guess - corner));
                return (byte)(a <= b && a <= c ? left : b <= c ? above : corner);
            default:
                return 0;
        }
    }

    /// <summary>Writes the picture as a PNG with nothing else in it.</summary>
    public byte[] ToPng()
    {
        var stride = Width * 4;
        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            var above = new byte[stride];
            var row = new byte[stride];
            var (best, attempt) = (new byte[stride + 1], new byte[stride + 1]);
            for (var y = 0; y < Height; y++)
            {
                Pixels.AsSpan(y * stride, stride).CopyTo(row);
                var smallest = long.MaxValue;
                for (var filter = 0; filter <= 4; filter++)
                {
                    attempt[0] = (byte)filter;
                    long total = 0;
                    for (var i = 0; i < stride; i++)
                    {
                        var value = (byte)(row[i] - Predict(filter, i >= 4 ? row[i - 4] : 0, above[i], i >= 4 ? above[i - 4] : 0));
                        attempt[i + 1] = value;
                        total += Math.Abs((int)(sbyte)value);
                    }

                    if (total < smallest)
                    {
                        smallest = total;
                        (best, attempt) = (attempt, best);
                    }
                }

                zlib.Write(best);
                (row, above) = (above, row);
            }
        }

        using var png = new MemoryStream();
        png.Write(PngSignature);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, Width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), Height);
        (header[8], header[9]) = (8, 6);
        WriteChunk(png, "IHDR"u8, header);
        WriteChunk(png, "IDAT"u8, packed.ToArray());
        WriteChunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream png, ReadOnlySpan<byte> name, byte[] content)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, content.Length);
        png.Write(number);
        byte[] named = [.. name, .. content];
        png.Write(named);
        BinaryPrimitives.WriteUInt32BigEndian(number, InnoSetupHeader.Crc32(named));
        png.Write(number);
    }
}
