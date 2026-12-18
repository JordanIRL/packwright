using System.Security.Cryptography;
using Packwright.Core.Generation;

namespace Packwright.Core.Packaging;

/// <summary>
/// A folder that keeps the latest removal remediation of every app, one subfolder per app. Each build or export
/// replaces the app's copy.
/// </summary>
public static class RemediationLibrary
{
    /// <summary>The app's folder in the library, such as <c>Remediations\Contoso Agent</c>.</summary>
    public static string FolderFor(string root, RemovalPlan plan) =>
        Path.Combine(root, PackageBuilder.SafeFileName(plan.AppName) is { Length: > 0 } name ? name : "Remediation");

    /// <summary>
    /// Copies Detect.ps1, Remediate.ps1, Publish-Remediation.ps1 and README.txt from <paramref name="source"/> into the
    /// app's folder in the library, replacing the copy there. Returns the folder, or null when the source is that folder.
    /// </summary>
    public static string? Save(string root, string source, RemovalPlan plan)
    {
        var target = Path.GetFullPath(FolderFor(root, plan));
        if (string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)), target, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (Directory.Exists(target) && new DirectoryInfo(target).LinkTarget is not null)
        {
            throw new IOException($"'{target}' is a link. Choose another remediations folder in Settings.");
        }

        Directory.CreateDirectory(target);
        foreach (var name in RemovalRemediation.OutputFiles)
        {
            File.Copy(Path.Combine(source, name), Path.Combine(target, name), overwrite: true);
        }

        // A result from publishing the copy that was here before doesn't belong to these scripts.
        File.Delete(Path.Combine(target, IntunePublisher.ResultName));
        return target;
    }

    /// <summary>
    /// A hash of the scripts Intune runs, Detect.ps1 and Remediate.ps1, so a rebuild that leaves them unchanged
    /// doesn't publish them again. Empty when either is missing.
    /// </summary>
    public static string ScriptsHash(string folder)
    {
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var name in new[] { RemovalRemediation.DetectionFile, RemovalRemediation.RemediationFile })
            {
                hash.AppendData(File.ReadAllBytes(Path.Combine(folder, name)));
                hash.AppendData([0]);
            }

            return Convert.ToHexString(hash.GetHashAndReset());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }
}
