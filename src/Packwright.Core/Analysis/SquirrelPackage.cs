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
            using var packed = package.Open();
            using var reader = ZipReader.Open(packed);
            for (var i = 0; i < MaxEntries && reader.MoveToNextEntry(); i++)
            {
                if (reader.Entry.Key?.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase) == true && reader.Entry.Size <= MaxManifestBytes)
                {
                    using var manifest = reader.OpenEntryStream();
                    return Parse(XDocument.Load(manifest));
                }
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
        var title = Value("title");
        return id.Length == 0 ? null : new DeclaredEntry
        {
            Key = id,
            DisplayName = title.Length > 0 ? title : id,
            DisplayVersion = Value("version"),
            Publisher = Value("authors"),
            Scope = DeclaredEntry.User,
            Source = "the app's package inside it",
        };
    }
}
