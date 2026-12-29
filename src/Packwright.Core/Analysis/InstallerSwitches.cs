using System.Text.RegularExpressions;
using Packwright.Core.Catalog;
using Packwright.Core.Models;

namespace Packwright.Core.Analysis;

/// <summary>Reads and changes the silent switches a project uses for its installer.</summary>
public static class InstallerSwitches
{
    /// <summary>The installer the project was built around, when it has one.</summary>
    public static PackageFile? MainInstaller(PackageProject project) =>
        project.Files.FirstOrDefault(f => f.Analysis is { Kind: not InstallerKind.Unknown and not InstallerKind.Archive });

    /// <summary>
    /// The installer of the app itself. In an imported package, the first one can be for a runtime or another app this one
    /// needs. Null when nothing tells which it is, and when the package has none.
    /// </summary>
    public static PackageFile? AppInstaller(PackageProject project) =>
        ChooseApp(project.Files.Where(f => ProjectFactory.HasDetails(f.Analysis)).ToList(), f => f.Analysis!, project.App.Name);

    /// <summary>The one that's named like the app, or else the only one that isn't for a shared runtime.</summary>
    internal static T? ChooseApp<T>(IReadOnlyList<T> installers, Func<T, InstallerAnalysis> read, string? app)
        where T : class
    {
        static bool Holds(string text, string part) => part.Length > 0
            && Regex.IsMatch(text, $@"(?<![\p{{L}}\d]){Regex.Escape(part)}(?![\p{{L}}\d])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var name = (app ?? string.Empty).Trim();
        return installers.Count == 1 ? installers[0]
            : installers.FirstOrDefault(i => read(i).BestName.Trim() is var own && (Holds(own, name) || Holds(name, own)))
                ?? (installers.Where(i => !InstalledAppNames.IsPrerequisite(read(i).BestName)).DistinctBy(i => read(i).FileName, StringComparer.OrdinalIgnoreCase).ToList() is [var only] ? only : null);
    }

    /// <summary>The install step that runs <paramref name="installer"/>.</summary>
    public static Step? InstallStep(PackageProject project, PackageFile installer) =>
        project.Install.Main.FirstOrDefault(s => s.Type == "exe" && IsSameFile(s.Get("FilePath"), installer));

    /// <summary>The uninstall step that removes the app by its Installed apps entry.</summary>
    public static Step? UninstallStep(PackageProject project) =>
        project.Uninstall.Main.FirstOrDefault(s => s.Type == "uninstall-app");

    private static Step? UninstallStepFor(PackageProject project, PackageFile installer) =>
        UninstallStep(project) ?? project.Uninstall.Main.FirstOrDefault(s => s.Type == "exe" && IsSameFile(s.Get("FilePath"), installer));

    /// <summary>Installer options are added on top of the silent switches and don't invalidate a match.</summary>
    public static HashSet<SwitchCandidate> MatchingCandidates(InstallerAnalysis? analysis, string arguments)
    {
        var bare = (analysis?.Options?.Options ?? []).Aggregate(arguments, (args, option) =>
            InstallerOptions.CurrentValue(args, option) is null ? args : InstallerOptions.Apply(args, option, null));
        return (analysis?.SwitchCandidates ?? []).Where(c => SwitchSuggestions.Same(c.Install, arguments)
            || (bare.Length > 0 && SwitchSuggestions.Same(c.Install, bare))).ToHashSet();
    }

    /// <summary>A background check may replace the default switches, but only on steps still using them.</summary>
    public static bool TryAdoptSuggestion(PackageProject project, PackageFile installer, SwitchCandidate? previous)
    {
        if (previous is null || installer.Analysis is not { KeepSwitches: false } analysis
            || analysis.SwitchCandidates.FirstOrDefault() is not { } best
            || SwitchSuggestions.Same(best.Install, previous.Install)
            || InstallStep(project, installer) is not { } install
            || install.Get("ArgumentList").Trim() != previous.Install.Trim())
        {
            return false;
        }

        install.Set("ArgumentList", best.Install);
        foreach (var repair in project.Repair.Main.Where(s => s.Type == "exe"
            && IsSameFile(s.Get("FilePath"), installer)
            && s.Get("ArgumentList").Trim() == previous.Install.Trim()))
        {
            repair.Set("ArgumentList", best.Install);
        }

        if (UninstallStepFor(project, installer) is { } uninstall && !string.IsNullOrWhiteSpace(best.Uninstall)
            && !string.Equals(uninstall.Get("ApplicationType"), "MSI", StringComparison.OrdinalIgnoreCase)
            && uninstall.Get("ArgumentList").Trim() == previous.Uninstall.Trim())
        {
            uninstall.Set("ArgumentList", best.Uninstall);
        }

        return true;
    }

    /// <summary>Uses a set of switches for the install, repair and uninstall steps.</summary>
    public static void Use(PackageProject project, PackageFile installer, SwitchCandidate candidate)
    {
        SetInstallArguments(project, installer, candidate.Install);
        if (UninstallStepFor(project, installer) is { } uninstall
            && !string.Equals(uninstall.Get("ApplicationType"), "MSI", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(candidate.Uninstall))
        {
            uninstall.Set("ArgumentList", candidate.Uninstall);
        }

        if (installer.Analysis is { } analysis)
        {
            analysis.SilentInstallArgs = candidate.Install;
            analysis.SilentUninstallArgs = candidate.Uninstall;
        }
    }

    /// <summary>Keep older copies of the install command in sync without overwriting a separate repair command.</summary>
    public static void SetInstallArguments(PackageProject project, PackageFile installer, string arguments)
    {
        var previous = InstallStep(project, installer)?.Get("ArgumentList");
        foreach (var step in project.Install.Main.Concat(project.Repair.Main.Where(s => s.Get("ArgumentList") == previous)))
        {
            if (step.Type == "exe" && IsSameFile(step.Get("FilePath"), installer))
            {
                step.Set("ArgumentList", arguments);
            }
        }
    }

    /// <summary>Adds the step that runs the installer when the install has none.</summary>
    public static Step EnsureInstallStep(PackageProject project, PackageFile installer)
    {
        if (InstallStep(project, installer) is { } existing)
        {
            return existing;
        }

        var step = StepCatalog.Create("exe", new Dictionary<string, string>
        {
            ["FilePath"] = Generation.Ps.EscapeVariables(installer.RelativeTarget),
            ["ArgumentList"] = installer.Analysis?.SilentInstallArgs ?? string.Empty,
        });
        project.Install.Main.Insert(0, step);
        return step;
    }

    public static bool IsSameFile(string stepPath, PackageFile file) =>
        IsSameTarget(stepPath, file.RelativeTarget);

    internal static bool IsSameTarget(string? stepPath, string? relativeTarget)
    {
        if (string.IsNullOrWhiteSpace(stepPath) || string.IsNullOrWhiteSpace(relativeTarget))
        {
            return false;
        }

        var trimmed = stepPath.Trim();
        var plain = Generation.Ps.ContainsVariable(trimmed) ? trimmed : Generation.Ps.UnescapeVariables(trimmed);
        return string.Equals(plain.Replace('/', '\\'), relativeTarget.Trim().Replace('/', '\\'), StringComparison.OrdinalIgnoreCase);
    }
}
