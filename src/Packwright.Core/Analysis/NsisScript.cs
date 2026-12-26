using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Packwright.Core.Models;
using SharpCompress.Compressors.LZMA;

namespace Packwright.Core.Analysis;

/// <summary>
/// The compiled script of an NSIS installer, read from the header that starts its data. It holds the text the script
/// uses and the registry values it writes, so the app's Installed apps entry can be read without running anything.
/// </summary>
internal sealed partial class NsisScript
{
    private const int MaxHeaderBytes = 64 << 20;

    /// <summary>How much text to decode in all. Texts can refer to each other, so a small script could ask for gigabytes.</summary>
    private const int MaxDecodedCharacters = 32 << 20;

    private const int MaxKeyLength = 512;
    private const int EntryBytes = 28;
    private const uint CurrentUser = 0x80000001;
    private const uint LocalMachine = 0x80000002;

    /// <summary>Stands for a variable or folder that's only known when the installer runs.</summary>
    private const char Unknown = '\uFFFF';

    static NsisScript() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private readonly byte[] _header;
    private readonly int _strings;
    private readonly int _stringsEnd;
    private readonly int _language = -1;
    private readonly int _languageEnd;
    private readonly bool _unicode;
    private readonly bool _usesLowCodes;
    private int _decoded;

    private NsisScript(byte[] header, bool is64Bit)
    {
        _header = header;

        // The header starts with its flags, then where each block is: pages, sections, entries, strings, language tables.
        var step = is64Bit ? 12 : 8;
        (int Offset, int Count) Block(int index) => (Int(4 + (index * step)), Int(4 + (index * step) + step - 4));
        var (entries, entryCount) = Block(2);
        (_strings, _) = Block(3);
        var (languages, languageCount) = Block(4);
        _stringsEnd = languages > _strings ? languages : header.Length;
        if (entries <= 0 || _strings <= entries || _strings + 2 > header.Length || entryCount < 0 || entries + ((long)entryCount * EntryBytes) > header.Length)
        {
            throw new InvalidDataException("The NSIS header isn't laid out as expected.");
        }

        _unicode = header[_strings] == 0 && header[_strings + 1] == 0;
        var texts = header.AsSpan(_strings, _stringsEnd - _strings);

        // NSIS 3 puts characters from 1 to 4 before the number of a variable, a folder or a text in another language.
        _usesLowCodes = _unicode
            ? System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(texts).IndexOfAnyInRange('\u0001', '\u0004') >= 0
            : texts.IndexOfAnyInRange((byte)1, (byte)4) >= 0;

        var next = Block(5).Offset;
        if (languageCount > 0 && languages > 0 && next > languages && next <= header.Length && (next - languages) / languageCount is >= 10 and var size)
        {
            // Every table has the same size and starts with its language. English reads best here.
            var table = languages;
            for (var i = 0; i < languageCount; i++)
            {
                if (BitConverter.ToUInt16(header, languages + (i * size)) == 1033)
                {
                    table = languages + (i * size);
                    break;
                }
            }

            _language = table + 10;
            _languageEnd = table + size;
        }

        ReadRegistryValues(entries, entryCount);
        var text = Text();
        IsElectron = PackedElectronApp().IsMatch(text);
        TakesAllUsers = AllUsersSwitch().IsMatch(text);
        TakesCurrentUser = CurrentUserSwitch().IsMatch(text);
    }

    /// <summary>True for an installer electron-builder made, which packs the app as app-64.7z.</summary>
    public bool IsElectron { get; }

    /// <summary>True when the script reads /allusers from its command line.</summary>
    public bool TakesAllUsers { get; }

    /// <summary>True when the script reads /currentuser from its command line.</summary>
    public bool TakesCurrentUser { get; }

    /// <summary>The Installed apps entry the script writes, or null when it doesn't write one that can be read.</summary>
    public DeclaredEntry? Entry { get; private set; }

    [GeneratedRegex(@"\\app-(?:arm64|64|32)\.(?:7z|zip)", RegexOptions.IgnoreCase)]
    private static partial Regex PackedElectronApp();

    [GeneratedRegex(@"(?:^|\0)/?allusers(?:\0|$)", RegexOptions.IgnoreCase)]
    private static partial Regex AllUsersSwitch();

    [GeneratedRegex(@"(?:^|\0)/?currentuser(?:\0|$)", RegexOptions.IgnoreCase)]
    private static partial Regex CurrentUserSwitch();

    [GeneratedRegex(@"^Software\\(?:Wow6432Node\\)?Microsoft\\Windows\\CurrentVersion\\Uninstall\\(?<key>[^\\]+)\\?$", RegexOptions.IgnoreCase)]
    private static partial Regex UninstallKey();

    /// <summary>Reads the script that starts at <paramref name="offset"/>. Null when it isn't NSIS or can't be read.</summary>
    public static NsisScript? TryRead(Stream stream, long offset, bool is64Bit = false)
    {
        try
        {
            if (offset <= 0 || offset + 40 > stream.Length)
            {
                return null;
            }

            var first = new byte[40];
            stream.Position = offset;
            stream.ReadExactly(first);
            if (BitConverter.ToUInt32(first, 4) != 0xDEADBEEF || Encoding.ASCII.GetString(first, 8, 12) != "NullsoftInst")
            {
                return null;
            }

            var size = BitConverter.ToInt32(first, 20);
            return size is > 100 and <= MaxHeaderBytes ? new NsisScript(Unpack(stream, offset + 28, first.AsSpan(28), size), is64Bit) : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or IndexOutOfRangeException
            or NullReferenceException or SharpCompress.Common.SharpCompressException or OverflowException)
        {
            // The library fails in its own ways on damaged data.
            return null;
        }
    }

    private static bool IsLzma(ReadOnlySpan<byte> data) => data[0] == 0x5D && data[1] == 0 && data[2] == 0;

    /// <summary>
    /// The header is either the start of one stream that holds everything, after its own length, or a block of its own with
    /// the top bit of its length set when it's compressed. A header is smaller than 16 MB, so the last byte of such a length
    /// is exactly 0x80. NSIS packs with LZMA, deflate or its own bzip2, which isn't read.
    /// </summary>
    private static byte[] Unpack(Stream stream, long at, ReadOnlySpan<byte> start, int size)
    {
        var solid = IsLzma(start);
        var length = BitConverter.ToUInt32(start);
        var packed = length >> 24 == 0x80;
        if (!solid && !packed && length == size)
        {
            stream.Position = at + 4;
            var stored = new byte[size];
            stream.ReadExactly(stored);
            return stored;
        }

        if (!solid && !packed)
        {
            // One deflate stream, which starts with the header's length as well.
            return Inflate(stream, at, size, skip: 4);
        }

        if (solid)
        {
            return Lzma(stream, at, stream.Length - at, size, skip: 4);
        }

        return IsLzma(start[4..])
            ? Lzma(stream, at + 4, length & 0x7FFFFFFF, size, skip: 0)
            : Inflate(stream, at + 4, size, skip: 0);
    }

    private static byte[] Inflate(Stream stream, long at, int size, int skip)
    {
        stream.Position = at;
        using var inflate = new DeflateStream(stream, CompressionMode.Decompress, leaveOpen: true);
        return Take(inflate, size, skip);
    }

    private static byte[] Lzma(Stream stream, long at, long packedSize, int size, int skip)
    {
        var properties = new byte[5];
        stream.Position = at;
        stream.ReadExactly(properties);
        using var lzma = UntrustedData.OpenLzma(properties, new SubStream(stream, at + 5, packedSize - 5), packedSize - 5, size + skip);
        return Take(lzma, size, skip);
    }

    private static byte[] Take(Stream unpacked, int size, int skip)
    {
        var data = new byte[size + skip];
        unpacked.ReadExactly(data);
        if (skip > 0 && BitConverter.ToInt32(data) != size)
        {
            throw new InvalidDataException("The NSIS header has another length than it says.");
        }

        return skip == 0 ? data : data[skip..];
    }

    private int Int(int offset) => offset >= 0 && offset + 4 <= _header.Length ? BitConverter.ToInt32(_header, offset) : 0;

    private string Text() => _unicode
        ? Encoding.Unicode.GetString(_header, _strings, (_stringsEnd - _strings) & ~1)
        : Encoding.Latin1.GetString(_header, _strings, _stringsEnd - _strings);

    /// <summary>
    /// A string of the script. A negative position is the number of a text in the language table. Inside a string, a code
    /// stands for a variable, a folder or such a text. A text longer than <paramref name="max"/> ends as if a variable followed.
    /// </summary>
    private string? String(int position, int max = UntrustedData.MaxTextLength, int depth = 0)
    {
        if (position < 0)
        {
            var at = _language + ((-(long)position - 1) * 4);
            return _language < 0 || at + 4 > _languageEnd || depth > 4 ? null : String(Int((int)at), max, depth + 1);
        }

        var width = _unicode ? 2 : 1;
        var offset = _strings + ((long)position * width);
        if (offset >= _stringsEnd)
        {
            return null;
        }

        var text = new StringBuilder();
        var i = (int)offset;
        int Next()
        {
            if (i + width > _stringsEnd)
            {
                return 0;
            }

            var c = _unicode ? BitConverter.ToUInt16(_header, i) : _header[i];
            i += width;
            return c;
        }

        while (Next() is not 0 and var c)
        {
            if (++_decoded > MaxDecodedCharacters)
            {
                throw new InvalidDataException("The NSIS script has more text than it should.");
            }

            if (text.Length > max)
            {
                return text.Append(Unknown).ToString();
            }

            // NSIS 2 uses 252 to 255 instead, and its Unicode edition U+E000 to U+E003.
            var code = _usesLowCodes ? c <= 4 ? c : 0
                : _unicode ? c switch { 0xE003 => 1, 0xE002 => 2, 0xE001 => 3, 0xE000 => 4, _ => 0 }
                : c switch { 255 => 1, 254 => 2, 253 => 3, 252 => 4, _ => 0 };
            switch (code)
            {
                case 0:
                    text.Append(_unicode ? (char)c : Encoding.GetEncoding(1252).GetString([(byte)c])[0]);
                    break;
                case 4:
                    text.Append((char)Next());
                    break;
                default:
                    var low = Next();
                    var number = !_unicode ? (low & 0x7F) | ((Next() & 0x7F) << 7) : _usesLowCodes ? (low & 0x7F) | ((low & 0x7F00) >> 1) : low & 0x7FFF;
                    text.Append(code == 1 ? String(-number - 1, max, depth + 1) ?? Unknown.ToString() : Unknown.ToString());
                    break;
            }
        }

        return text.ToString();
    }

    private void ReadRegistryValues(int entries, int count)
    {
        var found = new Dictionary<string, (DeclaredEntry Entry, uint Root)>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < count; i++)
        {
            // Writing a value takes the root, the key, the value's name, its data and its type: 1 for text, 2 for expandable text.
            var at = entries + (i * EntryBytes);
            if (Int(at + 20) is not (1 or 2)
                || String(Int(at + 12), "DisplayVersion".Length) is not { } name || name is not ("DisplayName" or "DisplayVersion" or "Publisher")
                || String(Int(at + 8), MaxKeyLength) is not { } path
                || UninstallKey().Match(path) is not { Success: true } match)
            {
                continue;
            }

            var key = match.Groups["key"].Value;

            // HKLM64 and the like add a bit for the registry view.
            var root = (uint)Int(at + 4) & ~0x60000000u;
            if (found.TryGetValue(key, out var known))
            {
                // A script that writes the entry in both places installs for one user or for everyone.
                if (known.Root != root)
                {
                    known.Entry.Scope = string.Empty;
                }
            }
            else
            {
                known = (new DeclaredEntry
                {
                    Key = key.Contains(Unknown) ? string.Empty : key,
                    Scope = root switch { LocalMachine => DeclaredEntry.Machine, CurrentUser => DeclaredEntry.User, _ => string.Empty },
                    Source = "the install script inside it",
                }, root);
                found.Add(key, known);
            }

            var entry = known.Entry;
            var value = String(Int(at + 16)) ?? string.Empty;
            switch (name)
            {
                // The part before a variable is still the start of the name.
                case "DisplayName" when entry.DisplayName.Length == 0:
                    entry.DisplayName = value.Split(Unknown)[0].Trim();
                    break;
                case "DisplayVersion" when entry.DisplayVersion.Length == 0 && !value.Contains(Unknown):
                    entry.DisplayVersion = value.Trim();
                    break;
                case "Publisher" when entry.Publisher.Length == 0 && !value.Contains(Unknown):
                    entry.Publisher = value.Trim();
                    break;
            }
        }

        Entry = found.Values.Select(f => f.Entry)
            .Where(e => e.DisplayName.Length > 1)
            .OrderByDescending(e => (e.DisplayVersion.Length > 0 ? 2 : 0) + (e.Publisher.Length > 0 ? 1 : 0))
            .FirstOrDefault();
    }
}
