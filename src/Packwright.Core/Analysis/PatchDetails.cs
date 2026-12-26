using System.Runtime.InteropServices;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Packwright.Core.Analysis;

/// <summary>Which products a Windows Installer patch updates and to which version, as Windows Installer reads it.</summary>
internal static class PatchDetails
{
    private const int MoreData = 234;

    [DllImport("msi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MsiExtractPatchXMLDataW(string patch, int reserved, StringBuilder? data, ref int size);

    /// <summary>The product codes and the version. The version is empty when it differs between the products.</summary>
    public static (List<string> Targets, string Version) Read(string path)
    {
        try
        {
            var size = 0;
            var result = MsiExtractPatchXMLDataW(path, 0, null, ref size);
            if (result is not (0 or MoreData) || size is <= 0 or > 16 << 20)
            {
                return ([], string.Empty);
            }

            size++;
            var data = new StringBuilder(size);
            return MsiExtractPatchXMLDataW(path, 0, data, ref size) == 0 ? Parse(data.ToString()) : ([], string.Empty);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return ([], string.Empty);
        }
    }

    internal static (List<string> Targets, string Version) Parse(string xml)
    {
        try
        {
            var products = XDocument.Parse(xml).Descendants().Where(e => e.Name.LocalName == "TargetProduct").ToList();
            static string Value(XElement product, string name) => product.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim() ?? string.Empty;
            var targets = products.Select(p => Value(p, "TargetProductCode")).Where(c => c.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var versions = products.Select(p => Value(p, "UpdatedVersion")).Where(v => v.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return (targets, versions.Count == 1 ? versions[0] : string.Empty);
        }
        catch (XmlException)
        {
            return ([], string.Empty);
        }
    }
}
