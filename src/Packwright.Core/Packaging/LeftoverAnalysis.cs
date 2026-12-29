using System.Text.RegularExpressions;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Models;

namespace Packwright.Core.Packaging;

/// <summary>How a group of leftovers came about, and what to do about it.</summary>
public enum LeftoverGroupKind
{
    /// <summary>The app's own files, settings, services or tasks that its uninstall didn't remove.</summary>
    LeftBehind,

    /// <summary>Other apps the install added that are still installed after the uninstall.</summary>
    StillInstalled,

    /// <summary>Shared runtimes the install added, kept on purpose because other apps use them.</summary>
    Kept,

    /// <summary>Changes Windows, the toolkit or the test made, which have nothing to do with the app.</summary>
    Ignored,
}

public enum LeftoverItemKind
{
    Folder,
    File,
    RegistryKey,
    Service,
    ScheduledTask,
    App,
}

/// <summary>One leftover, with everything inside it folded in.</summary>
public sealed class LeftoverItem
{
    public LeftoverItemKind Kind { get; init; }

    /// <summary>The path, key, service or app as people read it.</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>What it holds or why it's here, for example "6 items inside".</summary>
    public string Detail { get; set; } = string.Empty;

    /// <summary>True for a file or registry key in the user's profile.</summary>
    public bool PerUser { get; init; }
}

/// <summary>Leftovers that share a cause, with the steps that remove them.</summary>
public sealed class LeftoverGroup
{
    public LeftoverGroupKind Kind { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Explanation { get; init; } = string.Empty;
    public List<LeftoverItem> Items { get; } = [];

    /// <summary>Steps for Post-Uninstall that remove these leftovers. Empty when they should stay.</summary>
    public List<Step> Fix { get; } = [];

    /// <summary>The button that adds <see cref="Fix"/>, for example "Add the cleanup to the uninstall".</summary>
    public string FixLabel { get; init; } = string.Empty;

    /// <summary>What the fix does, in one sentence.</summary>
    public string FixDescription { get; init; } = string.Empty;

    public bool HasFix => Fix.Count > 0;
}

/// <summary>
/// Sorts what a test found after the uninstall: what the app left behind, other apps it installed that are still
/// there, shared runtimes kept on purpose, and changes Windows, the toolkit or the test made. Then suggests
/// toolkit steps that remove the real leftovers.
/// </summary>
public sealed partial class LeftoverAnalysis
{
    private LeftoverAnalysis()
    {
    }

    /// <summary>Every item the test listed, before sorting.</summary>
    public int Total { get; private set; }

    /// <summary>The groups worth showing, most important first. Ignored changes are in <see cref="Ignored"/>.</summary>
    public List<LeftoverGroup> Groups { get; } = [];

    public LeftoverGroup Ignored { get; private set; } = new();

    public string AppName { get; private set; } = string.Empty;

    public LeftoverGroup? Group(LeftoverGroupKind kind) => kind == LeftoverGroupKind.Ignored ? Ignored : Groups.FirstOrDefault(g => g.Kind == kind);

    public int LeftBehindCount => LeftBehind.Count();

    /// <summary>What the app left, without the plug-ins that are uninstalled with it.</summary>
    private IEnumerable<LeftoverItem> LeftBehind => Group(LeftoverGroupKind.LeftBehind)?.Items.Where(i => i.Kind != LeftoverItemKind.App) ?? [];

    /// <summary>The apps the install added that are still installed, with the step that uninstalls each.</summary>
    private readonly List<(AppInfoRecord App, Step Uninstall)> _stillInstalled = [];

    public IReadOnlyList<string> StillInstalledApps { get; private set; } = [];

    public IReadOnlyList<string> KeptApps { get; private set; } = [];

    /// <summary>
    /// What the package itself puts in Installed apps: the entries the install added and the uninstall removed,
    /// leaving out runtimes, hidden parts of bundles and entries Windows adds on its own.
    /// </summary>
    public IReadOnlyList<TestApp> RemovedApps { get; private set; } = [];

    /// <summary>True when something needs fixing: the app left things behind, or apps it added are still installed.</summary>
    public bool NeedsCleanup => LeftBehindCount > 0 || StillInstalledApps.Count > 0;

    /// <summary>One or two sentences that say what's left and whether that's a problem.</summary>
    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (LeftBehindCount > 0)
            {
                parts.Add(LeftBehindCount == 1 ? $"{AppName} leaves 1 thing behind" : $"{AppName} leaves {LeftBehindCount} things behind");
            }

            if (StillInstalledApps.Count > 0)
            {
                parts.Add(StillInstalledApps.Count == 1 ? "1 app it installed is still installed" : $"{StillInstalledApps.Count} apps it installed are still installed");
            }

            var text = parts.Count switch
            {
                0 => Total == 0 ? "Nothing is left behind." : "Nothing the app owns is left behind.",
                _ => Capitalize(InstallerOptions.List(parts)) + (LeftBehindCount + StillInstalledApps.Count == 1 ? ". The fix below removes it." : ". The fixes below remove them."),
            };

            if (KeptApps.Count > 0)
            {
                text += KeptApps.Count == 1
                    ? $" {KeptApps[0]} stays on purpose, as a shared runtime other apps use."
                    : $" {KeptApps.Count} shared runtimes it added stay on purpose, because other apps use them.";
            }

            if (Ignored.Items.Count > 0)
            {
                text += Ignored.Items.Count == 1
                    ? " 1 change Windows or the test made was ignored."
                    : $" {Ignored.Items.Count} changes Windows or the test made were ignored.";
            }

            return text;
        }
    }

    // ------------------------------------------------------------------ analysis

    /// <summary>"Contoso Agent" for the app Agent by Contoso Ltd; "Citrix Workspace" stays as it is.</summary>
    private static string DisplayName(string? appName, string? vendor, string reportName)
    {
        if (string.IsNullOrWhiteSpace(appName))
        {
            return string.IsNullOrWhiteSpace(reportName) ? "The app" : reportName.Trim();
        }

        var name = appName.Trim();
        var company = CompanyWords(vendor ?? string.Empty);
        return company.Count == 0 || name.Contains(company[0], StringComparison.OrdinalIgnoreCase) ? name : $"{string.Join(' ', company)} {name}";
    }

    /// <summary>Sorts the leftovers in <paramref name="report"/>.</summary>
    /// <param name="appName">The app's name, for example "Citrix Workspace". Defaults to the name in the report.</param>
    /// <param name="vendor">The app's vendor, used to spot folders and keys the vendor's other apps may share.</param>
    public static LeftoverAnalysis Analyze(TestReport report, string? appName = null, string? vendor = null)
    {
        var name = DisplayName(appName, vendor, report.AppName);
        var analysis = new LeftoverAnalysis { AppName = name, Total = report.Leftovers.Count };
        var apps = ReadApps(report);
        var hasFolderMarkers = report.Leftovers.Any(Entry.HasTrailingFolderMarker);
        var entries = report.Leftovers.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => Entry.Parse(l, hasFolderMarkers)).ToList();
        Entry.MarkFolders(entries);

        // 1. Changes that have nothing to do with the app.
        var ignored = new LeftoverGroup
        {
            Kind = LeftoverGroupKind.Ignored,
            Title = "Ignored",
            Explanation = "Windows, Microsoft Edge, the toolkit and the test change these on their own, or many apps share them, so they say nothing about the app.",
        };
        var kept = new List<Entry>();
        foreach (var entry in entries)
        {
            if (NoiseReason(entry) is { } reason)
            {
                ignored.Items.Add(new LeftoverItem { Kind = entry.Kind, Text = entry.Display, Detail = reason, PerUser = entry.PerUser });
            }
            else
            {
                kept.Add(entry);
            }
        }

        analysis.Ignored = ignored;

        // 2. Fold everything inside a new folder or key into it.
        var tops = Entry.Collapse(kept);

        // 3. Decide who owns each one.
        var mainTokens = Tokens(name).Concat(Tokens(vendor ?? string.Empty)).Concat(apps.Where(a => a.Removed && !a.Runtime).SelectMany(a => Tokens(a.Name))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var vendors = new VendorNames([vendor ?? string.Empty, .. apps.Where(a => !a.Runtime).Select(a => a.Publisher)], name, appName, report.AppName);
        var stillApps = apps.Where(a => !a.Removed && !a.Hidden && !a.Runtime && !a.Noise).ToList();
        var keptApps = apps.Where(a => !a.Removed && !a.Hidden && a.Runtime).ToList();
        var owned = new Dictionary<AppInfoRecord, List<Entry>>();
        var leftBehind = new List<Entry>();
        var unmatchedCache = new List<Entry>();
        foreach (var entry in tops)
        {
            // A runtime or another app that is still installed keeps what's its own; a hidden part of a bundle
            // counts for the runtime it belongs to.
            var owner = Owner(entry, apps, mainTokens);
            var holder = owner is null || owner.Removed
                ? null
                : owner.Hidden
                    ? keptApps.FirstOrDefault(a => owner.Family.Length > 0 && a.Family == owner.Family)
                    : owner.Runtime || stillApps.Contains(owner) ? owner : null;
            if (holder is not null)
            {
                owned.TryAdd(holder, []);
                owned[holder].Add(entry);
                continue;
            }

            if (entry.IsPackageCache && owner is not { Removed: true })
            {
                unmatchedCache.Add(entry);
                continue;
            }

            leftBehind.Add(entry);
        }

        if (keptApps.Count == 0 && stillApps.Count == 0)
        {
            leftBehind.AddRange(unmatchedCache);
            unmatchedCache.Clear();
        }

        analysis.StillInstalledApps = stillApps.Select(a => a.Name).ToList();
        analysis.RemovedApps = report.Checks.Any(c => c.Id == "uninstall-apps")
            ? apps.Where(a => a.Removed && !a.Hidden && !a.Runtime && !a.Noise)
                .Select(a => new TestApp
                {
                    Key = a.Key,
                    Path = a.Entry?.Path ?? string.Empty,
                    Name = a.Name,
                    Version = a.Version,
                    Publisher = a.Publisher,
                    InstallLocation = a.InstallLocation,
                    MainFile = a.Entry?.MainFile ?? string.Empty,
                    MainFileVersion = a.Entry?.MainFileVersion ?? string.Empty,
                    Msi = a.Msi,
                    Removed = true,
                })
                .ToList()
            : [];
        analysis.KeptApps = keptApps.Select(a => a.Name).ToList();

        // Contoso\Updater belongs to Contoso Updater while that's installed, so it stays when Contoso Agent goes.
        var ownNames = apps.Where(a => a.Removed).Select(a => a.Name).Append(name).ToList();
        foreach (var entry in leftBehind.Where(e => IsShared(e, vendors)).ToList())
        {
            foreach (var app in stillApps)
            {
                var own = entry.Children.Where(c => IsFolderOf(c, app, apps, ownNames)).ToList();
                if (own.Count == 0)
                {
                    continue;
                }

                entry.Children.RemoveAll(own.Contains);
                entry.Inside = Math.Max(0, entry.Inside - own.Sum(c => c.SubtreeCount));
                owned.TryAdd(app, []);
                owned[app].AddRange(own);
                if (entry.Children.Count == 0)
                {
                    leftBehind.Remove(entry);
                }
            }
        }

        LeftoverItem AppItem(AppInfoRecord app)
        {
            var with = owned.TryGetValue(app, out var files) ? $", with {Describe(files)}"
                : app.Folders.Count > 0 ? $", with files in {InstallerOptions.List(app.Folders.Take(2).ToList())}"
                : string.Empty;
            return new LeftoverItem { Kind = LeftoverItemKind.App, Text = app.Name, Detail = $"Still in Installed apps{with}" };
        }

        // Left behind by the app: the cleanup step. A plug-in with files in the folders it deletes would stay in Installed
        // apps without them, and a later install of the app wouldn't put them back, so it's uninstalled first.
        var plugIns = new List<AppInfoRecord>();
        if (leftBehind.Count > 0)
        {
            var cleanup = CleanupStep(leftBehind, vendors, name, report);
            plugIns = stillApps.Where(a => LosesFilesTo(cleanup, a)).ToList();
            var names = InstallerOptions.List(plugIns.Select(a => a.Name).ToList());
            var explanation = leftBehind.Any(e => e.PerUser)
                ? $"{name}'s uninstall finished, but these were still there. Some are in the user's profile, so the cleanup removes them from every profile on the PC."
                : $"{name}'s uninstall finished, but these were still there. Nothing else on a clean PC uses them, so the uninstall can delete them.";
            const string careful = "skips anything already gone, and a vendor folder or key other apps might share is only deleted once it's empty.";
            var group = new LeftoverGroup
            {
                Kind = LeftoverGroupKind.LeftBehind,
                Title = $"Left behind by {name}",
                Explanation = plugIns.Count switch
                {
                    0 => explanation,
                    1 => $"{explanation} {names} is still installed, and the cleanup can delete files it needs, so it's uninstalled first.",
                    _ => $"{explanation} {names} are still installed, and the cleanup can delete files they need, so they're uninstalled first.",
                },
                FixLabel = "Add the cleanup to the uninstall",
                FixDescription = plugIns.Count switch
                {
                    0 => $"Adds one Clean up leftovers step to Post-Uninstall. It {careful}",
                    1 => $"Adds a step that uninstalls {names} and one Clean up leftovers step to Post-Uninstall. The cleanup {careful}",
                    _ => $"Adds steps that uninstall {names} and one Clean up leftovers step to Post-Uninstall. The cleanup {careful}",
                },
            };
            foreach (var entry in Order(leftBehind))
            {
                group.Items.Add(entry.ToItem());
            }

            foreach (var app in plugIns)
            {
                group.Items.Add(AppItem(app));
                group.Fix.Add(UninstallStep(app, name, isWithCleanup: true));
            }

            group.Fix.Add(cleanup);
            analysis.Groups.Add(group);
        }

        analysis._stillInstalled.AddRange(stillApps.Select(a => (a, UninstallStep(a, name, isWithCleanup: true))));

        // Other apps the install added that are still installed.
        stillApps = stillApps.Except(plugIns).ToList();
        if (stillApps.Count > 0)
        {
            var group = new LeftoverGroup
            {
                Kind = LeftoverGroupKind.StillInstalled,
                Title = stillApps.Count == 1 ? $"Installed with {name}, still there" : $"Installed with {name}, still there ({stillApps.Count} apps)",
                Explanation = $"The install added {(stillApps.Count == 1 ? "this app" : "these apps")} too, but {name}'s uninstall doesn't remove {(stillApps.Count == 1 ? "it" : "them")}. Uninstalling {(stillApps.Count == 1 ? "it" : "them")} also removes {(stillApps.Count == 1 ? "its" : "their")} files.",
                FixLabel = stillApps.Count == 1 ? "Uninstall it too" : "Uninstall them too",
                FixDescription = stillApps.Count == 1
                    ? "Adds an Uninstall application step to Post-Uninstall."
                    : $"Adds {stillApps.Count} Uninstall application steps to Post-Uninstall.",
            };
            foreach (var app in stillApps)
            {
                group.Items.Add(AppItem(app));
                group.Fix.Add(UninstallStep(app, name));
            }

            analysis.Groups.Add(group);
        }

        // Shared runtimes, kept on purpose.
        if (keptApps.Count > 0 || unmatchedCache.Count > 0)
        {
            var group = new LeftoverGroup
            {
                Kind = LeftoverGroupKind.Kept,
                Title = "Shared runtimes, kept on purpose",
                Explanation = keptApps.Count == 1
                    ? $"{name} installed this runtime because it needs it. Other apps use it too, so uninstalls leave it in place, and so should yours. Windows keeps its setup files in Package Cache so it can be repaired or removed later."
                    : $"{name} installed these runtimes because it needs them. Other apps use them too, so uninstalls leave them in place, and so should yours. Windows keeps their setup files in Package Cache so they can be repaired or removed later.",
            };
            foreach (var app in keptApps)
            {
                var files = owned.TryGetValue(app, out var list) ? list : [];
                group.Items.Add(new LeftoverItem
                {
                    Kind = LeftoverItemKind.App,
                    Text = app.Name,
                    Detail = files.Count == 0 ? "Still in Installed apps" : $"Still in Installed apps, with {Describe(files)}",
                });
            }

            if (unmatchedCache.Count > 0)
            {
                group.Items.Add(new LeftoverItem
                {
                    Kind = LeftoverItemKind.Folder,
                    Text = @"C:\ProgramData\Package Cache",
                    Detail = unmatchedCache.Count == 1 ? "1 more setup folder for apps that are still installed" : $"{unmatchedCache.Count} more setup folders for apps that are still installed",
                });
            }

            analysis.Groups.Add(group);
        }

        return analysis;
    }

    /// <summary>The leftover check's line: what's left, in a few words, pointing to the details below it.</summary>
    public string CheckDetail
    {
        get
        {
            if (!NeedsCleanup)
            {
                return Summary;
            }

            var parts = new List<string>();
            if (LeftBehindCount > 0)
            {
                parts.Add(LeftBehindCount == 1 ? "1 thing is left behind" : $"{LeftBehindCount} things are left behind");
            }

            if (StillInstalledApps.Count > 0)
            {
                parts.Add(StillInstalledApps.Count == 1 ? "1 app the install added is still there" : $"{StillInstalledApps.Count} apps the install added are still there");
            }

            var ignored = Ignored.Items.Count + KeptApps.Count > 0 ? " Shared runtimes and changes Windows or the test made don't count." : string.Empty;
            return $"{Capitalize(InstallerOptions.List(parts))}. The section below shows what they are and how to remove them.{ignored}";
        }
    }

    /// <summary>
    /// Rewrites the leftover checks in plain words: shared runtimes kept on purpose and changes Windows or the test
    /// made don't count against the package.
    /// </summary>
    public static void Annotate(TestReport report)
    {
        var leftovers = report.Checks.FirstOrDefault(c => c.Id == "uninstall-leftovers");
        var apps = report.Checks.FirstOrDefault(c => c.Id == "uninstall-apps");
        if (leftovers is null && apps is null)
        {
            return;
        }

        var analysis = Analyze(report, "The app");
        if (leftovers is not null)
        {
            leftovers.Detail = analysis.CheckDetail;
            leftovers.Status = analysis.LeftBehindCount > 0 ? "warning" : "passed";
            leftovers.Title = analysis.LeftBehindCount > 0 ? "Uninstall leaves things behind" : "Uninstall leaves nothing behind";
        }

        // What came with the previous version counts the same way: changes Windows made say nothing about the app.
        if (report.Checks.FirstOrDefault(c => c.Id == "upgrade-leftovers") is { } old)
        {
            var previous = Analyze(new TestReport { AppName = report.AppName, Apps = report.Apps, Checks = report.Checks, Leftovers = report.PreviousLeftovers }, "The previous version")
                .LeftBehind.ToList();
            old.Status = previous.Count > 0 ? "warning" : "passed";
            old.Title = previous.Count > 0 ? "The previous version left things behind" : "Nothing is left of the previous version";
            old.Detail = previous.Count == 0 ? "Everything the previous version added is gone."
                : $"{(previous.Count == 1 ? "1 thing" : $"{previous.Count} things")} came with the previous version and stayed: {string.Join(", ", previous.Take(3).Select(i => i.Text))}{(previous.Count > 3 ? ", and more" : string.Empty)}.";
        }

        if (apps is not null && apps.Status != "passed")
        {
            var gone = report.Checks.FirstOrDefault(c => c.Id == "Uninstall-detect") is not { IsFailed: true };
            var kept = analysis.KeptApps.Count > 0 ? $" Kept on purpose, as shared runtimes: {string.Join(", ", analysis.KeptApps)}." : string.Empty;
            if (analysis.StillInstalledApps.Count == 0)
            {
                apps.Status = "passed";
                apps.Detail = $"Every app the install added is gone, apart from shared runtimes.{kept}";
            }
            else
            {
                apps.Status = gone ? "warning" : "failed";
                apps.Detail = $"Still listed: {string.Join(", ", analysis.StillInstalledApps)}. The install added {(analysis.StillInstalledApps.Count == 1 ? "it" : "them")}, but the uninstall doesn't remove {(analysis.StillInstalledApps.Count == 1 ? "it" : "them")}.{kept}";
            }
        }
    }

    // ------------------------------------------------------------------ applying fixes

    /// <summary>True when every step of the group's fix is already in the uninstall.</summary>
    public static bool IsApplied(LeftoverGroup group, PackageProject project)
        => group.HasFix && group.Fix.All(step => FindExisting(project, step) is not null);

    /// <summary>
    /// Adds the group's fix to Post-Uninstall: app uninstalls before any cleanup step, so their own files go first.
    /// Returns how many steps were added; steps already there aren't added twice.
    /// </summary>
    public static int Apply(LeftoverGroup group, PackageProject project)
    {
        var post = project.Uninstall.Post;
        var added = 0;
        foreach (var step in group.Fix)
        {
            if (FindExisting(project, step) is not null)
            {
                continue;
            }

            var copy = step.Clone();
            if (copy.Type == "uninstall-app")
            {
                var cleanup = post.ToList().FindIndex(s => s.Type == "remove-leftovers");
                if (cleanup >= 0)
                {
                    post.Insert(cleanup, copy);
                    added++;
                    continue;
                }
            }

            post.Add(copy);
            added++;
        }

        return added;
    }

    /// <summary>
    /// Adds what the app left behind to the uninstall's cleanup, as a test finishes: into the enabled cleanup step in
    /// Post-Uninstall, or as a new one, so a test after a rebuild only adds what's new. A plug-in that loses files to the
    /// cleanup is uninstalled before it, also when an earlier test added the cleanup. Other apps the install added stay a
    /// choice. Nothing is added when someone turned the cleanup step off. Returns how many folders, files, keys, services,
    /// tasks and plug-ins were added.
    /// </summary>
    public int ApplyLeftBehind(PackageProject project)
    {
        var post = project.Uninstall.Post;
        if (post.Any(s => s.Type == CleanupType && !s.Enabled))
        {
            return 0;
        }

        var added = 0;
        foreach (var step in Group(LeftoverGroupKind.LeftBehind)?.Fix.Where(s => s.Type == CleanupType) ?? [])
        {
            var cleanup = post.FirstOrDefault(s => s.Type == CleanupType);
            if (cleanup is null)
            {
                if (Apply(new LeftoverGroup { Fix = { step } }, project) > 0)
                {
                    added += step.Values.Values.Sum(v => Generation.Ps.SplitList(v).Count());
                }

                continue;
            }

            foreach (var (key, value) in step.Values)
            {
                var lines = Generation.Ps.SplitList(cleanup.Get(key)).ToList();
                var fresh = Generation.Ps.SplitList(value).Where(l => !lines.Contains(l, StringComparer.OrdinalIgnoreCase)).ToList();
                if (fresh.Count > 0)
                {
                    cleanup.Set(key, string.Join("\n", lines.Concat(fresh)));
                    added += fresh.Count;
                }
            }
        }

        if (post.FirstOrDefault(s => s.Type == CleanupType) is { } inProject)
        {
            foreach (var (app, uninstall) in _stillInstalled.Where(a => LosesFilesTo(inProject, a.App)))
            {
                added += Apply(new LeftoverGroup { Fix = { uninstall } }, project);
            }
        }

        return added;
    }

    /// <summary>
    /// The cleanup deletes files of this app. Windows Installer's records or its install folder can show that. Some plug-ins
    /// copy a file into the app's folder without a record, as Zoom's does for Citrix Workspace, so for those the name is enough.
    /// </summary>
    private static bool LosesFilesTo(Step cleanup, AppInfoRecord app)
    {
        var folders = Generation.Ps.SplitList(cleanup.Get("Folders")).Select(f => ToolkitFolder(f.Trim().Replace('/', '\\').TrimEnd('\\'))).ToList();
        var files = Generation.Ps.SplitList(cleanup.Get("Files")).Select(f => ToolkitFolder(f.Trim().Replace('/', '\\'))).ToList();
        return app.Folders.Append(app.InstallLocation).Select(p => p.Trim().TrimEnd('\\')).Where(p => p.Length > 3).Select(p => ToolkitFolder(Generation.Ps.EscapeVariables(p)))
                .Any(p => folders.Any(f => IsInside(p, f)) || files.Any(f => f.LastIndexOf('\\') is > 0 and var cut && f[..cut].Equals(p, StringComparison.OrdinalIgnoreCase)))
            || (PlugIn().IsMatch(app.Name) && folders.Any(f => f.StartsWith("$envProgramFiles", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// The plug-ins the project's installer can add that the uninstall says nothing about, while its cleanup deletes files
    /// they need. A step that's turned off is a choice, so its plug-in isn't one of these.
    /// </summary>
    public static IReadOnlyList<KnownPlugIn> MissingPlugIns(Step cleanup, PackageProject project)
    {
        if (cleanup.Type != CleanupType
            || !Generation.Ps.SplitList(cleanup.Get("Folders")).Any(f => ToolkitFolder(f.Trim().Replace('/', '\\')).StartsWith("$envProgramFiles", StringComparison.OrdinalIgnoreCase)))
        {
            return [];
        }

        var known = KnownInstallers.FindFor(project, InstallerSwitches.MainInstaller(project)?.Analysis);
        return known?.PlugIns.Where(p => FindExisting(project, UninstallStep(p, known.App)) is null).ToList() ?? [];
    }

    /// <summary>Uninstalls <see cref="MissingPlugIns"/> right before the cleanup that deletes files they need.</summary>
    public static void AddMissingPlugIns(Step cleanup, PackageProject project)
    {
        var phase = new[] { project.Uninstall.Pre, project.Uninstall.Main, project.Uninstall.Post }.FirstOrDefault(p => p.Contains(cleanup));
        var app = KnownInstallers.FindFor(project, InstallerSwitches.MainInstaller(project)?.Analysis)?.App ?? project.App.Name;
        foreach (var plugIn in MissingPlugIns(cleanup, project))
        {
            phase?.Insert(phase.IndexOf(cleanup), UninstallStep(plugIn, app));
        }
    }

    private static Step UninstallStep(KnownPlugIn plugIn, string appName)
    {
        var step = StepCatalog.Create("uninstall-app", new Dictionary<string, string>
        {
            ["Name"] = Generation.Ps.EscapeVariables(plugIn.Name), ["NameMatch"] = "Exact", ["ApplicationType"] = "MSI",
        });
        step.Note = $"{appName} can install this, but its own uninstall leaves it. PCs without it skip this step."
            + (plugIn.AlsoUsedBy.Length > 0 ? $" {plugIn.AlsoUsedBy} can use it too, so turn this step off if people need it there." : string.Empty);
        step.ContinueOnError = true;
        return step;
    }

    private static bool IsInside(string path, string folder) =>
        path.Equals(folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The folder or key is this app's own: it's where the app is installed, or it's called like it. Not when an app that
    /// the uninstall removed is in there or has that name too.
    /// </summary>
    private static bool IsFolderOf(Entry entry, AppInfoRecord app, List<AppInfoRecord> apps, List<string> removedNames)
    {
        if (entry.Kind is not (LeftoverItemKind.Folder or LeftoverItemKind.RegistryKey)
            || apps.Any(a => a.Removed && a.InstallLocation.Length > 3 && IsInside(a.InstallLocation, entry.Path)))
        {
            return false;
        }

        var words = Words(entry.Name);
        bool IsNamedLike(string name) => words.Count > 0 && words.All(w => Words(name).Contains(w, StringComparer.OrdinalIgnoreCase));
        return (app.InstallLocation.Length > 3 && IsInside(entry.Path, app.InstallLocation))
            || (IsNamedLike(app.Name) && !removedNames.Any(IsNamedLike));
    }

    private const string CleanupType = "remove-leftovers";

    private static Step? FindExisting(PackageProject project, Step step)
    {
        foreach (var (type, _, existing) in project.AllSteps())
        {
            if (type != DeploymentType.Uninstall || existing.Type != step.Type)
            {
                continue;
            }

            if (step.Type == "uninstall-app")
            {
                var names = Lines(existing.Get("Name"));
                if (Lines(step.Get("Name")).All(n => names.Contains(n, StringComparer.OrdinalIgnoreCase)))
                {
                    return existing;
                }

                continue;
            }

            if (step.Values.All(kv => SameLines(existing.Get(kv.Key), kv.Value)))
            {
                return existing;
            }
        }

        return null;

        static List<string> Lines(string value) => Generation.Ps.SplitList(value).ToList();

        static bool SameLines(string have, string want)
        {
            var existing = Generation.Ps.SplitList(have).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return Generation.Ps.SplitList(want).All(existing.Contains);
        }
    }

    // ------------------------------------------------------------------ steps

    /// <summary>
    /// A folder or key named after the vendor, such as Program Files\Citrix, can hold the vendor's other apps on a real PC,
    /// even when it's empty in the sandbox. What the app left in it is deleted one by one, and the folder or key itself only
    /// once it's empty.
    /// </summary>
    private static bool IsShared(Entry entry, VendorNames vendors) =>
        entry.Kind is LeftoverItemKind.Folder or LeftoverItemKind.RegistryKey && vendors.IsNameOf(entry.Name) && !vendors.IsOnlyTheApps(entry.Name);

    private static Step CleanupStep(List<Entry> leftBehind, VendorNames vendors, string appName, TestReport report)
    {
        var folders = new List<string>();
        var files = new List<string>();
        var keys = new List<string>();
        var emptyFolders = new List<string>();
        var emptyKeys = new List<string>();
        var services = new List<string>();
        var tasks = new List<string>();
        var profilePaths = new List<string>();
        var userKeys = new List<string>();
        var emptyProfilePaths = new List<string>();
        var emptyUserKeys = new List<string>();
        var childlessKeys = new List<string>();
        var childlessUserKeys = new List<string>();

        foreach (var entry in Order(leftBehind))
        {
            var isShared = IsShared(entry, vendors);
            switch (entry.Kind)
            {
                case LeftoverItemKind.Service:
                    services.Add(Generation.Ps.EscapeVariables(entry.Path));
                    break;
                case LeftoverItemKind.ScheduledTask:
                    tasks.Add(Generation.Ps.EscapeVariables(entry.Path));
                    break;
                case LeftoverItemKind.RegistryKey when isShared && entry.Children.Count == 0:
                    // The app may have left values in it, which the test doesn't see. Other apps have keys of their own in there.
                    (entry.PerUser ? childlessUserKeys : childlessKeys).Add(entry.ToolkitPath);
                    break;
                case LeftoverItemKind.RegistryKey when entry.PerUser && isShared:
                    userKeys.AddRange(entry.Children.Select(c => c.ToolkitPath));
                    emptyUserKeys.Add(entry.ToolkitPath);
                    break;
                case LeftoverItemKind.RegistryKey when entry.PerUser:
                    userKeys.Add(entry.ToolkitPath);
                    break;
                case LeftoverItemKind.RegistryKey when isShared:
                    keys.AddRange(entry.Children.Select(c => c.ToolkitPath));
                    emptyKeys.Add(entry.ToolkitPath);
                    break;
                case LeftoverItemKind.RegistryKey:
                    keys.Add(entry.ToolkitPath);
                    break;
                case LeftoverItemKind.Folder when entry.PerUser && isShared:
                    profilePaths.AddRange(entry.Children.Select(c => c.ToolkitProfilePath));
                    emptyProfilePaths.Add(entry.ToolkitProfilePath);
                    break;
                case LeftoverItemKind.Folder or LeftoverItemKind.File when entry.PerUser:
                    profilePaths.Add(entry.ToolkitProfilePath);
                    break;
                case LeftoverItemKind.Folder when isShared:
                    foreach (var child in entry.Children)
                    {
                        (child.Kind == LeftoverItemKind.File ? files : folders).Add(child.ToolkitPath);
                    }

                    emptyFolders.Add(entry.ToolkitPath);
                    break;
                case LeftoverItemKind.Folder:
                    folders.Add(entry.ToolkitPath);
                    break;
                default:
                    files.Add(entry.ToolkitPath);
                    break;
            }
        }

        var values = new Dictionary<string, string>();
        void Put(string key, List<string> list)
        {
            var distinct = list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (distinct.Count > 0)
            {
                values[key] = string.Join("\n", distinct);
            }
        }

        Put("Folders", folders);
        Put("Files", files);
        Put("RegistryKeys", keys);
        Put("ProfilePaths", profilePaths);
        Put("UserKeys", userKeys);
        Put("EmptyFolders", emptyFolders);
        Put("EmptyKeys", emptyKeys);
        Put("EmptyProfilePaths", emptyProfilePaths);
        Put("EmptyUserKeys", emptyUserKeys);
        Put("ChildlessKeys", childlessKeys);
        Put("ChildlessUserKeys", childlessUserKeys);
        Put("Services", services);
        Put("Tasks", tasks);

        var step = StepCatalog.Create("remove-leftovers", values);
        step.Note = $"{appName}'s uninstall leaves these behind (found by the {report.Title.ToLowerInvariant()} test).";
        step.ContinueOnError = true;
        return step;
    }

    private static Step UninstallStep(AppInfoRecord app, string appName, bool isWithCleanup = false)
    {
        var values = new Dictionary<string, string> { ["Name"] = Generation.Ps.EscapeVariables(app.Name), ["NameMatch"] = "Exact" };
        if (app.Msi is true)
        {
            values["ApplicationType"] = "MSI";
        }
        else
        {
            values["WaitUntilRemoved"] = "true";
        }

        var step = StepCatalog.Create("uninstall-app", values);
        step.Note = app.Msi is false
            ? $"{appName} installs this, but its own uninstall leaves it. If it shows a window, add its silent uninstall switches."
            : $"{appName} installs this, but its own uninstall leaves it.";
        if (isWithCleanup)
        {
            step.Note += " Keep it with the cleanup, which can delete files it needs.";
        }

        step.ContinueOnError = true;
        return step;
    }

    /// <summary>
    /// The folder or key that <paramref name="path"/> names is the publisher's, such as Program Files\Citrix or
    /// HKLM\SOFTWARE\SAP, so other apps may keep things in it too.
    /// </summary>
    public static bool IsVendorFolder(string path, PackageProject project)
    {
        var clean = path.Trim().Replace('/', '\\').TrimEnd('\\');
        if (clean.Contains(@"\CurrentVersion\Uninstall\", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segments = clean.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        var name = segments[^1];
        var vendors = new VendorNames([project.App.Vendor], string.Empty, project.App.Name);
        if (!vendors.IsNameOf(name) || vendors.IsOnlyTheApps(name) || IsSameName(name, project.App.Name) && string.Concat(CompanyWords(project.App.Vendor)).Length == 0)
        {
            return false;
        }

        // A subfolder inside the app's own folder (such as Contoso Agent\Contoso) isn't shared with other apps.
        var appWords = CompanyWords(project.App.Name);
        return !(appWords.Count > 0 && segments.SkipLast(1).Any(s => !IsWellKnownSegment(s) && !vendors.IsNameOf(s)
            && appWords.All(w => Words(s).Contains(w, StringComparer.OrdinalIgnoreCase))));
    }

    private static bool IsWellKnownSegment(string segment) =>
        segment.StartsWith('$') || segment.EndsWith(':')
        || segment.Equals("Program Files", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("Program Files (x86)", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("Common Files", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("ProgramData", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("SOFTWARE", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("WOW6432Node", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("HKLM", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("HKCU", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("AppData", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("Local", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("LocalLow", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("Roaming", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("Users", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("Windows", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("Microsoft", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("Start Menu", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("Programs", StringComparison.OrdinalIgnoreCase);


    /// <summary>
    /// A folder in a user's profile that a library makes for every app that uses it. Microsoft's notification library keeps
    /// icons in ToastNotificationManagerCompat\Apps\{app}, and Sentry's error reporting an ID in Sentry\{app}. Only the
    /// folder inside is the app's own.
    /// </summary>
    public static bool IsSharedByApps(string path) => SharedByApps().IsMatch(path.Trim().Replace('/', '\\'));

    /// <summary>A folder with the app's whole name, such as Zoom, is the app's own.</summary>
    private static bool IsSameName(string folder, string appName) =>
        string.Concat(CompanyWords(folder)).Equals(string.Concat(CompanyWords(appName)), StringComparison.OrdinalIgnoreCase);

    /// <summary>The names a vendor's shared folder can have.</summary>
    private sealed class VendorNames
    {
        private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _companies = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _projects = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _ownNames;

        public VendorNames(IEnumerable<string> publishers, string appName, params string?[] ownNames)
        {
            _ownNames = ownNames.OfType<string>().Select(n => n.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var publisher in publishers)
            {
                _companies.Add(string.Concat(CompanyWords(publisher)));

                // The people behind one app, such as Audacity Team or The GIMP Team.
                var people = Words(publisher);
                var length = people.Count;
                while (length > 0 && ProjectWords.Contains(people[length - 1]))
                {
                    length--;
                }

                if (length < people.Count)
                {
                    _projects.Add(string.Concat(people.Take(length).SkipWhile(w => w.Equals("the", StringComparison.OrdinalIgnoreCase))));
                }
                _names.UnionWith(Tokens(publisher));

                // "Palo Alto Networks" is called that in full, "Foxit Software Inc." can be Foxit or Foxit Software and
                // "SAP SE" is SAP.
                var words = CompanyWords(publisher);
                for (var count = 1; count <= words.Count; count++)
                {
                    _names.Add(string.Concat(words.Take(count)));
                }
            }

            if (Tokens(appName).FirstOrDefault() is { } first)
            {
                _names.Add(first);
            }

            // "HP Support Assistant" is in a folder called HP.
            if (Words(appName) is [var brand, _, ..])
            {
                _names.Add(brand);
            }
        }

        public bool IsNameOf(string folder) => string.Concat(CompanyWords(folder)) is { Length: > 0 } name && _names.Contains(name);

        /// <summary>
        /// True for a folder that's called Audacity or Notepad++ to the letter, when the app is and its publisher is Audacity
        /// Team. With a plain word such as Zoom, or a company with the same name such as F-Secure, it can hold other apps.
        /// </summary>
        public bool IsOnlyTheApps(string folder)
        {
            var words = Words(folder);
            var name = string.Concat(words);
            return _ownNames.Contains(folder) && !_companies.Contains(name) && (_projects.Contains(name) || (words.Count == 1 && name.Length < folder.Length));
        }
    }

    // ------------------------------------------------------------------ apps

    private sealed class AppInfoRecord
    {
        public string Key { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string Version { get; init; } = string.Empty;
        public string Publisher { get; init; } = string.Empty;
        public string InstallLocation { get; init; } = string.Empty;
        public bool? Msi { get; init; }
        public bool Hidden { get; init; }
        public bool Removed { get; init; }
        public bool Runtime { get; init; }
        public bool Noise { get; init; }

        /// <summary>The entry as the test saved it.</summary>
        public TestApp? Entry { get; set; }

        /// <summary>The folders it has files in, when Windows Installer keeps a record of them.</summary>
        public IReadOnlyList<string> Folders => Entry?.Folders ?? [];

        /// <summary>Runtime family, such as ".NET" or "VC++", for matching files to the runtime.</summary>
        public string Family { get; init; } = string.Empty;

        /// <summary>Words in the name that point to this app and not to others.</summary>
        public List<string> Tokens { get; set; } = [];
    }

    private static List<AppInfoRecord> ReadApps(TestReport report)
    {
        if (report.Apps.Count == 0)
        {
            report.Apps = AppsFromChecks(report);
        }

        var records = report.Apps.Where(a => !string.IsNullOrWhiteSpace(a.Name))
            .Select(a =>
            {
                var record = Record(a.Name.Trim(), a.Version, a.Key, a.Publisher, a.InstallLocation, a.Msi, a.Hidden, a.Removed != false);
                record.Entry = a;
                return record;
            })
            .ToList();

        // Words that point to one app and not to the app being packaged or to the others.
        foreach (var app in records)
        {
            var mine = Tokens(app.Name);
            app.Tokens = mine.Where(t => !records.Any(o => o != app && !o.Runtime && o.Removed && Tokens(o.Name).Contains(t, StringComparer.OrdinalIgnoreCase))).ToList();
        }

        return records;
    }

    /// <summary>Older tests only name the apps in the checks: "Added: A 1.0, B 2.0." and "Still listed: B 2.0."</summary>
    private static List<TestApp> AppsFromChecks(TestReport report)
    {
        var added = NamesIn(report.Checks.FirstOrDefault(c => c.Id == "install-apps" && c.IsPassed)?.Detail, "Added:");
        var still = NamesIn(report.Checks.FirstOrDefault(c => c.Id == "uninstall-apps" && !c.IsPassed)?.Detail, "Still listed:").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var uninstalled = report.Checks.Any(c => c.Id == "uninstall-apps");
        return added.Select(full =>
        {
            var (name, version) = SplitVersion(full);
            return new TestApp { Name = name, Version = version, Msi = null, Removed = uninstalled ? !still.Contains(full) : null };
        }).ToList();
    }

    private static AppInfoRecord Record(string name, string version, string key, string publisher, string location, bool? msi, bool hidden, bool removed)
    {
        var family = RuntimeFamily(name);
        return new AppInfoRecord
        {
            Key = key ?? string.Empty,
            Name = name,
            Version = version ?? string.Empty,
            Publisher = publisher ?? string.Empty,
            InstallLocation = (location ?? string.Empty).Trim().TrimEnd('\\'),
            Msi = msi,
            Hidden = hidden,
            Removed = removed,
            Runtime = family.Length > 0,
            Family = family,
            Noise = NoiseApp().IsMatch(name),
        };
    }

    private static IEnumerable<string> NamesIn(string? detail, string prefix)
    {
        if (string.IsNullOrWhiteSpace(detail) || !detail.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var list = detail[prefix.Length..].Trim();
        var end = list.IndexOf(". ", StringComparison.Ordinal);
        if (end >= 0)
        {
            list = list[..end];
        }

        return list.TrimEnd('.').Split(", ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>"Zoom VDI Plugin Management(64bit) 7.0.27170" is the name and the version Installed apps shows.</summary>
    private static (string Name, string Version) SplitVersion(string text)
    {
        var cut = text.LastIndexOf(' ');
        if (cut > 0 && VersionText().IsMatch(text[(cut + 1)..]))
        {
            return (text[..cut].Trim(), text[(cut + 1)..]);
        }

        return (text, string.Empty);
    }

    private static string RuntimeFamily(string name)
    {
        if (VcRuntime().IsMatch(name))
        {
            return "VC++";
        }

        if (DotNetRuntime().IsMatch(name))
        {
            return ".NET";
        }

        if (name.Contains("WebView2", StringComparison.OrdinalIgnoreCase))
        {
            return "WebView2";
        }

        if (JavaRuntime().IsMatch(name))
        {
            return "Java";
        }

        return OtherRuntime().IsMatch(name) || InstalledAppNames.IsPrerequisite(name) ? "Other" : string.Empty;
    }

    private static readonly HashSet<string> GenericWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "microsoft", "windows", "plugin", "plug", "management", "manager", "the", "for", "and", "x64", "x86", "arm64", "64bit", "32bit",
        "bit", "app", "apps", "application", "client", "desktop", "runtime", "runtimes", "redistributable", "service", "services", "update",
        "updater", "helper", "tool", "tools", "version", "edition", "setup", "installer", "inc", "systems", "system", "corporation", "corp",
        "software", "component", "components", "core", "pack", "driver", "drivers", "module", "modules", "add", "addin", "extension",
        "support", "common", "files", "shared", "data", "user", "users", "host", "machine", "wide", "plus", "online", "launcher", "agent",
        "ltd", "llc", "gmbh", "limited", "technologies", "technology", "solutions", "group", "international",
    };

    /// <summary>Distinctive words: at least four letters, not a version, not a word every app uses.</summary>
    private static List<string> Tokens(string text) => WordSplit().Split(text)
        .Where(w => w.Length >= 4 && !GenericWords.Contains(w) && !w.All(char.IsDigit) && !VersionText().IsMatch(w))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    private static readonly HashSet<string> LegalForms = new(StringComparer.OrdinalIgnoreCase)
    {
        "inc", "incorporated", "corp", "corporation", "co", "company", "ltd", "limited", "llc", "llp", "lp", "plc", "gmbh", "mbh", "ag", "kg", "ug",
        "se", "sa", "sas", "sarl", "srl", "spa", "bv", "nv", "ab", "as", "aps", "oy", "oyj", "kk", "pty", "pte", "pvt", "pt",
    };

    private static readonly HashSet<string> ProjectWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "team", "project", "foundation", "developer", "developers", "contributors", "authors", "community",
    };

    private static List<string> Words(string text) => WordSplit().Split(text).Where(w => w.Length > 0).ToList();

    /// <summary>The words of a company's name without its legal form: "SAP" for "SAP SE".</summary>
    private static List<string> CompanyWords(string text)
    {
        var words = Words(text);
        while (words.Count > 1 && LegalForms.Contains(words[^1]))
        {
            words.RemoveAt(words.Count - 1);
        }

        return words;
    }

    /// <summary>Which app the install added owns this leftover, or null for the app being packaged.</summary>
    private static AppInfoRecord? Owner(Entry entry, List<AppInfoRecord> apps, HashSet<string> mainTokens)
    {
        if (entry.IsPackageCache)
        {
            // Package Cache\{bundle or product code}[v<version>], holding the setup file.
            var folder = entry.Name;
            var code = PackageCacheCode().Match(folder);
            if (code.Success)
            {
                var byKey = apps.FirstOrDefault(a => a.Key.Length > 0 && string.Equals(a.Key, code.Groups["code"].Value, StringComparison.OrdinalIgnoreCase));
                if (byKey is not null)
                {
                    return byKey;
                }

                var version = code.Groups["version"].Value;
                if (version.Length > 0 && apps.FirstOrDefault(a => !a.Removed && (a.Version == version || a.Name.EndsWith(version, StringComparison.Ordinal))) is { } byVersion)
                {
                    return byVersion;
                }
            }

            var inside = string.Join(" ", entry.Children.Select(c => c.Name).Append(folder));
            return RuntimeByFiles(inside, apps);
        }

        foreach (var app in apps.Where(a => a.InstallLocation.Length > 3))
        {
            if (entry.Path.StartsWith(app.InstallLocation + "\\", StringComparison.OrdinalIgnoreCase) || string.Equals(entry.Path, app.InstallLocation, StringComparison.OrdinalIgnoreCase))
            {
                return app;
            }
        }

        if (RuntimeByFiles(entry.Path, apps) is { } runtime)
        {
            return runtime;
        }

        // A distinctive word of another app in the name, such as "Zoom" in ZoomVDIPluginManagement. Two apps from one company
        // can share that word, so the one with files in there comes first, and then the one with the most words in common.
        var words = entry.MatchText;
        int InCommon(AppInfoRecord app) => app.Tokens.Count(t => !mainTokens.Contains(t) && words.Contains(t, StringComparison.OrdinalIgnoreCase));
        return apps.Where(a => !a.Runtime && !a.Removed && InCommon(a) > 0)
            .OrderByDescending(a => a.Folders.Any(f => IsInside(f, entry.Path)))
            .ThenByDescending(InCommon)
            .FirstOrDefault();
    }

    private static AppInfoRecord? RuntimeByFiles(string text, List<AppInfoRecord> apps)
    {
        string? family = null;
        if (DotNetFiles().IsMatch(text))
        {
            family = ".NET";
        }
        else if (VcFiles().IsMatch(text))
        {
            family = "VC++";
        }
        else if (text.Contains("WebView", StringComparison.OrdinalIgnoreCase))
        {
            family = "WebView2";
        }
        else if (JavaFiles().IsMatch(text))
        {
            family = "Java";
        }

        if (family is null)
        {
            return null;
        }

        // VC_redist.x86.exe goes with the x86 runtime, VC_redist.x64.exe with the x64 one.
        var arch = Architecture().Match(text) is { Success: true } m ? m.Value.ToLowerInvariant() : null;
        return apps.Where(a => a.Family == family)
            .OrderBy(a => a.Removed)
            .ThenBy(a => a.Hidden)
            .ThenByDescending(a => arch is not null && a.Name.Contains(arch, StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();
    }

    // ------------------------------------------------------------------ noise

    /// <summary>Why an item has nothing to do with the app, or null when it might.</summary>
    private static string? NoiseReason(Entry entry)
    {
        switch (entry.Kind)
        {
            case LeftoverItemKind.Service:
                return NoiseService().IsMatch(entry.Path) ? "A Windows service" : null;
            case LeftoverItemKind.ScheduledTask:
                return NoiseTask().IsMatch(entry.Path) ? "A Windows or Microsoft Edge task" : null;
            case LeftoverItemKind.RegistryKey:
                if (ToolkitKey().IsMatch(entry.Path))
                {
                    return "PSAppDeployToolkit's own settings";
                }

                return WindowsKey().IsMatch(entry.Path) ? "Windows settings" : null;
            default:
                if (TestFiles().IsMatch(entry.Path))
                {
                    return "The test's own files";
                }

                if (ToolkitFiles().IsMatch(entry.Path))
                {
                    return "PSAppDeployToolkit's logs";
                }

                if (EdgeFiles().IsMatch(entry.Path))
                {
                    return "Microsoft Edge updates itself";
                }

                if (InstallerTemp().IsMatch(entry.Path))
                {
                    return "Temporary installer files";
                }

                if (IsSharedByApps(entry.Path))
                {
                    return "Many apps keep their own files in here";
                }

                return WindowsFiles().IsMatch(entry.Path) ? "Windows keeps these up to date on its own" : null;
        }
    }

    private static IEnumerable<Entry> Order(IEnumerable<Entry> entries) => entries
        .OrderBy(e => e.PerUser)
        .ThenBy(e => e.Kind switch
        {
            LeftoverItemKind.Folder or LeftoverItemKind.File => 0,
            LeftoverItemKind.RegistryKey => 1,
            LeftoverItemKind.Service => 2,
            _ => 3,
        })
        .ThenBy(e => e.Path, StringComparer.OrdinalIgnoreCase);

    private static string Describe(List<Entry> entries)
    {
        var cache = entries.Count(e => e.IsPackageCache);
        var named = entries.Where(e => !e.IsPackageCache).Select(e => e.Display).ToList();
        var parts = new List<string>();
        if (named.Count > 0)
        {
            parts.Add(named.Count <= 3 ? string.Join(", ", named) : $"{string.Join(", ", named.Take(2))} and {named.Count - 2} more");
        }

        if (cache > 0)
        {
            parts.Add(cache == 1 ? "its setup files in Package Cache" : $"{cache} setup folders in Package Cache");
        }

        return InstallerOptions.List(parts);
    }

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    // ------------------------------------------------------------------ entries

    /// <summary>One line of the test's leftover list.</summary>
    private sealed class Entry
    {
        public string Path { get; private init; } = string.Empty;
        public LeftoverItemKind Kind { get; set; }
        public bool PerUser { get; private init; }

        /// <summary>For a file in a user's profile: the path inside the profile, such as AppData\Local\Contoso.</summary>
        public string ProfileRelative { get; private init; } = string.Empty;

        public List<Entry> Children { get; } = [];
        public int Inside { get; set; }

        public int SubtreeCount => 1 + Children.Sum(c => c.SubtreeCount);

        public string Name => Kind is LeftoverItemKind.Service ? Path : Path[(Path.LastIndexOf('\\') + 1)..];

        public bool IsPackageCache => Kind is LeftoverItemKind.Folder or LeftoverItemKind.File && PackageCacheFolder().IsMatch(Path);

        /// <summary>The text another app's name is looked for in: the path below the well-known folder.</summary>
        public string MatchText => Kind switch
        {
            LeftoverItemKind.Service or LeftoverItemKind.ScheduledTask => Path,
            LeftoverItemKind.RegistryKey => RegistryRoot().Replace(Path, string.Empty),
            _ => WellKnownRoot().Replace(Path, string.Empty),
        };

        public string Display => Kind switch
        {
            LeftoverItemKind.Service => $"Service: {Path}",
            LeftoverItemKind.ScheduledTask => $"Scheduled task: {Path}",
            LeftoverItemKind.RegistryKey => ShortHive(Path),
            _ when PerUser => $"{ProfileRelative} (in the user's profile)",
            _ => Path,
        };

        /// <summary>The path as the cleanup step writes it, with toolkit variables for well-known folders.</summary>
        public string ToolkitPath => Kind switch
        {
            LeftoverItemKind.RegistryKey when PerUser => "HKCU" + Generation.Ps.EscapeVariables(Path)["HKEY_CURRENT_USER".Length..],
            LeftoverItemKind.RegistryKey => Generation.StepEmitter.NormalizeRegistryProviderPath(Generation.Ps.EscapeVariables(Path)),
            _ => ToolkitFolder(Generation.Ps.EscapeVariables(Path)),
        };

        /// <summary>The path below the user's profile folder, as the cleanup step writes it.</summary>
        public string ToolkitProfilePath => Generation.Ps.EscapeVariables(ProfileRelative);

        public LeftoverItem ToItem()
        {
            var detail = Kind switch
            {
                LeftoverItemKind.Folder when Inside > 0 => Inside == 1 ? "Folder, 1 item inside" : $"Folder, {Inside} items inside",
                LeftoverItemKind.Folder => "Folder",
                LeftoverItemKind.File => "File",
                LeftoverItemKind.RegistryKey when Inside > 0 => Inside == 1 ? "Registry key, 1 key inside" : $"Registry key, {Inside} keys inside",
                LeftoverItemKind.RegistryKey => "Registry key",
                LeftoverItemKind.Service => "Still registered with Windows",
                _ => "Still scheduled",
            };
            if (PerUser)
            {
                detail += Kind == LeftoverItemKind.RegistryKey ? ", in the user's registry" : string.Empty;
            }

            return new LeftoverItem { Kind = Kind, Text = Kind is LeftoverItemKind.Service or LeftoverItemKind.ScheduledTask ? Path : Display, Detail = detail, PerUser = PerUser };
        }

        public static bool HasTrailingFolderMarker(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            var text = raw.Trim();
            return text.EndsWith('\\')
                && !text.StartsWith("Service: ", StringComparison.OrdinalIgnoreCase)
                && !text.StartsWith("Scheduled task: ", StringComparison.OrdinalIgnoreCase)
                && !text.StartsWith("HKEY_", StringComparison.OrdinalIgnoreCase)
                && !text.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase)
                && !text.StartsWith("HKCU", StringComparison.OrdinalIgnoreCase);
        }

        public static Entry Parse(string raw, bool hasFolderMarkers = false)
        {
            var text = raw.Trim();
            if (text.StartsWith("Service: ", StringComparison.OrdinalIgnoreCase))
            {
                return new Entry { Path = text["Service: ".Length..].Trim(), Kind = LeftoverItemKind.Service };
            }

            if (text.StartsWith("Scheduled task: ", StringComparison.OrdinalIgnoreCase))
            {
                return new Entry { Path = text["Scheduled task: ".Length..].Trim(), Kind = LeftoverItemKind.ScheduledTask };
            }

            if (text.StartsWith("HKEY_", StringComparison.OrdinalIgnoreCase) || text.StartsWith("HKLM", StringComparison.OrdinalIgnoreCase) || text.StartsWith("HKCU", StringComparison.OrdinalIgnoreCase))
            {
                var key = LongHive(text.TrimEnd('\\'));
                return new Entry { Path = key, Kind = LeftoverItemKind.RegistryKey, PerUser = key.StartsWith("HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase) };
            }

            // Newer tests end folders with a backslash, so anything without one is a file.
            // Older reports omit trailing backslashes and fall back to the extension heuristic.
            var folder = text.EndsWith('\\');
            var path = text.TrimEnd('\\');
            var profile = UserProfile().Match(path);
            return new Entry
            {
                Path = path,
                Kind = folder
                    ? LeftoverItemKind.Folder
                    : hasFolderMarkers
                        ? LeftoverItemKind.File
                        : !FileExtension().IsMatch(path) ? LeftoverItemKind.Folder : LeftoverItemKind.File,
                PerUser = profile.Success,
                ProfileRelative = profile.Success ? path[profile.Length..] : string.Empty,
            };
        }

        /// <summary>Anything another entry sits inside is a folder.</summary>
        public static void MarkFolders(List<Entry> entries)
        {
            var paths = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                if (entry.Kind is LeftoverItemKind.File)
                {
                    paths.TryAdd(entry.Path, entry);
                }
            }

            foreach (var entry in entries)
            {
                if (entry.Kind is not (LeftoverItemKind.Folder or LeftoverItemKind.File))
                {
                    continue;
                }

                var cut = entry.Path.LastIndexOf('\\');
                if (cut > 0 && paths.TryGetValue(entry.Path[..cut], out var parent))
                {
                    parent.Kind = LeftoverItemKind.Folder;
                }
            }
        }

        /// <summary>Folds every entry inside another entry into the outermost one. Returns the outermost entries.</summary>
        public static List<Entry> Collapse(List<Entry> entries)
        {
            var byPath = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries.Where(e => e.Kind is LeftoverItemKind.Folder or LeftoverItemKind.File or LeftoverItemKind.RegistryKey))
            {
                if (!byPath.TryAdd(entry.Path, entry) && entry.Kind is LeftoverItemKind.Folder)
                {
                    byPath[entry.Path].Kind = LeftoverItemKind.Folder;
                }
            }

            var tops = new List<Entry>();
            var seenNonPath = new HashSet<(LeftoverItemKind, string)>();
            foreach (var entry in entries)
            {
                if (entry.Kind is LeftoverItemKind.Service or LeftoverItemKind.ScheduledTask)
                {
                    if (seenNonPath.Add((entry.Kind, entry.Path.ToUpperInvariant())))
                    {
                        tops.Add(entry);
                    }

                    continue;
                }

                if (!ReferenceEquals(byPath[entry.Path], entry))
                {
                    continue;
                }

                Entry? outermost = null;
                Entry? direct = null;
                var path = entry.Path;
                for (var cut = path.LastIndexOf('\\'); cut > 0; cut = path.LastIndexOf('\\', cut - 1))
                {
                    if (byPath.TryGetValue(path[..cut], out var ancestor))
                    {
                        direct ??= ancestor;
                        outermost = ancestor;
                    }
                }

                if (direct is not null && direct.Path.Length == path.LastIndexOf('\\'))
                {
                    direct.Children.Add(entry);
                }

                if (outermost is null)
                {
                    tops.Add(entry);
                }
                else
                {
                    outermost.Inside++;
                }
            }

            return tops;
        }
    }

    private static string ShortHive(string key) => key
        .Replace("HKEY_LOCAL_MACHINE\\", "HKLM\\", StringComparison.OrdinalIgnoreCase)
        .Replace("HKEY_CURRENT_USER\\", "HKCU\\", StringComparison.OrdinalIgnoreCase);

    private static string LongHive(string key)
    {
        var k = key.Replace(":\\", "\\");
        if (k.StartsWith("HKLM\\", StringComparison.OrdinalIgnoreCase))
        {
            return "HKEY_LOCAL_MACHINE" + k[4..];
        }

        if (k.StartsWith("HKCU\\", StringComparison.OrdinalIgnoreCase))
        {
            return "HKEY_CURRENT_USER" + k[4..];
        }

        return k;
    }

    private static readonly (string Prefix, string Variable)[] ToolkitFolders =
    [
        (@"C:\Program Files (x86)\Common Files", "$envCommonProgramFilesX86"),
        (@"C:\Program Files\Common Files", "$envCommonProgramFiles"),
        (@"C:\Program Files (x86)", "$envProgramFilesX86"),
        (@"C:\Program Files", "$envProgramFiles"),
        (@"C:\ProgramData\Microsoft\Windows\Start Menu\Programs", "$envCommonStartMenuPrograms"),
        (@"C:\ProgramData", "$envProgramData"),
        (@"C:\Users\Public\Desktop", "$envCommonDesktop"),
        (@"C:\Windows", "$envWinDir"),
    ];

    /// <summary>C:\Program Files\Contoso becomes $envProgramFiles\Contoso, so the step reads like the toolkit's examples.</summary>
    public static string ToolkitFolder(string path)
    {
        foreach (var (prefix, variable) in ToolkitFolders)
        {
            if (path.Equals(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return variable;
            }

            if (path.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase))
            {
                return variable + path[prefix.Length..];
            }
        }

        return path;
    }

    // ------------------------------------------------------------------ patterns

    [GeneratedRegex(@"^\d+(\.\d+)+$")]
    private static partial Regex VersionText();

    [GeneratedRegex(@"(?<=[^a-z0-9])(x64|x86|arm64)(?=[^a-z0-9]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex Architecture();

    [GeneratedRegex(@"[^\p{L}\p{M}\p{Nd}]+")]
    private static partial Regex WordSplit();

    [GeneratedRegex(@"\.(lnk|url|exe|dll|sys|ocx|json|txt|ico|png|jpg|bmp|msi|msp|mst|cab|log|xml|ini|dat|db|sqlite|rsm|config|ps1|psm1|psd1|bat|cmd|vbs|js|css|html?|chm|pdf|rtf|manifest|cat|inf|zip|tmp|mui|pak|bin|tlb|reg|cer|crt|pem|etl|evtx|lock|jar|md|cfg|xsd|dic|ttf|otf)$", RegexOptions.IgnoreCase)]
    private static partial Regex FileExtension();

    [GeneratedRegex(@"^[A-Z]:\\Users\\(?!Public\\|Default\\)[^\\]+\\", RegexOptions.IgnoreCase)]
    private static partial Regex UserProfile();

    [GeneratedRegex(@"\\Package Cache\\[^\\]+$", RegexOptions.IgnoreCase)]
    private static partial Regex PackageCacheFolder();

    [GeneratedRegex(@"^(?<code>\{[0-9A-F-]{36}\})(v(?<version>\d+(\.\d+)+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex PackageCacheCode();

    [GeneratedRegex(@"^HKEY_[A-Z_]+\\(SOFTWARE\\)?(WOW6432Node\\)?", RegexOptions.IgnoreCase)]
    private static partial Regex RegistryRoot();

    [GeneratedRegex(@"^[A-Z]:\\(Program Files( \(x86\))?(\\Common Files)?|ProgramData(\\Microsoft\\Windows\\Start Menu\\Programs)?|Users\\Public\\Desktop|Users\\[^\\]+(\\AppData\\(Local|LocalLow|Roaming))?)\\?", RegexOptions.IgnoreCase)]
    private static partial Regex WellKnownRoot();

    [GeneratedRegex(@"Microsoft Visual C\+\+ .*(Redistributable|Runtime)|Visual C\+\+ Redistributable", RegexOptions.IgnoreCase)]
    private static partial Regex VcRuntime();

    [GeneratedRegex(@"^Microsoft (\.NET|ASP\.NET Core|Windows Desktop Runtime)|\.NET (Runtime|Desktop Runtime|Host|Framework)", RegexOptions.IgnoreCase)]
    private static partial Regex DotNetRuntime();

    [GeneratedRegex(@"^(Java( \d+)?( Update \d+)?( \(64-bit\))?|Java\(TM\)|Eclipse Temurin|Microsoft Build of OpenJDK|Amazon Corretto|Azul Zulu)", RegexOptions.IgnoreCase)]
    private static partial Regex JavaRuntime();

    [GeneratedRegex(@"^(Microsoft Windows App Runtime|Windows App Runtime|Microsoft Access database engine|Microsoft ODBC Driver|Microsoft OLE DB Driver|Microsoft System CLR Types|Microsoft Report Viewer|Microsoft Visual Studio Tools for Applications|Microsoft Visual Studio 2010 Tools for Office Runtime)", RegexOptions.IgnoreCase)]
    private static partial Regex OtherRuntime();

    [GeneratedRegex(@"^(Microsoft Update Health Tools|Microsoft Edge|Microsoft Edge Update|Packwright Sandbox Check)", RegexOptions.IgnoreCase)]
    private static partial Regex NoiseApp();

    [GeneratedRegex(@"\bplug-?\s?ins?\b|\badd-?\s?(in|on)s?\b|\bextension\b", RegexOptions.IgnoreCase)]
    private static partial Regex PlugIn();

    [GeneratedRegex(@"(^|\\)dotnet(\\|$)|dotnet-|windowsdesktop-runtime|aspnetcore-", RegexOptions.IgnoreCase)]
    private static partial Regex DotNetFiles();

    [GeneratedRegex(@"vc_?redist|vc_runtime|VC_runtimeMinimum|VC_runtimeAdditional", RegexOptions.IgnoreCase)]
    private static partial Regex VcFiles();

    [GeneratedRegex(@"(^|\\)(Java|JavaSoft|Eclipse Adoptium)(\\|$)", RegexOptions.IgnoreCase)]
    private static partial Regex JavaFiles();

    [GeneratedRegex(@"_[0-9a-f]{4,8}$|^(edgeupdate|edgeupdatem|MicrosoftEdgeElevationService|uhssvc|MDCoreSvc|MpKsl[0-9a-f]+|WaaSMedicSvc|TrustedInstaller|sppsvc|wuauserv|BITS|DoSvc|UsoSvc|InstallService|AppXSvc|ClipSVC|camsvc|WSearch|msiserver)$", RegexOptions.IgnoreCase)]
    private static partial Regex NoiseService();

    [GeneratedRegex(@"^\\(Microsoft\\Windows\\|MicrosoftEdgeUpdateTask|OneDrive |Microsoft\\XblGameSave|User_Feed_Synchronization|CreateExplorerShellUnelevatedTask)", RegexOptions.IgnoreCase)]
    private static partial Regex NoiseTask();

    [GeneratedRegex(@"^HKEY_(LOCAL_MACHINE|CURRENT_USER)\\SOFTWARE\\(WOW6432Node\\)?(PSAppDeployToolkit|Packwright)(\\|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ToolkitKey();

    [GeneratedRegex(@"^HKEY_(LOCAL_MACHINE|CURRENT_USER)\\SOFTWARE\\(WOW6432Node\\)?(Microsoft|Classes|Policies|RegisteredApplications|AppDataLow)(\\|$)", RegexOptions.IgnoreCase)]
    private static partial Regex WindowsKey();

    [GeneratedRegex(@"^[A-Z]:\\(Packwright|Package|PreviousPackage|Windows\\IMECache)(\\|$)|Packwright-Sandbox-Check", RegexOptions.IgnoreCase)]
    private static partial Regex TestFiles();

    [GeneratedRegex(@"^[A-Z]:\\(ProgramData\\Logs|ProgramData\\Microsoft\\IntuneManagementExtension\\Logs|Windows\\Logs\\Software)(\\|$)|\\PSAppDeployToolkit(\\|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ToolkitFiles();

    [GeneratedRegex(@"^[A-Z]:\\Program Files( \(x86\))?\\Microsoft\\(Edge|EdgeCore|EdgeUpdate|EdgeWebView|Temp)(\\|$)|\\Microsoft Edge\.lnk$", RegexOptions.IgnoreCase)]
    private static partial Regex EdgeFiles();

    [GeneratedRegex(@"\\Package Cache\\\.unverified(\\|$)|^[A-Z]:\\Config\.Msi(\\|$)|^[A-Z]:\\Windows\\Installer(\\|$)", RegexOptions.IgnoreCase)]
    private static partial Regex InstallerTemp();

    [GeneratedRegex(@"(AppData\\Local|LocalAppData%?)\\(ToastNotificationManagerCompat(\\Apps)?|Sentry)\\*$", RegexOptions.IgnoreCase)]
    private static partial Regex SharedByApps();

    [GeneratedRegex(@"^[A-Z]:\\Program Files\\(WindowsApps|Microsoft Update Health Tools|Windows Defender[^\\]*)(\\|$)|^[A-Z]:\\ProgramData\\(Microsoft(?!\\Windows\\Start Menu\\)|Microsoft OneDrive|WindowsHolographicDevices|Comms|DeviceSync|Packages|USOShared|USOPrivate|SoftwareDistribution|ssh|regid\.1991-06\.com\.microsoft)(\\|$)|^[A-Z]:\\Users\\[^\\]+\\AppData\\(Local|LocalLow|Roaming)\\(Microsoft(?!\\Windows\\Start Menu\\)|Packages|Temp|D3DSCache|ConnectedDevicesPlatform|PlaceholderTileLogoFolder|Publishers|Comms|CrashDumps|PeerDistRepub|\.IdentityService|IconCache\.db|History|Temporary Internet Files|Application Data|VirtualStore|SquirrelTemp|Diagnostics|ElevatedDiagnostics)(\\|$)|^[A-Z]:\\Users\\[^\\]+\\Desktop\\desktop\.ini$", RegexOptions.IgnoreCase)]
    private static partial Regex WindowsFiles();
}
