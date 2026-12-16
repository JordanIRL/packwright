using System.Runtime.InteropServices;
using Microsoft.Windows.AppLifecycle;
using Packwright.App.Services;
using Windows.ApplicationModel.Activation;
using Windows.Storage;

namespace Packwright.WinUI.Services;

/// <summary>Detects MSIX package identity so packaged runs use real LocalState paths and file activation.</summary>
internal static class PackageIdentity
{
    private const int ErrorInsufficientBuffer = 122;

    public static bool IsPackaged
    {
        get
        {
            uint length = 0;
            var result = GetCurrentPackageFullName(ref length, null);
            return result is 0 or ErrorInsufficientBuffer;
        }
    }

    /// <summary>
    /// Returns the per-user folder for settings, downloaded toolkits and crash logs.
    /// Packaged runs use the package's real LocalState path so File Explorer opens the actual folder rather than an empty virtualised path.
    /// </summary>
    public static string GetAppDataFolder()
    {
        if (IsPackaged)
        {
            try
            {
                return ApplicationData.Current.LocalFolder.Path;
            }
            catch (Exception)
            {
                // Fall back to LocalApplicationData if package storage isn't available.
            }
        }

        return AppSettings.Folder;
    }

    /// <summary>Reads a file or folder passed via MSIX file association or on the command line.</summary>
    public static string? GetActivatedPath()
    {
        try
        {
            var activated = AppInstance.GetCurrent().GetActivatedEventArgs();
            if (activated.Kind == ExtendedActivationKind.File && activated.Data is IFileActivatedEventArgs fileArgs)
            {
                foreach (var item in fileArgs.Files)
                {
                    var itemPath = item?.Path;
                    if (!string.IsNullOrWhiteSpace(itemPath) && (File.Exists(itemPath) || Directory.Exists(itemPath)))
                    {
                        return itemPath;
                    }
                }
            }
        }
        catch (Exception)
        {
            // Fall back to command-line arguments when AppLifecycle activation data isn't available.
        }

        return Environment.GetCommandLineArgs().Skip(1).FirstOrDefault(a => File.Exists(a) || Directory.Exists(a));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, char[]? packageFullName);
}
