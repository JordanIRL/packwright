using System.Diagnostics;

namespace Packwright.App.Services;

/// <summary>Opens folders and files with the operating system, and runs package tests on Windows.</summary>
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

    public static void OpenFile(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // Ignored: the file type has no handler.
        }
    }

    public static void OpenUrl(string url) => OpenFile(url);

    public static bool IsSandboxAvailable =>
        OperatingSystem.IsWindows() && File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsSandbox.exe"));

    /// <summary>Runs the packaged deployment on this computer, elevated, and returns its exit code.</summary>
    public static async Task<int> RunPackageAsync(string packageDir, string deploymentType, string deployMode, CancellationToken ct = default)
    {
        var exe = Path.Combine(packageDir, "Invoke-AppDeployToolkit.exe");
        var start = new ProcessStartInfo(exe, $"-DeploymentType {deploymentType} -DeployMode {deployMode}")
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = packageDir,
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The package could not be started.");
        await process.WaitForExitAsync(ct);
        return process.ExitCode;
    }
}
