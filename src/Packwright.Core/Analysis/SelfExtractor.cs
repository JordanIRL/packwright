using System.Text;
using System.Text.RegularExpressions;
using SharpCompress.Archives.SevenZip;

namespace Packwright.Core.Analysis;

/// <summary>What a self-extractor carries, going by the setup program or the app inside it.</summary>
internal sealed record PackedApp(string Name, string Version, string Publisher);

/// <summary>
/// A 7-Zip self-extractor that starts a setup program after unpacking, as Firefox's installer does. Its own version details
/// can be 7-Zip's, so the app's are read from what it carries.
/// </summary>
internal static partial class SelfExtractor
{
    private const int SearchBytes = 1 << 20;

    /// <summary>The archive unpacks in one go, so a file far into it takes as long as everything before it.</summary>
    private const long MaxUnpackedBytes = 40L << 20;

    private static readonly byte[] Signature = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];

    [GeneratedRegex(@"^\s*(?:RunProgram|ExecuteFile)\s*=\s*""(?<command>(?:\\.|[^""\\])*)""", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex StartCommand();

    [GeneratedRegex(@"(?:%%T\\)?(?<file>[^""]+?\.exe)", RegexOptions.IgnoreCase)]
    private static partial Regex Program();

    [GeneratedRegex(@"^\s*(?<name>Vendor|Name|Version)\s*=\s*(?<value>.+?)\s*$", RegexOptions.Multiline)]
    private static partial Regex AppSetting();

    /// <summary>The app inside the self-extractor, or null when it starts no program or its details are too far in.</summary>
    public static PackedApp? TryRead(Stream stream, long offset)
    {
        try
        {
            if (offset <= 0 || offset >= stream.Length)
            {
                return null;
            }

            var head = new byte[(int)Math.Min(SearchBytes, stream.Length - offset)];
            stream.Position = offset;
            stream.ReadExactly(head);
            var archiveAt = head.AsSpan().IndexOf(Signature);
            if (archiveAt <= 0 || StartCommand().Match(Encoding.UTF8.GetString(head, 0, archiveAt)) is not { Success: true } start
                || Program().Match(start.Groups["command"].Value.Replace("\\\"", "\"", StringComparison.Ordinal).Replace(@"\\", @"\", StringComparison.Ordinal)) is not { Success: true } program)
            {
                return null;
            }

            using var archive = SevenZipArchive.Open(new SubStream(stream, offset + archiveAt, stream.Length - offset - archiveAt));
            var wanted = program.Groups["file"].Value.Replace('\\', '/').TrimStart('.', '/');
            long before = 0;
            foreach (var entry in archive.Entries)
            {
                before += Math.Max(0, entry.Size);
                if (before > MaxUnpackedBytes)
                {
                    return null;
                }

                var name = entry.Key?.Replace('\\', '/') ?? string.Empty;
                if (string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase))
                {
                    return PeInfo.Read(Unpack(entry)) is { } pe
                        ? new PackedApp(pe.Get("ProductName"), pe.Get("ProductVersion") is { Length: > 0 } version ? version : pe.Get("FileVersion"), pe.Get("CompanyName"))
                        : null;
                }

                // Mozilla's apps say what they are in application.ini, which comes long before their setup program.
                if (name.EndsWith("/application.ini", StringComparison.OrdinalIgnoreCase))
                {
                    var settings = AppSetting().Matches(Encoding.UTF8.GetString(Unpack(entry).ToArray()))
                        .GroupBy(m => m.Groups["name"].Value).ToDictionary(g => g.Key, g => g.First().Groups["value"].Value);
                    if (settings.TryGetValue("Name", out var app) && settings.TryGetValue("Version", out var appVersion))
                    {
                        return new PackedApp(app, appVersion, settings.GetValueOrDefault("Vendor", string.Empty));
                    }
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or InvalidOperationException or NotSupportedException
            or IndexOutOfRangeException or SharpCompress.Common.SharpCompressException)
        {
            return null;
        }
    }

    private static MemoryStream Unpack(SevenZipArchiveEntry entry)
    {
        var unpacked = new MemoryStream();
        using (var packed = entry.OpenEntryStream())
        {
            packed.CopyTo(unpacked);
        }

        unpacked.Position = 0;
        return unpacked;
    }
}
