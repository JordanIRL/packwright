using System.Diagnostics;

namespace Packwright.App.Services;

/// <summary>Opens folders and files with the operating system.</summary>
public static class Shell
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    public static void OpenFolder(string path)
    {
        if (!Directory.Exists(path) && !File.Exists(path))
        {
            return;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo("explorer.exe", File.Exists(path) ? $"/select,\"{path}\"" : $"\"{path}\"") { UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                Process.Start("open", File.Exists(path) ? ["-R", path] : [path]);
            }
            else
            {
                Process.Start("xdg-open", Directory.Exists(path) ? path : Path.GetDirectoryName(path)!);
            }
        }
        catch (Exception)
        {
            // Nothing to do when no file manager is available.
        }
    }

    public static bool OpenFile(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static void OpenUrl(string url) => OpenFile(url);

    public static bool IsSandboxAvailable =>
        OperatingSystem.IsWindows() && File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsSandbox.exe"));
}
