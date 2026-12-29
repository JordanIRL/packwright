using System.IO.Compression;
using System.Runtime.InteropServices;

namespace Packwright.Core.Analysis;

/// <summary>Texts an MSIX package keeps in its resources, such as a name that its manifest only refers to.</summary>
internal static class PackageResources
{
    private const string Scheme = "ms-resource:";
    private const long MaxResourceBytes = 64L << 20;

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHLoadIndirectString(string source, [Out] char[] buffer, int size, IntPtr reserved);

    public static bool IsReference(string? text) => text?.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>The text a reference such as ms-resource:AppName stands for. Empty when the package doesn't have it.</summary>
    public static string Resolve(ZipArchive package, string identity, string reference)
    {
        var entry = package.Entries.FirstOrDefault(e => e.FullName.Equals("resources.pri", StringComparison.OrdinalIgnoreCase));
        if (entry is null || entry.Length > MaxResourceBytes || !IsReference(reference))
        {
            return string.Empty;
        }

        var file = Path.Combine(Path.GetTempPath(), "packwright-" + Guid.NewGuid().ToString("N") + ".pri");
        try
        {
            using (var packed = new LimitedStream(entry.Open(), MaxResourceBytes))
            using (var copy = File.Create(file))
            {
                packed.CopyTo(copy);
            }

            var path = reference[Scheme.Length..];
            string[] addresses = path.StartsWith("//", StringComparison.Ordinal)
                ? [path.StartsWith("///", StringComparison.Ordinal) ? $"//{identity}/{path[3..]}" : path]
                : [$"//{identity}/Resources/{path.TrimStart('/')}", $"//{identity}/{path.TrimStart('/')}"];
            var buffer = new char[1024];
            foreach (var address in addresses)
            {
                if (SHLoadIndirectString($"@{{{file}?{Scheme}{address}}}", buffer, buffer.Length, IntPtr.Zero) == 0)
                {
                    var nul = Array.IndexOf(buffer, '\0');
                    var text = new string(buffer, 0, nul < 0 ? buffer.Length : nul).Trim();
                    if (text.Length > 0 && !IsReference(text))
                    {
                        return text;
                    }
                }
            }

            return string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or DllNotFoundException or EntryPointNotFoundException)
        {
            return string.Empty;
        }
        finally
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
