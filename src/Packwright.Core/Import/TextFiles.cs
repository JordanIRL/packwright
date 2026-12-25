using System.Globalization;
using System.Text;

namespace Packwright.Core.Import;

/// <summary>Reads text files that other tools wrote.</summary>
internal static class TextFiles
{
    /// <summary>
    /// The text of a file. Scripts saved by older editors, such as Windows PowerShell ISE, have neither a byte order mark nor
    /// UTF-8 in them. They use the code page of the PC, which is what Windows PowerShell expects too.
    /// </summary>
    public static string Read(string path)
    {
        using var file = File.OpenRead(path);
        try
        {
            using var reader = new StreamReader(file, new UTF8Encoding(false, throwOnInvalidBytes: true), detectEncodingFromByteOrderMarks: true, leaveOpen: true);
            return reader.ReadToEnd();
        }
        catch (DecoderFallbackException)
        {
            file.Position = 0;
            using var reader = new StreamReader(file, Ansi, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
    }

    /// <summary>The PC's code page, or Western European when Windows is set to use UTF-8 for everything.</summary>
    public static Encoding Ansi { get; } = CodePagesEncodingProvider.Instance.GetEncoding(CultureInfo.InstalledUICulture.TextInfo.ANSICodePage)
        ?? CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
}
