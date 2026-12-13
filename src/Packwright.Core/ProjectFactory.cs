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

    /// <summary>Creates a ready-to-build project from an installer file.</summary>
    public static PackageProject CreateFromInstaller(string installerPath, string author = "", string company = "")
    {
        var project = CreateEmpty(author, company);
        var analysis = InstallerAnalyzer.Analyze(installerPath);
        AddInstaller(project, installerPath, analysis, populateMetadata: true);
        return project;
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

        if (!string.IsNullOrWhiteSpace(analysis.Architecture) && analysis.Kind is InstallerKind.Msi or InstallerKind.Msix)
        {
            app.Architecture = analysis.Architecture;
        }

        if (!string.IsNullOrWhiteSpace(analysis.Language))
        {
            app.Language = analysis.Language;
        }

        AddDefaultSteps(project, file, analysis);
        AddDefaultDetection(project, analysis);

        var intune = project.Intune;
        if (string.IsNullOrWhiteSpace(intune.Publisher))
        {
            intune.Publisher = app.Vendor;
        }

        project.Detection.Requirements.Architecture = app.Architecture switch
        {
            "x86" => "x64x86",
            "arm64" => "arm64",
            _ => "x64",
        };

        return file;
    }

    public static void AddDefaultSteps(PackageProject project, PackageFile file, InstallerAnalysis analysis)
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
                    ["Name"] = string.IsNullOrWhiteSpace(name) ? project.App.Name : name,
                    ["ApplicationType"] = uninstallMsi ? "MSI" : "EXE",
                    ["ArgumentList"] = uninstallMsi ? string.Empty : analysis.SilentUninstallArgs,
                }));
                project.Repair.Main.Add(StepCatalog.Create("exe", new Dictionary<string, string>
                {
                    ["FilePath"] = fileRef,
                    ["ArgumentList"] = analysis.SilentInstallArgs,
                }));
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

        switch (analysis.Kind)
        {
            case InstallerKind.Msi when !string.IsNullOrWhiteSpace(analysis.ProductCode):
                project.Detection.Rules.Add(new DetectionRule
                {
                    Kind = DetectionKind.Msi,
                    ProductCode = analysis.ProductCode,
                    ProductVersion = analysis.ProductVersion,
                    Operator = ComparisonOperator.GreaterThanOrEqual,
                });
                break;
            case InstallerKind.Msix:
                project.Detection.Rules.Add(new DetectionRule
                {
                    Kind = DetectionKind.Script,
                    Script = DetectionScriptGenerator.MsixScript(analysis.PackageIdentityName, analysis.ProductVersion),
                });
                break;
            case InstallerKind.Exe:
                project.Detection.Rules.Add(new DetectionRule
                {
                    Kind = DetectionKind.UninstallEntry,
                    DisplayName = CleanProductName(analysis.BestName, string.Empty, analysis.BestVersion) + "*",
                    MinimumVersion = analysis.BestVersion,
                    Operator = ComparisonOperator.GreaterThanOrEqual,
                });
                break;
        }
    }

    [GeneratedRegex(@"\b(Inc|Inc\.|LLC|Ltd|Ltd\.|GmbH|Corporation|Corp\.|Co\.|S\.A\.|B\.V\.|AB|AG|Limited)\.?$", RegexOptions.IgnoreCase)]
    private static partial Regex CompanySuffix();

    [GeneratedRegex(@"\s*\(?\b(x64|x86|64-bit|32-bit|amd64|arm64)\b\)?", RegexOptions.IgnoreCase)]
    private static partial Regex ArchitectureSuffix();

    public static string CleanVendor(string vendor)
    {
        var v = vendor.Trim().TrimEnd(',', '.');
        for (var i = 0; i < 2; i++)
        {
            v = CompanySuffix().Replace(v, string.Empty).Trim().TrimEnd(',', '.').Trim();
        }

        return v.Length == 0 ? vendor.Trim() : v;
    }

    /// <summary>Removes the vendor prefix, version and architecture from a product name.</summary>
    public static string CleanProductName(string name, string vendor, string version)
    {
        var n = name.Trim();
        if (!string.IsNullOrWhiteSpace(version))
        {
            n = n.Replace(version, string.Empty, StringComparison.OrdinalIgnoreCase);
            var shortVersion = string.Join('.', version.Split('.').Take(2));
            if (shortVersion.Contains('.'))
            {
                n = Regex.Replace(n, $@"\b{Regex.Escape(shortVersion)}\b", string.Empty);
            }
        }

        n = ArchitectureSuffix().Replace(n, string.Empty);
        n = Regex.Replace(n, @"\s+(Setup|Installer|Install)$", string.Empty, RegexOptions.IgnoreCase);
        n = Regex.Replace(n, @"\s+v\.?$", string.Empty, RegexOptions.IgnoreCase);
        n = Regex.Replace(n, @"\s{2,}", " ").Trim(' ', '-', '_', '(', ')');
        if (!string.IsNullOrWhiteSpace(vendor) && n.StartsWith(vendor + " ", StringComparison.OrdinalIgnoreCase) && n.Length > vendor.Length + 1)
        {
            n = n[(vendor.Length + 1)..].Trim();
        }

        return n.Length == 0 ? name.Trim() : n;
    }
}
