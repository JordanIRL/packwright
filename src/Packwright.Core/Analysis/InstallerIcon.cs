using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Packwright.Core.Analysis;

/// <summary>
/// Finds the app's own icon in its installer, as a PNG of up to 256 pixels. Nothing is run or installed. An installer
/// that only has the icon of the tool that made it gives none, as that says nothing about the app.
/// </summary>
internal static partial class InstallerIcon
{
    /// <summary>A picture this large still looks right in Company Portal, so there's no need to look for another one.</summary>
    private const int GoodSize = 48;

    private const int MaxPictures = 16;
    private const long MaxLogoBytes = 4L << 20;
    private const long MaxProgramBytes = 64L << 20;
    private const long MaxUnpackedBytes = 128L << 20;

    /// <summary>The blue Windows gives a tile that names no colour of its own.</summary>
    private static readonly (byte Red, byte Green, byte Blue) DefaultTile = (0x00, 0x78, 0xD4);

    /// <summary>The icons setup tools give an installer when its maker doesn't choose one, by <see cref="IconImage.Hash"/>.</summary>
    private static readonly HashSet<string> ToolIcons = new(StringComparer.Ordinal)
    {
        "DAB07194A1BCA180", // WiX bundle
        "C9AA265B3B6300B7", // NSIS
        "66BE6B2C40FDFBA3", // IExpress
        "E8E03B78F3B578C9", // Windows Installer
        "91797C3119519CF9", // Inno Setup 6.7
        "E94D7B66EA00967F", // InstallBuilder
    };

    [GeneratedRegex(@"uninstall|remove|\bhelp\b|manual|read ?me|release notes|licen[cs]e|website|documentation|repair", RegexOptions.IgnoreCase)]
    private static partial Regex SideShortcut();

    /// <summary>The size in the name of a logo file: targetsize-48 is in pixels and scale-200 in percent.</summary>
    [GeneratedRegex(@"(?:(?<target>targetsize)|scale)-(?<number>\d{1,4})(?!\d)", RegexOptions.IgnoreCase)]
    private static partial Regex LogoSize();

    [GeneratedRegex(@"^#(?:[0-9a-f]{2})?(?<rgb>[0-9a-f]{6})$", RegexOptions.IgnoreCase)]
    private static partial Regex HexColour();

    /// <summary>The icon Explorer shows for a program.</summary>
    public static byte[]? FromProgram(Stream program) => Find(() => OwnIcon(PeInfo.ReadIcon(program)));

    /// <summary>
    /// The icon an MSI gives its entry in Installed apps, or else the one of its shortcut or of the program that one starts.
    /// </summary>
    /// <param name="unpack">False to leave the program packed, as unpacking it can take a few seconds.</param>
    public static byte[]? FromMsi(Stream stream, MsiReader msi, bool unpack = true) => Find(() =>
    {
        var product = msi.Get("ProductName");

        // The app's own name can have such a word too, as Contoso Help Desk does.
        var shortcuts = msi.Shortcuts.Where(s => !SideShortcut().Matches(s.Name).Any(m => !product.Contains(m.Value, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(s => Likeness(s.Name, product)).ThenByDescending(s => s.File.Length > 0).ToList();
        byte[]? Picture(string name) => name.Length == 0 ? null : Attempt(() => msi.ReadIcon(stream, name));
        IEnumerable<byte[]?> Main()
        {
            yield return Picture(msi.Get("ARPPRODUCTICON"));
            if (shortcuts is [var main, ..])
            {
                yield return Picture(main.Icon);
                yield return unpack && main.File.Length > 0 ? Attempt(() => msi.ReadFile(stream, main.File, MaxProgramBytes, MaxUnpackedBytes)) : null;
            }
        }

        IconImage? best = null;
        foreach (var icon in Main().Select(OwnIcon).OfType<IconImage>())
        {
            best = best is null || icon.Width > best.Width ? icon : best;
            if (best.Width >= GoodSize)
            {
                break;
            }
        }

        // The other shortcuts can be for a guide or a tool, so they only count when nothing else has an icon.
        return best ?? shortcuts.Skip(1).Select(s => s.Icon).Distinct(StringComparer.Ordinal).Take(MaxPictures).Select(name => OwnIcon(Picture(name))).FirstOrDefault(i => i is not null);
    });

    /// <summary>How well a shortcut's name fits the app: 0 for the same name, 3 for another one.</summary>
    private static int Likeness(string shortcut, string product) =>
        shortcut.Length == 0 || product.Length == 0 ? 3
        : shortcut.Equals(product, StringComparison.OrdinalIgnoreCase) ? 0
        : product.Contains(shortcut, StringComparison.OrdinalIgnoreCase) ? 1
        : shortcut.Contains(product, StringComparison.OrdinalIgnoreCase) ? 2
        : 3;

    /// <summary>
    /// The logo an MSIX package has for the Start menu and taskbar. The manifest names one file, and the package has it in
    /// several sizes and for light and dark backgrounds.
    /// </summary>
    public static byte[]? FromPackage(ZipArchive package, XDocument manifest) => Find(() =>
    {
        var visuals = manifest.Descendants().Where(e => e.Name.LocalName == "VisualElements")
            .OrderBy(e => string.Equals((string?)e.Attribute("AppListEntry"), "none", StringComparison.OrdinalIgnoreCase)).FirstOrDefault();
        (string? Name, int Size)[] logos =
        [
            ((string?)visuals?.Attribute("Square44x44Logo"), 44),
            ((string?)visuals?.Attribute("Square150x150Logo"), 150),
            (manifest.Descendants().FirstOrDefault(e => e.Name.LocalName == "Properties")?.Elements().FirstOrDefault(e => e.Name.LocalName == "Logo")?.Value, 50),
        ];

        var best = logos.Where(l => !string.IsNullOrWhiteSpace(l.Name))
            .Select(l => (Name: NormaliseLogoPath(l.Name!), l.Size))
            .Where(l => l.Name.Length > 0)
            .DistinctBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
            .SelectMany(l => LogoFiles(package, l.Name, l.Size))
            .OrderByDescending(f => Math.Min(IconImage.MaxSize, f.Size)).ThenBy(f => f.Rank).Take(MaxPictures)
            .Select(f => (Image: ReadLogo(f.Entry), f.Rank))
            .Where(f => f.Image is { IsBlank: false })
            .Select(f => (Image: f.Image!.WithoutMargins(), f.Image.NeedsBackground, f.Rank))
            .OrderBy(f => f.NeedsBackground)
            .ThenByDescending(f => Math.Min(IconImage.MaxSize, Math.Max(f.Image.Width, f.Image.Height)))
            .ThenBy(f => f.Rank)
            .FirstOrDefault();
        if (!best.NeedsBackground)
        {
            return best.Image;
        }

        var (red, green, blue) = Colour((string?)visuals?.Attribute("BackgroundColor"));
        return best.Image.OnBackground(red, green, blue);
    });

    private static string NormaliseLogoPath(string name)
    {
        var path = Uri.UnescapeDataString(name.Trim()).Replace('\\', '/').TrimStart('/');
        while (path.StartsWith("./", StringComparison.Ordinal))
        {
            path = path[2..].TrimStart('/');
        }

        return path;
    }

    /// <summary>The files a logo of the manifest stands for: Assets/Logo.png can be Assets/Logo.targetsize-256_altform-unplated.png.</summary>
    /// <param name="size">The logo's size at 100%.</param>
    private static IEnumerable<(ZipArchiveEntry Entry, int Size, int Rank)> LogoFiles(ZipArchive package, string name, int size)
    {
        var folder = name[..(name.LastIndexOf('/') + 1)];
        var extension = Path.GetExtension(name);
        if (extension.Length == 0)
        {
            yield break;
        }

        var stem = name[..^extension.Length][folder.Length..];
        if (stem.Length == 0)
        {
            yield break;
        }
        foreach (var entry in package.Entries)
        {
            var path = Uri.UnescapeDataString(entry.FullName).Replace('\\', '/');
            var file = path[(path.LastIndexOf('/') + 1)..];
            if (entry.Length is <= 0 or > MaxLogoBytes || !path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) || !file.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
                || !file.StartsWith(stem, StringComparison.OrdinalIgnoreCase) || (file.Length > stem.Length && file[stem.Length] != '.')
                || path.Contains("contrast-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Made for a light background, for any background, or for a tile.
            var stated = LogoSize().Match(path);
            var number = stated.Success ? int.Parse(stated.Groups["number"].Value, CultureInfo.InvariantCulture) : 100;
            yield return (entry, stated.Groups["target"].Success ? number : size * number / 100, path.Contains("lightunplated", StringComparison.OrdinalIgnoreCase) ? 0 : path.Contains("unplated", StringComparison.OrdinalIgnoreCase) ? 1 : 2);
        }
    }

    private static IconImage? ReadLogo(ZipArchiveEntry entry)
    {
        var data = Attempt(() =>
        {
            using var packed = new LimitedStream(entry.Open(), MaxLogoBytes);
            using var unpacked = new MemoryStream();
            packed.CopyTo(unpacked);
            return unpacked.ToArray();
        });
        return data is null ? null : IconImage.FromPng(data);
    }

    private static (byte Red, byte Green, byte Blue) Colour(string? text)
    {
        if (HexColour().Match(text?.Trim() ?? string.Empty) is { Success: true } hex)
        {
            var rgb = int.Parse(hex.Groups["rgb"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return ((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        }

        // Some packages name it instead, such as black or navy.
        return System.Drawing.Color.FromName(text?.Trim() ?? string.Empty) is { IsKnownColor: true, IsSystemColor: false, A: 255 } named
            ? (named.R, named.G, named.B)
            : DefaultTile;
    }

    /// <summary>Reads an .ico file, or a program with icons in it.</summary>
    private static IconImage? OwnIcon(byte[]? data)
    {
        if (data is [(byte)'M', (byte)'Z', ..])
        {
            using var program = new MemoryStream(data, writable: false);
            data = PeInfo.ReadIcon(program);
        }

        return data is not null && IconImage.FromIcon(data) is { } image && !ToolIcons.Contains(image.Hash) ? image : null;
    }

    private static byte[]? Find(Func<IconImage?> read) =>
        Attempt(() => read() is { } image && Math.Max(image.Width, image.Height) >= IconImage.MinSize ? image.Fit().ToPng() : null);

    /// <summary>A damaged picture only means there's one less to choose from.</summary>
    private static byte[]? Attempt(Func<byte[]?> read)
    {
        try
        {
            return read();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
