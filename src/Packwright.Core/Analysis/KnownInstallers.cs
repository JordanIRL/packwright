using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Packwright.Core.Models;

namespace Packwright.Core.Analysis;

/// <summary>An app whose silent switches are recorded in Packwright's list of known installers.</summary>
public sealed class KnownInstaller
{
    [JsonPropertyName("app")] public string App { get; init; } = string.Empty;

    /// <summary>Pattern matched against the product name or file description.</summary>
    [JsonPropertyName("product")] public string? Product { get; init; }

    /// <summary>Pattern matched against the file name.</summary>
    [JsonPropertyName("file")] public string? File { get; init; }

    /// <summary>Pattern matched against the company name or manufacturer.</summary>
    [JsonPropertyName("company")] public string? Company { get; init; }

    [JsonPropertyName("install")] public string Install { get; init; } = string.Empty;
    [JsonPropertyName("uninstall")] public string Uninstall { get; init; } = string.Empty;

    /// <summary>Uninstall switches earlier releases recorded that need someone at the device.</summary>
    [JsonPropertyName("earlierUninstall")] public string[] EarlierUninstall { get; init; } = [];

    /// <summary>EXE or MSI: how the installed product is removed.</summary>
    [JsonPropertyName("uninstallType")] public string UninstallType { get; init; } = "EXE";

    /// <summary>Alternate publisher names (for example after a vendor rebrand) matched alongside the primary vendor.</summary>
    [JsonPropertyName("publishers")] public string[] Publishers { get; init; } = [];

    /// <summary>Alternate display names the app may register in Windows Installed apps.</summary>
    [JsonPropertyName("names")] public string[] Names { get; init; } = [];

    /// <summary>The start of the name the app has in Installed apps, when its installer doesn't say it.</summary>
    [JsonPropertyName("displayName")] public string DisplayName { get; init; } = string.Empty;

    /// <summary>Default process names (without .exe) closed before removal.</summary>
    [JsonPropertyName("processes")] public string[] Processes { get; init; } = [];

    /// <summary>PowerShell lines that put right what the installer itself leaves broken. A new package runs them after the install and before the uninstall.</summary>
    [JsonPropertyName("afterInstall")] public string[] AfterInstall { get; init; } = [];

    /// <summary>Says on that step why it's there.</summary>
    [JsonPropertyName("afterInstallNote")] public string AfterInstallNote { get; init; } = string.Empty;

    [JsonPropertyName("notes")] public string[] Notes { get; init; } = [];

    /// <summary>
    /// MSI plug-ins the installer can add, which its uninstall leaves. A package that turns them off can still meet them on a
    /// PC where someone else installed the app, and its own test never sees them.
    /// </summary>
    [JsonPropertyName("plugIns")] public KnownPlugIn[] PlugIns { get; init; } = [];

    public bool Matches(InstallerAnalysis analysis)
    {
        if (Product is null && File is null)
        {
            return false;
        }

        static bool Match(string? pattern, params string[] values) =>
            pattern is null || values.Any(v => !string.IsNullOrWhiteSpace(v) && Regex.IsMatch(v, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)));

        return Match(Product, analysis.ProductName, analysis.FileDescription, ProjectFactory.CleanProductName(analysis.ProductName, string.Empty, analysis.BestVersion))
            && Match(File, analysis.FileName)
            && Match(Company, analysis.CompanyName, analysis.Manufacturer);
    }
}

/// <summary>An app of its own that another app's installer adds, such as Zoom's plug-in for Citrix Workspace.</summary>
public sealed class KnownPlugIn
{
    /// <summary>Its name in Installed apps.</summary>
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;

    [JsonPropertyName("publishers")] public string[] Publishers { get; init; } = [];

    /// <summary>Something else that can use the same plug-in, so people may still need it once the app is gone.</summary>
    [JsonPropertyName("alsoUsedBy")] public string AlsoUsedBy { get; init; } = string.Empty;
}

/// <summary>Packwright's list of apps with known silent switches.</summary>
public static class KnownInstallers
{
    /// <summary>The plug-in with this name in Installed apps that the project's installer can add.</summary>
    public static KnownPlugIn? PlugIn(KnownInstaller? known, Step step) =>
        step.Type == "uninstall-app"
            ? known?.PlugIns.FirstOrDefault(p => Generation.Ps.SplitList(step.Get("Name")).Select(Generation.Ps.UnescapeVariables).Contains(p.Name, StringComparer.OrdinalIgnoreCase))
            : null;

    private static readonly Lazy<IReadOnlyList<KnownInstaller>> Catalogue = new(Load);

    public static IReadOnlyList<KnownInstaller> All => Catalogue.Value;

    public static KnownInstaller? Find(InstallerAnalysis analysis) => All.FirstOrDefault(k => k.Matches(analysis));

    public static KnownInstaller? FindByApp(string? appName) =>
        string.IsNullOrWhiteSpace(appName)
            ? null
            : All.FirstOrDefault(k => string.Equals(k.App, appName.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Finds the known app matching an installer analysis or, when none is attached, the project's app name and publisher.</summary>
    public static KnownInstaller? FindFor(PackageProject project, InstallerAnalysis? analysis)
    {
        if (analysis is not null)
        {
            return FindByApp(analysis.KnownApp) ?? Find(analysis);
        }

        var name = (project.App.Name ?? string.Empty).Trim();
        var title = project.App.DisplayTitle.Trim();
        if (name.Length == 0 && title.Length == 0)
        {
            return null;
        }

        var vendor = (project.App.Vendor ?? string.Empty).Trim();
        foreach (var entry in All)
        {
            var nameMatches = string.Equals(entry.App, name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(entry.App, title, StringComparison.OrdinalIgnoreCase)
                || entry.Names.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase) || string.Equals(n, title, StringComparison.OrdinalIgnoreCase));
            if (!nameMatches)
            {
                continue;
            }

            if (vendor.Length == 0 || entry.Company is null
                || Regex.IsMatch(vendor, entry.Company, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))
                || entry.Publishers.Any(p => string.Equals(ProjectFactory.CleanVendor(p), ProjectFactory.CleanVendor(vendor), StringComparison.OrdinalIgnoreCase)))
            {
                return entry;
            }
        }

        return null;
    }

    /// <summary>Puts the known app's switches first when the installer matches an entry.</summary>
    public static void Apply(InstallerAnalysis analysis)
    {
        var known = Find(analysis);
        if (known is null)
        {
            return;
        }

        analysis.KnownApp = known.App;
        analysis.Evidence.Add($"It matches {known.App} in Packwright's list of known installers.");
        analysis.SwitchCandidates.RemoveAll(c => SwitchSuggestions.Same(c.Install, known.Install));
        analysis.SwitchCandidates.Insert(0, new SwitchCandidate
        {
            Label = known.App,
            Install = known.Install,
            Uninstall = known.Uninstall,
            Confidence = Confidence.High,
            Source = SwitchSource.KnownApp,
            Reason = $"Recorded for {known.App}.",
        });
        analysis.SilentInstallArgs = known.Install;
        analysis.SilentUninstallArgs = known.Uninstall;
        analysis.Confidence = Confidence.High;
        analysis.KnownUninstallType = known.UninstallType;
        if (analysis.Entry is null && known.DisplayName.Length > 0)
        {
            analysis.Entry = new DeclaredEntry { DisplayName = known.DisplayName, Source = "Packwright's list of known apps" };
        }

        analysis.Notes.AddRange(known.Notes);
    }

    private static IReadOnlyList<KnownInstaller> Load()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var name = assembly.GetManifestResourceNames().First(n => n.EndsWith("known-installers.json", StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(name)!;
        return JsonSerializer.Deserialize<List<KnownInstaller>>(stream) ?? [];
    }
}
