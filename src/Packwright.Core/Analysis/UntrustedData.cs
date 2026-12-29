using SharpCompress.Compressors.LZMA;

namespace Packwright.Core.Analysis;

/// <summary>
/// Limits for what's read from an installer. Anyone can have made the file, so a size, count or name in it is only
/// believed when it fits what a real installer has.
/// </summary>
internal static class UntrustedData
{
    /// <summary>Installed apps shows at most this much of a name.</summary>
    public const int MaxTextLength = 259;

    /// <summary>True for a name, version, publisher or key that Installed apps could show.</summary>
    public static bool IsText(string? text) => text is { Length: > 0 and <= MaxTextLength }
        && !text.Any(c => char.IsControl(c) || c is >= '\uE000' and <= '\uF8FF' or '\uFFFE' or '\uFFFF');

    /// <summary>
    /// Unpacks LZMA data. The settings say how much memory to reserve, up to 4 GB, but never more than what's unpacked is
    /// needed.
    /// </summary>
    public static LzmaStream OpenLzma(byte[] properties, Stream packed, long packedSize, int unpackedSize)
    {
        if (properties.Length < 5 || properties[0] >= 9 * 5 * 5 || packedSize < 0 || unpackedSize <= 0)
        {
            throw new InvalidDataException("The LZMA settings aren't valid.");
        }

        var needed = (uint)unpackedSize >= 0x80000000u ? 0x80000000u : Math.Max(4096u, System.Numerics.BitOperations.RoundUpToPowerOf2((uint)unpackedSize));
        var dictionary = Math.Clamp(BitConverter.ToUInt32(properties, 1), 4096u, needed);
        return new LzmaStream([properties[0], .. BitConverter.GetBytes(dictionary)], packed, packedSize, -1);
    }

    /// <summary>Reads exactly <paramref name="count"/> bytes from <paramref name="at"/>.</summary>
    public static byte[] ReadAt(Stream stream, long at, int count)
    {
        var data = new byte[count];
        stream.Position = at;
        stream.ReadExactly(data);
        return data;
    }

    /// <summary>The value of each "name=value" line. Quotes around a value go, and the first of several counts.</summary>
    public static Dictionary<string, string> Settings(string text)
    {
        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in (text ?? string.Empty).AsSpan().TrimStart('\uFEFF').EnumerateLines())
        {
            if (line.IndexOf('=') is > 0 and var at)
            {
                settings.TryAdd(line[..at].Trim().ToString(), line[(at + 1)..].Trim().Trim('"').ToString());
            }
        }

        return settings;
    }
}

/// <summary>Stops after a number of bytes, for data whose real size only shows while it's unpacked.</summary>
internal sealed class LimitedStream(Stream source, long limit, bool leaveOpen = false) : Stream
{
    private long _read;
    private bool _disposed;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => _read;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (limit < 0 || _read > limit)
        {
            throw new InvalidDataException("The data is larger than it should be.");
        }

        if (buffer.Length == 0)
        {
            return 0;
        }

        var read = source.Read(buffer[..(int)Math.Min(buffer.Length, limit - _read + 1)]);
        _read += read;
        return _read <= limit ? read : throw new InvalidDataException("The data is larger than it should be.");
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            if (disposing && !leaveOpen)
            {
                source.Dispose();
            }
        }

        base.Dispose(disposing);
    }
}
