namespace Packwright.Core.Analysis;

/// <summary>Thrown when compressed data can't be decoded.</summary>
public sealed class CompressedDataException(string message) : Exception(message);

/// <summary>Reads 16-bit little-endian words and hands out bits most significant first, as LZX stores them.</summary>
internal sealed class LzxBits(Func<int> readByte)
{
    private ulong _buffer;
    private int _left;
    private int _eofBits;

    public int Left => _left;

    public void Ensure(int n)
    {
        while (_left < n)
        {
            var b0 = readByte();
            var b1 = readByte();
            if (b0 < 0 || b1 < 0)
            {
                _eofBits += 16;
            }

            var word = (ulong)(((b1 < 0 ? 0 : b1) << 8) | (b0 < 0 ? 0 : b0));
            _buffer |= word << (64 - 16 - _left);
            _left += 16;
        }
    }

    public int Peek(int n) => n == 0 ? 0 : (int)(_buffer >> (64 - n));

    public void Remove(int n)
    {
        _buffer <<= n;
        _left -= n;
        if (_left < _eofBits)
        {
            throw new CompressedDataException("The cabinet data is truncated or damaged.");
        }
    }

    public int Read(int n)
    {
        if (n == 0)
        {
            return 0;
        }

        Ensure(n);
        var v = Peek(n);
        Remove(n);
        return v;
    }

    public void Reset()
    {
        _buffer = 0;
        _left = 0;
        _eofBits = 0;
    }
}

/// <summary>A canonical Huffman code, decoded through a lookup table with a slower path for long codes.</summary>
internal sealed class LzxTree
{
    private const int TableBits = 11;
    private const int MaxBits = 16;
    private readonly int _symbols;
    private readonly ushort[] _table = new ushort[1 << TableBits];
    private readonly byte[] _tableLength = new byte[1 << TableBits];
    private readonly int[] _count = new int[MaxBits + 1];
    private readonly int[] _first = new int[MaxBits + 1];
    private readonly int[] _offset = new int[MaxBits + 1];
    private readonly ushort[] _sorted;

    public LzxTree(int symbols)
    {
        _symbols = symbols;
        Lengths = new byte[symbols];
        _sorted = new ushort[symbols];
    }

    public byte[] Lengths { get; }

    public bool Empty { get; private set; } = true;

    public void Build()
    {
        Array.Clear(_count);
        foreach (var l in Lengths)
        {
            _count[l]++;
        }

        _count[0] = 0;
        Empty = _count.All(c => c == 0);
        Array.Clear(_tableLength);
        if (Empty)
        {
            return;
        }

        // A complete prefix code can't need more codes of a length than are left.
        var code = 0;
        var index = 0;
        for (var len = 1; len <= MaxBits; len++)
        {
            code = (code + _count[len - 1]) << 1;
            if (len == 1)
            {
                code = 0;
            }

            if (code + _count[len] > (1 << len))
            {
                throw new CompressedDataException("A Huffman table is overfull.");
            }

            _first[len] = code;
            _offset[len] = index;
            index += _count[len];
        }

        var next = new int[MaxBits + 1];
        Array.Copy(_offset, next, MaxBits + 1);
        for (var s = 0; s < _symbols; s++)
        {
            if (Lengths[s] != 0)
            {
                _sorted[next[Lengths[s]]++] = (ushort)s;
            }
        }

        for (var len = 1; len <= Math.Min(TableBits, MaxBits); len++)
        {
            for (var i = 0; i < _count[len]; i++)
            {
                var c = _first[len] + i;
                var start = c << (TableBits - len);
                var end = (c + 1) << (TableBits - len);
                if (end > _table.Length)
                {
                    throw new CompressedDataException("A Huffman table is overfull.");
                }

                var symbol = _sorted[_offset[len] + i];
                for (var e = start; e < end; e++)
                {
                    _table[e] = symbol;
                    _tableLength[e] = (byte)len;
                }
            }
        }
    }

    public int Decode(LzxBits bits)
    {
        if (Empty)
        {
            throw new CompressedDataException("A symbol was read from an empty Huffman table.");
        }

        bits.Ensure(MaxBits);
        var peek = bits.Peek(TableBits);
        var len = _tableLength[peek];
        if (len != 0)
        {
            bits.Remove(len);
            return _table[peek];
        }

        for (len = TableBits + 1; len <= MaxBits; len++)
        {
            var code = bits.Peek(len);
            var delta = code - _first[len];
            if (delta >= 0 && delta < _count[len])
            {
                bits.Remove(len);
                return _sorted[_offset[len] + delta];
            }
        }

        throw new CompressedDataException("An invalid Huffman code was found.");
    }
}

/// <summary>
/// Decodes LZX, the compression Microsoft cabinets use most. Frames of 32 KB are decoded one after another;
/// the window, trees and repeated offsets carry over from frame to frame.
/// </summary>
public sealed class LzxDecoder
{
    private const int NumChars = 256;
    private const int MinMatch = 2;
    private const int NumPrimaryLengths = 7;
    private const int NumSecondaryLengths = 249;
    private const int FrameSize = 32768;

    private static readonly int[] ExtraBits = BuildExtraBits();
    private static readonly int[] PositionBase = BuildPositionBase();

    private readonly byte[] _window;
    private readonly int _windowSize;
    private readonly int _numOffsets;
    private readonly LzxTree _main;
    private readonly LzxTree _length = new(NumSecondaryLengths);
    private readonly LzxTree _aligned = new(8);
    private readonly LzxTree _pretree = new(20);
    private readonly LzxBits _bits;
    private readonly Func<int> _readByte;

    private int _windowPosn;
    private int _framePosn;
    private int _frame;
    private int _r0 = 1, _r1 = 1, _r2 = 1;
    private bool _headerRead;
    private int _intelFileSize;
    private int _intelCurPos;
    private bool _intelStarted;
    private int _blockType;
    private int _blockLength;
    private int _blockRemaining;

    /// <param name="windowBits">15 to 21, from the cabinet folder's compression type.</param>
    /// <param name="readByte">Reads the next compressed byte, or -1 at the end.</param>
    public LzxDecoder(int windowBits, Func<int> readByte)
    {
        if (windowBits is < 15 or > 21)
        {
            throw new CompressedDataException($"LZX window size 2^{windowBits} isn't supported.");
        }

        _windowSize = 1 << windowBits;
        _window = new byte[_windowSize];
        var slots = windowBits switch { 21 => 50, 20 => 42, _ => windowBits * 2 };
        _numOffsets = slots << 3;
        _main = new LzxTree(NumChars + _numOffsets);
        _readByte = readByte;
        _bits = new LzxBits(readByte);
    }

    private static int[] BuildExtraBits()
    {
        var e = new int[52];
        for (int i = 0, j = 0; i < 51; i += 2)
        {
            e[i] = e[i + 1] = j;
            if (i != 0 && j < 17)
            {
                j++;
            }
        }

        return e;
    }

    private static int[] BuildPositionBase()
    {
        var p = new int[52];
        for (var i = 0; i < 51; i++)
        {
            p[i + 1] = p[i] + (1 << ExtraBits[i]);
        }

        return p;
    }

    private void ReadLengths(LzxTree tree, int first, int last)
    {
        for (var x = 0; x < 20; x++)
        {
            _pretree.Lengths[x] = (byte)_bits.Read(4);
        }

        _pretree.Build();
        var lens = tree.Lengths;
        for (var x = first; x < last;)
        {
            var z = _pretree.Decode(_bits);
            if (z == 17)
            {
                var y = _bits.Read(4) + 4;
                while (y-- > 0 && x < last)
                {
                    lens[x++] = 0;
                }
            }
            else if (z == 18)
            {
                var y = _bits.Read(5) + 20;
                while (y-- > 0 && x < last)
                {
                    lens[x++] = 0;
                }
            }
            else if (z == 19)
            {
                var y = _bits.Read(1) + 4;
                z = _pretree.Decode(_bits);
                if (z > 16)
                {
                    throw new CompressedDataException("An invalid LZX tree length code was found.");
                }

                z = lens[x] - z;
                if (z < 0)
                {
                    z += 17;
                }

                while (y-- > 0 && x < last)
                {
                    lens[x++] = (byte)z;
                }
            }
            else
            {
                z = lens[x] - z;
                if (z < 0)
                {
                    z += 17;
                }

                lens[x++] = (byte)z;
            }
        }
    }

    /// <summary>Decodes the next frame into <paramref name="output"/>: 32 KB, or less for the last one.</summary>
    public void DecodeFrame(Span<byte> output)
    {
        var frameSize = output.Length;
        if (frameSize is <= 0 or > FrameSize)
        {
            throw new CompressedDataException("An LZX frame must be between 1 byte and 32 KB.");
        }

        if (!_headerRead)
        {
            var hi = 0;
            var lo = 0;
            if (_bits.Read(1) != 0)
            {
                hi = _bits.Read(16);
                lo = _bits.Read(16);
            }

            _intelFileSize = (hi << 16) | lo;
            _headerRead = true;
        }

        var bytesTodo = _framePosn + frameSize - _windowPosn;
        while (bytesTodo > 0)
        {
            if (_blockRemaining == 0)
            {
                if (_blockType == 3 && (_blockLength & 1) != 0)
                {
                    _readByte();
                }

                _blockType = _bits.Read(3);
                var i = _bits.Read(16);
                var j = _bits.Read(8);
                _blockRemaining = _blockLength = (i << 8) | j;
                if (_blockLength <= 0)
                {
                    throw new CompressedDataException("An LZX block has zero length.");
                }
                switch (_blockType)
                {
                    case 2:
                        for (var k = 0; k < 8; k++)
                        {
                            _aligned.Lengths[k] = (byte)_bits.Read(3);
                        }

                        _aligned.Build();
                        goto case 1;
                    case 1:
                        ReadLengths(_main, 0, 256);
                        ReadLengths(_main, 256, NumChars + _numOffsets);
                        _main.Build();
                        if (_main.Lengths[0xE8] != 0)
                        {
                            _intelStarted = true;
                        }

                        ReadLengths(_length, 0, NumSecondaryLengths);
                        _length.Build();
                        break;
                    case 3:
                        _intelStarted = true;
                        if (_bits.Left == 0)
                        {
                            _bits.Read(16);
                        }

                        _bits.Reset();
                        _r0 = ReadInt32();
                        _r1 = ReadInt32();
                        _r2 = ReadInt32();
                        break;
                    default:
                        throw new CompressedDataException($"LZX block type {_blockType} isn't valid.");
                }
            }

            var thisRun = Math.Min(_blockRemaining, bytesTodo);
            bytesTodo -= thisRun;
            _blockRemaining -= thisRun;

            if (_blockType == 3)
            {
                if (_windowPosn + thisRun > _windowSize)
                {
                    throw new CompressedDataException("An LZX uncompressed block ran over the end of the window.");
                }

                for (var k = 0; k < thisRun; k++)
                {
                    var b = _readByte();
                    if (b < 0)
                    {
                        throw new CompressedDataException("The cabinet data is truncated or damaged.");
                    }

                    _window[_windowPosn++] = (byte)b;
                }

                thisRun = 0;
            }
            else
            {
                thisRun = DecodeRun(thisRun, _blockType == 2);
            }

            if (thisRun < 0)
            {
                if (-thisRun > _blockRemaining)
                {
                    throw new CompressedDataException("An LZX match ran past the end of its block.");
                }

                _blockRemaining -= -thisRun;
            }
        }

        if (_windowPosn - _framePosn != frameSize)
        {
            throw new CompressedDataException("LZX data decoded past the end of a frame.");
        }

        if (_bits.Left > 0)
        {
            _bits.Ensure(16);
        }

        if ((_bits.Left & 15) != 0)
        {
            _bits.Remove(_bits.Left & 15);
        }

        _window.AsSpan(_framePosn, frameSize).CopyTo(output);
        if (_frame++ < 32768 && _intelFileSize > 0)
        {
            if (frameSize > 10 && _intelStarted)
            {
                UndoE8(output);
            }

            _intelCurPos += frameSize;
        }

        _framePosn += frameSize;
        if (_windowPosn == _windowSize)
        {
            _windowPosn = 0;
        }

        if (_framePosn == _windowSize)
        {
            _framePosn = 0;
        }
    }

    private int ReadInt32()
    {
        var value = 0;
        for (var k = 0; k < 4; k++)
        {
            var b = _readByte();
            if (b < 0)
            {
                throw new CompressedDataException("The cabinet data is truncated or damaged.");
            }

            value |= b << (8 * k);
        }

        return value;
    }

    /// <summary>Reverses the E8 call translation that makes x86 code compress better.</summary>
    private void UndoE8(Span<byte> data)
    {
        var curPos = _intelCurPos;
        var end = data.Length - 10;
        var i = 0;
        while (i < end)
        {
            if (data[i++] != 0xE8)
            {
                curPos++;
                continue;
            }

            var absOff = BitConverter.ToInt32(data.Slice(i, 4));
            if (absOff >= -curPos && absOff < _intelFileSize)
            {
                var relOff = absOff >= 0 ? absOff - curPos : absOff + _intelFileSize;
                BitConverter.TryWriteBytes(data.Slice(i, 4), relOff);
            }

            i += 4;
            curPos += 5;
        }
    }

    private int DecodeRun(int thisRun, bool aligned)
    {
        var window = _window;
        while (thisRun > 0)
        {
            var mainElement = _main.Decode(_bits);
            if (mainElement < NumChars)
            {
                if (_windowPosn >= _windowSize)
                {
                    throw new CompressedDataException("An LZX literal ran over the end of the window.");
                }

                window[_windowPosn++] = (byte)mainElement;
                thisRun--;
                continue;
            }

            mainElement -= NumChars;
            var matchLength = mainElement & NumPrimaryLengths;
            if (matchLength == NumPrimaryLengths)
            {
                matchLength += _length.Decode(_bits);
            }

            matchLength += MinMatch;
            var matchOffset = mainElement >> 3;
            switch (matchOffset)
            {
                case 0:
                    matchOffset = _r0;
                    break;
                case 1:
                    matchOffset = _r1;
                    _r1 = _r0;
                    _r0 = matchOffset;
                    break;
                case 2:
                    matchOffset = _r2;
                    _r2 = _r0;
                    _r0 = matchOffset;
                    break;
                default:
                    var extra = matchOffset >= 36 ? 17 : ExtraBits[matchOffset];
                    var basePosition = PositionBase[matchOffset] - 2;
                    if (!aligned)
                    {
                        matchOffset = matchOffset == 3 ? 1 : basePosition + _bits.Read(extra);
                    }
                    else if (extra > 3)
                    {
                        matchOffset = basePosition + (_bits.Read(extra - 3) << 3);
                        matchOffset += _aligned.Decode(_bits);
                    }
                    else if (extra == 3)
                    {
                        matchOffset = basePosition + _aligned.Decode(_bits);
                    }
                    else if (extra > 0)
                    {
                        matchOffset = basePosition + _bits.Read(extra);
                    }
                    else
                    {
                        matchOffset = 1;
                    }

                    _r2 = _r1;
                    _r1 = _r0;
                    _r0 = matchOffset;
                    break;
            }

            if (matchOffset <= 0 || matchOffset > _windowSize)
            {
                throw new CompressedDataException("An LZX match offset is outside the window.");
            }

            if (_windowPosn + matchLength > _windowSize)
            {
                throw new CompressedDataException("An LZX match ran over the end of the window.");
            }

            var dest = _windowPosn;
            var count = matchLength;
            if (matchOffset > _windowPosn)
            {
                var j = matchOffset - _windowPosn;
                if (j > _windowSize)
                {
                    throw new CompressedDataException("An LZX match offset is outside the window.");
                }

                var src = _windowSize - j;
                if (j < count)
                {
                    count -= j;
                    while (j-- > 0)
                    {
                        window[dest++] = window[src++];
                    }

                    src = 0;
                }

                while (count-- > 0)
                {
                    window[dest++] = window[src++];
                }
            }
            else
            {
                var src = dest - matchOffset;
                while (count-- > 0)
                {
                    window[dest++] = window[src++];
                }
            }

            thisRun -= matchLength;
            _windowPosn += matchLength;
        }

        return thisRun;
    }
}
