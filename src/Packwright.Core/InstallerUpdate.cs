using Packwright.Core.Analysis;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Serialization;

namespace Packwright.Core;

/// <summary>A proposed edit. Nothing in the open project changes while the user reviews it.</summary>
public sealed class InstallerUpdate
{
    private InstallerUpdate(PackageProject updated) => Updated = updated;

    public PackageProject Updated { get; }
    public List<InstallerChange> Changes { get; } = [];
    public List<string> Warnings { get; } = [];
    public int StepsChanged { get; private set; }
    public int RulesChanged { get; private set; }
    public bool HasWarnings => Warnings.Count > 0;

    public static bool Supports(InstallerAnalysis? analysis) =>
        analysis?.Kind is InstallerKind.Msi or InstallerKind.Exe or InstallerKind.Msix or InstallerKind.Msp;

    public static InstallerUpdate Preview(PackageProject current, string path, InstallerAnalysis fresh)
    {
        var project = ProjectSerializer.Snapshot(current);
        var file = InstallerSwitches.MainInstaller(project);
        if (file?.Analysis is not { } old || !Supports(old) || old.Kind != fresh.Kind)
        {
            throw new InvalidOperationException("Choose the same installer type. Start a new package to switch formats.");
        }

        CheckIdentity(old, fresh);
        var update = new InstallerUpdate(project);
        var previousTarget = file.RelativeTarget;
        var oldName = file.FileName;
        var oldPath = project.ResolvePath(file.SourcePath);
        var wasDefault = DetectionSuggestions.HasDefaultRule(project);
        file.SourcePath = path;
        if (project.Files.Any(f => f != file && f.Folder == file.Folder && Same(f.RelativeTarget, file.RelativeTarget)))
        {
            throw new InvalidOperationException($"Another item already uses {file.Folder}\\{file.RelativeTarget}. Check Package files first.");
        }

        file.Analysis = fresh;
        if (fresh.Kind == InstallerKind.Exe)
        {
            fresh.KeepSwitches = true;
        }

        // A legacy fingerprint has no content hash and cannot detect an in-place replacement.
        if (!ProjectFingerprint.TracksSources(project.Status.LastBuildFingerprint))
        {
            project.Status.LastBuildFingerprint = string.Empty;
        }

        update.Changes.Add(new("Installer", oldName, file.FileName));
        if (Same(oldName, file.FileName) && !Same(oldPath, project.ResolvePath(path)))
        {
            update.Changes.Add(new("Folder", Path.GetDirectoryName(oldPath) ?? "",
                Path.GetDirectoryName(project.ResolvePath(path)) ?? ""));
        }

        update.UpdateDetails(old, fresh);
        update.UpdateSteps(file, previousTarget, old);
        update.UpdateDetection(old, file, wasDefault, current.App.Version);
        return update;
    }

    private static void CheckIdentity(InstallerAnalysis old, InstallerAnalysis fresh)
    {
        if (fresh.FileSize == 0 || fresh.Kind switch
        {
            InstallerKind.Msi => !DetectionSuggestions.IsProductCode(fresh.ProductCode) || fresh.ProductVersion.Length == 0,
            InstallerKind.Msix => fresh.PackageIdentityName.Length == 0 || fresh.ProductVersion.Length == 0,
            InstallerKind.Exe => fresh.Framework == InstallerFramework.None || fresh.Architecture.Length == 0,
            InstallerKind.Msp => fresh.ProductCode.Length == 0,
            _ => true,
        })
        {
            throw new InvalidOperationException($"Couldn't read the installer details from {fresh.FileName}. Choose a complete installer.");
        }

        if (old.Kind == InstallerKind.Msi && Guid.TryParse(old.UpgradeCode, out var family)
            && Guid.TryParse(fresh.UpgradeCode, out var next) && family != next)
        {
            throw new InvalidOperationException("The MSI upgrade codes differ. Choose another release of this app or start a new package.");
        }

        if (old.Kind == InstallerKind.Msix && (!Same(old.PackageIdentityName, fresh.PackageIdentityName) || !Same(old.PackagePublisher, fresh.PackagePublisher)))
        {
            throw new InvalidOperationException("The MSIX package name or publisher differs. Choose another release of this app.");
        }

        if (old.Kind == InstallerKind.Exe && old.KnownApp.Length > 0 && fresh.KnownApp.Length > 0 && !Same(old.KnownApp, fresh.KnownApp))
        {
            throw new InvalidOperationException($"Packwright recognised {fresh.KnownApp}. Choose an installer for {old.KnownApp}.");
        }
    }

    private void UpdateDetails(InstallerAnalysis old, InstallerAnalysis fresh)
    {
        var app = Updated.App;
        static string Product(InstallerAnalysis a) => ProjectFactory.CleanProductName(a.BestName, "", a.BestVersion);
        if (!Same(Product(old), Product(fresh)) || !Same(old.BestPublisher, fresh.BestPublisher))
        {
            Changes.Add(new("Product", old.BestName, fresh.BestName));
            Changes.Add(new("Publisher", old.BestPublisher, fresh.BestPublisher));
            Warnings.Add("Check that this is the same app. The project keeps its name, publisher and uninstall filters.");
        }

        if (fresh.Kind == InstallerKind.Exe && old.Framework != fresh.Framework)
        {
            Changes.Add(new("Setup", old.FrameworkDisplayName, fresh.FrameworkDisplayName));
            Warnings.Add("The installer type has changed. Check the existing switches and install account before building.");
        }

        if (fresh.Kind == InstallerKind.Msi && old.AllUsers != fresh.AllUsers)
        {
            Warnings.Add("The MSI install scope has changed. Check the install account and ALLUSERS arguments.");
        }

        Changes.Add(new("Version", old.BestVersion, fresh.BestVersion));
        if (fresh.BestVersion.Length == 0)
        {
            Warnings.Add("No version was found. Check the app version and detection on Overview.");
        }
        else
        {
            if (Version.TryParse(old.BestVersion, out var previous) && Version.TryParse(fresh.BestVersion, out var selected) && selected < previous)
            {
                Warnings.Add("This installer is older than the current one.");
            }

            if (app.Version.Length == 0 || app.Version == old.BestVersion)
            {
                app.Version = fresh.BestVersion;
            }
            else if (app.Version != fresh.BestVersion)
            {
                Warnings.Add($"The project uses a custom version ({app.Version}). Change it on Overview if needed.");
            }
        }

        if (old.Kind == InstallerKind.Msi && !SameCode(old.ProductCode, fresh.ProductCode))
        {
            Changes.Add(new("Product code", old.ProductCode, fresh.ProductCode));
        }

        if (!Same(old.Architecture, fresh.Architecture))
        {
            Changes.Add(new("Architecture", old.Architecture, fresh.Architecture));
            var oldAppArch = Same(old.Architecture, "x86") ? "x64" : old.Architecture;
            if (old.Kind is InstallerKind.Msi or InstallerKind.Msix
                && (Same(app.Architecture, oldAppArch) || Same(app.Architecture, old.Architecture))
                && fresh.Architecture is "x86" or "x64" or "arm64")
            {
                var nextAppArch = Same(fresh.Architecture, "x86") ? "x64" : fresh.Architecture;
                ProjectLinks.Follow(Updated, nameof(AppInfo.Architecture), app.Architecture, nextAppArch);
                app.Architecture = nextAppArch;
            }

            Warnings.Add("Check the architecture requirement on Detection before building.");
        }
    }

    private void UpdateSteps(PackageFile file, string previousTarget, InstallerAnalysis old)
    {
        var fresh = file.Analysis!;
        var linkedInstall = false;
        var review = false;
        var newCode = old.Kind == InstallerKind.Msi && DetectionSuggestions.IsProductCode(old.ProductCode)
            && !SameCode(old.ProductCode, fresh.ProductCode);
        var newPath = !Same(previousTarget, file.RelativeTarget);
        bool MentionsOldTarget(string value) =>
            (newPath && previousTarget.Length > 0 && value.Replace('/', '\\').Contains(previousTarget, StringComparison.OrdinalIgnoreCase))
            || (newCode && value.Contains(old.ProductCode.Trim('{', '}'), StringComparison.OrdinalIgnoreCase));

        foreach (var (type, _, step) in Updated.AllSteps())
        {
            var field = step.Type switch
            {
                "msix-install" => "PackagePath",
                "new-mst" => "MsiPath",
                _ => "FilePath",
            };
            var linked = file.Folder == PackageFolder.Files
                && step.Type is "msi" or "msi-user" or "exe" or "exe-user" or "msix-install" or "msp" or "msp-user" or "new-mst"
                && Same(step.Get(field).Trim().Replace('/', '\\'), previousTarget);
            linkedInstall |= linked && step.Type != "new-mst" && type == DeploymentType.Install && step.Enabled;
            var changed = false;
            if (linked && previousTarget != file.RelativeTarget)
            {
                step.Set(field, file.RelativeTarget);
                changed = true;
            }

            // Pre-install removal of an earlier release must still target the earlier code.
            if (newCode && type is DeploymentType.Uninstall or DeploymentType.Repair
                && step.Type is "msi" or "msi-user" or "uninstall-app" && SameCode(step.Get("ProductCode"), old.ProductCode))
            {
                step.Set("ProductCode", fresh.ProductCode);
                changed = true;
            }

            if (changed)
            {
                StepsChanged++;
            }

            review |= step.Values.Any(v => !(linked && Same(v.Key, field)) && MentionsOldTarget(v.Value))
                || MentionsOldTarget(step.Condition.Value) || MentionsOldTarget(step.Condition.Value2);
        }

        if (!linkedInstall)
        {
            Warnings.Add("No enabled install step points directly to this installer. Check the install steps before building.");
        }

        if (review)
        {
            Warnings.Add("Some steps still mention the old filename or product code. Check these references before building.");
        }
    }

    private void UpdateDetection(InstallerAnalysis old, PackageFile file, bool wasDefault, string previousVersion)
    {
        var fresh = file.Analysis!;
        var rules = Updated.Detection.Rules;
        if (old.Kind == InstallerKind.Exe && wasDefault && rules[0].Kind == DetectionKind.Msi
            && DetectionSuggestions.Default(Updated, file) is { } fallback)
        {
            // An MSI code learned from winget or Sandbox belongs to the old EXE.
            rules[0] = fallback.Rule;
            RulesChanged++;
            Warnings.Add("Detection will use Installed apps until a product code is confirmed for this EXE.");
            return;
        }

        foreach (var rule in rules)
        {
            var changed = false;
            if (rule.Kind == DetectionKind.Msi)
            {
                if (old.Kind != InstallerKind.Msi || !SameCode(rule.ProductCode, old.ProductCode))
                {
                    if (old.Kind == InstallerKind.Exe)
                    {
                        Warnings.Add("Check the custom MSI product code against the new EXE.");
                    }

                    continue;
                }

                if (!SameCode(old.ProductCode, fresh.ProductCode))
                {
                    rule.ProductCode = fresh.ProductCode;
                    changed = true;
                }

                if (old.ProductVersion.Length > 0 && old.ProductVersion != fresh.ProductVersion)
                {
                    changed |= ProjectLinks.UpdateVersion(rule, old.ProductVersion, fresh.ProductVersion);
                }
            }
            else if (rule.Kind == DetectionKind.Script)
            {
                if (old.Kind == InstallerKind.Msix && rule.Script == DetectionScriptGenerator.MsixScript(old.PackageIdentityName, old.ProductVersion))
                {
                    rule.Script = DetectionScriptGenerator.MsixScript(fresh.PackageIdentityName, fresh.ProductVersion);
                    changed = old.ProductVersion != fresh.ProductVersion;
                }
                else
                {
                    Warnings.Add("Check the custom detection script for references to the previous version.");
                }
            }
            else
            {
                if (rule.Kind == DetectionKind.Registry
                    && old.Kind == InstallerKind.Msi
                    && DetectionSuggestions.IsProductCode(old.ProductCode)
                    && RegistryTarget.For(rule) is { IsValid: true, IsMachine: true } regTarget
                    && regTarget.ItemPath.StartsWith(RegistryTarget.Uninstall, StringComparison.OrdinalIgnoreCase)
                    && SameCode(regTarget.ItemPath[RegistryTarget.Uninstall.Length..], old.ProductCode))
                {
                    var freshCode = Guid.Parse(fresh.ProductCode.Trim()).ToString("B").ToUpperInvariant();
                    var use32Bit = fresh.Architecture.Length > 0 ? Same(fresh.Architecture, "x86") : regTarget.Is32Bit;
                    var nextPath = RegistryTarget.Parse(DetectionSuggestions.UninstallKey + freshCode, is32Bit: use32Bit).EditorPath;
                    if (rule.Path != nextPath || rule.Check32BitOn64System)
                    {
                        rule.Path = nextPath;
                        rule.Check32BitOn64System = false;
                        changed = true;
                    }

                    if (old.ProductVersion.Length > 0 && old.ProductVersion != fresh.ProductVersion)
                    {
                        changed |= ProjectLinks.UpdateVersion(rule, old.ProductVersion, fresh.ProductVersion);
                    }
                }

                if (previousVersion.Length > 0 && Updated.App.Version != previousVersion)
                {
                    changed |= ProjectLinks.UpdateVersion(rule, previousVersion, Updated.App.Version);
                }
            }

            if (changed)
            {
                RulesChanged++;
            }
        }
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool SameCode(string a, string b) => Guid.TryParse(a, out var x) && Guid.TryParse(b, out var y) && x == y;
}

public sealed record InstallerChange(string Label, string Before, string After)
{
    public string Current => string.IsNullOrWhiteSpace(Before) ? "Unknown" : Before;
    public string Selected => string.IsNullOrWhiteSpace(After) ? "Unknown" : After;
}
