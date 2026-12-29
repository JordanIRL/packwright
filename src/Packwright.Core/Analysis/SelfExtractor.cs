using System.Text;
using System.Text.RegularExpressions;
using SharpCompress.Archives.SevenZip;

namespace Packwright.Core.Analysis;

/// <summary>What a self-extractor carries, going by the setup program or the app inside it.</summary>
/// <param name="EntryName">The start of the name the app has in Installed apps. Empty when that isn't known.</param>
internal sealed record PackedApp(string Name, string Version, string Publisher, string EntryName = "");

/// <summary>
/// A 7-Zip self-extractor that starts a setup program after unpacking, as Firefox's installer does. Its own version details
/// can be 7-Zip's, so the app's are read from what it carries.
/// </summary>
internal static partial class SelfExtractor
{
    private const int MaxSettingsBytes = 64 << 10;

    /// <summary>The archive unpacks in one go, so a file far into it takes as long as everything before it.</summary>
    private const long MaxUnpackedBytes = 40L << 20;

    private static readonly byte[] Signature = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];

    [GeneratedRegex(@"^(?:%%T\\)?(?<file>[^""]+?\.exe)", RegexOptions.IgnoreCase)]
    private static partial Regex Program();

    /// <summary>The app inside the self-extractor, or null when it starts no program or its details are too far in.</summary>
    public static PackedApp? TryRead(Stream stream, long offset)
    {
        try
        {
            if (offset <= 0 || offset >= stream.Length)
            {
                return null;
            }

            var head = new byte[(int)Math.Min(MaxSettingsBytes, stream.Length - offset)];
            stream.Position = offset;
            stream.ReadExactly(head);
            var archiveAt = head.AsSpan().IndexOf(Signature);
            if (archiveAt <= 0)
            {
                return null;
            }

            var settings = UntrustedData.Settings(Encoding.UTF8.GetString(head, 0, archiveAt));
            var command = settings.GetValueOrDefault("RunProgram") ?? settings.GetValueOrDefault("ExecuteFile") ?? string.Empty;
            if (Program().Match(command.Replace("\\\"", string.Empty, StringComparison.Ordinal).Replace(@"\\", @"\", StringComparison.Ordinal)) is not { Success: true } program)
            {
                return null;
            }

            var packed = new SubStream(stream, offset + archiveAt, stream.Length - offset - archiveAt);
            if (!SevenZipHeader.IsPlausible(packed))
            {
                return null;
            }

            packed.Position = 0;
            using var archive = SevenZipArchive.Open(packed);
            var wanted = program.Groups["file"].Value.Replace('\\', '/').TrimStart('.', '/');
            long before = 0;
            foreach (var entry in archive.Entries)
            {
                var size = Math.Max(0, entry.Size);
                if (size > MaxUnpackedBytes - before)
                {
                    return null;
                }

                before += size;

                var name = entry.Key?.Replace('\\', '/') ?? string.Empty;
                if (string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase))
                {
                    using var unpacked = Unpack(entry);
                    return PeInfo.Read(unpacked) is { } pe
                        ? new PackedApp(pe.Get("ProductName"), pe.Get("ProductVersion") is { Length: > 0 } version ? version : pe.Get("FileVersion"), pe.Get("CompanyName"))
                        : null;
                }

                // Mozilla's apps say what they are in application.ini, which comes long before their setup program.
                if (name.Equals("application.ini", StringComparison.OrdinalIgnoreCase) || name.EndsWith("/application.ini", StringComparison.OrdinalIgnoreCase))
                {
                    using var unpacked = Unpack(entry);
                    if (Mozilla(Encoding.UTF8.GetString(unpacked.ToArray())) is { } app)
                    {
                        return app;
                    }
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or IndexOutOfRangeException
            or NullReferenceException or InvalidOperationException or SharpCompress.Common.SharpCompressException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>
    /// Every edition calls itself Firefox there. The name of its channel tells them apart, and so what Installed apps shows.
    /// </summary>
    internal static PackedApp? Mozilla(string ini)
    {
        var settings = UntrustedData.Settings(ini);
        if (settings.GetValueOrDefault("Name") is not { Length: > 0 } name || settings.GetValueOrDefault("Version") is not { Length: > 0 } version)
        {
            return null;
        }

        var entry = settings.GetValueOrDefault("RemotingName", string.Empty).ToLowerInvariant() switch
        {
            "firefox" or "firefox-beta" => "Mozilla Firefox",
            "firefox-esr" => "Mozilla Firefox ESR",
            "firefox-dev" or "firefox-aurora" => "Firefox Developer Edition",
            "firefox-nightly" => "Firefox Nightly",
            "thunderbird" or "thunderbird-esr" or "thunderbird-beta" => "Mozilla Thunderbird",
            _ => string.Empty,
        };
        return new PackedApp(name, version, settings.GetValueOrDefault("Vendor", string.Empty), entry);
    }

    private static MemoryStream Unpack(SevenZipArchiveEntry entry)
    {
        var unpacked = new MemoryStream();
        using (var packed = new LimitedStream(entry.OpenEntryStream(), MaxUnpackedBytes))
        {
            packed.CopyTo(unpacked);
        }

        unpacked.Position = 0;
        return unpacked;
    }
}
