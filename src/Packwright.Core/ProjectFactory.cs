using System.Globalization;
using System.Text.RegularExpressions;
using Packwright.Core.Analysis;
using Packwright.Core.Catalog;
using Packwright.Core.Generation;
using Packwright.Core.Models;

namespace Packwright.Core;

/// <summary>Creates projects and the steps that go with a newly added installer.</summary>
public static partial class ProjectFactory
{
    public static PackageProject CreateEmpty(string author = "", string company = "")
    {
        var project = new PackageProject();
        project.App.ScriptAuthor = author;
        project.Toolkit.CompanyName = company;
        return project;
    }

    /// <summary>Creates a project for generating removal remediation scripts without an installer package.</summary>
    public static PackageProject CreateForRemoval(string author = "", string company = "")
    {
        var project = CreateEmpty(author, company);
        project.RemediationOnly = true;
        return project;
    }

    /// <summary>Creates a removal remediation project from an installer file without preparing a full Intune package.</summary>
    public static PackageProject CreateForRemovalFromInstaller(string installerPath, string author = "", string company = "") =>
        CreateForRemovalFromInstaller(installerPath, InstallerAnalyzer.Analyze(installerPath), author, company);

    /// <summary>Creates a removal remediation project from an installer file and its existing analysis.</summary>
    public static PackageProject CreateForRemovalFromInstaller(string installerPath, InstallerAnalysis analysis, string author = "", string company = "")
    {
        var project = CreateFromInstaller(installerPath, analysis, author, company);
        project.RemediationOnly = true;

        // Only a package shows these. It gets them when the project becomes one.
        project.App.Description = project.Intune.InformationUrl = project.Intune.PrivacyUrl = string.Empty;
        project.Detection.Rules.Clear();
        RemoveRepairs(project);
        if (project.Files[0].Analysis is { } fileAnalysis && project.Uninstall.Main is [{ Type: "exe" }])
        {
            project.Uninstall.Main[0] = UninstallByName(fileAnalysis, project.App.Name);
        }

        return project;
    }

    /// <summary>
    /// Reads an installer into a removal remediation project to populate the app name, publisher,
    /// MSI codes and silent uninstall switches, keeping scope, processes and leftover cleanup.
    /// </summary>
    public static void PopulateRemovalFromInstaller(PackageProject project, string installerPath, InstallerAnalysis? analysis = null)
    {
        analysis ??= InstallerAnalyzer.Analyze(installerPath);

        // Replace any previously read installer metadata and generated install/uninstall/detection rules,
        // while keeping custom leftover cleanup steps and processes to close.
        project.Files.Clear();
        project.Install.Main.Clear();
        project.Detection.Rules.Clear();
        RemoveRepairs(project);
        for (var i = project.Uninstall.Main.Count - 1; i >= 0; i--)
        {
            if (project.Uninstall.Main[i].Type is "uninstall-app" or "msi" or "msix-remove")
            {
                project.Uninstall.Main.RemoveAt(i);
            }
        }

        project.App.Vendor = CleanVendor(analysis.BestPublisher);
        project.App.Name = CleanProductName(analysis.BestName, project.App.Vendor, analysis.BestVersion);
        project.App.Version = analysis.BestVersion;
        TakeIcon(project, analysis);

        var file = new PackageFile
        {
            SourcePath = installerPath,
            Folder = PackageFolder.Files,
            Analysis = analysis,
        };
        project.Files.Add(file);

        var scratch = new PackageProject();
        AddStepsTo(scratch, file, analysis, project.App.Name);
        foreach (var step in scratch.Install.Main)
        {
            project.Install.Main.Add(step);
        }

        var insertIndex = 0;
        foreach (var step in scratch.Uninstall.Main)
        {
            project.Uninstall.Main.Insert(insertIndex++, step.Type == "exe" ? UninstallByName(analysis, project.App.Name) : step);
        }

        if (!project.RemediationOnly)
        {
            AddDefaultDetection(project, analysis);
        }
    }

    /// <summary>Creates a ready-to-build project from an installer file.</summary>
    public static PackageProject CreateFromInstaller(string installerPath, string author = "", string company = "") =>
        CreateFromInstaller(installerPath, InstallerAnalyzer.Analyze(installerPath), author, company);

    /// <summary>Creates a ready-to-build project from an installer file and its existing analysis.</summary>
    public static PackageProject CreateFromInstaller(string installerPath, InstallerAnalysis analysis, string author = "", string company = "")
    {
        var project = CreateEmpty(author, company);
        // Only apply deployment preferences to a new package. Adding a file to an
        // existing or imported project must not change its prompts or run context.
        ApplyNewPackagePreferences(project);
        if (analysis.InstallsForOneUser)
        {
            project.Intune.InstallExperience = "user";
            project.App.RequireAdmin = false;
        }

        AddInstaller(project, installerPath, analysis, populateMetadata: true);
        return project;
    }

    /// <summary>
    /// The preferences every new package starts with, whichever installer it's for. The progress window is off. Once turned
    /// on, it sits in the bottom-right corner, people can move it, and it shows live progress (Windows Installer percentage
    /// for MSIs, elapsed time for EXEs).
    /// </summary>
    public static void ApplyNewPackagePreferences(PackageProject project)
    {
        project.Toolkit.BalloonNotifications = false;
        ResetProgressWindow(project);
    }

    /// <summary>
    /// Sets the progress window up as in a new package. A removal remediation has no page for it, so one that becomes a
    /// package starts from here too, whatever an earlier version saved with it.
    /// </summary>
    public static void ResetProgressWindow(PackageProject project)
    {
        foreach (var type in Enum.GetValues<DeploymentType>())
        {
            var progress = project.Experience.GetProgress(type);
            progress.Enabled = false;
            progress.WindowLocation = "BottomRight";
            progress.AllowMove = true;
            progress.LiveProgress = true;
        }
    }

    /// <summary>
    /// Adds an installer to the project. With <paramref name="populateMetadata"/> the app details, steps,
    /// detection rule and Intune details are filled in from the installer.
    /// </summary>
    public static PackageFile AddInstaller(PackageProject project, string installerPath, InstallerAnalysis analysis, bool populateMetadata)
    {
        var file = new PackageFile
        {
            SourcePath = installerPath,
            Folder = PackageFolder.Files,
            Analysis = analysis,
        };
        project.Files.Add(file);

        if (!populateMetadata)
        {
            return file;
        }

        var app = project.App;
        if (string.IsNullOrWhiteSpace(app.Vendor))
        {
            app.Vendor = CleanVendor(analysis.BestPublisher);
        }

        if (string.IsNullOrWhiteSpace(app.Name))
        {
            app.Name = CleanProductName(analysis.BestName, app.Vendor, analysis.BestVersion);
        }

        if (string.IsNullOrWhiteSpace(app.Version))
        {
            app.Version = analysis.BestVersion;
        }

        // Many 64-bit apps use an x86 setup stub. A native ARM64 installer,
        // however, needs an ARM64 device to run.
        if (analysis.Architecture is "x86" or "x64" or "arm64"
            && (analysis.Kind is InstallerKind.Msi or InstallerKind.Msix || analysis.Architecture == "arm64"))
        {
            app.Architecture = analysis.Architecture;
        }

        if (!string.IsNullOrWhiteSpace(analysis.Language))
        {
            app.Language = analysis.Language;
        }

        if (InstallerSwitches.MainInstaller(project) == file)
        {
            TakeIcon(project, analysis);
            TakeDetails(project, analysis);
        }

        AddExitCodes(project, analysis);

        var isNew = project.Install.Main.Count == 0;
        AddDefaultSteps(project, file, analysis, onlyIntoEmpty: true);
        if (isNew)
        {
            AddRepairs(project, file);
        }

        AddDefaultDetection(project, analysis);

        project.Detection.Requirements.Architecture = ProjectLinks.RequirementFor(app.Architecture);

        return file;
    }

    /// <summary>
    /// Gives the app the icon from its installer, in place of one from an installer it had before. An image of the project's own
    /// stays.
    /// </summary>
    public static void TakeIcon(PackageProject project, InstallerAnalysis analysis)
    {
        if (string.IsNullOrWhiteSpace(project.App.IconPath))
        {
            project.App.InstallerIcon = analysis.Icon;
            analysis.WantsIcon = analysis is { Kind: InstallerKind.Exe, Icon: null };
        }
    }

    /// <summary>Fills in what the installer says about its app, and asks for a look in the winget catalogue, which usually says it better.</summary>
    public static void TakeDetails(PackageProject project, InstallerAnalysis analysis)
    {
        FillDetails(project, analysis.Details);
        analysis.WantsDetails = HasDetails(analysis);
    }

    /// <summary>True for an installer of an app, which the winget catalogue can have. A patch or script isn't in it.</summary>
    public static bool HasDetails(InstallerAnalysis? analysis) => analysis?.Kind is InstallerKind.Msi or InstallerKind.Exe or InstallerKind.Msix;

    /// <summary>True without a description or information link. Many apps have no privacy link, so a gap there is normal.</summary>
    public static bool LacksDetails(PackageProject project) =>
        string.IsNullOrWhiteSpace(project.App.Description) || string.IsNullOrWhiteSpace(project.Intune.InformationUrl);

    /// <summary>Fills in the description and links that are still empty. What someone typed stays.</summary>
    /// <param name="replaces">Details filled in earlier that these may replace, such as the installer's own.</param>
    /// <returns>What was filled in, in words.</returns>
    public static IReadOnlyList<string> FillDetails(PackageProject project, AppDetails details, AppDetails? replaces = null)
    {
        var filled = new List<string>();
        bool Fills(string current, string found, string name, string? earlier)
        {
            if (found.Length == 0 || found == current || !(string.IsNullOrWhiteSpace(current) || current == earlier))
            {
                return false;
            }

            filled.Add(name);
            return true;
        }

        if (Fills(project.App.Description, details.Description, "description", replaces?.Description))
        {
            project.App.Description = details.Description;
        }

        if (Fills(project.Intune.InformationUrl, details.InformationUrl, "information link", replaces?.InformationUrl))
        {
            project.Intune.InformationUrl = details.InformationUrl;
        }

        if (Fills(project.Intune.PrivacyUrl, details.PrivacyUrl, "privacy link", replaces?.PrivacyUrl))
        {
            project.Intune.PrivacyUrl = details.PrivacyUrl;
        }

        return filled;
    }

    /// <summary>Lets an icon that came from the installer follow a new reading. One the reading doesn't have stays.</summary>
    /// <returns>True when the icon changed.</returns>
    public static bool FollowIcon(PackageProject project, PackageFile file, InstallerAnalysis fresh)
    {
        // In a package with a runtime as well, the icon is from the app's own installer.
        if (!project.App.UsesInstallerIcon || InstallerSwitches.AppInstaller(project) is { } own && own != file)
        {
            return false;
        }

        fresh.WantsIcon = fresh is { Kind: InstallerKind.Exe, Icon: null };
        if (fresh.Icon is null || fresh.Icon.AsSpan().SequenceEqual(project.App.InstallerIcon))
        {
            return false;
        }

        project.App.InstallerIcon = fresh.Icon;
        return true;
    }

    /// <summary>
    /// Adds the exit codes that mean success for this kind of installer. Dell Update Packages end with 2 when a restart is
    /// needed and 6 when they started one.
    /// </summary>
    /// <param name="earlier">An earlier reading. When that one knew the kind too, someone may have removed the codes.</param>
    public static void AddExitCodes(PackageProject project, InstallerAnalysis analysis, InstallerAnalysis? earlier = null)
    {
        if (analysis.Framework != InstallerFramework.DellUpdatePackage || earlier?.Framework == InstallerFramework.DellUpdatePackage)
        {
            return;
        }

        foreach (var (code, type, note) in new[] { (2, "softReboot", "Restart required (Dell)"), (6, "hardReboot", "Restart initiated (Dell)") })
        {
            if (project.Intune.ReturnCodes.All(r => r.Code != code))
            {
                project.Intune.ReturnCodes.Add(new ReturnCodeEntry { Code = code, Type = type, Note = note });
            }

            if (!Ps.SplitCsv(project.App.RebootExitCodes).Contains(code.ToString(CultureInfo.InvariantCulture)))
            {
                project.App.RebootExitCodes = $"{project.App.RebootExitCodes}, {code}".TrimStart(',', ' ');
            }
        }
    }

    /// <summary>
    /// Adds the steps that install, uninstall and repair with <paramref name="file"/>. A step that already runs the same
    /// installer isn't added twice; with <paramref name="onlyIntoEmpty"/>, steps go only where there are none yet, so
    /// adding an installer to an imported package doesn't repeat what it already does.
    /// </summary>
    public static void AddDefaultSteps(PackageProject project, PackageFile file, InstallerAnalysis analysis, bool onlyIntoEmpty = false)
    {
        var scratch = new PackageProject();
        AddStepsTo(scratch, file, analysis, project.App.Name);
        foreach (var type in Enum.GetValues<DeploymentType>())
        {
            var target = project.GetFlow(type).Main;
            if (onlyIntoEmpty && target.Count > 0)
            {
                continue;
            }

            foreach (var step in scratch.GetFlow(type).Main)
            {
                var path = step.Get("FilePath") + step.Get("PackagePath");
                var already = target.Any(s => s.Type == step.Type && s.Get("Action") == step.Get("Action")
                    && (path.Length > 0
                        ? InstallerSwitches.IsSameFile(s.Get("FilePath") + s.Get("PackagePath"), file)
                        : step.Values.Where(v => v.Key != "WaitUntilRemoved").All(v => string.Equals(s.Get(v.Key), v.Value, StringComparison.OrdinalIgnoreCase))));
                if (!already)
                {
                    target.Add(step);
                }
            }
        }
    }

    private static void AddStepsTo(PackageProject project, PackageFile file, InstallerAnalysis analysis, string appName)
    {
        var fileRef = Ps.EscapeVariables(file.RelativeTarget);
        switch (analysis.Kind)
        {
            case InstallerKind.Msi:
            {
                var extra = analysis.AllUsers is "" or "2" ? "ALLUSERS=1" : string.Empty;
                project.Install.Main.Add(StepCatalog.Create("msi", new Dictionary<string, string>
                {
                    ["Action"] = "Install",
                    ["FilePath"] = fileRef,
                    ["AdditionalArgumentList"] = extra,
                }));
                project.Uninstall.Main.Add(string.IsNullOrWhiteSpace(analysis.ProductCode)
                    ? StepCatalog.Create("msi", new Dictionary<string, string> { ["Action"] = "Uninstall", ["FilePath"] = fileRef })
                    : StepCatalog.Create("msi", new Dictionary<string, string> { ["Action"] = "Uninstall", ["ProductCode"] = analysis.ProductCode }));
                project.Repair.Main.Add(StepCatalog.Create("msi", new Dictionary<string, string> { ["Action"] = "Repair", ["FilePath"] = fileRef }));
                break;
            }

            case InstallerKind.Exe:
            {
                project.Install.Main.Add(StepCatalog.Create("exe", new Dictionary<string, string>
                {
                    ["FilePath"] = fileRef,
                    ["ArgumentList"] = analysis.SilentInstallArgs,
                }));
                project.Uninstall.Main.Add(UninstallStepFor(file, analysis, appName));
                // EXEs have no standard repair command. Running setup again is already tested by Reinstall.
                break;
            }

            case InstallerKind.Msix:
                project.Install.Main.Add(StepCatalog.Create("msix-install", new Dictionary<string, string> { ["PackagePath"] = fileRef }));
                project.Uninstall.Main.Add(StepCatalog.Create("msix-remove", new Dictionary<string, string> { ["PackageName"] = Ps.EscapeVariables(analysis.PackageIdentityName) }));
                project.Repair.Main.Add(StepCatalog.Create("msix-install", new Dictionary<string, string> { ["PackagePath"] = fileRef }));
                break;

            case InstallerKind.Msp:
                project.Install.Main.Add(StepCatalog.Create("msp", new Dictionary<string, string> { ["FilePath"] = fileRef }));
                break;

            case InstallerKind.Script:
                project.Install.Main.Add(StepCatalog.Create("exe", new Dictionary<string, string> { ["FilePath"] = fileRef }));
                break;
        }
    }

    /// <summary>The step that puts right what a known app's installer leaves broken.</summary>
    internal static Step RepairStep(KnownInstaller known)
    {
        var repair = StepCatalog.Create("custom", new Dictionary<string, string> { ["Script"] = string.Join('\n', known.AfterInstall) });
        repair.Note = known.AfterInstallNote;
        repair.ContinueOnError = true;
        return repair;
    }

    /// <summary>
    /// True when a deployment has the repair already. It can be changed or turned off, so its first line, which says what
    /// it's for, is enough.
    /// </summary>
    internal static bool HasRepair(PackageProject project, KnownInstaller known, DeploymentType type) =>
        project.AllSteps().Any(s => s.Type == type && s.Step.Type == "custom" && s.Step.Get("Script").Contains(known.AfterInstall[0], StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Adds the repair of a known app where it's missing: after the install, and before the uninstall for a copy that was
    /// installed without this package.
    /// </summary>
    internal static void AddRepairs(PackageProject project, KnownInstaller known)
    {
        if (!HasRepair(project, known, DeploymentType.Install))
        {
            project.Install.Post.Add(RepairStep(known));
        }

        if (!HasRepair(project, known, DeploymentType.Uninstall))
        {
            project.Uninstall.Pre.Add(RepairStep(known));
        }
    }

    /// <summary>Adds what a known app's installer needs put right, when the package installs with <paramref name="file"/>.</summary>
    public static void AddRepairs(PackageProject project, PackageFile file)
    {
        if (!project.RemediationOnly && file.Analysis is { Kind: InstallerKind.Exe } analysis && InstallerSwitches.InstallStep(project, file) is not null
            && KnownInstallers.FindFor(project, analysis) is { AfterInstall.Length: > 0 } known)
        {
            AddRepairs(project, known);
        }
    }

    private static void RemoveRepairs(PackageProject project)
    {
        foreach (var known in KnownInstallers.All.Where(k => k.AfterInstall.Length > 0))
        {
            foreach (var steps in new[] { project.Install.Post, project.Uninstall.Pre })
            {
                foreach (var step in steps.Where(s => s.Type == "custom" && s.Get("Script").Contains(known.AfterInstall[0], StringComparison.OrdinalIgnoreCase)).ToList())
                {
                    steps.Remove(step);
                }
            }
        }
    }

    /// <summary>The step that uninstalls what an EXE installs.</summary>
    internal static Step UninstallStepFor(PackageFile file, InstallerAnalysis analysis, string appName) =>
        analysis is not { Entry.RegistersForAccount: true, InstallsForOneUser: false }
            ? UninstallByName(analysis, appName)

            // The bundle registers itself for the System account, with a path 64-bit programs can't find: Windows keeps a
            // 32-bit installer's files for that account in another folder. The installer finds its own copy.
            : StepCatalog.Create("exe", new Dictionary<string, string>
            {
                ["FilePath"] = Ps.EscapeVariables(file.RelativeTarget),
                ["ArgumentList"] = analysis.SilentUninstallArgs,
            });

    /// <summary>The step that finds the app in Installed apps and runs the uninstaller it registered there.</summary>
    /// <param name="reader">The <see cref="InstallerAnalysis.Reader"/> of the release whose step this is, to recognise an earlier one.</param>
    internal static Step UninstallByName(InstallerAnalysis analysis, string appName, int reader = InstallerAnalysis.CurrentReader)
    {
        var (name, match) = reader == 0
            ? (EarlierProductName(analysis.EarlierName, analysis.EarlierVersion), string.Empty)
            : UninstallName(analysis.EntryName, analysis.BestVersion, reader);
        var uninstallMsi = string.Equals(analysis.KnownUninstallType, "MSI", StringComparison.OrdinalIgnoreCase);

        // The product code finds this app only. Adobe's Reader and Acrobat, for one, share a name.
        var code = reader > 0 && analysis.Entry is { WindowsInstaller: true } entry && DetectionSuggestions.IsProductCode(entry.Key) ? entry.Key : string.Empty;
        var targetName = code.Length > 0 ? string.Empty : Ps.EscapeVariables(string.IsNullOrWhiteSpace(name) ? appName ?? string.Empty : name);
        return StepCatalog.Create("uninstall-app", new Dictionary<string, string>
        {
            ["Name"] = targetName,
            ["NameMatch"] = code.Length > 0 ? string.Empty : match,
            ["ProductCode"] = code,
            ["ApplicationType"] = uninstallMsi ? "MSI" : "EXE",
            ["ArgumentList"] = uninstallMsi ? string.Empty : analysis.SilentUninstallArgs,

            // Many uninstallers start a copy of themselves in the temporary folder and end. Without the wait, the app is
            // still there when Intune checks whether it's gone.
            ["WaitUntilRemoved"] = uninstallMsi ? string.Empty : "true",
        });
    }

    public static void AddDefaultDetection(PackageProject project, InstallerAnalysis analysis)
    {
        if (project.Detection.Rules.Count > 0)
        {
            return;
        }

        var installer = project.Files.FirstOrDefault(f => ReferenceEquals(f.Analysis, analysis)) ?? new PackageFile { Analysis = analysis };
        if (DetectionSuggestions.Default(project, installer) is { } fill)
        {
            project.Detection.Rules.Add(fill.Rule);
        }
    }

    [GeneratedRegex(@"[\s,]+(?:Inc(?:orporated)?|Corp(?:oration)?|L(?:td|imited)|LLC|GmbH|AG|AB|Co|Company|S\.?A\.?|B\.?V\.?|N\.?V\.?|UAB|Pte\.?|Pty\.?|PLC|SE|Oy|S\.?r\.?l\.?|A/S)\.?$", RegexOptions.IgnoreCase)]
    private static partial Regex CompanySuffix();

    [GeneratedRegex(@"\s*\((?:(?:current\s+user|all\s+users|per[- ]?user|per[- ]?machine|user|machine|system|x64|x86|64-?bit|32-?bit|amd64|arm64|edition)(?:[\s,/]+|(?=\))))+\)", RegexOptions.IgnoreCase)]
    private static partial Regex ScopeOrArchitectureNote();

    [GeneratedRegex(@"[\s_\-,]*(?<![a-zA-Z0-9])(x64|x86|64-bit|32-bit|amd64|arm64)(?![a-zA-Z0-9])(?:\s+edition(?=\s*(?:\)|$)))?", RegexOptions.IgnoreCase)]
    private static partial Regex ArchitectureSuffix();

    [GeneratedRegex(@"(?:[\s_\-]+(?:Full|Offline|Web|Online))?[\s_\-]+(Setup|Installer|Install)$", RegexOptions.IgnoreCase)]
    private static partial Regex InstallerSuffix();

    /// <summary>An email or web address, or a note about the installer such as "(MSI installer)", isn't part of a name.</summary>
    [GeneratedRegex(@"\s*[<(]?(?:\S+@\S+\.[a-z]+|https?://[^\s)>]+)[)>]?|\s*\([^()]*\b(?:installer|setup)\)$", RegexOptions.IgnoreCase)]
    private static partial Regex ContactDetails();

    /// <summary>
    /// Words that say what kind of app it is, not which one. A name with only these left needs its vendor: Workplace is
    /// Zoom Workplace, and Password Manager is Bitwarden Password Manager.
    /// </summary>
    private static readonly HashSet<string> GenericWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "app", "apps", "assistant", "backup", "browser", "client", "cloud", "command", "configure", "connect", "console", "control", "desktop", "drive",
        "editor", "engine", "for", "games", "launcher", "mail", "manager", "meetings", "monitor", "password", "player", "reader", "remote", "rooms", "runtime",
        "security", "server", "service", "studio", "suite", "support", "sync", "system", "tool", "toolkit", "tools", "update", "updater", "viewer", "vpn",
        "windows", "workplace", "workspace",
    };

    public static string CleanVendor(string? vendor)
    {
        if (string.IsNullOrWhiteSpace(vendor))
        {
            return string.Empty;
        }

        var v = ContactDetails().Replace(vendor, string.Empty).Trim().TrimEnd(',');
        for (var i = 0; i < 3; i++)
        {
            var next = CompanySuffix().Replace(v, string.Empty).Trim().TrimEnd(',', '.').Trim();
            if (next == v)
            {
                break;
            }

            v = next;
        }

        return v.Length == 0 ? vendor.Trim() : v;
    }

    /// <summary>
    /// Removes the vendor prefix, version and architecture from a product name. The vendor stays when what's left wouldn't
    /// say which app it is.
    /// </summary>
    public static string CleanProductName(string? name, string? vendor, string? version) => CleanProductName(name, vendor, version, InstallerAnalysis.CurrentReader);

    /// <param name="reader">The <see cref="InstallerAnalysis.Reader"/> of the release whose name this is.</param>
    internal static string CleanProductName(string? name, string? vendor, string? version, int reader)
    {
        name ??= string.Empty;
        vendor ??= string.Empty;
        version ??= string.Empty;
        var n = WebAddress().Replace(name, string.Empty).Trim();

        // The series of a .NET runtime is part of its name, as 8.0 and 9.0 are installed side by side.
        n = WithoutVersion(n, version, reader >= 2 ? InstalledAppNames.DotNetSeries(n, version) : string.Empty);
        n = ScopeOrArchitectureNote().Replace(n, " ");
        n = ArchitectureSuffix().Replace(n, " ");
        n = Regex.Replace(n, @"\([\s,]+", "(");
        n = Regex.Replace(n, @"[\s,]+\)", ")");
        n = TrimEdges(n);
        n = InstallerSuffix().Replace(n, string.Empty);
        n = Regex.Replace(n, @"\s+(?:v\.?|version)$", string.Empty, RegexOptions.IgnoreCase);
        n = TrimEdges(n);
        n = SeriesOnly(n, version);
        if (!string.IsNullOrWhiteSpace(vendor) && n.StartsWith(vendor + " ", StringComparison.OrdinalIgnoreCase) && n.Length > vendor.Length + 1
            && !n[(vendor.Length + 1)..].Split([' ', '|', '-', '(', ')'], StringSplitOptions.RemoveEmptyEntries).All(w => GenericWords.Contains(w) || w.All(c => char.IsDigit(c) || c == '.')))
        {
            n = n[(vendor.Length + 1)..].Trim();
        }

        return n.Length == 0 ? name.Trim() : n;
    }

    [GeneratedRegex(@"\s*[-|(]?\s*https?://\S+", RegexOptions.IgnoreCase)]
    private static partial Regex WebAddress();

    /// <summary>A version in a name, with a revision such as the -1 of GIMP 2.10.36-1.</summary>
    [GeneratedRegex(@"(?<=[\s_(-])v?(?<number>\d+(?:\.\d+)+)(?:-\d{1,3})?(?![A-Za-z0-9.])", RegexOptions.IgnoreCase)]
    private static partial Regex VersionInName();

    /// <summary>
    /// Replaces the app's version in its name. The name may have less of it, as in GIMP 3.0.8 for 3.0.8.0, or more. A number
    /// that isn't the version, as in Windows 11 Agent, stays.
    /// </summary>
    private static string WithoutVersion(string name, string version, string replacement)
    {
        var whole = version.Trim();
        if (whole.Length == 0)
        {
            return name;
        }

        // The version wildcard starts at a digit, so letters before it stay, as in v2.4 and R5.
        string With(Match m) => replacement != InstalledAppNames.VersionWildcard ? replacement
            : m.Value.IndexOfAny([.. "0123456789"]) is >= 0 and var digit ? m.Value[..digit] + replacement : "*";
        var revision = whole.Contains('.') ? @"(?:-\d{1,3})?" : string.Empty;
        var n = Regex.Replace(name, $@"(?<=[\s_(-])v?{Regex.Escape(whole)}{revision}(?![A-Za-z0-9.])", With, RegexOptions.IgnoreCase);
        var numbers = whole.TrimStart('v', 'V').Split(['-', '+', ' '], 2)[0];
        static bool Starts(string longer, string shorter) => (longer + ".").StartsWith(shorter + ".", StringComparison.Ordinal);
        return VersionInName().Replace(n, m => m.Groups["number"].Value is var number && (Starts(numbers, number) || (numbers.Contains('.') && Starts(number, numbers))) ? With(m) : m.Value);
    }

    /// <summary>
    /// What the uninstall step looks for. The toolkit finds entries that contain the name, so a name whose version was in the
    /// middle needs a wildcard there: "Contoso Tools" isn't in "Contoso 2.4 Tools". It only takes a version, so Contoso
    /// Agent Tools stays. A shared runtime keeps its series and
    /// kind of processor, or the step would uninstall every copy, and with them what other apps on the PC need.
    /// </summary>
    internal static (string Name, string Match) UninstallName(string entryName, string version, int reader = InstallerAnalysis.CurrentReader)
    {
        if (reader >= 2 && InstalledAppNames.StaysBesideOthers(entryName))
        {
            var runtime = InstalledAppNames.DetectionName(entryName, version).TrimEnd('*').TrimEnd();
            return runtime.Contains('*') ? (runtime + "*", "Wildcard") : (runtime, string.Empty);
        }

        var name = CleanProductName(entryName, string.Empty, version, reader);
        if (name.Length == 0 || entryName.Contains(name, StringComparison.OrdinalIgnoreCase))
        {
            return (name, string.Empty);
        }

        if (entryName.IndexOfAny(['[', ']', '*', '?']) >= 0)
        {
            return (entryName.Trim(), "Exact");
        }

        if (reader < 3)
        {
            return (WithoutVersion(entryName.Trim(), version, "*").TrimEnd('*') + "*", "Wildcard");
        }

        // What comes after the version can change with it too, as in "2.4.1 Console (build 77)".
        var wildcard = WithoutVersion(entryName.Trim(), version, InstalledAppNames.VersionWildcard);
        if (wildcard.IndexOf(InstalledAppNames.VersionWildcard, StringComparison.Ordinal) is >= 0 and var at)
        {
            at += InstalledAppNames.VersionWildcard.Length;
            wildcard = wildcard[..at] + InstalledAppNames.WithoutRelease(wildcard[at..]);
        }

        return (wildcard.TrimEnd('*', ' ') + "*", "Wildcard");
    }

    /// <summary>The name earlier releases made, for recognising the rules they filled in.</summary>
    internal static string EarlierProductName(string name, string version)
    {
        var n = name.Trim();
        if (!string.IsNullOrWhiteSpace(version))
        {
            var trimmed = version.Trim();
            n = Regex.Replace(n, $@"(?<=[\s_(-])v?{Regex.Escape(trimmed)}(?![A-Za-z0-9.])", string.Empty, RegexOptions.IgnoreCase);
            if (string.Join('.', trimmed.Split('.').Take(2)) is var shorter && shorter.Contains('.'))
            {
                n = Regex.Replace(n, $@"(?<=[\s_(-])v?{Regex.Escape(shorter)}(?![A-Za-z0-9.])", string.Empty, RegexOptions.IgnoreCase);
            }
        }

        n = Regex.Replace(n, @"[\s_\-]*\(?(?<![a-zA-Z0-9])(x64|x86|64-bit|32-bit|amd64|arm64)(?![a-zA-Z0-9])\)?", " ", RegexOptions.IgnoreCase);
        n = Regex.Replace(n, @"\s{2,}", " ").Trim(' ', '-', '_', '(', ')');
        n = InstallerSuffix().Replace(n, string.Empty);
        n = Regex.Replace(n, @"\s+v\.?$", string.Empty, RegexOptions.IgnoreCase);
        n = Regex.Replace(n, @"\s{2,}", " ").Trim(' ', '-', '_', '(', ')');
        return n.Length == 0 ? name.Trim() : n;
    }

    /// <summary>Drops what removing the version leaves behind, but not the closing bracket of a name such as "PowerToys (Preview)".</summary>
    private static string TrimEdges(string text)
    {
        var t = Regex.Replace(Regex.Replace(text, @"\(\s*\)", " "), @"\s{2,}", " ").Trim(' ', '-', '_');
        while (t.Length > 0 && ((t[^1] == ')' && t.Count(c => c == ')') > t.Count(c => c == '(')) || t[^1] == '('))
        {
            t = t[..^1].TrimEnd(' ', '-', '_');
        }

        while (t.Length > 0 && ((t[0] == '(' && t.Count(c => c == '(') > t.Count(c => c == ')')) || t[0] == ')'))
        {
            t = t[1..].TrimStart(' ', '-', '_');
        }

        return t.Length > 1 && t[0] == '(' && t[^1] == ')' && t.IndexOf(')') == t.Length - 1 ? t[1..^1].Trim() : t;
    }

    /// <summary>
    /// Python 3.13.17 calls its version 3.13.17150.0, so the version in its name never matches. The series stays in the name,
    /// as 3.13 and 3.14 are installed side by side.
    /// </summary>
    private static string SeriesOnly(string name, string version)
    {
        var series = version.Trim().Split('.');
        return series.Length < 3 ? name
            : Regex.Replace(name, $@"(?<=\s)({Regex.Escape(string.Join('.', series.Take(2)))})(?:\.\d+)+$", "$1");
    }
}
