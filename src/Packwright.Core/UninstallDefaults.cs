using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Models;

namespace Packwright.Core;

/// <summary>
/// Recognises the uninstall step Packwright filled in for an installer, so it can follow a new reading of the file or
/// another release of the app, as detection does. A step someone changed stays as it is.
/// </summary>
public static class UninstallDefaults
{
    private const string Wait = "WaitUntilRemoved";

    /// <summary>
    /// The step that looks for the app under the name Packwright gave it, now or in an earlier release. Null when someone
    /// chose another name. This only works with the reading the step was made from, so ask before replacing it.
    /// </summary>
    public static Step? FindUntouched(PackageProject project, InstallerAnalysis reading)
    {
        if (reading.Kind != InstallerKind.Exe)
        {
            return null;
        }

        if (!project.RemediationOnly
            && reading is { Entry.RegistersForAccount: true, InstallsForOneUser: false }
            && (project.Files.FirstOrDefault(f => ReferenceEquals(f.Analysis, reading)) ?? InstallerSwitches.MainInstaller(project)) is { } file
            && project.Uninstall.Main.FirstOrDefault(s => s.Type == "exe" && InstallerSwitches.IsSameFile(s.Get("FilePath"), file)) is { } ownExe)
        {
            return ownExe;
        }

        if (InstallerSwitches.UninstallStep(project) is not { } step || step.Has("FilterScript"))
        {
            return null;
        }

        var name = project.App.Name;
        var made = new List<Step> { ProjectFactory.UninstallByName(reading, name) };
        if (reading.Reader < InstallerAnalysis.CurrentReader)
        {
            made.Add(ProjectFactory.UninstallByName(reading, name, reading.Reader));
        }

        return made.Any(m => SameName(m, step) && Same(m, step, "NameMatch") && Same(m, step, "ApplicationType") && SameCode(m, step)) ? step : null;
    }

    /// <summary>
    /// Makes an untouched step what a new package gets for <paramref name="file"/> as it's read now. Conditions, notes and
    /// what happens after a failure stay. Returns true when anything changed.
    /// </summary>
    /// <param name="earlier">What was known about the installer before, for its switches.</param>
    /// <param name="keepSwitches">True for another release of the app, whose switches someone has to review.</param>
    public static bool Follow(PackageProject project, Step step, PackageFile file, InstallerAnalysis earlier, bool keepSwitches)
    {
        var steps = project.Uninstall.Main;
        var index = steps.IndexOf(step);
        if (index < 0 || file.Analysis is not { } reading)
        {
            return false;
        }

        // A remediation without a package has no installer on the device to run.
        var next = project.RemediationOnly ? ProjectFactory.UninstallByName(reading, project.App.Name) : ProjectFactory.UninstallStepFor(file, reading, project.App.Name);
        // The switches are only Packwright's own when the install still uses the same suggestion, the first one. Someone who
        // chose another suggestion chose its uninstall switches too.
        var first = earlier.SwitchCandidates.FirstOrDefault();
        var install = InstallerSwitches.InstallStep(project, file)?.Get("ArgumentList").Trim();
        var own = first is not null && first.Uninstall.Trim() == step.Get("ArgumentList").Trim()
            && (install is null || install == first.Install.Trim() || install == reading.SwitchCandidates.FirstOrDefault()?.Install.Trim());
        var takesNew = own && !keepSwitches;
        if (next.Type != step.Type)
        {
            // Both run an EXE, so its switches and exit codes mean the same.
            foreach (var field in StepCatalog.Find(next.Type)!.Fields.Where(f => f.Name is not ("FilePath" or "ArgumentList" or "Name" or "NameMatch" or "ProductCode" or "ApplicationType" or Wait) && step.Has(f.Name)))
            {
                next.Set(field.Name, step.Get(field.Name));
            }

            if (!takesNew && step.Has("ArgumentList") && !string.Equals(next.Get("ApplicationType"), "MSI", StringComparison.OrdinalIgnoreCase))
            {
                next.Set("ArgumentList", step.Get("ArgumentList"));
            }

            // The other step has one field for them.
            if (step.Has("AdditionalArgumentList") && !next.Has("AdditionalArgumentList")
                && !string.Equals(next.Get("ApplicationType"), "MSI", StringComparison.OrdinalIgnoreCase))
            {
                next.Set("ArgumentList", $"{next.Get("ArgumentList")} {step.Get("AdditionalArgumentList").Trim()}".Trim());
            }

            if (next.Type == "uninstall-app" && step.GetBool("WaitForChildProcesses"))
            {
                next.Set(Wait, null);
            }

            next.Enabled = step.Enabled;
            next.Note = step.Note;
            next.Condition = step.Condition.Clone();
            next.ContinueOnError = step.ContinueOnError;
            next.RetryCount = step.RetryCount;
            next.RetryDelaySeconds = step.RetryDelaySeconds;
            steps[index] = next;
            return true;
        }

        var before = Text(step);
        if (step.Type == "exe")
        {
            step.Set("FilePath", next.Get("FilePath"));
            if (takesNew)
            {
                step.Set("ArgumentList", next.Get("ArgumentList"));
            }

            return Text(step) != before;
        }

        // msiexec's arguments mean nothing to an EXE uninstaller, and the other way round.
        var otherKind = !Same(step, next, "ApplicationType");
        if (otherKind || takesNew)
        {
            step.Set("ArgumentList", next.Get("ArgumentList"));
        }

        foreach (var field in new[] { "Name", "NameMatch", "ProductCode", "ApplicationType" })
        {
            step.Set(field, next.Get(field));
        }

        // Someone who turned the wait off has "false" here.
        if (!step.Has(Wait) && !step.GetBool("WaitForChildProcesses"))
        {
            step.Set(Wait, next.Get(Wait));
        }

        return Text(step) != before;
    }

    private static string Text(Step step) => string.Join('\n', step.Values.OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => $"{v.Key}={v.Value}"));

    private static bool Same(Step a, Step b, string field) => string.Equals(a.Get(field).Trim(), b.Get(field).Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool SameName(Step a, Step b)
    {
        static string Plain(Step s)
        {
            var raw = s.Get("Name").Trim();
            return Generation.Ps.ContainsVariable(raw) ? raw : Generation.Ps.UnescapeVariables(raw);
        }

        return string.Equals(Plain(a), Plain(b), StringComparison.OrdinalIgnoreCase);
    }

    private static bool SameCode(Step a, Step b) => Same(a, b, "ProductCode")
        || (Guid.TryParse(a.Get("ProductCode"), out var x) && Guid.TryParse(b.Get("ProductCode"), out var y) && x == y);
}
