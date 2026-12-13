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

    /// <summary>EXE or MSI: how the installed product is removed.</summary>
    [JsonPropertyName("uninstallType")] public string UninstallType { get; init; } = "EXE";

    [JsonPropertyName("notes")] public string[] Notes { get; init; } = [];

    public bool Matches(InstallerAnalysis analysis)
    {
        if (Product is null && File is null)
        {
            return false;
        }

        static bool Match(string? pattern, params string[] values) =>
            pattern is null || values.Any(v => !string.IsNullOrWhiteSpace(v) && Regex.IsMatch(v, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)));

        return Match(Product, analysis.ProductName, analysis.FileDescription)
            && Match(File, analysis.FileName)
            && Match(Company, analysis.CompanyName, analysis.Manufacturer);
    }
}

/// <summary>Packwright's list of apps with known silent switches.</summary>
public static class KnownInstallers
{
    private static readonly Lazy<IReadOnlyList<KnownInstaller>> Catalogue = new(Load);

    public static IReadOnlyList<KnownInstaller> All => Catalogue.Value;

    public static KnownInstaller? Find(InstallerAnalysis analysis) => All.FirstOrDefault(k => k.Matches(analysis));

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
        analysis.SwitchCandidates.RemoveAll(c => c.Install == known.Install && c.Uninstall == known.Uninstall);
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
