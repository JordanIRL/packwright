using Packwright.Core.Analysis;
using Packwright.Core.Models;

namespace Packwright.Core.Packaging;

/// <summary>What a full lifecycle test in Windows Sandbox saw the app add to Installed apps, for its detection rules.</summary>
public static class TestedApp
{
    private static readonly HashSet<string> Succeeded = new(["success", "softReboot", "hardReboot"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The app's own entry, rather than one of a component it brings: of those the install added, the one whose key the
    /// installer or the winget catalogue gives, or else the one named most like the app, even when the uninstall doesn't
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

        var installer = InstallerSwitches.MainInstaller(project)?.Analysis;
        var version = DetectionRules.WithoutTrailingZeros(installer?.BestVersion ?? string.Empty);
        var analysis = LeftoverAnalysis.Analyze(report, project.App.Name, project.App.Vendor);
        var entries = analysis.RemovedApps
            .Concat(report.Apps.Where(a => a.Removed != true && !a.Hidden && analysis.StillInstalledApps.Contains(a.Name)))
            .Where(a => RegistryTarget.Parse(a.Path).IsUninstallEntry)
            .Select(a => (App: a, Fit: (
                KnownKey: IsKnownKey(a, installer),
                Name: DetectionSuggestions.NameScore(a.Name, project.App.Name, installer?.BestName ?? string.Empty, $"{project.App.Vendor} {a.Publisher}"),
                SameVersion: version.Length > 0 && DetectionRules.WithoutTrailingZeros(a.Version) == version,
                Removed: a.Removed == true)))
            .OrderByDescending(e => e.Fit)
            .ToList();
        if (entries.Count == 0
            || (entries[0].Fit is { KnownKey: false, Name: <= 0 } && (entries.Count > 1 || !entries[0].Fit.Removed))
            || (entries.Count > 1 && entries[0].Fit == entries[1].Fit))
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
    /// True when the installer's own script or the winget catalogue gives this key as the app's. Citrix Workspace has the key
    /// CitrixOnlinePluginPackWeb, which looks like one of its plug-ins.
    /// </summary>
    private static bool IsKnownKey(TestApp app, InstallerAnalysis? installer)
    {
        var key = app.Path[(app.Path.LastIndexOf('\\') + 1)..];
        return Is(installer?.Entry?.Key) || (installer?.Winget is { Found: true } winget && Is(winget.ProductCode));

        bool Is(string? known) => !string.IsNullOrWhiteSpace(known) && string.Equals(known.Trim(), key, StringComparison.OrdinalIgnoreCase);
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
