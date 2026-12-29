using System.Buffers.Binary;

namespace Packwright.Core.Analysis;

/// <summary>
/// Checks the header of a 7-Zip archive before it's opened. The library reserves memory for every file and stream the
/// header counts, so a small file could ask for many gigabytes.
/// </summary>
internal static class SevenZipHeader
{
    private const int MaxHeaderBytes = 4 << 20;
    private const uint MaxDictionaryBytes = 512u << 20;

    /// <summary>True when the counts fit the header they're in.</summary>
    public static bool IsPlausible(Stream archive)
    {
        try
        {
            var start = UntrustedData.ReadAt(archive, 0, 32);
            var offset = BitConverter.ToInt64(start, 12);
            var size = BitConverter.ToInt64(start, 20);
            if (offset < 0 || size is <= 0 or > MaxHeaderBytes || offset > archive.Length - 32 - size)
            {
                return false;
            }

            var header = UntrustedData.ReadAt(archive, 32 + offset, (int)size);
            for (var packed = 0; packed < 3 && header.Length > 0 && header[0] == 0x17; packed++)
            {
                header = new Reader(header, 1).Unpack(archive);
            }

            return header.Length > 0 && header[0] == 0x01 && new Reader(header, 1).FilesFit();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            return false;
        }
    }

    private sealed class Reader(byte[] data, int position)
    {
        private sealed record Folder(int Outputs, byte[] Method, byte[] Settings, int Coders);

        private int _at = position;
        private long _packedAt;
        private readonly List<long> _packedSizes = [];
        private readonly List<Folder> _folders = [];
        private readonly List<long> _unpackedSizes = [];

        /// <summary>Unpacks a packed header, which is one LZMA stream or stored as it is.</summary>
        public byte[] Unpack(Stream archive)
        {
            Streams();
            if (_folders is not [{ Coders: 1 } folder] || _packedSizes is not [var packed, ..] || _unpackedSizes is not [var unpacked, ..]
                || unpacked is <= 0 or > MaxHeaderBytes || packed <= 0 || _packedAt < 0 || _packedAt > archive.Length - 32 - packed)
            {
                throw new InvalidDataException();
            }

            if (folder.Method is [0])
            {
                return UntrustedData.ReadAt(archive, 32 + _packedAt, (int)Math.Min(packed, unpacked));
            }

            if (folder.Method is not [3, 1, 1] || folder.Settings.Length != 5)
            {
                throw new InvalidDataException();
            }

            using var lzma = UntrustedData.OpenLzma(folder.Settings, new SubStream(archive, 32 + _packedAt, packed), packed, (int)unpacked);
            var header = new byte[unpacked];
            lzma.ReadExactly(header);
            return header;
        }

        public bool FilesFit()
        {
            var id = Byte();
            if (id == 0x04)
            {
                Streams();
                id = Byte();
            }

            // Every file has a name, so there can't be more files than bytes.
            return id == 0x00 || (id == 0x05 && Count() >= 0);
        }

        private void Streams()
        {
            for (var id = Byte(); id != 0; id = Byte())
            {
                switch (id)
                {
                    case 0x06:
                        PackedStreams();
                        break;
                    case 0x07:
                        Folders();
                        break;
                    case 0x08:
                        Substreams();
                        break;
                    default:
                        throw new InvalidDataException();
                }
            }
        }

        private void PackedStreams()
        {
            _packedAt = Number();
            var count = Count();
            for (var id = Byte(); id != 0; id = Byte())
            {
                if (id == 0x09)
                {
                    for (var i = 0; i < count; i++)
                    {
                        _packedSizes.Add(Number());
                    }
                }
                else if (id == 0x0A)
                {
                    Checksums(count);
                }
                else
                {
                    throw new InvalidDataException();
                }
            }
        }

        private bool[] _hasChecksum = [];

        private void Folders()
        {
            Expect(0x0B);
            var count = Count();
            Expect(0);
            for (var i = 0; i < count; i++)
            {
                _folders.Add(ReadFolder());
            }

            Expect(0x0C);
            foreach (var output in _folders.SelectMany(f => Enumerable.Range(0, f.Outputs)))
            {
                _unpackedSizes.Add(Number());
            }

            _hasChecksum = new bool[count];
            for (var id = Byte(); id != 0; id = Byte())
            {
                _hasChecksum = id == 0x0A ? Checksums(count) : throw new InvalidDataException();
            }
        }

        private Folder ReadFolder()
        {
            var coders = Small();
            int inputs = 0, outputs = 0;
            byte[] method = [], settings = [];
            for (var i = 0; i < coders; i++)
            {
                var flags = Byte();
                method = Bytes(flags & 0x0F);
                var (ins, outs) = (flags & 0x10) != 0 ? (Small(), Small()) : (1, 1);
                settings = (flags & 0x20) != 0 ? Bytes(Count()) : [];
                inputs += ins;
                outputs += outs;

                // LZMA says how much memory it needs. LZMA2 has one byte for it.
                var dictionary = method is [3, 1, 1] && settings.Length == 5 ? BinaryPrimitives.ReadUInt32LittleEndian(settings.AsSpan(1))
                    : method is [3, 1, 1] ? uint.MaxValue
                    : method is [0x21] && settings is [< 40 and var bits] ? (2u | (bits & 1u)) << ((bits / 2) + 11)
                    : method is [0x21] ? uint.MaxValue : 0;
                if (dictionary > MaxDictionaryBytes)
                {
                    throw new InvalidDataException();
                }
            }

            if (coders == 0 || outputs == 0)
            {
                throw new InvalidDataException();
            }

            for (var i = 0; i < (outputs - 1) * 2; i++)
            {
                Number();
            }

            var packed = inputs - (outputs - 1);
            for (var i = 0; packed > 1 && i < packed; i++)
            {
                Number();
            }

            return new Folder(outputs, method, settings, coders);
        }

        private void Substreams()
        {
            var counts = _folders.Select(_ => 1).ToArray();
            for (var id = Byte(); id != 0; id = Byte())
            {
                switch (id)
                {
                    case 0x0D:
                        var total = 0L;
                        for (var i = 0; i < counts.Length; i++)
                        {
                            counts[i] = Count();
                            total += counts[i];
                            if (total > data.Length)
                            {
                                throw new InvalidDataException();
                            }
                        }

                        break;
                    case 0x09:
                        foreach (var count in counts)
                        {
                            for (var i = 1; i < count; i++)
                            {
                                Number();
                            }
                        }

                        break;
                    case 0x0A:
                        Checksums(counts.Where((n, i) => n != 1 || !_hasChecksum[i]).Sum());
                        break;
                    default:
                        throw new InvalidDataException();
                }
            }
        }

        private bool[] Checksums(int count)
        {
            if (count < 0 || count > data.Length)
            {
                throw new InvalidDataException();
            }

            var defined = new bool[count];
            if (Byte() != 0)
            {
                Array.Fill(defined, true);
            }
            else
            {
                var bits = Bytes((count + 7) / 8);
                for (var i = 0; i < count; i++)
                {
                    defined[i] = (bits[i / 8] & (0x80 >> (i % 8))) != 0;
                }
            }

            Bytes(checked(defined.Count(d => d) * 4));
            return defined;
        }

        private byte Byte() => _at < data.Length ? data[_at++] : throw new InvalidDataException();

        private void Expect(byte value)
        {
            if (Byte() != value)
            {
                throw new InvalidDataException();
            }
        }

        private byte[] Bytes(int count)
        {
            if (count < 0 || count > data.Length - _at)
            {
                throw new InvalidDataException();
            }

            _at += count;
            return data[(_at - count).._at];
        }

        /// <summary>The first byte's leading ones say how many more bytes follow.</summary>
        private long Number()
        {
            var first = Byte();
            var value = 0UL;
            var mask = 0x80;
            for (var i = 0; i < 8; i++)
            {
                if ((first & mask) == 0)
                {
                    value |= (ulong)(first & (mask - 1)) << (8 * i);
                    break;
                }

                value |= (ulong)Byte() << (8 * i);
                mask >>= 1;
            }

            return value <= long.MaxValue ? (long)value : throw new InvalidDataException();
        }

        /// <summary>A number of things that each take space in the header.</summary>
        private int Count() => Number() is var n && n <= data.Length ? (int)n : throw new InvalidDataException();

        private int Small() => Number() is var n && n <= 32 ? (int)n : throw new InvalidDataException();
    }
}
