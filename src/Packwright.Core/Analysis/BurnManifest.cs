using System.Xml;
using System.Xml.Linq;
using Packwright.Core.Models;

namespace Packwright.Core.Analysis;

/// <summary>
/// The manifest of a WiX bundle: the first file of the first cabinet the bundle carries. It holds the bundle's entry in
/// Installed apps, and whether it installs for the whole PC or for one user.
/// </summary>
internal static class BurnManifest
{
    private const int MaxManifestBytes = 32 << 20;

    /// <summary>Reads the bundle's Installed apps entry from the cabinet after the bundle's own program.</summary>
    public static DeclaredEntry? TryRead(Stream stream, long offset)
    {
        try
        {
            if (Cabinet.TryOpen(stream, offset) is not { } cabinet || cabinet.Files.FirstOrDefault(f => f.Name == "0" && f.Size <= MaxManifestBytes) is not { } file)
            {
                return null;
            }

            DeclaredEntry? entry = null;
            cabinet.Extract(f => ReferenceEquals(f, file), _ => new MemoryStream((int)Math.Min(Math.Max(0, file.Size), 64 << 10)), (_, unpacked) =>
            {
                using (unpacked)
                {
                    unpacked.Position = 0;
                    entry = Parse(XDocument.Load(unpacked));
                }
            }, null, CancellationToken.None);
            return entry;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or XmlException or CompressedDataException or ArgumentException)
        {
            return null;
        }
    }

    internal static DeclaredEntry? Parse(XDocument manifest)
    {
        var registration = manifest.Descendants().FirstOrDefault(e => e.Name.LocalName == "Registration");
        var arp = registration?.Elements().FirstOrDefault(e => e.Name.LocalName == "Arp");
        if (registration is null || arp is null || string.Equals((string?)arp.Attribute("Register"), "no", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string Value(XElement element, string name) => ((string?)element.Attribute(name) ?? string.Empty).Trim();
        var name = Value(arp, "DisplayName");
        return name.Length == 0 ? null : new DeclaredEntry
        {
            Key = FirstNonEmpty(Value(registration, "Code"), Value(registration, "Id")),
            DisplayName = name,
            DisplayVersion = FirstNonEmpty(Value(arp, "DisplayVersion"), Value(registration, "Version")),
            Publisher = Value(arp, "Publisher"),

            // WiX 5 and later write Scope, where a bundle can also leave the choice to the person installing it.
            Scope = Value(registration, "Scope").ToLowerInvariant() switch
            {
                "permachine" => DeclaredEntry.Machine,
                "peruser" => DeclaredEntry.User,
                "" when Value(registration, "PerMachine").Equals("yes", StringComparison.OrdinalIgnoreCase) => DeclaredEntry.Machine,

                // A bundle registered for one user can still carry packages for the whole device, as Python's does.
                "" when !manifest.Descendants().Any(e => e.Name.LocalName is "MsiPackage" or "ExePackage" or "BundlePackage" or "MspPackage" && Value(e, "PerMachine").Equals("yes", StringComparison.OrdinalIgnoreCase)
                    && !Value(e, "Permanent").Equals("yes", StringComparison.OrdinalIgnoreCase)) => DeclaredEntry.User,
                _ => string.Empty,
            },
            RegistersForAccount = Value(registration, "PerMachine").Equals("no", StringComparison.OrdinalIgnoreCase),
            Source = "the bundle's own manifest",
        };
    }

    private static string FirstNonEmpty(params string[] values) => values.FirstOrDefault(v => v.Length > 0) ?? string.Empty;
}
