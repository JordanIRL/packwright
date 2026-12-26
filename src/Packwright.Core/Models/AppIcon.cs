using System.Security.Cryptography;

namespace Packwright.Core.Models;

/// <summary>Shared rules for the single app icon used by toolkit dialogs and Company Portal.</summary>
public static class AppIcon
{
    /// <summary>The name an installer's icon has in a package.</summary>
    public const string InstallerIconName = "Logo.png";

    public static readonly string[] Extensions = [".png", ".jpg", ".jpeg"];

    public static readonly string[] TaskbarExtensions = [".png", ".jpg", ".jpeg", ".ico"];

    public static bool IsSupportedPath(string? path) =>
        !string.IsNullOrWhiteSpace(path)
        && Extensions.Contains(Path.GetExtension(path.Trim()), StringComparer.OrdinalIgnoreCase);

    public static bool IsSupportedTaskbarIconPath(string? path) =>
        !string.IsNullOrWhiteSpace(path)
        && TaskbarExtensions.Contains(Path.GetExtension(path.Trim()), StringComparer.OrdinalIgnoreCase);

    public static string MimeType(string fileName) =>
        Path.GetExtension((fileName ?? string.Empty).Trim()).ToLowerInvariant() is ".jpg" or ".jpeg" ? "image/jpeg" : "image/png";

    /// <summary>
    /// A file with the icon from an installer, for what can only show a file. It's in the temporary folder and named after
    /// its content, so it never changes. Empty when it can't be written.
    /// </summary>
    public static string FileFor(byte[] png)
    {
        var folder = Path.Combine(Path.GetTempPath(), "Packwright", "Icons");
        var path = Path.Combine(folder, Convert.ToHexString(SHA256.HashData(png), 0, 12) + ".png");
        bool IsWritten() => new FileInfo(path) is { Exists: true } file && file.Length == png.Length;
        if (IsWritten())
        {
            return path;
        }

        var temporary = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(temporary, png);
            File.Move(temporary, path, overwrite: true);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException)
            {
            }

            // Another preview can have written it in the meantime.
            return IsWritten() ? path : string.Empty;
        }
    }
}
