using Packwright.Core.Analysis;
using Packwright.Core.Generation;
using Packwright.Core.Models;

namespace Packwright.Core.Validation;

/// <summary>
/// Checks the upgrade rules before a build: that each one says exactly which app and versions it's for, that nothing is
/// removed twice, and that Intune still finds the app afterwards. Also warns about EXE commands that repeat each other.
/// </summary>
internal static class UpgradeChecks
{
    public static void Validate(PackageProject project, List<ValidationIssue> issues)
    {
        RepeatedExeCommands(project, issues);
        if (!project.Upgrade.IsActive)
        {
            return;
        }

        var plan = UpgradePlan.For(project);
        if (plan.ChecksVersions)
        {
            CheckApp(project, plan, issues);
        }

        CheckLegacyApps(project, plan, issues);
        CheckDuplicateRemoval(project, plan, issues);
    }

    private static void Add(List<ValidationIssue> issues, IssueSeverity severity, string message, object? target = null) =>
        issues.Add(new(severity, IssueArea.Upgrade, message, Target: target));

    private static void CheckApp(PackageProject project, UpgradePlan plan, List<ValidationIssue> issues)
    {
        if (plan.InstallerKindHandlesVersions)
        {
            Add(issues, IssueSeverity.Error, "Windows compares the versions of MSIX packages and patches itself. Choose Let the installer handle it for older and newer versions.");
            return;
        }

        if (plan.App.UpgradeCodes.Count == 0 && plan.App.NamePattern.Length > 0 && plan.App.PublisherPattern.Length == 0)
        {
            Add(issues, IssueSeverity.Error, $"Enter the publisher on Overview. Without it, another company's {plan.App.Label} could match the upgrade rules.");
        }
        else if (!plan.App.CanIdentify)
        {
            Add(issues, IssueSeverity.Error, "Packwright can't tell which installed app is an earlier version of this one. Check the app's name on Overview.");
        }

        if (plan.App.Below.Length == 0)
        {
            Add(issues, IssueSeverity.Error, project.App.Version.Trim() is { Length: > 0 } version
                ? $"Upgrade rules compare versions, but Packwright can't tell which version Installed apps shows for {version}. Turn the rules off, run a full lifecycle test and turn them on again."
                : "Upgrade rules compare versions. Enter the app's version on Overview.");
        }
        else if (plan.VersionIsAssumed)
        {
            Add(issues, IssueSeverity.Warning, $"Installed apps may show another version than {plan.App.Below} for this EXE, and the same version could then look older or newer. Run a full lifecycle test to find out what it shows.");
        }

        if (plan.Newer == NewerVersionAction.Skip && MissesNewerVersions(project) is { } reason)
        {
            Add(issues, IssueSeverity.Warning, $"When the package leaves a newer version alone, Intune has to detect that version. {reason} Otherwise Intune reports a failure and tries again.");
        }
    }

    /// <summary>Why detection wouldn't find a newer version the package left alone. Null when it would, or when nothing says.</summary>
    private static string? MissesNewerVersions(PackageProject project)
    {
        foreach (var rule in project.Detection.Rules)
        {
            if (rule.RegistryMarkerId is not null)
            {
                return "The registry entry this package creates isn't there yet. Choose Installed apps entry on Detection.";
            }

            if (rule.Kind == DetectionKind.Msi)
            {
                return "The MSI product code on Detection usually changes with each version. Choose Installed apps entry instead.";
            }

            var comparesVersion = rule.Kind switch
            {
                DetectionKind.UninstallEntry => rule.MinimumVersion.Trim().Length > 0,
                DetectionKind.File => rule.FileType == FileDetectionType.Version,
                DetectionKind.Registry => rule.RegistryType is RegistryDetectionType.Version or RegistryDetectionType.String && rule.Value.Trim().Length > 0,
                _ => false,
            };
            if (comparesVersion && rule.Operator is not (ComparisonOperator.GreaterThanOrEqual or ComparisonOperator.GreaterThan or ComparisonOperator.NotEqual))
            {
                return $"The rule on Detection doesn't accept later versions: {rule.Summary}.";
            }
        }

        return null;
    }

    private static void CheckLegacyApps(PackageProject project, UpgradePlan plan, List<ValidationIssue> issues)
    {
        var ownCode = InstallerSwitches.MainInstaller(project)?.Analysis?.ProductCode;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in plan.LegacyApps)
        {
            var app = rule.Source!;
            var name = app.Name.Trim();
            void Error(string message) => Add(issues, IssueSeverity.Error, message, app);

            if (name.Length == 0 && app.ProductCode.Trim().Length == 0)
            {
                Error("Enter the name or the MSI product code of the app to replace, or remove its row.");
                continue;
            }

            if (app.ProductCode.Trim().Length > 0 && rule.ProductCodes.Count == 0)
            {
                Error($"'{app.ProductCode.Trim()}' isn't a valid MSI product code.");
                continue;
            }

            if (rule.ProductCodes.Count == 0)
            {
                if (name.Contains('*') || name.Contains('?'))
                {
                    Error($"Enter the name of '{name}' without * or ?, so it can only match one app. Packwright allows for version numbers.");
                    continue;
                }

                if (rule.NamePattern.Length == 0)
                {
                    Error($"The name '{name}' is too short to tell apps apart. Enter the MSI product code instead.");
                    continue;
                }

                if (rule.PublisherPattern.Length == 0)
                {
                    Error($"Enter the publisher of {name}, so another company's app with that name stays.");
                    continue;
                }
            }

            foreach (var (label, typed, read) in new[] { ("first", app.FromVersion, rule.From), ("last", app.BelowVersion, rule.Below) })
            {
                if (typed.Trim().Length > 0 && read.Length == 0)
                {
                    Error($"The {label} version for {rule.Label}, '{typed.Trim()}', must look like 1.2.3.");
                }
            }

            if (rule.From.Length > 0 && rule.Below.Length > 0 && UpgradePlan.Compare(rule.From, rule.Below) >= 0)
            {
                Error($"No version of {rule.Label} is {rule.From} or later and also older than {rule.Below}.");
            }

            // Every version of the app matches its own name, so this would remove the version the package installs too.
            if (rule.Matches(plan.App.Label, plan.App.Publisher) || rule.HasProductCode(ownCode))
            {
                Error($"{rule.Label} is the app in this package. Choose Uninstall older versions first instead of adding it here.");
            }

            if (!seen.Add(rule.ProductCodes.Count > 0 ? rule.ProductCodes[0] : $"{name}|{rule.PublisherPattern}|{rule.From}|{rule.Below}"))
            {
                Add(issues, IssueSeverity.Warning, $"{rule.Label} is listed more than once.", app);
            }
        }
    }

    private static void CheckDuplicateRemoval(PackageProject project, UpgradePlan plan, List<ValidationIssue> issues)
    {
        foreach (var (rule, name) in RemovedByIntuneToo(project, plan))
        {
            Add(issues, IssueSeverity.Warning,
                $"Intune already uninstalls {name} before this package runs, so the package doesn't have to. Turn off Uninstall it first under Build & test → Publish, or {(rule.IsApp ? "let the installer handle older versions" : $"remove {rule.Label} here")}.",
                rule.Source);
        }

        foreach (var step in project.Install.Pre.Where(s => s.Enabled))
        {
            var rule = plan.Rules.Where(r => !r.IsApp || plan.Older == OlderVersionAction.Remove).FirstOrDefault(r => Uninstalls(step, r));
            if (rule is not null)
            {
                Add(issues, IssueSeverity.Warning, $"A step before the install already uninstalls {rule.Label}. Remove that step or the upgrade rule, so it only happens once.", rule.Source);
            }
        }
    }

    /// <summary>The rules that remove an app Intune uninstalls first, going by what this project published before.</summary>
    internal static IEnumerable<(UpgradeRule Rule, string Name)> RemovedByIntuneToo(PackageProject project, UpgradePlan plan)
    {
        var publishing = project.Publishing;
        if (!publishing.SupersedePrevious || !publishing.UninstallPrevious)
        {
            yield break;
        }

        foreach (var published in publishing.PreviousVersions(project.Status.LastBuildId))
        {
            // Intune knows the app by the name it was published with, which has no publisher.
            var legacy = plan.LegacyApps.FirstOrDefault(r => UpgradeRule.IsMatch(r.NamePattern.Length > 0 ? r.NamePattern : "^$", published.DisplayName));
            if (legacy is not null)
            {
                yield return (legacy, published.Title);
                yield break;
            }

            if (plan.Older == OlderVersionAction.Remove)
            {
                yield return (plan.App, published.Title);
                yield break;
            }
        }
    }

    private static bool Uninstalls(Step step, UpgradeRule rule) => step.Type switch
    {
        "uninstall-app" => Ps.SplitList(step.Get("Name")).Any(n => rule.NamePattern.Length > 0 && UpgradeRule.IsMatch(rule.NamePattern, Analysis.InstalledAppNames.Sample(n)))
            || Ps.SplitCsv(step.Get("ProductCode")).Any(rule.HasProductCode),
        "msi" or "msi-user" => step.Get("Action") == "Uninstall" && rule.HasProductCode(step.Get("ProductCode")),
        _ => false,
    };

    // ------------------------------------------------------------------ repeated commands

    /// <summary>
    /// Warns when two deployments run the same program with the same arguments, such as an uninstall that starts the
    /// installer again. Without any arguments, both usually open the same setup window.
    /// </summary>
    private static void RepeatedExeCommands(PackageProject project, List<ValidationIssue> issues)
    {
        var commands = project.AllSteps()
            .Where(s => s.Step is { Enabled: true, Type: "exe" or "exe-user" } && !s.Step.Condition.IsActive && s.Step.Has("FilePath"))
            .Select(s => (s.Type, s.Step, Key: CommandKey(project, s.Step)))
            .ToList();
        foreach (var command in commands.Where(c => c.Type != DeploymentType.Install))
        {
            var first = commands.FirstOrDefault(c => c.Type == DeploymentType.Install && c.Key == command.Key);
            if (first.Step is null)
            {
                continue;
            }

            var file = Path.GetFileName(command.Step.Get("FilePath").Trim().Replace('/', '\\'));
            var arguments = command.Step.Get("ArgumentList").Trim();
            var uninstall = command.Type == DeploymentType.Uninstall;
            var what = uninstall ? "Uninstall" : "Repair";
            issues.Add(new(IssueSeverity.Warning, uninstall ? IssueArea.Uninstall : IssueArea.Repair, arguments.Length == 0
                ? $"Install and {what} both run {file} without any arguments, so both may only open its setup window. Enter the vendor's silent switches for each."
                : $"Install and {what} both run {file} {arguments}, so {(uninstall ? "uninstalling would install the app again" : "a repair only repeats the install")}. Enter the vendor's {what.ToLowerInvariant()} switches.",
                command.Step));
        }
    }

    /// <summary>The program and arguments a step ends up running, whichever way its path is written.</summary>
    private static (string File, string Arguments) CommandKey(PackageProject project, Step step)
    {
        const string filesFolder = @"$($adtSession.DirFiles)\";
        var path = step.Get("FilePath").Trim().Trim('"').Replace('/', '\\');
        if (path.StartsWith(filesFolder, StringComparison.OrdinalIgnoreCase))
        {
            path = path[filesFolder.Length..];
        }

        if (path.StartsWith(@".\", StringComparison.Ordinal))
        {
            path = path[2..];
        }

        var file = project.Files.FirstOrDefault(f => f.Folder == PackageFolder.Files && InstallerSwitches.IsSameFile(path, f));
        var arguments = string.Join(' ', step.Get("ArgumentList").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return ((file?.RelativeTarget ?? path).ToUpperInvariant(), arguments.ToUpperInvariant());
    }
}
