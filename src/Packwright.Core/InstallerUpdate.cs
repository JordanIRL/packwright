using System.Text.RegularExpressions;
using Packwright.Core.Analysis;
using Packwright.Core.Generation;
using Packwright.Core.Models;
using Packwright.Core.Serialization;

namespace Packwright.Core;

/// <summary>A proposed edit. Nothing in the open project changes while the user reviews it.</summary>
public sealed partial class InstallerUpdate
{
    private InstallerUpdate(PackageProject updated) => Updated = updated;

    public PackageProject Updated { get; }
    public List<InstallerChange> Changes { get; } = [];
    public List<string> Warnings { get; } = [];
    public int StepsChanged { get; private set; }
    public int RulesChanged { get; private set; }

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
        var filledIn = project.Detection.Rules.Where(r => wasDefault || DetectionSuggestions.IsFilledIn(project, r)).ToHashSet();
        var oldEntry = DetectionSuggestions.Create(project, DetectionKind.UninstallEntry).Rule;
        var uninstall = UninstallDefaults.FindUntouched(project, old);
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
        if (ProjectFactory.FollowIcon(project, file, fresh))
        {
            update.Changes.Add(new("App icon", "Icon in use", "New icon"));
        }

        update.UpdateSteps(file, previousTarget, old, uninstall);
        ProjectFactory.AddExitCodes(project, fresh, old);
        update.UpdateDetection(old, file, wasDefault, filledIn, oldEntry, current.App.Version);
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

        // Another release of Packwright can read the same app's name and publisher differently. The file's own details, or an
        // MSIX's identity, still say whether it's the same app.
        var alike = old.Reader != fresh.Reader && (old.Kind == InstallerKind.Msix
            || (old.FileDescription.Length > 0 && Same(old.FileDescription, fresh.FileDescription) && Same(old.CompanyName, fresh.CompanyName)));
        if (!alike && (!Same(Product(old), Product(fresh)) || !Same(old.BestPublisher, fresh.BestPublisher)))
        {
            Changes.Add(new("Product", old.BestName, fresh.BestName));
            Changes.Add(new("Publisher", old.BestPublisher, fresh.BestPublisher));
            Warnings.Add("Check that this is the same app. The project keeps its name and publisher.");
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
            // Earlier releases took a bundle's own version, such as 3001.25.3551.0, for the app's.
            var numbered = old.BundleVersion is null && fresh.BundleVersion is not null ? fresh.ProvisionedVersion : fresh.BestVersion;

            // Another release of Packwright can have read the version from somewhere else in an EXE. What Windows shows for
            // the file is the same for both.
            var earlier = old.BestVersion;
            if (old.Kind == InstallerKind.Exe && old.Reader != fresh.Reader)
            {
                (earlier, numbered) = (old.FileVersion, fresh.FileVersion);
            }

            if (Version.TryParse(earlier, out var previous) && Version.TryParse(numbered, out var selected) && selected < previous)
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

        if (old.Kind is InstallerKind.Msi or InstallerKind.Exe && CodeOf(old).Length > 0 && !SameCode(CodeOf(old), CodeOf(fresh)))
        {
            Changes.Add(new("Product code", CodeOf(old), CodeOf(fresh)));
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

    /// <summary>The app's product code: an MSI's own, or the one an EXE says its MSI has, as Adobe Reader's does.</summary>
    private static string CodeOf(InstallerAnalysis a) => a.Kind == InstallerKind.Msi ? a.ProductCode
        : a.Entry is { WindowsInstaller: true } entry ? entry.Key : string.Empty;

    /// <param name="uninstall">The uninstall step nobody changed after Packwright filled it in for the old installer.</param>
    private void UpdateSteps(PackageFile file, string previousTarget, InstallerAnalysis old, Step? uninstall)
    {
        var fresh = file.Analysis!;

        // It looks for the app by name, and that can hold the old version: Python 3.13 or .NET 8.0.
        if (uninstall is not null && UninstallDefaults.Follow(Updated, uninstall, file, old, keepSwitches: true))
        {
            StepsChanged++;
        }

        foreach (var step in Updated.Uninstall.Main.Concat(Updated.Uninstall.Post).Where(s => s.Enabled && s.Type == "uninstall-app" && NamesOldVersion(s.Get("Name"), old, fresh)))
        {
            Warnings.Add($"The uninstall still looks for {step.Get("Name").ReplaceLineEndings(", ").Trim()}, which names the old version. Check it under Deployment → Uninstall.");
        }

        var linkedInstall = false;
        var review = false;
        var (oldCode, freshCode) = (CodeOf(old), CodeOf(fresh));
        var newCode = DetectionSuggestions.IsProductCode(oldCode) && !SameCode(oldCode, freshCode)
            && (old.Kind == InstallerKind.Msi || DetectionSuggestions.IsProductCode(freshCode));
        var newPath = !Same(previousTarget, file.RelativeTarget);
        bool MentionsOldTarget(string value) =>
            (newPath && previousTarget.Length > 0 && value.Replace('/', '\\').Contains(previousTarget, StringComparison.OrdinalIgnoreCase))
            || (newCode && value.Contains(oldCode.Trim('{', '}'), StringComparison.OrdinalIgnoreCase));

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
                && InstallerSwitches.IsSameTarget(step.Get(field), previousTarget);
            linkedInstall |= file.Folder == PackageFolder.Files
                && step.Type is "msi" or "msi-user" or "exe" or "exe-user" or "msix-install" or "msp" or "msp-user"
                && type == DeploymentType.Install && step.Enabled
                && (linked || InstallerSwitches.IsSameFile(step.Get(field), file));
            var changed = false;
            if (linked && previousTarget != file.RelativeTarget)
            {
                step.Set(field, Ps.EscapeVariables(file.RelativeTarget));
                changed = true;
            }

            // Pre-install removal of an earlier release must still target the earlier code.
            if (newCode && type is DeploymentType.Uninstall or DeploymentType.Repair
                && step.Type is "msi" or "msi-user" or "uninstall-app" && SameCode(step.Get("ProductCode"), oldCode))
            {
                step.Set("ProductCode", freshCode);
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

    private static bool NamesOldVersion(string name, InstallerAnalysis old, InstallerAnalysis fresh)
    {
        var whole = old.BestVersion.Trim();
        var parts = whole.Split('.');
        return whole.Contains('.') && whole != fresh.BestVersion.Trim()
            && new[] { whole, string.Join('.', parts.Take(3)) }.Distinct().Any(v => v.Contains('.')
                && Regex.IsMatch(name, $@"(?<![\d.]){Regex.Escape(v)}(?![\d.]*\d)") && !(fresh.BestVersion + ".").StartsWith(v + ".", StringComparison.Ordinal));
    }

    /// <param name="filledIn">The rules nobody changed after Packwright filled them in.</param>
    /// <param name="oldEntry">The Installed apps rule Packwright fills in for the old installer.</param>
    private void UpdateDetection(InstallerAnalysis old, PackageFile file, bool wasDefault, HashSet<DetectionRule> filledIn, DetectionRule oldEntry, string previousVersion)
    {
        var fresh = file.Analysis!;
        var rules = Updated.Detection.Rules;
        if (old.Kind == InstallerKind.Exe && wasDefault && rules[0].Kind == DetectionKind.Msi
            && DetectionSuggestions.Default(Updated, file) is { } fallback)
        {
            // An MSI code learned from winget or Sandbox belongs to the old EXE.
            if (!DetectionSuggestions.SameRule(rules[0], fallback.Rule))
            {
                rules[0] = fallback.Rule;
                RulesChanged++;
            }

            if (fallback.Rule.Kind != DetectionKind.Msi)
            {
                Warnings.Add("Detection will use Installed apps until a product code is confirmed for this EXE.");
            }

            return;
        }

        var shown = DetectionSuggestions.ShownVersion(old);
        foreach (var rule in rules.ToList())
        {
            // What a Sandbox check saw, or a key the winget catalogue gave that is named after the app, is better than a
            // new guess. Those rules only follow the version below, apart from a script, which has to be written again.
            var tested = old.InstalledApp is not null;
            var keepsKey = filledIn.Contains(rule) && !tested && HasCatalogueName(rule, old);
            if (filledIn.Contains(rule) && !keepsKey && (!tested || rule.Kind == DetectionKind.Script)
                && FillInAgain(rule, file, old, tested ? oldEntry : null))
            {
                continue;
            }

            var changed = false;
            if (rule.Kind == DetectionKind.Msi)
            {
                if (old.Kind == InstallerKind.Msp)
                {
                    var oldTargets = old.PatchTargets is { Count: > 0 } ot ? ot : [old.ProductCode];
                    if (!oldTargets.Any(t => SameCode(rule.ProductCode, t)))
                    {
                        Warnings.Add("Check the custom MSI product code against the new patch.");
                        continue;
                    }

                    var freshTargets = fresh.PatchTargets is { Count: > 0 } ft ? ft : [fresh.ProductCode];
                    if (!freshTargets.Any(t => SameCode(rule.ProductCode, t)))
                    {
                        if (freshTargets is [var singleTarget] && DetectionSuggestions.IsProductCode(singleTarget))
                        {
                            rule.ProductCode = Guid.Parse(singleTarget.Trim()).ToString("B").ToUpperInvariant();
                            changed = true;
                        }
                        else
                        {
                            Warnings.Add("The new patch targets different MSI product codes. Check the detection rule before building.");
                        }
                    }

                    if (old.ProductVersion.Length > 0 && old.ProductVersion != fresh.ProductVersion)
                    {
                        if (DetectionRules.IsVersion(fresh.ProductVersion))
                        {
                            changed |= ProjectLinks.UpdateVersion(rule, old.ProductVersion, fresh.ProductVersion);
                        }
                        else if (ProjectLinks.HoldsVersion(rule, old.ProductVersion))
                        {
                            Warnings.Add($"Check the version in this detection rule, which stayed the same: {rule.Summary}.");
                        }
                    }

                    if (changed)
                    {
                        RulesChanged++;
                    }

                    continue;
                }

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
                if (old.Kind == InstallerKind.Msix && rule.Script == DetectionScriptGenerator.MsixScript(old.PackageIdentityName, old.ProvisionedVersion))
                {
                    rule.Script = DetectionScriptGenerator.MsixScript(fresh.PackageIdentityName, fresh.ProvisionedVersion);
                    changed = old.ProvisionedVersion != fresh.ProvisionedVersion;
                }
                else
                {
                    Warnings.Add("Check the custom detection script for references to the previous version.");
                }
            }
            else
            {
                var followed = false;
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
                        followed = ProjectLinks.UpdateVersion(rule, old.ProductVersion, fresh.ProductVersion);
                    }
                }

                // The MSI's own version, when the app's details give another one.
                if (rule.Kind == DetectionKind.UninstallEntry && old.Kind == InstallerKind.Msi && old.ProductVersion.Length > 0 && old.ProductVersion != fresh.ProductVersion)
                {
                    followed = ProjectLinks.UpdateVersion(rule, old.ProductVersion, fresh.ProductVersion);
                }

                var appChanged = previousVersion.Length > 0 && Updated.App.Version != previousVersion;
                var version = appChanged ? Updated.App.Version : fresh.BestVersion;
                var versionChanged = version.Length > 0 && old.BestVersion != fresh.BestVersion;
                if (versionChanged && old.Kind == InstallerKind.Exe && rule is { Kind: DetectionKind.Registry, RegistryMarkerId: null })
                {
                    changed |= FollowKey(rule, old, version);
                }

                // The rule may hold the version Installed apps showed for the old installer rather than the app's own.
                if (!followed && versionChanged && rule.Kind != DetectionKind.File && shown.Length > 0)
                {
                    followed = FollowShownVersion(rule, shown, old.BestVersion, version);
                }

                // A file's version isn't the one Installed apps shows, so a file rule always goes by the app's own.
                if (!followed && appChanged && (rule.Kind == DetectionKind.File || !ProjectLinks.HoldsVersion(rule, shown)))
                {
                    followed = ProjectLinks.UpdateVersion(rule, previousVersion, Updated.App.Version);
                }

                var holdsVersion = rule.Kind == DetectionKind.UninstallEntry ? rule.MinimumVersion.Trim().Length > 0
                    : rule.Kind == DetectionKind.File ? rule.FileType == FileDetectionType.Version
                    : rule.RegistryType == RegistryDetectionType.Version || (rule.RegistryType == RegistryDetectionType.String && Same(rule.Item, RegistryTarget.DisplayVersion));
                if (!followed && holdsVersion && old.BestVersion != fresh.BestVersion && !ProjectLinks.HoldsVersion(rule, Updated.App.Version))
                {
                    Warnings.Add($"Check the version in this detection rule, which stayed the same: {rule.Summary}.");
                }

                if (versionChanged && rule.Kind == DetectionKind.File && rule.RegistryMarkerId is null && DetectionSuggestions.NamesVersion($@"{rule.Path}\{rule.Item}"))
                {
                    Warnings.Add($@"The file rule for {rule.Path}\{rule.Item} names a version. Check the folder and file on a PC where the new one is installed.");
                }

                if (keepsKey)
                {
                    DetectionSuggestions.KeepForLookup(rule);
                }

                changed |= followed;
            }

            if (changed)
            {
                RulesChanged++;
            }
        }
    }

    /// <summary>True for a rule on the key the winget catalogue gave for the old installer, unless that is a product code.</summary>
    private static bool HasCatalogueName(DetectionRule rule, InstallerAnalysis old) =>
        rule.Kind == DetectionKind.Registry && old is { Kind: InstallerKind.Exe, Winget: { Found: true, ProductCode.Length: > 0 } w }
        && !DetectionSuggestions.IsCodeKey(w.ProductCode) && Same(KeyName(rule), w.ProductCode.Trim());

    private static string KeyName(DetectionRule rule) =>
        rule.Path.Trim().TrimEnd('\\') is var trimmed ? trimmed[(trimmed.LastIndexOf('\\') + 1)..] : string.Empty;

    /// <summary>
    /// Moves a version in the name of an EXE's Installed apps key to the new one. A product code there usually belongs to
    /// the old version, and nothing says what the new one is.
    /// </summary>
    private bool FollowKey(DetectionRule rule, InstallerAnalysis old, string version)
    {
        if (!RegistryTarget.For(rule).IsUninstallEntry)
        {
            return false;
        }

        var trimmedPath = rule.Path.Trim().TrimEnd('\\');
        var key = KeyName(rule);
        if (DetectionSuggestions.IsCodeKey(key))
        {
            Warnings.Add($"The registry key {key} is named after a product code, which usually changes with each version. Check it against the new installer.");
            return false;
        }

        var named = new[] { old.Winget?.Version, DetectionSuggestions.ShownVersion(old), old.BestVersion, DetectionRules.WithoutTrailingZeros(old.BestVersion) }
            .FirstOrDefault(v => DetectionRules.IsVersion(v) && key.Contains(v!.Trim(), StringComparison.OrdinalIgnoreCase))?.Trim();
        if (named is null && !DetectionSuggestions.NamesVersion(key))
        {
            return false;
        }

        if (named is null || DetectionSuggestions.NextShown(named, old.BestVersion, version) is not { } next)
        {
            Warnings.Add($"The registry key {key} names a version. Check it on a PC where the new one is installed.");
            return false;
        }

        rule.Path = trimmedPath[..^key.Length] + key.Replace(named, next, StringComparison.OrdinalIgnoreCase);
        Warnings.Add($"Detection now looks for the registry key {KeyName(rule)}, as the old one named the old version. Check it on a PC where the app is installed.");
        return true;
    }

    /// <summary>
    /// Moves a rule that holds what Installed apps showed for the old version to what it should show for the new one.
    /// False when it holds something else, or when nothing says what the app will show.
    /// </summary>
    private bool FollowShownVersion(DetectionRule rule, string shown, string itsVersion, string version)
    {
        if (DetectionRules.ComparesText(rule))
        {
            if (!ProjectLinks.HoldsVersion(rule, shown) || NextText(shown, itsVersion, version) is not { } text)
            {
                return false;
            }

            rule.Value = text;
            if (text != version)
            {
                Warnings.Add($"Detection now looks for the version text {text}. Check it on a PC where the app is installed.");
            }

            return true;
        }

        if (DetectionSuggestions.NextShown(shown, itsVersion, version) is not { } next
            || (rule.Kind == DetectionKind.Registry && !DetectionRules.IsVersion(next))
            || !(ProjectLinks.UpdateVersion(rule, shown, next)
                || (DetectionScriptGenerator.ReadVersion(shown) is { Length: > 0 } read && ProjectLinks.UpdateVersion(rule, read, next))))
        {
            return false;
        }

        // Only "this version or later" still finds an app that shows more of the version than its installer.
        if (rule.Operator != ComparisonOperator.GreaterThanOrEqual && DetectionRules.WithoutTrailingZeros(shown) != DetectionRules.WithoutTrailingZeros(itsVersion))
        {
            Warnings.Add($"Installed apps showed {shown} for version {itsVersion}, so check what it shows for the new one: {rule.Summary}.");
        }

        return true;
    }

    /// <summary>
    /// The text Installed apps should show for the new version. It's compared whole, so "v5.2 (x64)" has to become
    /// "v5.3 (x64)". Null when the text has another number, such as a build, that the new version may change.
    /// </summary>
    private static string? NextText(string shown, string itsVersion, string version)
    {
        var read = DetectionScriptGenerator.ReadVersion(shown);
        var named = read.Length > 0 ? read : itsVersion.Trim();
        var start = named.Length == 0 ? -1 : shown.IndexOf(named, StringComparison.Ordinal);
        if (start < 0 || DetectionSuggestions.NextShown(named, itsVersion, version) is not { } next)
        {
            return null;
        }

        string before = shown[..start], after = shown[(start + named.Length)..];
        return Architecture().Replace(before + after, string.Empty).Any(char.IsDigit) ? null : before + next + after;
    }

    [GeneratedRegex(@"\b(x64|x86|amd64|arm64|(32|64)[- ]?bit)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Architecture();

    /// <summary>
    /// Fills in a rule nobody changed from the new installer. The name, key and version the winget catalogue gave were
    /// for the old one, and a rule that matches what Packwright fills in can be improved by the next lookup.
    /// </summary>
    /// <param name="seen">The Installed apps rule for the name a Sandbox check saw, which stays the app's name.</param>
    private bool FillInAgain(DetectionRule rule, PackageFile file, InstallerAnalysis old, DetectionRule? seen)
    {
        // An MSI's rules follow its product code below, and so does the script for an MSIX.
        if (rule.Kind == DetectionKind.Msi || old.Kind == InstallerKind.Msix || (rule.Kind == DetectionKind.Registry && old.Kind == InstallerKind.Msi)
            || DetectionSuggestions.Create(Updated, rule.Kind, file) is not { IsFilled: true, Rule: var next })
        {
            return false;
        }

        // The old installer says how Installed apps numbers the app, which the new one doesn't know yet.
        var shown = old.Kind == InstallerKind.Exe && DetectionSuggestions.ShownVersion(file.Analysis!).Length == 0
            ? DetectionSuggestions.ShownVersion(old)
            : string.Empty;
        var fresh = file.Analysis!.BestVersion;
        if (rule.Kind is DetectionKind.UninstallEntry or DetectionKind.Script && fresh.Length > 0 && (shown.Length > 0 || seen is not null))
        {
            var entry = DetectionSuggestions.Create(Updated, DetectionKind.UninstallEntry, file).Rule;
            if (seen is not null)
            {
                entry.DisplayName = seen.DisplayName;
                entry.PublisherFilter = seen.PublisherFilter;
            }

            if (shown.Length > 0)
            {
                var numbered = DetectionSuggestions.NextShown(shown, old.BestVersion, fresh);
                entry.MinimumVersion = DetectionScriptGenerator.ReadVersion(numbered ?? shown);
                if (numbered is null && entry.MinimumVersion.Length > 0)
                {
                    Warnings.Add($"Detection still looks for version {entry.MinimumVersion} or later, as Installed apps numbers the app differently from its installer. Check what it shows for the new one.");
                }
            }

            var created = next;
            next = rule.Kind == DetectionKind.Script ? DetectionSuggestions.ScriptFor(Updated, entry) : entry;
            if (seen is null && !DetectionSuggestions.SameRule(created, next))
            {
                DetectionSuggestions.KeepForLookup(next);
            }
        }

        if (DetectionSuggestions.SameRule(rule, next))
        {
            return true;
        }

        var looksFor = rule.Kind == DetectionKind.Registry && !Same(rule.Path, next.Path) ? $"the registry key {next.Path}"
            : seen is null && (!Same(rule.DisplayName, next.DisplayName) || DetectionScriptGenerator.NameIn(rule.Script) != DetectionScriptGenerator.NameIn(next.Script))
                ? DetectionSuggestions.Create(Updated, DetectionKind.UninstallEntry, file).Rule.DisplayName
            : string.Empty;
        if (looksFor.Length > 0)
        {
            // Only EXE installers are looked up. An MSI says its own name.
            Warnings.Add(old.Kind == InstallerKind.Exe
                ? $"Detection will look for {looksFor} until the winget catalogue is checked for this installer."
                : $"Detection will look for {looksFor}, the name in the new installer.");
        }

        Updated.Detection.Rules[Updated.Detection.Rules.IndexOf(rule)] = next;
        RulesChanged++;
        return true;
    }
    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool SameCode(string a, string b) => Guid.TryParse(a, out var x) && Guid.TryParse(b, out var y) && x == y;
}

public sealed record InstallerChange(string Label, string Before, string After)
{
    public string Current => string.IsNullOrWhiteSpace(Before) ? "Unknown" : Before;
    public string Selected => string.IsNullOrWhiteSpace(After) ? "Unknown" : After;
}
