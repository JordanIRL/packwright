using System.Diagnostics;

namespace Packwright.App.Services;

/// <summary>Opens folders and files with the operating system.</summary>
public static class Shell
{
    public static void OpenFolder(string path)
    {
        if (!Directory.Exists(path) && !File.Exists(path))
        {
            return;
        }

        try
        {
            using var _ = Process.Start(new ProcessStartInfo("explorer.exe", File.Exists(path) ? $"/select,\"{path}\"" : $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception)
        {
            // Nothing to do when File Explorer can't start.
        }
    }

    public static bool OpenFile(string path)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static void OpenUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            OpenFile(uri.AbsoluteUri);
        }
    }

    public static bool IsSandboxAvailable =>
        File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsSandbox.exe"));
}
