using Packwright.Core.Analysis;
using Packwright.Core.Models;

namespace Packwright.Core.Packaging;

/// <summary>What a full lifecycle test in Windows Sandbox saw the app add to Installed apps, for its detection rules.</summary>
public static class TestedApp
{
    private static readonly HashSet<string> Succeeded = new(["success", "softReboot", "hardReboot"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The app's own entry: of those the install added, the one named most like the app, even when the uninstall doesn't
    /// remove it yet. An entry with another name counts only when it's the only one and the uninstall removed it. Null when
    /// the install failed or nothing says which entry is the app's.
    /// </summary>
    public static InstalledAppRecord? Find(TestReport report, PackageProject project)
    {
        if (report.ScenarioValue != TestScenario.Lifecycle || !report.IsFinished
            || !Succeeded.Contains(report.Runs.FirstOrDefault(r => r.Run == "Install")?.Result ?? string.Empty))
        {
            return null;
        }

        var names = $"{project.App.Vendor} {project.App.Name} {InstallerSwitches.MainInstaller(project)?.Analysis?.BestName}";
        var analysis = LeftoverAnalysis.Analyze(report, project.App.Name, project.App.Vendor);
        var entries = analysis.RemovedApps
            .Concat(report.Apps.Where(a => a.Removed != true && !a.Hidden && analysis.StillInstalledApps.Contains(a.Name)))
            .Where(a => RegistryTarget.Parse(a.Path).IsUninstallEntry)
            .Select(a => (App: a, Score: DetectionSuggestions.NameScore(a.Name, names), Removed: a.Removed == true))
            .OrderByDescending(e => e.Score).ThenByDescending(e => e.Removed)
            .ToList();
        if (entries.Count == 0
            || (entries[0].Score <= 0 && (entries.Count > 1 || !entries[0].Removed))
            || (entries.Count > 1 && entries[0].Score == entries[1].Score && entries[0].Removed == entries[1].Removed))
        {
            return null;
        }
        var app = entries[0].App;
        return new InstalledAppRecord
        {
            Key = app.Path,
            DisplayName = app.Name,
            DisplayVersion = app.Version,
            Publisher = app.Publisher,
            InstallLocation = app.InstallLocation,
            MainFile = app.MainFile,
            MainFileVersion = app.MainFileVersion,
            WindowsInstaller = app.Msi == true,
            ProductCode = app.Msi == true ? app.Key : string.Empty,
        };
    }

    /// <summary>
    /// Keeps what the test saw with the project's EXE installer, so rules are filled in from it. An MSI already says
    /// what it adds. The rules in the project stay as they are, because they're the ones the test checked.
    /// </summary>
    public static bool Remember(TestReport report, PackageProject project)
    {
        if (InstallerSwitches.MainInstaller(project)?.Analysis is not { Kind: InstallerKind.Exe } analysis || Find(report, project) is not { } seen)
        {
            return false;
        }

        analysis.InstalledApp = seen;
        return true;
    }
}
