using System.IO.Compression;
using System.Text;

namespace Packwright.Core.Analysis;

/// <summary>A file stored in a cabinet.</summary>
public sealed record CabinetEntry(string Name, long Size, long Offset, int Folder);

/// <summary>How far an extraction has got, in uncompressed bytes.</summary>
public readonly record struct CabinetProgress(long Done, long Total);

/// <summary>
/// Reads Microsoft cabinet (.cab) files, including ones carried inside an installer EXE.
/// Supports stored, MSZIP and LZX folders, which covers makecab, IExpress, WiX and most vendor bootstrappers.
/// </summary>
public sealed class Cabinet
{
    private const int HeaderSize = 36;
    private readonly Stream _stream;
    private readonly List<Folder> _folders = [];
    private int _dataReserve;

    private Cabinet(Stream stream, long offset)
    {
        _stream = stream;
        Offset = offset;
    }

    /// <summary>Where the cabinet starts in the stream it was read from.</summary>
    public long Offset { get; }

    /// <summary>The cabinet's size in bytes, as its header gives it.</summary>
    public long Size { get; private set; }

    public IReadOnlyList<CabinetEntry> Files { get; private set; } = [];

    /// <summary>The compression each folder uses: None, MSZIP, Quantum or LZX.</summary>
    public IReadOnlyList<string> Compression => _folders.Select(f => f.Type switch
    {
        0 => "None",
        1 => "MSZIP",
        2 => "Quantum",
        3 => $"LZX:{f.WindowBits}",
        _ => "Unknown",
    }).ToList();

    private sealed record Folder(long DataStart, int Blocks, int Type, int WindowBits);

    /// <summary>Finds every cabinet in a stream, such as the ones an installer EXE carries in its resources.</summary>
    public static List<Cabinet> FindAll(Stream stream, CancellationToken cancellationToken = default)
    {
        var found = new List<Cabinet>();
        var length = stream.Length;
        var buffer = new byte[1 << 20];
        long position = 0;
        while (position + HeaderSize <= length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            stream.Position = position;
            var read = stream.ReadAtLeast(buffer, Math.Min(buffer.Length, (int)Math.Min(int.MaxValue, length - position)), false);
            if (read < 4)
            {
                break;
            }

            var next = position + Math.Max(1, read - 3);
            for (var i = 0; i + 3 < read; i++)
            {
                if (buffer[i] != (byte)'M' || buffer[i + 1] != (byte)'S' || buffer[i + 2] != (byte)'C' || buffer[i + 3] != (byte)'F')
                {
                    continue;
                }

                var cab = TryOpen(stream, position + i);
                if (cab is not null)
                {
                    found.Add(cab);
                    next = cab.Offset + cab.Size;
                    break;
                }
            }

            position = next;
        }

        return found;
    }

    /// <summary>Reads the cabinet header at <paramref name="offset"/>, or returns null when there's no valid cabinet there.</summary>
    public static Cabinet? TryOpen(Stream stream, long offset)
    {
        try
        {
            var length = stream.Length;
            if (offset < 0 || offset + HeaderSize > length)
            {
                return null;
            }

            stream.Position = offset;
            using var r = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);
            if (r.ReadUInt32() != 0x4643534D || r.ReadUInt32() != 0)
            {
                return null;
            }

            var size = r.ReadUInt32();
            r.ReadUInt32();
            var filesAt = r.ReadUInt32();
            r.ReadUInt32();
            var minor = r.ReadByte();
            var major = r.ReadByte();
            var folders = r.ReadUInt16();
            var files = r.ReadUInt16();
            var flags = r.ReadUInt16();
            r.ReadUInt16();
            r.ReadUInt16();
            if (major != 1 || minor != 3 || folders == 0 || files == 0 || (flags & ~7) != 0 || size < HeaderSize
                || offset + size > length || filesAt >= size || filesAt < HeaderSize)
            {
                return null;
            }

            var cab = new Cabinet(stream, offset) { Size = size };
            var cabEnd = offset + size;
            var folderReserve = 0;
            if ((flags & 4) != 0)
            {
                var headerReserve = r.ReadUInt16();
                folderReserve = r.ReadByte();
                cab._dataReserve = r.ReadByte();
                stream.Position += headerReserve;
                if (stream.Position > cabEnd)
                {
                    return null;
                }
            }

            if ((flags & 1) != 0 && (!SkipString(r, cabEnd) || !SkipString(r, cabEnd)))
            {
                return null;
            }

            if ((flags & 2) != 0 && (!SkipString(r, cabEnd) || !SkipString(r, cabEnd)))
            {
                return null;
            }

            for (var i = 0; i < folders; i++)
            {
                var dataStart = r.ReadUInt32();
                var blocks = r.ReadUInt16();
                var type = r.ReadUInt16();
                stream.Position += folderReserve;
                if (dataStart >= size || stream.Position > cabEnd)
                {
                    return null;
                }

                cab._folders.Add(new Folder(offset + dataStart, blocks, type & 0x0F, (type >> 8) & 0x1F));
            }

            stream.Position = offset + filesAt;
            var list = new List<CabinetEntry>(files);
            for (var i = 0; i < files; i++)
            {
                var fileSize = r.ReadUInt32();
                var folderOffset = r.ReadUInt32();
                var folder = r.ReadUInt16();
                r.ReadUInt16();
                r.ReadUInt16();
                var attributes = r.ReadUInt16();
                var name = ReadName(r, (attributes & 0x80) != 0, cabEnd);
                if (name is null || stream.Position > cabEnd)
                {
                    return null;
                }

                if (folder >= 0xFFFD)
                {
                    // Continued from or into another cabinet in a set; not something a single installer carries.
                    continue;
                }

                if (folder >= folders)
                {
                    return null;
                }

                list.Add(new CabinetEntry(name, fileSize, folderOffset, folder));
            }

            cab.Files = list;
            return cab;
        }
        catch (EndOfStreamException)
        {
            return null;
        }
    }

    private static bool SkipString(BinaryReader r, long cabEnd)
    {
        for (var i = 0; i < 256; i++)
        {
            if (r.BaseStream.Position >= cabEnd)
            {
                return false;
            }

            if (r.ReadByte() == 0)
            {
                return true;
            }
        }

        return false;
    }

    private static string? ReadName(BinaryReader r, bool utf8, long cabEnd)
    {
        var bytes = new List<byte>();
        for (var i = 0; i < 1024; i++)
        {
            if (r.BaseStream.Position >= cabEnd)
            {
                return null;
            }

            var b = r.ReadByte();
            if (b == 0)
            {
                return (utf8 ? Encoding.UTF8 : Encoding.Latin1).GetString(bytes.ToArray()).Replace('\\', '/');
            }

            bytes.Add(b);
        }

        return null;
    }

    /// <summary>
    /// Unpacks the files <paramref name="wanted"/> picks. Each one is written to the stream <paramref name="open"/> returns and handed to
    /// <paramref name="completed"/> as soon as it's whole, so large files can be dealt with and deleted one at a time.
    /// Folders are compressed as one stream, so reaching a file means unpacking everything before it; unpacking stops after the last wanted file.
    /// </summary>
    public void Extract(
        Func<CabinetEntry, bool> wanted,
        Func<CabinetEntry, Stream> open,
        Action<CabinetEntry, Stream> completed,
        IProgress<CabinetProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var picks = Files.Where(wanted).ToList();
        var total = 0L;
        foreach (var group in picks.GroupBy(f => f.Folder))
        {
            total += group.Max(f => f.Offset + f.Size);
        }

        var done = 0L;
        foreach (var group in picks.GroupBy(f => f.Folder).OrderBy(g => g.Key))
        {
            var folder = _folders[group.Key];
            var targets = group.OrderBy(f => f.Offset).ToList();
            var end = targets.Max(f => f.Offset + f.Size);
            var folderEnd = Files.Where(f => f.Folder == group.Key).Max(f => f.Offset + f.Size);
            var open_ = new Dictionary<CabinetEntry, Stream>(ReferenceEqualityComparer.Instance);
            var next = 0;
            var position = 0L;
            var lastReport = 0L;

            void Write(ReadOnlySpan<byte> data)
            {
                var start = position;
                var stop = position + data.Length;
                while (next < targets.Count && targets[next].Offset < stop)
                {
                    if (open_.Count >= 64)
                    {
                        throw new CompressedDataException("The cabinet has too many overlapping files.");
                    }

                    var t = targets[next];
                    open_[t] = open(t);
                    next++;
                }

                foreach (var (entry, stream) in open_.ToList())
                {
                    var a = Math.Max(entry.Offset, start);
                    var b = Math.Min(entry.Offset + entry.Size, stop);
                    if (b > a)
                    {
                        stream.Write(data.Slice((int)(a - start), (int)(b - a)));
                    }

                    if (entry.Offset + entry.Size <= stop)
                    {
                        open_.Remove(entry);
                        try
                        {
                            stream.Position = 0;
                            completed(entry, stream);
                        }
                        catch
                        {
                            stream.Dispose();
                            throw;
                        }
                    }
                }

                position = stop;
                done += data.Length;
                if (progress is not null && done - lastReport >= 1 << 22)
                {
                    lastReport = done;
                    progress.Report(new CabinetProgress(done, total));
                }
            }

            // Files of size zero are complete before any data arrives.
            foreach (var empty in targets.Where(t => t.Size == 0).ToList())
            {
                var s = open(empty);
                try
                {
                    completed(empty, s);
                }
                catch
                {
                    s.Dispose();
                    throw;
                }

                targets.Remove(empty);
            }

            if (targets.Count == 0)
            {
                continue;
            }

            var reader = new BlockReader(_stream, folder.DataStart, Offset + Size, folder.Blocks, _dataReserve);
            try
            {
                switch (folder.Type)
                {
                    case 0:
                        while (position < end && reader.NextBlock(out var block, out var unpacked))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (block.Length != unpacked)
                            {
                                throw new CompressedDataException("The cabinet data is truncated or damaged.");
                            }

                            Write(block);
                        }

                        break;
                    case 1:
                        var history = new byte[32768];
                        var historyLength = 0;
                        while (position < end && reader.NextBlock(out var block, out var unpacked))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var output = InflateMsZip(block, history, historyLength, unpacked);
                            Write(output);
                            if (output.Length >= history.Length)
                            {
                                Array.Copy(output, output.Length - history.Length, history, 0, history.Length);
                                historyLength = history.Length;
                            }
                            else
                            {
                                var keep = Math.Min(historyLength, history.Length - output.Length);
                                Array.Copy(history, historyLength - keep, history, 0, keep);
                                Array.Copy(output, 0, history, keep, output.Length);
                                historyLength = keep + output.Length;
                            }
                        }

                        break;
                    case 3:
                        var lzx = new LzxDecoder(folder.WindowBits, reader.ReadByte);
                        var frame = new byte[32768];
                        while (position < end)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var size = (int)Math.Min(frame.Length, folderEnd - position);
                            if (size <= 0)
                            {
                                break;
                            }

                            lzx.DecodeFrame(frame.AsSpan(0, size));
                            Write(frame.AsSpan(0, size));
                        }

                        break;
                    default:
                        throw new CompressedDataException($"The cabinet uses {Compression[group.Key]} compression, which Packwright can't unpack.");
                }
            }
            catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException)
            {
                throw new CompressedDataException("The cabinet data is truncated or damaged.");
            }
            finally
            {
                foreach (var stream in open_.Values)
                {
                    stream.Dispose();
                }

                open_.Clear();
            }

            if (position < end)
            {
                throw new CompressedDataException("The cabinet ended before all its files were unpacked.");
            }
        }

        progress?.Report(new CabinetProgress(total, total));
    }

    /// <summary>
    /// MSZIP blocks are deflate streams that may refer back into the previous block's output. .NET's inflater can't be given that history,
    /// so it's fed in front of the block as a stored deflate block and skipped on the way out.
    /// </summary>
    private static byte[] InflateMsZip(ReadOnlySpan<byte> block, byte[] history, int historyLength, int unpacked)
    {
        if (block.Length < 2 || block[0] != (byte)'C' || block[1] != (byte)'K')
        {
            throw new CompressedDataException("An MSZIP block is missing its signature.");
        }

        var input = new byte[5 + historyLength + block.Length - 2];
        input[0] = 0;
        input[1] = (byte)historyLength;
        input[2] = (byte)(historyLength >> 8);
        input[3] = (byte)~historyLength;
        input[4] = (byte)(~historyLength >> 8);
        Array.Copy(history, 0, input, 5, historyLength);
        block[2..].CopyTo(input.AsSpan(5 + historyLength));
        using var inflater = new DeflateStream(new MemoryStream(input), CompressionMode.Decompress);
        var all = new byte[historyLength + unpacked];
        var got = inflater.ReadAtLeast(all, all.Length, throwOnEndOfStream: false);
        if (got < all.Length)
        {
            throw new CompressedDataException("An MSZIP block unpacked to fewer bytes than its header says.");
        }

        return all[historyLength..];
    }

    /// <summary>Reads a folder's data blocks, either one at a time or as one continuous stream of compressed bytes.</summary>
    private sealed class BlockReader(Stream stream, long start, long cabEnd, int blocks, int reserve)
    {
        private readonly byte[] _buffer = new byte[65536 + 8];
        private long _next = start;
        private int _left = blocks;
        private int _pos;
        private int _end;

        public bool NextBlock(out ReadOnlySpan<byte> data, out int unpacked)
        {
            data = default;
            unpacked = 0;
            if (_left == 0)
            {
                return false;
            }

            if (_next + 8L + reserve > cabEnd)
            {
                throw new EndOfStreamException();
            }

            stream.Position = _next;
            Span<byte> header = stackalloc byte[8];
            stream.ReadExactly(header);
            var packed = header[4] | (header[5] << 8);
            unpacked = header[6] | (header[7] << 8);
            if (_next + 8L + reserve + packed > cabEnd)
            {
                throw new EndOfStreamException();
            }

            stream.Position += reserve;
            stream.ReadExactly(_buffer, 0, packed);
            _next = stream.Position;
            _left--;
            data = _buffer.AsSpan(0, packed);
            return true;
        }

        public int ReadByte()
        {
            while (_pos == _end)
            {
                if (!NextBlock(out var data, out _))
                {
                    return -1;
                }

                _pos = 0;
                _end = data.Length;
            }

            return _buffer[_pos++];
        }
    }
}
