using Packwright.Core.Analysis;
using Packwright.Core.Generation;
using Packwright.Core.Models;

namespace Packwright.Core.Validation;

/// <summary>
/// Points out what a package made by an earlier release, or imported, lacks when that can stop it from working or leave the
/// app behind. <see cref="ProjectFactory"/> gives new packages these. A saved one may be tested and in use, so it only
/// changes when the person chooses it.
/// </summary>
internal static class EarlierProjectChecks
{
    private const string Again = " Build and test the package again.";

    private static readonly IssueFix TurnOnWait = new(
        "Turn on",
        "The step now waits until the app is gone." + Again,
        (_, step) => step?.Set("WaitUntilRemoved", "true"));

    private static readonly IssueFix ReadAgain = new("Read again", string.Empty, (_, _) => { }) { ReadsInstaller = true };

    private static readonly IssueFix InstallAsUser = new(
        "Use signed-in user",
        "The package now installs as the signed-in user." + Again,
        (project, _) =>
        {
            project.Intune.InstallExperience = "user";
            project.App.RequireAdmin = false;
        });

    public static void Validate(PackageProject project, List<ValidationIssue> issues, bool checkFilesOnDisk)
    {
        var file = InstallerSwitches.MainInstaller(project);
        var installer = file?.Analysis;
        var isExe = installer is { Kind: InstallerKind.Exe };

        // Reading the file again brings along what nobody changed, so the step that goes with it needs no warning of its own.
        Step? follows = null;
        if (isExe && checkFilesOnDisk && installer!.Reader < InstallerAnalysis.CurrentReader && File.Exists(project.ResolvePath(file!.SourcePath)))
        {
            follows = UninstallDefaults.FindUntouched(project, installer);
            issues.Add(new(IssueSeverity.Warning, IssueArea.Files,
                $"An earlier release of Packwright read {file.FileName}, and could get its name, version or uninstall wrong. Read it again to update them. What you changed yourself stays.", Target: file)
            {
                Fix = ReadAgain,
            });
        }

        foreach (var (type, phase, step) in project.AllSteps().Where(s => s.Step.Enabled && !ReferenceEquals(s.Step, follows) && MayEndEarly(s.Step, installer)))
        {
            var why = type == DeploymentType.Uninstall
                ? "Intune then still finds it"
                : "the next steps then start too early";
            issues.Add(new(IssueSeverity.Warning, ProjectValidator.AreaOf(type),
                $"{type} › {ProjectValidator.PhaseName(phase)}: the uninstaller can end while {AppOf(step)} is still being removed, and {why}. Turn on Wait until the app is gone.", step)
            {
                Fix = TurnOnWait,
            });
        }

        if (!isExe)
        {
            return;
        }

        CheckKnownApp(project, installer!, issues);
        CheckScope(project, file!, installer!, issues);
    }

    private static void CheckKnownApp(PackageProject project, InstallerAnalysis installer, List<ValidationIssue> issues)
    {
        if (KnownInstallers.FindFor(project, installer) is not { } known)
        {
            return;
        }

        if (InstallerSwitches.UninstallStep(project) is { Enabled: true } uninstall && known.EarlierUninstall.Contains(uninstall.Get("ArgumentList").Trim(), StringComparer.OrdinalIgnoreCase))
        {
            issues.Add(new(IssueSeverity.Warning, IssueArea.Uninstall,
                $"With {uninstall.Get("ArgumentList").Trim()}, {known.App}'s uninstaller waits for someone to close a window, which nobody can when Intune runs it. Use {known.Uninstall} instead.", uninstall)
            {
                Fix = new("Change", $"The uninstall now uses {known.Uninstall}." + Again, (_, step) => step?.Set("ArgumentList", known.Uninstall)),
            });
        }

        if (known.AfterInstall.Length > 0
            && (!ProjectFactory.HasRepair(project, known, DeploymentType.Install) || !ProjectFactory.HasRepair(project, known, DeploymentType.Uninstall)))
        {
            issues.Add(new(IssueSeverity.Warning, IssueArea.Install,
                $"{known.App}'s installer leaves a mistake that stops its uninstall. Add the repair after the install, and before the uninstall for copies that are installed already.")
            {
                Fix = new("Add steps", "Added the repair to the install and the uninstall." + Again, (target, _) => ProjectFactory.AddRepairs(target, known)),
            });
        }
    }

    /// <summary>As System, an app that installs for one person ends up in the System account's own profile, where nobody can use it.</summary>
    private static void CheckScope(PackageProject project, PackageFile file, InstallerAnalysis installer, List<ValidationIssue> issues)
    {
        if (string.Equals(project.Intune.InstallExperience.Trim(), "user", StringComparison.OrdinalIgnoreCase)
            || InstallerSwitches.InstallStep(project, file) is not { Enabled: true } install)
        {
            return;
        }

        var arguments = install.Get("ArgumentList").Trim();
        var words = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool Has(string option) => words.Contains(option, StringComparer.OrdinalIgnoreCase);
        if (Has("/allusers"))
        {
            return;
        }

        if (installer.InstallsForOneUser)
        {
            issues.Add(new(IssueSeverity.Warning, IssueArea.Install,
                $"{file.FileName} only installs for the person who runs it. As System, nobody gets the app and Intune doesn't find it. Install it as the signed-in user.", install)
            {
                Fix = InstallAsUser,
            });
            return;
        }

        // Electron's installers can take both, and then install for one person when they get neither. Some always install for
        // everyone and don't know the switch, and the list of known apps has what works for its own.
        var takesBoth = installer is { Framework: InstallerFramework.ElectronNsis, Entry.Scope: not DeclaredEntry.Machine } or { Framework: InstallerFramework.ElectronNsis, Entry: null }
            && installer.SwitchCandidates.Any(c => SwitchSuggestions.Same(c.Install, "/S /allusers"))
            && KnownInstallers.FindFor(project, installer)?.Install != arguments;
        var everyone = Has("/currentuser")
            ? string.Join(' ', words.Select(w => w.Equals("/currentuser", StringComparison.OrdinalIgnoreCase) ? "/allusers" : w))
            : takesBoth && words is ["/S"] ? "/S /allusers" : null;
        if (everyone is not null)
        {
            issues.Add(new(IssueSeverity.Warning, IssueArea.Install,
                $"With {arguments}, {file.FileName} only installs for the account that runs it, which is System here. Use {everyone} to install it for everyone.", install)
            {
                Fix = new("Change", $"The install now uses {everyone}." + Again, (target, step) =>
                {
                    if (step is not null && InstallerSwitches.MainInstaller(target) is { } current)
                    {
                        InstallerSwitches.SetInstallArguments(target, current, everyone);
                    }
                }),
            });
        }
    }

    /// <summary>
    /// Many EXE uninstallers start a copy of themselves and end. Windows Installer doesn't, and neither does a step that
    /// waits already. Someone who turned the wait off has "false" there instead of nothing.
    /// </summary>
    private static bool MayEndEarly(Step step, InstallerAnalysis? installer)
    {
        if (step.Type != "uninstall-app" || step.Has("WaitUntilRemoved") || step.GetBool("WaitForChildProcesses")
            || !(step.Has("Name") || step.Has("ProductCode") || step.Has("FilterScript")))
        {
            return false;
        }

        // Without a type, the step uninstalls either kind. The package's own installer then says which to expect.
        var type = step.Get("ApplicationType").Trim();
        return type.Equals("EXE", StringComparison.OrdinalIgnoreCase)
            || (!type.Equals("MSI", StringComparison.OrdinalIgnoreCase)
                && installer is { Kind: InstallerKind.Exe }
                && !installer.KnownUninstallType.Equals("MSI", StringComparison.OrdinalIgnoreCase));
    }

    private static string AppOf(Step step) =>
        Ps.SplitList(step.Get("Name")).ToList() is [var name] && step.Get("NameMatch") is not "Regex" && Ps.UnescapeVariables(name).Trim('*', ' ') is { Length: > 0 } plain
            ? InstalledAppNames.WithoutWildcards(plain)
            : "the app";
}
