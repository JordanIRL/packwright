using System.IO.Compression;
using System.Text;

namespace Packwright.Core.Tests;

/// <summary>Writes small single-folder cabinets for tests: stored, MSZIP, or LZX made of uncompressed blocks.</summary>
public static class CabWriter
{
    public enum Method
    {
        None,
        MsZip,
        LzxUncompressed,
    }

    private const int Frame = 32768;

    public static byte[] Write(IReadOnlyList<(string Name, byte[] Data)> files, Method method, int lzxBlockSize = 40001)
    {
        var all = files.SelectMany(f => f.Data).ToArray();
        var blocks = method switch
        {
            Method.None => Chunks(all).Select(c => (c, c.Length)).ToList(),
            Method.MsZip => Chunks(all).Select(c => (MsZip(c), c.Length)).ToList(),
            _ => Lzx(all, lzxBlockSize),
        };

        var names = files.Select(f => Encoding.ASCII.GetBytes(f.Name)).ToList();
        var coffFiles = 36 + 8;
        var coffCabStart = coffFiles + names.Sum(n => 16 + n.Length + 1);
        var total = coffCabStart + blocks.Sum(b => 8 + b.Item1.Length);

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write("MSCF"u8);
        w.Write(0u);
        w.Write((uint)total);
        w.Write(0u);
        w.Write((uint)coffFiles);
        w.Write(0u);
        w.Write((byte)3);
        w.Write((byte)1);
        w.Write((ushort)1);
        w.Write((ushort)files.Count);
        w.Write((ushort)0);
        w.Write((ushort)0x1234);
        w.Write((ushort)0);

        w.Write((uint)coffCabStart);
        w.Write((ushort)blocks.Count);
        w.Write(method switch { Method.None => (ushort)0, Method.MsZip => (ushort)1, _ => (ushort)(3 | (21 << 8)) });

        var offset = 0u;
        for (var i = 0; i < files.Count; i++)
        {
            w.Write((uint)files[i].Data.Length);
            w.Write(offset);
            w.Write((ushort)0);
            w.Write((ushort)0x5A8D);
            w.Write((ushort)0x6000);
            w.Write((ushort)0x20);
            w.Write(names[i]);
            w.Write((byte)0);
            offset += (uint)files[i].Data.Length;
        }

        foreach (var (data, unpacked) in blocks)
        {
            w.Write(0u);
            w.Write((ushort)data.Length);
            w.Write((ushort)unpacked);
            w.Write(data);
        }

        w.Flush();
        return ms.ToArray();
    }

    private static IEnumerable<byte[]> Chunks(byte[] data)
    {
        for (var i = 0; i < data.Length; i += Frame)
        {
            yield return data.AsSpan(i, Math.Min(Frame, data.Length - i)).ToArray();
        }
    }

    private static byte[] MsZip(byte[] chunk)
    {
        using var ms = new MemoryStream();
        ms.Write("CK"u8);
        using (var deflate = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            deflate.Write(chunk);
        }

        return ms.ToArray();
    }

    /// <summary>
    /// LZX made only of uncompressed blocks of <paramref name="blockSize"/> bytes. The first block sits after the
    /// stream header, each block header is padded to 16 bits, and odd-sized blocks end with a padding byte.
    /// </summary>
    private static List<(byte[], int)> Lzx(byte[] data, int blockSize)
    {
        var stream = new List<byte>();
        var bits = new BitWriter(stream);
        bits.Write(0, 1);
        for (var at = 0; at < data.Length; at += blockSize)
        {
            var size = Math.Min(blockSize, data.Length - at);
            bits.Write(3, 3);
            bits.Write(size >> 8, 16);
            bits.Write(size & 0xFF, 8);
            bits.Align();
            foreach (var r in new[] { 1, 1, 1 })
            {
                stream.AddRange(BitConverter.GetBytes(r));
            }

            stream.AddRange(data.AsSpan(at, size).ToArray());
            if ((size & 1) != 0)
            {
                stream.Add(0);
            }
        }

        // One CFDATA block for each 32 KB frame; the compressed bytes are read as one stream, so where they split doesn't matter.
        var frames = (data.Length + Frame - 1) / Frame;
        var per = (stream.Count + frames - 1) / frames;
        var blocks = new List<(byte[], int)>();
        for (var f = 0; f < frames; f++)
        {
            var from = Math.Min(stream.Count, f * per);
            var to = f == frames - 1 ? stream.Count : Math.Min(stream.Count, from + per);
            blocks.Add((stream.GetRange(from, to - from).ToArray(), Math.Min(Frame, data.Length - (f * Frame))));
        }

        return blocks;
    }

    /// <summary>Writes bits most significant first into 16-bit little-endian words.</summary>
    private sealed class BitWriter(List<byte> output)
    {
        private int _word;
        private int _count;

        public void Write(int value, int n)
        {
            for (var i = n - 1; i >= 0; i--)
            {
                _word = (_word << 1) | ((value >> i) & 1);
                if (++_count == 16)
                {
                    Flush();
                }
            }
        }

        /// <summary>Pads to the next 16-bit word; when already on one, LZX expects a whole word of padding.</summary>
        public void Align()
        {
            if (_count == 0)
            {
                output.Add(0);
                output.Add(0);
                return;
            }

            _word <<= 16 - _count;
            Flush();
        }

        private void Flush()
        {
            output.Add((byte)(_word & 0xFF));
            output.Add((byte)(_word >> 8));
            _word = 0;
            _count = 0;
        }
    }
}
