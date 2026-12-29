using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Packwright.Core.Models;

namespace Packwright.Core.Analysis;

/// <summary>What an EXE installer says about the app it carries, read from its own script, manifest or settings.</summary>
internal sealed partial record InstallerFacts
{
    /// <summary>The entry in Installed apps it says it adds.</summary>
    public DeclaredEntry? Entry { get; init; }

    public NsisScript? Nsis { get; init; }

    /// <summary>The app inside a 7-Zip self-extractor.</summary>
    public PackedApp? Packed { get; init; }

    /// <summary>What a vendor's own packaging says it carries, such as Adobe's self-extractor or a Dell Update Package.</summary>
    public PackedApp? VendorPackage { get; init; }

    public InstallerFramework VendorFramework { get; init; }

    private static readonly InstallerFacts None = new();

    /// <summary>
    /// Whatever goes wrong while reading only means knowing less about the app. The file's own details and the kind of
    /// installer still come from elsewhere.
    /// </summary>
    public static InstallerFacts Read(string path, PeInfo pe)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            return Checked(Read(stream, pe));
        }
        catch (Exception)
        {
            return None;
        }
    }

    /// <summary>Leaves out texts Installed apps couldn't show, which are damaged or made up.</summary>
    internal static InstallerFacts Checked(InstallerFacts facts)
    {
        static string Text(string text) => UntrustedData.IsText(text) ? text : string.Empty;
        static PackedApp? App(PackedApp? app) => app is null || !UntrustedData.IsText(app.Name) ? null
            : new PackedApp(app.Name, Text(app.Version), Text(app.Publisher), Text(app.EntryName));
        if (facts.Entry is { } entry)
        {
            entry.Key = Text(entry.Key);
            entry.DisplayVersion = Text(entry.DisplayVersion);
            entry.Publisher = Text(entry.Publisher);
        }

        var vendor = App(facts.VendorPackage);
        return facts with
        {
            Entry = UntrustedData.IsText(facts.Entry?.DisplayName) ? facts.Entry : null,
            Packed = App(facts.Packed),
            VendorPackage = vendor,
            VendorFramework = vendor is null ? InstallerFramework.None : facts.VendorFramework,
        };
    }

    private static InstallerFacts Read(Stream stream, PeInfo pe)
    {
        if (pe.SectionNames.Contains(".wixburn", StringComparer.OrdinalIgnoreCase))
        {
            return new InstallerFacts { Entry = BurnManifest.TryRead(stream, pe.OverlayOffset) };
        }

        if (NsisScript.TryRead(stream, pe.OverlayOffset, pe.Architecture is "x64" or "arm64") is { } nsis)
        {
            return new InstallerFacts { Nsis = nsis, Entry = nsis.Entry };
        }

        if (pe.Manifest.Contains("JR.Inno.Setup", StringComparison.OrdinalIgnoreCase) || pe.Get("Comments").Contains("Inno Setup", StringComparison.OrdinalIgnoreCase))
        {
            return new InstallerFacts { Entry = InnoSetupHeader.TryRead(stream) };
        }

        // Squirrel's setup program keeps the app in this resource.
        if (PeInfo.FindResource(stream, "DATA", "#131") is { } package && SquirrelPackage.TryRead(new SubStream(stream, package.Offset, package.Size)) is { } app)
        {
            return new InstallerFacts { Entry = app };
        }

        if (AdobePackage(stream, pe) is { } adobe)
        {
            return adobe;
        }

        if (DellPackage(stream) is { } dell)
        {
            return new InstallerFacts { VendorPackage = dell, VendorFramework = InstallerFramework.DellUpdatePackage };
        }

        return SelfExtractor.TryRead(stream, pe.OverlayOffset) is not { } packed ? None : new InstallerFacts
        {
            Packed = packed,
            Entry = packed.EntryName.Length == 0 ? null : new DeclaredEntry { DisplayName = packed.EntryName, DisplayVersion = packed.Version, Publisher = packed.Publisher, Source = "the app inside it" },
        };
    }

    /// <summary>AcroRdrDCx64Upd2600322210_MUI.msp brings 26.003.22210.</summary>
    [GeneratedRegex(@"Upd(?<major>\d{2})(?<minor>\d{3})(?<build>\d{5})(?!\d)")]
    private static partial Regex AdobeUpdate();

    [GeneratedRegex(@"\s+DC$")]
    private static partial Regex AdobeTrack();

    /// <summary>Adobe's self-extractor names itself, not the app. Its settings say what it installs.</summary>
    private static InstallerFacts? AdobePackage(Stream stream, PeInfo pe) =>
        ReadText(stream, "ADOBE_SFX_INI") is { } settings ? AdobePackage(settings, pe.Architecture == "x64") : null;

    internal static InstallerFacts? AdobePackage(string settings, bool x64)
    {
        var values = UntrustedData.Settings(settings);
        var name = AdobeTrack().Replace(values.GetValueOrDefault("DisplayName", string.Empty), string.Empty);

        // Acrobat and the free Reader share one 64-bit installer and its name. Only Reader's files are called AcroRdr.
        var files = values.GetValueOrDefault("SetupFiles", string.Empty);
        if (files.Contains("AcroRdr", StringComparison.OrdinalIgnoreCase))
        {
            name = "Adobe Acrobat Reader";
        }

        if (name.Length == 0)
        {
            return null;
        }

        var version = AdobeUpdate().Match(files) is { Success: true } update ? $"{update.Groups["major"].Value}.{update.Groups["minor"].Value}.{update.Groups["build"].Value}" : string.Empty;
        var code = values.GetValueOrDefault("ProductCode", string.Empty);
        return new InstallerFacts
        {
            VendorPackage = new PackedApp(name, version, "Adobe"),
            VendorFramework = InstallerFramework.AdobeSelfExtractor,

            // Installed apps shows the 64-bit Reader as Adobe Acrobat too.
            Entry = !DetectionSuggestions.IsProductCode(code) ? null : new DeclaredEntry
            {
                Key = code, WindowsInstaller = true, DisplayName = x64 ? "Adobe Acrobat (64-bit)" : name, DisplayVersion = version, Publisher = "Adobe",
                Scope = DeclaredEntry.Machine, Source = "the settings inside it",
            },
        };
    }

    /// <summary>A Dell Update Package describes what it installs in an XML file. Its name ends with the version and Dell's revision.</summary>
    private static PackedApp? DellPackage(Stream stream)
    {
        if (ReadText(stream, "#10", "PACKAGEXML") is not { } text)
        {
            return null;
        }

        try
        {
            var root = XDocument.Parse(text.TrimStart('\uFEFF')).Root;
            if (root?.Name.LocalName != "SoftwareComponent")
            {
                return null;
            }

            var version = ((string?)root.Attribute("vendorVersion") ?? string.Empty).Trim();
            var name = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Elements().FirstOrDefault()?.Value.Trim() ?? string.Empty;
            name = DellRevision().Replace(name, string.Empty).Trim();

            // The package for "Dell Command | Update for Win32" installs "Dell Command | Update".
            var device = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "Device")?.Elements().FirstOrDefault()?.Value.Trim() ?? string.Empty;
            if (device.Length > 0 && name.StartsWith(device + " for ", StringComparison.OrdinalIgnoreCase))
            {
                name = device;
            }

            return name.Length == 0 ? null : new PackedApp(name, version, "Dell Inc.");
        }
        catch (XmlException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"(?:,\s*[\d.]+)?,\s*[A-Z]\d{2}$")]
    private static partial Regex DellRevision();

    private static string? ReadText(Stream stream, string type, string? name = null)
    {
        if (PeInfo.FindResource(stream, type, name) is not { Size: > 4 and <= 2 << 20 } found)
        {
            return null;
        }

        var data = new byte[found.Size];
        stream.Position = found.Offset;
        stream.ReadExactly(data);
        return (data[0] == 0xFF && data[1] == 0xFE ? Encoding.Unicode.GetString(data, 2, (data.Length - 2) & ~1)
            : data[0] == 0xFE && data[1] == 0xFF ? Encoding.BigEndianUnicode.GetString(data, 2, (data.Length - 2) & ~1)
            : data[1] == 0 ? Encoding.Unicode.GetString(data, 0, data.Length & ~1)
            : Encoding.UTF8.GetString(data)).TrimStart('\uFEFF');
    }
}
