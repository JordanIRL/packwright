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
    public static PackageProject CreateForRemovalFromInstaller(string installerPath, string author = "", string company = "")
    {
        var project = CreateFromInstaller(installerPath, author, company);
        project.RemediationOnly = true;
        project.Detection.Rules.Clear();
        return project;
    }

    /// <summary>
    /// Reads an installer into a removal remediation project to populate the app name, publisher,
    /// MSI codes and silent uninstall switches, keeping scope, processes and leftover cleanup.
    /// </summary>
    public static InstallerAnalysis PopulateRemovalFromInstaller(PackageProject project, string installerPath, InstallerAnalysis? analysis = null)
    {
        analysis ??= InstallerAnalyzer.Analyze(installerPath);

        // Replace any previously read installer metadata and generated install/uninstall/detection rules,
        // while keeping custom leftover cleanup steps and processes to close.
        project.Files.Clear();
        project.Install.Main.Clear();
        project.Detection.Rules.Clear();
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
            project.Uninstall.Main.Insert(insertIndex++, step);
        }

        if (!project.RemediationOnly)
        {
            AddDefaultDetection(project, analysis);
        }

        return analysis;
    }

    /// <summary>Creates a ready-to-build project from an installer file.</summary>
    public static PackageProject CreateFromInstaller(string installerPath, string author = "", string company = "")
    {
        var project = CreateEmpty(author, company);
        var analysis = InstallerAnalyzer.Analyze(installerPath);
        // Only apply deployment preferences to a new package. Adding a file to an
        // existing or imported project must not change its prompts or run context.
        ApplyNewPackagePreferences(project);
        if (analysis.Framework == InstallerFramework.Squirrel)
        {
            project.Intune.InstallExperience = "user";
            project.App.RequireAdmin = false;
        }

        AddInstaller(project, installerPath, analysis, populateMetadata: true);
        return project;
    }

    /// <summary>
    /// The preferences every new package starts with, whichever installer it's for: the progress window sits in the
    /// bottom-right corner, people can move it, and it shows live progress (Windows Installer percentage for MSIs,
    /// elapsed time for EXEs).
    /// </summary>
    public static void ApplyNewPackagePreferences(PackageProject project)
    {
        project.Toolkit.BalloonNotifications = false;
        foreach (var type in Enum.GetValues<DeploymentType>())
        {
            var progress = project.Experience.GetProgress(type);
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

        AddDefaultSteps(project, file, analysis, onlyIntoEmpty: true);
        AddDefaultDetection(project, analysis);

        project.Detection.Requirements.Architecture = ProjectLinks.RequirementFor(app.Architecture);

        return file;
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
                        : step.Values.All(v => string.Equals(s.Get(v.Key), v.Value, StringComparison.OrdinalIgnoreCase))));
                if (!already)
                {
                    target.Add(step);
                }
            }
        }
    }

    private static void AddStepsTo(PackageProject project, PackageFile file, InstallerAnalysis analysis, string appName)
    {
        var fileRef = file.RelativeTarget;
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
                var name = CleanProductName(analysis.BestName, string.Empty, analysis.BestVersion);
                var uninstallMsi = string.Equals(analysis.KnownUninstallType, "MSI", StringComparison.OrdinalIgnoreCase);
                project.Uninstall.Main.Add(StepCatalog.Create("uninstall-app", new Dictionary<string, string>
                {
                    ["Name"] = string.IsNullOrWhiteSpace(name) ? appName : name,
                    ["ApplicationType"] = uninstallMsi ? "MSI" : "EXE",
                    ["ArgumentList"] = uninstallMsi ? string.Empty : analysis.SilentUninstallArgs,
                }));
                // EXEs have no standard repair command. Running setup again is already tested by Reinstall.
                break;
            }

            case InstallerKind.Msix:
                project.Install.Main.Add(StepCatalog.Create("msix-install", new Dictionary<string, string> { ["PackagePath"] = fileRef }));
                project.Uninstall.Main.Add(StepCatalog.Create("msix-remove", new Dictionary<string, string> { ["PackageName"] = analysis.PackageIdentityName }));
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

    [GeneratedRegex(@"[\s_\-]*\(?(?<![a-zA-Z0-9])(x64|x86|64-bit|32-bit|amd64|arm64)(?![a-zA-Z0-9])\)?", RegexOptions.IgnoreCase)]
    private static partial Regex ArchitectureSuffix();

    [GeneratedRegex(@"(?:[\s_\-]+(?:Full|Offline|Web|Online))?[\s_\-]+(Setup|Installer|Install)$", RegexOptions.IgnoreCase)]
    private static partial Regex InstallerSuffix();

    public static string CleanVendor(string vendor)
    {
        var v = vendor.Trim().TrimEnd(',');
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

    /// <summary>Removes the vendor prefix, version and architecture from a product name.</summary>
    public static string CleanProductName(string name, string vendor, string version)
    {
        var n = name.Trim();
        if (!string.IsNullOrWhiteSpace(version))
        {
            var trimmedVersion = version.Trim();
            n = Regex.Replace(n, $@"(?<=[\s_(-])v?{Regex.Escape(trimmedVersion)}(?![A-Za-z0-9.])", string.Empty, RegexOptions.IgnoreCase);
            var shortVersion = string.Join('.', trimmedVersion.Split('.').Take(2));
            if (shortVersion.Contains('.'))
            {
                n = Regex.Replace(n, $@"(?<=[\s_(-])v?{Regex.Escape(shortVersion)}(?![A-Za-z0-9.])", string.Empty, RegexOptions.IgnoreCase);
            }
        }

        n = ArchitectureSuffix().Replace(n, " ");
        n = Regex.Replace(n, @"\s{2,}", " ").Trim(' ', '-', '_', '(', ')');
        n = InstallerSuffix().Replace(n, string.Empty);
        n = Regex.Replace(n, @"\s+v\.?$", string.Empty, RegexOptions.IgnoreCase);
        n = Regex.Replace(n, @"\s{2,}", " ").Trim(' ', '-', '_', '(', ')');
        if (!string.IsNullOrWhiteSpace(vendor) && n.StartsWith(vendor + " ", StringComparison.OrdinalIgnoreCase) && n.Length > vendor.Length + 1)
        {
            n = n[(vendor.Length + 1)..].Trim();
        }

        return n.Length == 0 ? name.Trim() : n;
    }
}
