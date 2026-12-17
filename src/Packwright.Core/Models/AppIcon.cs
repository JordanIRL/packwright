namespace Packwright.Core.Models;

/// <summary>Shared rules for the single app icon used by toolkit dialogs and Company Portal.</summary>
public static class AppIcon
{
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
}
