using System.Text;
using System.Text.RegularExpressions;
using Packwright.Core.Models;

namespace Packwright.Core.Analysis;

/// <summary>
/// The start of an Inno Setup installer's compiled script, which holds the app's name, ID, version and publisher. Setup
/// names the app's key in Installed apps after the ID.
/// </summary>
internal static partial class InnoSetupHeader
{
    private const string Marker = "Inno Setup Setup Data (";
    private const int MarkerBytes = 64;
    private const int ChunkBytes = 4096;

    /// <summary>Enough for the texts at the start of the script. A licence text can come later.</summary>
    private const int HeaderBytes = 64 * 1024;

    /// <summary>The script is close to the end, after the files it installs.</summary>
    private const int TailBytes = 24 << 20;

    // Where the texts are in the header, from Inno Setup 5.1.13 on.
    private const int AppName = 0, AppVerName = 1, AppId = 2, AppPublisher = 4, AppVersion = 9, DefaultDirName = 10, UninstallDisplayName = 14,
        CreateUninstallRegKey = 24, Uninstallable = 25;

    [GeneratedRegex(@"^Inno Setup Setup Data \((?<version>\d+\.\d+)(?:\.\d+)*[a-z]?\)", RegexOptions.IgnoreCase)]
    private static partial Regex Version();

    public static DeclaredEntry? TryRead(Stream stream)
    {
        try
        {
            foreach (var at in FindMarkers(stream))
            {
                var id = UntrustedData.ReadAt(stream, at, MarkerBytes);
                if (Version().Match(Encoding.ASCII.GetString(id)) is not { Success: true } match
                    || !System.Version.TryParse(match.Groups["version"].Value, out var version) || version < new Version(5, 5))
                {
                    continue;
                }

                if (Unpack(stream, at + MarkerBytes) is { } header && Parse(header) is { } entry)
                {
                    return entry;
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or OverflowException or NullReferenceException
            or SharpCompress.Common.SharpCompressException)
        {
            return null;
        }
    }

    /// <summary>The setup program itself also has the marker's text, so the one after the files comes first.</summary>
    private static IEnumerable<long> FindMarkers(Stream stream)
    {
        var start = Math.Max(0, stream.Length - TailBytes);
        var tail = UntrustedData.ReadAt(stream, start, (int)(stream.Length - start));
        var marker = Encoding.ASCII.GetBytes(Marker);
        for (var end = tail.Length; end > 0;)
        {
            var i = tail.AsSpan(0, end).LastIndexOf(marker);
            if (i < 0)
            {
                yield break;
            }

            yield return start + i;
            end = i;
        }
    }

    /// <summary>
    /// The block after the marker: a checksum, its size, whether it's compressed, then chunks of 4 KB with a checksum each.
    /// Inno Setup 6.7 stores a 64-bit size, and first the settings of an encrypted setup.
    /// </summary>
    private static byte[]? Unpack(Stream stream, long at)
    {
        foreach (var skip in new[] { 0, 53 })
        {
            foreach (var sizeBytes in new[] { 4, 8 })
            {
                if (at + skip + 4 + sizeBytes + 1 > stream.Length)
                {
                    continue;
                }

                var head = UntrustedData.ReadAt(stream, at + skip, 4 + sizeBytes + 1);
                if (Crc32(head.AsSpan(4)) != BitConverter.ToUInt32(head))
                {
                    continue;
                }

                var stored = sizeBytes == 4 ? BitConverter.ToUInt32(head, 4) : BitConverter.ToInt64(head, 4);
                if (stored <= 0)
                {
                    continue;
                }

                var position = at + skip + head.Length;
                var left = Math.Min(Math.Min(stored, HeaderBytes * 4L), stream.Length - position);
                using var packed = new MemoryStream();
                while (left > 4)
                {
                    var chunk = UntrustedData.ReadAt(stream, position, (int)Math.Min(ChunkBytes + 4, left));
                    packed.Write(chunk, 4, chunk.Length - 4);
                    position += chunk.Length;
                    left -= chunk.Length;
                }

                packed.Position = 0;
                if (head[^1] == 0)
                {
                    return packed.ToArray();
                }

                if (packed.Length < 5)
                {
                    continue;
                }

                var properties = new byte[5];
                packed.ReadExactly(properties);
                try
                {
                    using var lzma = UntrustedData.OpenLzma(properties, packed, packed.Length - 5, HeaderBytes);
                    return ReadUpTo(lzma, HeaderBytes);
                }
                catch (InvalidDataException)
                {
                }
            }
        }

        return null;
    }

    /// <summary>Only the start is needed, so data that stops early is fine.</summary>
    private static byte[] ReadUpTo(Stream stream, int count)
    {
        var data = new byte[count];
        var read = 0;
        try
        {
            while (read < count && stream.Read(data, read, Math.Min(4096, count - read)) is > 0 and var n)
            {
                read += n;
            }
        }
        catch (Exception ex) when (read > 0 && ex is IOException or NullReferenceException or SharpCompress.Common.SharpCompressException)
        {
        }

        return data[..read];
    }

    private static DeclaredEntry? Parse(byte[] header)
    {
        var texts = new List<string>();
        for (var at = 0; texts.Count <= Uninstallable && at + 4 <= header.Length;)
        {
            var length = BitConverter.ToInt32(header, at);
            at += 4;
            if (length < 0 || (length & 1) != 0 || at + length > header.Length)
            {
                break;
            }

            texts.Add(Encoding.Unicode.GetString(header, at, length).Trim());
            at += length;
        }

        if (texts.Count <= Uninstallable || !UntrustedData.IsText(texts[AppName]))
        {
            return null;
        }

        // Add-ons and patches often leave the entry out.
        if (IsNo(texts[CreateUninstallRegKey]) || IsNo(texts[Uninstallable]))
        {
            return null;
        }

        // A constant such as {code:GetName} is only known when setup runs. {{ is a brace that's part of the text.
        static string Fixed(string text)
        {
            var plain = text.Replace("{{", "\u0001", StringComparison.Ordinal);
            return plain.Contains('{') ? string.Empty : plain.Replace('\u0001', '{');
        }

        // Installed apps shows the script's own name for it, or else the app's name with its version. When the script gives
        // neither, setup writes "Contoso Notes version 2.4".
        var app = Fixed(texts[AppName]);
        var appVersion = Fixed(texts[AppVersion]);
        var given = FirstNonEmpty(texts[UninstallDisplayName], texts[AppVerName]);
        var name = given.Length == 0 && app.Length > 0 && appVersion.Length > 0 ? $"{app} version {appVersion}" : FirstNonEmpty(Fixed(given), app);
        var id = Fixed(FirstNonEmpty(texts[AppId], texts[AppName]));
        return name.Length == 0 ? null : new DeclaredEntry
        {
            Key = id.Length == 0 ? string.Empty : ShortId(id) + "_is1",
            DisplayName = name,
            DisplayVersion = appVersion,
            Publisher = Fixed(texts[AppPublisher]),
            Scope = ScopeOf(texts[DefaultDirName]),
            Source = "the setup script inside it",
        };
    }

    private static bool IsNo(string value) => value.Trim().ToLowerInvariant() is "no" or "false" or "0";

    /// <summary>Setup keeps the start of an ID that's too long for a registry key, with a checksum of all of it.</summary>
    private static string ShortId(string id) => id.Length <= 57 ? id
        : $"{id[..48]}~{Crc32(id.All(c => c <= 126) ? Encoding.ASCII.GetBytes(id) : Encoding.Unicode.GetBytes(id)):X8}";

    /// <summary>
    /// The install folder shows who the setup installs for: {pf} is Program Files, {userpf} and {localappdata} are one
    /// user's, and {autopf} is either, depending on how setup runs.
    /// </summary>
    private static string ScopeOf(string folder) =>
        Regex.IsMatch(folder, @"^\{(?:pf|commonpf|commonappdata|sd)", RegexOptions.IgnoreCase) ? DeclaredEntry.Machine
        : Regex.IsMatch(folder, @"^\{(?:user|localappdata)", RegexOptions.IgnoreCase) ? DeclaredEntry.User
        : string.Empty;

    private static string FirstNonEmpty(params string[] values) => values.FirstOrDefault(v => v.Length > 0) ?? string.Empty;

    internal static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return ~crc;
    }
}
