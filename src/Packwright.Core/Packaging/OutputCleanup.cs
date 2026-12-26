using System.Text.RegularExpressions;
using Packwright.Core.Generation;
using Packwright.Core.Models;

namespace Packwright.Core.Packaging;

/// <summary>
/// Removes what a new build makes unnecessary in its output folder: the app's earlier .intunewin archives and its
/// older Windows Sandbox results. Files of other apps that share the folder, and files Packwright didn't write, stay.
/// </summary>
public static partial class OutputCleanup
{
    /// <summary>
    /// Deletes the app's other archives in <paramref name="intuneDir"/> and its older results in
    /// <paramref name="sandboxDir"/>. Keeps the results of the current build, a test still running, the newest finished
    /// test of each kind and the full lifecycle test the removal remediation uses. Returns how many it deleted.
    /// </summary>
    public static int Clean(PackageProject project, string intuneDir, string sandboxDir, string archiveName, Guid buildId)
    {
        var removed = 0;
        foreach (var archive in OldArchives(project, intuneDir, archiveName))
        {
            removed += TryDelete(() => FileTree.DeleteFile(archive));
        }

        foreach (var folder in OldResults(project, sandboxDir, buildId))
        {
            removed += TryDelete(() => FileTree.Delete(folder));
        }

        return removed;
    }

    /// <summary>The app's archives from earlier builds, such as an earlier version's, named as Packwright names them.</summary>
    public static IEnumerable<string> OldArchives(PackageProject project, string intuneDir, string archiveName) =>
        new[] { project.App.VendorAndName, $"{project.App.Vendor} {project.App.Name}".Trim() }.Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(title => OldArchives(title, intuneDir, archiveName)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Earlier releases wrote the vendor before every name, so an app can have archives under both.</summary>
    private static IEnumerable<string> OldArchives(string title, string intuneDir, string archiveName)
    {
        var name = PackageBuilder.SafeFileName(title).Replace(' ', '_');
        if (name.Length == 0 || !Directory.Exists(intuneDir))
        {
            return [];
        }

        var prefix = name + "_";
        var unversioned = name + ".intunewin";
        return Directory.EnumerateFiles(intuneDir, name + "*.intunewin")
            .Where(f =>
            {
                var file = Path.GetFileName(f);
                if (file.Equals(archiveName, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (file.Equals(unversioned, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (!file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                var suffix = Path.GetFileNameWithoutExtension(file)[prefix.Length..];
                return VersionSuffix().IsMatch(suffix);
            })
            .ToList();
    }

    [GeneratedRegex(@"^v?\d+(?:\.\d+)*(?:-[A-Za-z0-9.]+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionSuffix();

    /// <summary>Result folders of the app's tests that are no longer needed.</summary>
    public static IEnumerable<string> OldResults(PackageProject project, string sandboxDir, Guid buildId)
    {
        var results = Path.GetFullPath(Path.Combine(sandboxDir, "Results"));
        var reports = TestReport.ReadAll(sandboxDir).Where(r => RemovalPlan.IsSameApp(r.AppName, project)).ToList();
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var report in reports.Where(r => r.BuildId == buildId || r.IsRunning))
        {
            keep.Add(Path.GetFullPath(report.Folder));
        }

        foreach (var newest in reports.Where(r => r.IsFinished).GroupBy(r => r.Scenario, StringComparer.OrdinalIgnoreCase).Select(g => g.MaxBy(r => r.Finished)!))
        {
            keep.Add(Path.GetFullPath(newest.Folder));
        }

        if (RemovalPlan.LatestTest(sandboxDir, project) is { } used)
        {
            keep.Add(Path.GetFullPath(used.Folder));
        }

        return reports
            .Select(r => Path.GetFullPath(r.Folder))
            .Where(f => !keep.Contains(f) && Path.GetDirectoryName(f) is { } parent && parent.Equals(results, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static int TryDelete(Action delete)
    {
        try
        {
            delete();
            return 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An open log or archive stays until the next build.
            return 0;
        }
    }
}
