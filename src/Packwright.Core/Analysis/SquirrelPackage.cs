using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Packwright.Core.Models;
using SharpCompress.Readers.Zip;

namespace Packwright.Core.Analysis;

/// <summary>
/// The app a Squirrel installer carries: a zip in its resources with the app's NuGet package, whose .nuspec holds the
/// name, version and publisher Squirrel shows in Installed apps.
/// </summary>
internal static partial class SquirrelPackage
{
    /// <summary>The .nuspec comes first in the package. Entries this far in are the app's own files.</summary>
    private const int MaxEntries = 50;

    private const long MaxManifestBytes = 1 << 20;

    /// <summary>What an entry says about its size can't be relied on, so these are limits for what's really unpacked.</summary>
    private const long MaxUnpackedBytes = 64 << 20;

    [GeneratedRegex(@"\.(?:nupkg)$", RegexOptions.IgnoreCase)]
    private static partial Regex PackageFile();

    public static DeclaredEntry? TryRead(Stream archive)
    {
        try
        {
            using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.Entries.FirstOrDefault(e => PackageFile().IsMatch(e.Name)) is not { } package)
            {
                return null;
            }

            // Read from the start only as far as the manifest, as the package can be hundreds of megabytes.
            using var packed = new LimitedStream(package.Open(), MaxUnpackedBytes);
            using var reader = ZipReader.Open(packed);
            var left = MaxUnpackedBytes;
            for (var i = 0; i < MaxEntries && reader.MoveToNextEntry(); i++)
            {
                if (reader.Entry.Key?.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase) == true && reader.Entry.Size <= MaxManifestBytes)
                {
                    using var manifest = reader.OpenEntryStream();
                    using var limited = new LimitedStream(manifest, MaxManifestBytes, leaveOpen: true);
                    return Parse(XDocument.Load(limited));
                }

                // Going on to the next file unpacks this one. A few kilobytes can unpack to gigabytes.
                using var skipped = new LimitedStream(reader.OpenEntryStream(), left);
                skipped.CopyTo(Stream.Null);
                left -= skipped.Position;
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or XmlException or ArgumentException or NotSupportedException
            or InvalidOperationException or SharpCompress.Common.SharpCompressException)
        {
            return null;
        }
    }

    internal static DeclaredEntry? Parse(XDocument nuspec)
    {
        string Value(string name) => nuspec.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim() ?? string.Empty;
        var id = Value("id");

        // Squirrel shows the first of these that the package has.
        var title = new[] { Value("title"), Value("description"), Value("summary") }.FirstOrDefault(v => v.Length > 0) ?? id;
        return id.Length == 0 ? null : new DeclaredEntry
        {
            Key = id,
            DisplayName = title,
            DisplayVersion = Value("version"),
            Publisher = Value("authors"),
            Scope = DeclaredEntry.User,
            Source = "the app's package inside it",
        };
    }
}
