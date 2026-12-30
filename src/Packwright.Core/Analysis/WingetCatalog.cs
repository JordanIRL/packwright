using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Packwright.Core.Models;
using YamlDotNet.RepresentationModel;

namespace Packwright.Core.Analysis;

/// <summary>Reads folders and files of the winget community catalogue (the microsoft/winget-pkgs repository).</summary>
public interface IWingetRepository
{
    /// <summary>The names of the folders and files directly inside <paramref name="path"/>, or an empty list when it doesn't exist.</summary>
    Task<IReadOnlyList<string>> ListAsync(string path, CancellationToken ct);

    /// <summary>The text of a file, or null when it doesn't exist.</summary>
    Task<string?> ReadAsync(string path, CancellationToken ct);

    /// <summary>The web address of a file, to show where the switches came from.</summary>
    string UrlOf(string path);
}

/// <summary>Thrown when the catalogue can't be reached, with a reason to show as it is.</summary>
public sealed class WingetUnavailableException(string message) : Exception(message);

/// <summary>Reads the catalogue from GitHub: folder listings from its API, files from raw.githubusercontent.com.</summary>
public sealed class GitHubWingetRepository(HttpClient http) : IWingetRepository
{
    private const string Api = "https://api.github.com/repos/microsoft/winget-pkgs/contents/";
    private const string Raw = "https://raw.githubusercontent.com/microsoft/winget-pkgs/master/";
    private static readonly Dictionary<string, (long Read, IReadOnlyList<string> Names)> Listings = new(StringComparer.Ordinal);

    /// <summary>How long a listing is used again. GitHub limits lookups, but new versions keep arriving while the app is open.</summary>
    private static readonly TimeSpan ListingLifetime = TimeSpan.FromHours(1);

    public async Task<IReadOnlyList<string>> ListAsync(string path, CancellationToken ct)
    {
        lock (Listings)
        {
            if (Listings.TryGetValue(path, out var cached) && Stopwatch.GetElapsedTime(cached.Read) < ListingLifetime)
            {
                return cached.Names;
            }
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, Api + EscapePath(path) + "?ref=master");
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Packwright", "1.0"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await Send(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return [];
        }

        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            var reset = response.Headers.TryGetValues("X-RateLimit-Reset", out var values)
                && long.TryParse(values.FirstOrDefault(), out var epoch)
                && epoch is >= 0 and <= 253402300799L
                ? DateTimeOffset.FromUnixTimeSeconds(epoch).ToLocalTime().ToString("HH:mm", CultureInfo.CurrentCulture)
                : null;
            throw new WingetUnavailableException(reset is null
                ? "GitHub turned the lookup away. It allows about 60 lookups an hour from one network; try again later."
                : $"GitHub allows about 60 lookups an hour from one network, and that limit was reached. Try again after {reset}.");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new WingetUnavailableException($"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase}.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        JsonDocument doc;
        try
        {
            doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        }
        catch (JsonException)
        {
            throw new WingetUnavailableException("GitHub returned an unexpected response.");
        }

        using var _ = doc;
        var names = doc.RootElement.ValueKind == JsonValueKind.Array
            ? doc.RootElement.EnumerateArray().Select(e => e.TryGetProperty("name", out var n) ? n.GetString() : null).OfType<string>().ToList()
            : [];
        lock (Listings)
        {
            Listings[path] = (Stopwatch.GetTimestamp(), names);
        }

        return names;
    }

    public async Task<string?> ReadAsync(string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, UrlOf(path));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Packwright", "1.0"));
        using var response = await Send(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new WingetUnavailableException($"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase}.");
        }

        return await response.Content.ReadAsStringAsync(ct);
    }

    public string UrlOf(string path) => Raw + EscapePath(path);

    private async Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new WingetUnavailableException($"Couldn't reach GitHub: {ex.Message}");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new WingetUnavailableException("GitHub didn't answer in time.");
        }
    }

    private static string EscapePath(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
}

/// <summary>One installer listed in a winget manifest, with the package-wide values filled in.</summary>
public sealed record WingetInstaller(string Architecture, string InstallerType, string Scope, string Silent, string Custom, string Sha256, string Url)
{
    /// <summary>The manifest's ProductCode: an MSI product code, or the app's key under the Uninstall registry key.</summary>
    public string ProductCode { get; init; } = string.Empty;

    /// <summary>The app's first Installed apps entry, when the manifest lists one.</summary>
    public WingetAppsEntry? Entry { get; init; }
}

/// <summary>An entry of AppsAndFeaturesEntries: how the app shows in Installed apps.</summary>
public sealed record WingetAppsEntry(string DisplayName, string Publisher, string ProductCode, string InstallerType)
{
    /// <summary>The version Installed apps shows. Manifests leave it out when it's the package's own version.</summary>
    public string DisplayVersion { get; init; } = string.Empty;
}

/// <summary>The parts of a winget installer manifest Packwright uses.</summary>
public sealed record WingetManifest(string Id, string Version, IReadOnlyList<WingetInstaller> Installers)
{
    /// <summary>Reads an installer manifest, or a single-file manifest from older entries.</summary>
    public static WingetManifest Parse(string yaml)
    {
        if (Root(yaml) is not { } root)
        {
            return new WingetManifest(string.Empty, string.Empty, []);
        }

        var shared = Read(root, null);
        var installers = new List<WingetInstaller>();
        if (Child(root, "Installers") is YamlSequenceNode list)
        {
            installers.AddRange(list.Children.OfType<YamlMappingNode>().Select(node => Read(node, shared)));
        }

        if (installers.Count == 0)
        {
            installers.Add(shared);
        }

        return new WingetManifest(Scalar(root, "PackageIdentifier"), Scalar(root, "PackageVersion"), installers);
    }

    internal static YamlMappingNode? Root(string yaml)
    {
        var stream = new YamlStream();
        using var reader = new StringReader(yaml);
        stream.Load(reader);
        return stream.Documents.Count == 0 ? null : stream.Documents[0].RootNode as YamlMappingNode;
    }

    private static WingetInstaller Read(YamlMappingNode node, WingetInstaller? shared)
    {
        var switches = Child(node, "InstallerSwitches") as YamlMappingNode;
        string Pick(string value, string? fallback) => string.IsNullOrWhiteSpace(value) ? fallback ?? string.Empty : value.Trim();
        var entries = (Child(node, "AppsAndFeaturesEntries") as YamlSequenceNode)?.Children.OfType<YamlMappingNode>().ToList();
        var first = entries?.FirstOrDefault(e => Scalar(e, "DisplayName").Trim() is var dn && dn.Length > 0 && !InstalledAppNames.IsPrerequisite(dn))
            ?? entries?.FirstOrDefault(e => !InstalledAppNames.IsPrerequisite(Scalar(e, "DisplayName").Trim()) && Scalar(e, "ProductCode").Trim().Length > 0)
            ?? entries?.FirstOrDefault(e => !InstalledAppNames.IsPrerequisite(Scalar(e, "DisplayName").Trim()));
        var entry = first is not null
            ? new WingetAppsEntry(
                Pick(Scalar(first, "DisplayName"), shared?.Entry?.DisplayName),
                Pick(Scalar(first, "Publisher"), shared?.Entry?.Publisher),
                Pick(Scalar(first, "ProductCode"), shared?.Entry?.ProductCode),
                Pick(Scalar(first, "InstallerType"), shared?.Entry?.InstallerType).ToLowerInvariant())
            {
                DisplayVersion = Pick(Scalar(first, "DisplayVersion"), shared?.Entry?.DisplayVersion),
            }
            : shared?.Entry;
        return new WingetInstaller(
            Pick(Scalar(node, "Architecture"), shared?.Architecture).ToLowerInvariant(),
            Pick(Scalar(node, "InstallerType"), shared?.InstallerType).ToLowerInvariant(),
            Pick(Scalar(node, "Scope"), shared?.Scope).ToLowerInvariant(),
            Pick(switches is null ? string.Empty : Scalar(switches, "Silent"), shared?.Silent),
            Pick(switches is null ? string.Empty : Scalar(switches, "Custom"), shared?.Custom),
            Pick(Scalar(node, "InstallerSha256"), shared?.Sha256),
            Pick(Scalar(node, "InstallerUrl"), shared?.Url))
        {
            ProductCode = Pick(Scalar(node, "ProductCode"), shared?.ProductCode),
            Entry = entry,
        };
    }

    private static YamlNode? Child(YamlMappingNode node, string key) =>
        node.Children.FirstOrDefault(p => p.Key is YamlScalarNode k && k.Value == key).Value;

    internal static string Scalar(YamlMappingNode node, string key) => Child(node, key) is YamlScalarNode s ? s.Value ?? string.Empty : string.Empty;
}

/// <summary>The parts of a winget locale manifest Packwright uses: who makes the app, its name and what it says about itself.</summary>
/// <param name="Locale">The language it's written in, such as en-US.</param>
/// <param name="DefaultLocale">In the manifest that lists the others, the language that has every detail.</param>
/// <param name="IsPartial">True for a translation, which can leave out what it doesn't change.</param>
public sealed record WingetLocale(string Publisher, string PackageName, string Locale, string DefaultLocale, bool IsPartial, AppDetails Details)
{
    public static WingetLocale Parse(string yaml)
    {
        var root = WingetManifest.Root(yaml);
        string Value(string key) => root is null ? string.Empty : WingetManifest.Scalar(root, key).Trim();
        string First(params string[] keys) => keys.Select(Value).FirstOrDefault(v => v.Length > 0) ?? string.Empty;
        return new WingetLocale(Value("Publisher"), Value("PackageName"), Value("PackageLocale"), Value("DefaultLocale"),
            string.Equals(Value("ManifestType"), "locale", StringComparison.OrdinalIgnoreCase),
            new AppDetails(First("ShortDescription", "Description"), First("PackageUrl", "PublisherUrl"), Value("PrivacyUrl")));
    }
}

/// <summary>Looks an installer up in the winget community catalogue and reads the switches it lists.</summary>
public static partial class WingetCatalog
{
    /// <summary>The switches winget itself uses when a manifest gives an installer type but no switches.</summary>
    public static string DefaultSilent(string installerType) => installerType switch
    {
        "inno" => "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-",
        "nullsoft" => "/S",
        "burn" => "/quiet /norestart",
        _ => string.Empty,
    };

    private static string TypeName(string installerType) => installerType switch
    {
        "inno" => "an Inno Setup installer",
        "nullsoft" => "an NSIS installer",
        "burn" => "a WiX Burn bundle",
        "wix" or "msi" => "an MSI",
        "msix" or "appx" => "an MSIX package",
        "exe" => "an EXE installer",
        "zip" => "a zip file",
        "portable" => "a portable app",
        _ => $"a {installerType} installer",
    };

    /// <summary>Finds the app in the catalogue and reads its switches.</summary>
    /// <param name="installerPath">The installer file, used to match its exact download by SHA-256 when it's on this computer.</param>
    /// <param name="knownIds">Package identifiers found by other means, such as the winget command, tried before Packwright's own search.</param>
    /// <param name="forOneUser">
    /// True when the package installs as the signed-in user. The catalogue often lists one file twice, with a switch that
    /// installs it for one user and another for the whole device.
    /// </param>
    public static async Task<WingetFinding> FindAsync(InstallerAnalysis analysis, string? installerPath, IWingetRepository repo, IReadOnlyList<string>? knownIds = null, CancellationToken ct = default, bool forOneUser = false)
    {
        var finding = new WingetFinding { CheckedUtc = DateTime.UtcNow };
        try
        {
            var knownPackages = new List<string>();
            foreach (var id in knownIds ?? [])
            {
                if (PathOf(id) is { } p && !knownPackages.Contains(p, StringComparer.OrdinalIgnoreCase))
                {
                    knownPackages.Add(p);
                }
            }

            string? hash = null;
            var wantedWords = ProductTokens(analysis.BestName);
            var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            async Task<bool> TryPackagesAsync(IEnumerable<string> candidates)
            {
                WingetFinding? closest = null;
                var closestName = 0.0;
                foreach (var start in candidates.Where(attempted.Add).Take(3))
                {
                    if (await ResolveAsync(start, wantedWords, analysis, TrimVersion(analysis.BestVersion), repo, 0, ct) is not { } resolved)
                    {
                        continue;
                    }

                    var (package, versions) = resolved;
                    var version = PickVersion(versions, analysis.BestVersion);
                    if (version is null)
                    {
                        continue;
                    }

                    var id = IdOf(package);
                    var folder = $"{package}/{version}";
                    var file = $"{folder}/{id}.installer.yaml";
                    var yaml = await repo.ReadAsync(file, ct);
                    if (yaml is null)
                    {
                        file = $"{folder}/{id}.yaml";
                        yaml = await repo.ReadAsync(file, ct);
                    }

                    if (yaml is null)
                    {
                        continue;
                    }

                    var manifest = WingetManifest.Parse(yaml);
                    hash ??= installerPath is not null && File.Exists(installerPath) ? await Sha256Async(installerPath, ct) : string.Empty;
                    var installer = PickInstaller(manifest.Installers, analysis, hash, forOneUser, out var exact);
                    finding = new WingetFinding
                    {
                        CheckedUtc = finding.CheckedUtc,
                        Found = true,
                        Id = string.IsNullOrWhiteSpace(manifest.Id) ? id : manifest.Id,
                        Version = string.IsNullOrWhiteSpace(manifest.Version) ? version : manifest.Version,
                        ManifestUrl = repo.UrlOf(file),
                        ExactFile = exact,
                    };
                    finding.VersionMatched = exact || SameVersion(finding.Version, analysis.BestVersion);
                    if (installer is not null)
                    {
                        finding.InstallerType = installer.InstallerType;
                        finding.Scope = installer.Scope;
                        finding.SwitchesListed = !string.IsNullOrWhiteSpace(installer.Silent);
                        var silent = finding.SwitchesListed ? installer.Silent : DefaultSilent(installer.InstallerType);

                        // Custom switches only add to a silent install; on their own they don't make one.
                        finding.Silent = string.IsNullOrWhiteSpace(silent) ? string.Empty : $"{silent} {installer.Custom}".Trim();
                        finding.ProductCode = InstallerAnalysis.FirstNonEmpty(installer.Entry?.ProductCode, installer.ProductCode);
                        finding.EntryInstallerType = installer.Entry?.InstallerType ?? string.Empty;
                        finding.DisplayName = installer.Entry?.DisplayName ?? string.Empty;
                        finding.DisplayVersion = installer.Entry?.DisplayVersion ?? string.Empty;
                        finding.Publisher = installer.Entry?.Publisher ?? string.Empty;
                    }

                    // Past the best name, only the exact file counts, or this version of a package named just as well, such as
                    // Xampp.8.2 next to Xampp.8.1. Another app can have the same version number.
                    var name = NameScore(start, analysis);
                    if (finding.ExactFile || (finding.VersionMatched && (closest is null || name >= closestName)))
                    {
                        return true;
                    }

                    if (closest is null)
                    {
                        (closest, closestName) = (finding, name);
                    }
                }

                finding = closest ?? finding;
                return closest is not null;
            }

            if (knownPackages.Count > 0 && await TryPackagesAsync(BestFirst(knownPackages, analysis)))
            {
                return finding;
            }

            var searched = await SearchAsync(analysis, repo, ct);
            if (searched.Count == 0 && knownPackages.Count == 0)
            {
                finding.Problem = $"The catalogue has no entry that matches {Describe(analysis)}.";
                return finding;
            }

            if (await TryPackagesAsync(searched))
            {
                return finding;
            }

            finding.Problem = $"The catalogue has no entry Packwright could match to {Describe(analysis)}.";
        }
        catch (WingetUnavailableException ex)
        {
            (finding.Problem, finding.Failed) = (ex.Message, true);
        }
        catch (YamlDotNet.Core.YamlException ex)
        {
            (finding.Problem, finding.Failed) = ($"The catalogue's manifest couldn't be read: {ex.Message}", true);
        }

        return finding;
    }

    /// <summary>
    /// The description and links of the catalogue entry a lookup found. Empty when the entry isn't surely for this app, as a
    /// wrong description is worse than none.
    /// </summary>
    public static async Task<AppDetails> FindDetailsAsync(InstallerAnalysis analysis, WingetFinding finding, IWingetRepository repo, CancellationToken ct = default)
    {
        if (!finding.Found || PathOf(finding.Id) is not { } package)
        {
            return new AppDetails();
        }

        try
        {
            var (main, english) = await ReadLocalesAsync(package, finding, repo, ct);
            if ((main ?? english) is not { } named || !IsSameApp(named, analysis, finding))
            {
                return new AppDetails();
            }

            // A description in a language the app isn't in helps nobody. Links work in any.
            var details = named.Details;
            if (!named.Locale.StartsWith("en", StringComparison.OrdinalIgnoreCase)
                && !(analysis.Language.Length > 0 && named.Locale.StartsWith(analysis.Language, StringComparison.OrdinalIgnoreCase)))
            {
                details = new AppDetails(null, details.InformationUrl, details.PrivacyUrl);
            }

            return english is null ? details : english.Details.Or(details);
        }
        catch (YamlDotNet.Core.YamlException)
        {
            return new AppDetails();
        }
    }

    /// <summary>The entry in the language it was written in, unless that's English, and in English.</summary>
    private static async Task<(WingetLocale? Main, WingetLocale? English)> ReadLocalesAsync(string package, WingetFinding finding, IWingetRepository repo, CancellationToken ct)
    {
        var file = $"{package}/{finding.Version}/{finding.Id}";
        async Task<WingetLocale?> Read(string name) => await repo.ReadAsync(name, ct) is { } yaml ? WingetLocale.Parse(yaml) : null;
        var english = await Read($"{file}.locale.en-US.yaml");
        var main = english is { IsPartial: false } ? null : await Read($"{file}.yaml");
        if (main is { DefaultLocale.Length: > 0, Details.IsEmpty: true })
        {
            main = await Read($"{file}.locale.{main.DefaultLocale}.yaml");
        }

        return (main, english);
    }

    /// <summary>
    /// True when the entry is for the installer's own version and surely this app: the exact file, the same product code, or
    /// the same publisher and name. Another app of the publisher can have the same version number.
    /// </summary>
    internal static async Task<bool> IsSurelyForAsync(InstallerAnalysis analysis, WingetFinding finding, IWingetRepository repo, CancellationToken ct = default)
    {
        if (!IsForInstaller(finding, analysis) || PathOf(finding.Id) is not { } package)
        {
            return false;
        }

        if (finding.ExactFile || (finding.ProductCode.Length > 0 && (string.Equals(finding.ProductCode, analysis.ProductCode, StringComparison.OrdinalIgnoreCase)
            || string.Equals(finding.ProductCode, analysis.Entry?.Key, StringComparison.OrdinalIgnoreCase))))
        {
            return true;
        }

        try
        {
            var (main, english) = await ReadLocalesAsync(package, finding, repo, ct);
            return (main ?? english) is { } named && IsSameApp(named, analysis, finding);
        }
        catch (YamlDotNet.Core.YamlException)
        {
            return false;
        }
    }

    /// <summary>
    /// The newest release of a package after <paramref name="current"/>, or else one that may be later. Null when the catalogue
    /// doesn't have the package, or there's no version to compare with.
    /// </summary>
    internal static async Task<VersionCheck?> FindNewerAsync(string id, string current, IWingetRepository repo, CancellationToken ct = default)
    {
        if (PathOf(id) is not { } package || string.IsNullOrWhiteSpace(current))
        {
            return null;
        }

        var versions = (await repo.ListAsync(package, ct)).Where(IsVersion).ToList();
        if (versions.Count == 0)
        {
            return null;
        }

        var own = new ReleaseNumber(current);
        var later = versions.Select(v => new ReleaseNumber(v)).Select(v => (Release: v, IsLater: v.IsAfter(own))).Where(v => v.IsLater != Later.No)
            .OrderByDescending(v => v.IsLater).ThenBy(v => v.Release.IsPreRelease).ThenByDescending(v => v.Release);
        foreach (var (release, isLater) in later)
        {
            // A folder with a bare number can hold a package of its own, such as PostgreSQL.17. The manifest tells them apart.
            foreach (var file in new[] { $"{package}/{release.Text}/{id}.installer.yaml", $"{package}/{release.Text}/{id}.yaml" })
            {
                if (await repo.ReadAsync(file, ct) is not null)
                {
                    return new VersionCheck(isLater == Later.Yes ? VersionCheckOutcome.Newer : VersionCheckOutcome.PerhapsNewer, id, current, release.Text, repo.UrlOf(file));
                }
            }
        }

        return new VersionCheck(VersionCheckOutcome.UpToDate, id, current);
    }

    /// <summary>True for the exact file, or when both the publisher and the name of the app agree.</summary>
    private static bool IsSameApp(WingetLocale entry, InstallerAnalysis analysis, WingetFinding finding)
    {
        if (finding.ExactFile)
        {
            return true;
        }

        if (!IsSamePublisher(entry.Publisher, analysis.BestPublisher))
        {
            return false;
        }

        // A publisher can have many apps with names alike, such as SQL Server Management Studio and Management Objects, so every
        // word counts. The publisher's own don't, as one of the two often leaves them out.
        var publisher = PublisherWords(entry.Publisher).Concat(PublisherWords(analysis.BestPublisher)).ToHashSet();
        HashSet<string> Words(string name)
        {
            var all = ProductTokens(NameNote().Replace(name, " ")).Where(w => !NameExtras.Contains(w) && !VersionWithProcessor().IsMatch(w)).ToList();
            return all.Where(w => !publisher.Contains(w)).ToHashSet() is { Count: > 0 } rest ? rest : [.. all];
        }

        return Words(entry.PackageName) is { Count: > 0 } theirs && theirs.SetEquals(Words(analysis.BestName));
    }

    /// <summary>Words that many companies have in their names, and legal forms the search doesn't need to know.</summary>
    private static readonly HashSet<string> CommonCompanyWords = new(StringComparer.Ordinal)
    {
        "software", "systems", "system", "solutions", "technologies", "technology", "tech", "group", "holding", "holdings", "services", "service", "team", "it", "digital", "labs", "lab",
        "international", "global", "foundation", "development", "developer", "developers", "project", "authors", "contributors", "community", "studio", "studios", "network", "networks",
        "computing", "computer", "computers", "data", "online", "web", "open", "source", "media", "apps", "app", "enterprises", "industries", "consulting",
        "sro", "aps", "oo", "oy", "oyj", "sp", "zoo", "spzoo", "se", "sas", "kk", "ltda", "lp", "llp", "mbh", "ug", "gbr", "pte", "pvt", "pt", "sl", "eood", "doo", "kft", "zrt", "asa", "and", "of",
    };

    /// <summary>The words that tell a company from others: "Bicom Systems" gives bicom.</summary>
    private static List<string> PublisherWords(string company) => CompanyWords(company).Where(w => w.Length > 1 && !CommonCompanyWords.Contains(w)).ToList();

    /// <summary>
    /// True when one name starts with the other, as Zoom and Zoom Communications do. Names with only common words, such as
    /// The Software Group, have to be the same.
    /// </summary>
    private static bool IsSamePublisher(string one, string other)
    {
        var (a, b) = (PublisherWords(one), PublisherWords(other));
        if (a.Count == 0 || b.Count == 0)
        {
            return Norm(one).Length > 0 && Norm(one) == Norm(other);
        }

        var (shorter, longer) = a.Count <= b.Count ? (a, b) : (b, a);
        return longer.Take(shorter.Count).SequenceEqual(shorter) || string.Concat(a) == string.Concat(b);
    }

    /// <summary>Words in an app's name that say which kind of file or release it is, not which app.</summary>
    private static readonly HashSet<string> NameExtras = new(StringComparer.Ordinal) { "exe", "msi", "msix", "appx", "user", "machine", "wide", "release", "stable", "preview", "versions", "processors", "language", "english" };

    /// <summary>A language, such as (en-US) or (de), or a kind of file or processor in brackets.</summary>
    [GeneratedRegex(@"\(\s*(?:[a-z]{2}|[a-z]{2,3}-[A-Za-z]{2,4}|exe|msi|msix)\s*\)|(?<![\p{L}\d-])[a-z]{2}-[A-Z]{2}(?![\p{L}\d-])", RegexOptions.CultureInvariant)]
    private static partial Regex NameNote();

    /// <summary>A version run together with the kind of processor, as in PowerShell 7-x64.</summary>
    [GeneratedRegex(@"^\d+(?:x64|x86|arm64|64bit|32bit)$")]
    private static partial Regex VersionWithProcessor();

    /// <summary>True when the catalogue entry is a kind of installer whose switches apply to an EXE like this one.</summary>
    public static bool AppliesTo(WingetFinding finding) =>
        finding.Found && !string.IsNullOrWhiteSpace(finding.Silent) && finding.InstallerType is not ("msix" or "appx" or "msi" or "wix" or "portable")
        && !(finding.InstallerType == "zip" && !finding.SwitchesListed);

    /// <summary>Adds what the catalogue says to the installer's suggestions and evidence.</summary>
    /// <param name="forOneUser">True when the package installs as the signed-in user.</param>
    public static void Apply(InstallerAnalysis analysis, WingetFinding finding, bool forOneUser = false)
    {
        forOneUser |= analysis.InstallsForOneUser;
        analysis.Winget = finding;
        analysis.SwitchCandidates.RemoveAll(c => c.Source == SwitchSource.Winget);
        if (finding is { ExactFile: true, Scope: "user" } && !forOneUser && analysis.Kind == InstallerKind.Exe && analysis.Entry?.Scope != DeclaredEntry.Machine)
        {
            var note = $"The winget catalogue only lists this file for one user. If it doesn't install for the whole device, set Install as to the signed-in user.";
            if (!analysis.Notes.Contains(note))
            {
                analysis.Notes.Add(note);
            }
        }

        if (!AppliesTo(finding))
        {
            if (finding.Found && finding.InstallerType is "wix" or "msi" && analysis.Kind == InstallerKind.Exe)
            {
                var note = $"The winget catalogue lists {finding.Id} as an MSI. If the vendor offers the MSI, package that instead: it needs no switches.";
                if (!analysis.Notes.Contains(note))
                {
                    analysis.Notes.Add(note);
                }
            }

            SwitchSuggestions.Order(analysis);
            return;
        }

        var which = finding.ExactFile
            ? $"{finding.Id} {finding.Version}, the exact file you have"
            : finding.VersionMatched ? $"{finding.Id} {finding.Version}" : $"{finding.Id} {finding.Version} (yours is {analysis.BestVersion})";
        var safeSilent = Generation.Ps.EscapeVariables(finding.Silent);
        var uninstall = finding.InstallerType switch
        {
            "inno" => "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART",
            "nullsoft" => "/S",
            "burn" => "/uninstall /quiet /norestart",

            // Windows Installer removes the app, so the setup program's switches have no part in it.
            _ when string.Equals(analysis.KnownUninstallType, "MSI", StringComparison.OrdinalIgnoreCase) => string.Empty,
            _ => string.IsNullOrWhiteSpace(analysis.SilentUninstallArgs) ? safeSilent : analysis.SilentUninstallArgs,
        };

        var reason = finding.SwitchesListed
            ? $"The winget catalogue lists these for {which}."
            : $"The winget catalogue lists {which}{(finding.ExactFile ? "," : string.Empty)} as {TypeName(finding.InstallerType)}, which installs silently with these.";
        SwitchSuggestions.Add(analysis, new SwitchCandidate
        {
            Label = "winget catalogue",
            Install = safeSilent,
            Uninstall = uninstall,

            // Switches for one user don't replace the ones the installer surely takes for the whole device.
            Confidence = (finding.ExactFile || (finding.SwitchesListed && finding.VersionMatched)) && (finding.Scope != "user" || forOneUser
                    || !analysis.SwitchCandidates.Any(c => c.Source == SwitchSource.Framework && c.Confidence == Confidence.High))
                ? Confidence.High : Confidence.Medium,
            Source = SwitchSource.Winget,
            Reason = reason,
        }, "The winget catalogue lists the same switches.");
    }

    // ------------------------------------------------------------------ search

    private static readonly HashSet<string> LegalWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "inc", "incorporated", "llc", "ltd", "limited", "gmbh", "ag", "corp", "corporation", "co", "company", "sa", "srl", "bv", "nv", "ab", "as", "oy", "plc", "pty", "kg", "sarl", "spa", "the",
    };

    private static readonly HashSet<string> NoiseWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "app", "apps", "application", "setup", "installer", "install", "for", "windows", "win", "win64", "win32", "x64", "x86", "amd64", "arm64", "64", "32", "bit", "64bit", "32bit", "edition", "the", "client", "and", "version", "full", "offline",
    };

    [GeneratedRegex(@"(https?://|www\.)\S+|\S+@\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WebAddress();

    [GeneratedRegex(@"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", RegexOptions.CultureInvariant)]
    private static partial Regex CamelBoundary();

    private static string Norm(string text) => new(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>Space-separated words, each reduced to letters and digits: "7-Zip 24.08 (x64)" gives 7zip, "Options+" gives options, plus.</summary>
    private static List<string> Tokens(string text)
    {
        var result = new List<string>();
        foreach (var raw in WebAddress().Replace(text ?? string.Empty, " ")
            .Split([' ', ',', '|', '(', ')', '/', '\\', '_'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trailingPlus = raw.Length >= 2 && raw[^1] == '+' && raw[^2] != '+';
            var w = Norm(raw);
            if (w.Length > 0 && !w.All(char.IsDigit) && !Regex.IsMatch(w, @"^v?\d+(\d|\.)*$"))
            {
                result.Add(w);
                if (trailingPlus)
                {
                    result.Add("plus");
                }
            }
        }

        return result;
    }

    /// <summary>The words of a company name without legal endings: "Citrix Systems, Inc." gives citrix, systems.</summary>
    internal static List<string> CompanyWords(string company) => Tokens(company).Where(w => !LegalWords.Contains(w)).ToList();

    private static List<string> ProductTokens(string product) => Tokens(product).Where(w => !NoiseWords.Contains(w)).Distinct().ToList();

    /// <summary>The words of a catalogue folder name: VisualStudioCode gives visual, studio, code.</summary>
    private static List<string> FolderWords(string folder) =>
        Tokens(CamelBoundary().Replace(folder.Replace('-', ' ').Replace('.', ' '), " ")).Where(w => !NoiseWords.Contains(w)).Distinct().ToList();

    private static string Describe(InstallerAnalysis a) =>
        (string.IsNullOrWhiteSpace(a.BestPublisher) ? a.BestName : $"{a.BestName} from {a.BestPublisher}").TrimEnd('.');

    /// <summary>Finds catalogue folders that look like this app, best first.</summary>
    internal static async Task<List<string>> SearchAsync(InstallerAnalysis a, IWingetRepository repo, CancellationToken ct)
    {
        var company = CompanyWords(a.BestPublisher);
        var companyWithThe = Tokens(a.BestPublisher).Where(w => w == "the" || !LegalWords.Contains(w)).ToList();
        var product = ProductTokens(a.BestName);

        // Publisher folders are usually the company's first word or words run together, or the product's.
        var keys = new List<(string Key, int Score)>();
        for (var k = Math.Min(3, company.Count); k >= 1; k--)
        {
            keys.Add((string.Concat(company.Take(k)), 10 + k));
        }

        if (companyWithThe.FirstOrDefault() == "the")
        {
            keys.Add((string.Concat(companyWithThe.Take(4)), 13));
        }

        for (var k = Math.Min(2, product.Count); k >= 1; k--)
        {
            keys.Add((string.Concat(product.Take(k)), 5 + k));
        }

        keys = keys.Where(k => k.Key.Length >= 2).GroupBy(k => k.Key).Select(g => g.OrderByDescending(x => x.Score).First()).ToList();
        var publishers = new List<(string Path, int Score)>();
        foreach (var letter in keys.Select(k => k.Key[0]).Distinct())
        {
            foreach (var folder in await repo.ListAsync($"manifests/{letter}", ct))
            {
                var norm = Norm(folder);

                // An exact match counts most; a folder that starts with the company's name, like WiresharkFoundation, less.
                var match = keys.Select(k => k.Key == norm ? k.Score : k.Key.Length >= 4 && norm.StartsWith(k.Key, StringComparison.Ordinal) ? k.Score - 6 : 0).Max();
                if (match > 0)
                {
                    publishers.Add(($"manifests/{letter}/{folder}", match));
                }
            }
        }

        var results = new List<(string Path, double Score)>();
        foreach (var (publisherPath, publisherScore) in publishers.OrderByDescending(p => p.Score).Take(3))
        {
            // A company's own words never tell its products apart, unless the product is named after the company.
            var publisherWords = FolderWords(publisherPath[(publisherPath.LastIndexOf('/') + 1)..]).Concat(company).ToHashSet();
            var wanted = product.Where(w => !publisherWords.Contains(w)).ToList();
            if (wanted.Count == 0)
            {
                wanted = product;
            }

            foreach (var package in await repo.ListAsync(publisherPath, ct))
            {
                var score = Similarity(wanted, package, publisherWords);
                if (score >= 0.6)
                {
                    results.Add(($"{publisherPath}/{package}", score + publisherScore / 100.0));
                }
            }
        }

        return results.OrderByDescending(r => r.Score).Select(r => r.Path).Distinct().ToList();
    }

    /// <summary>How well a catalogue folder name matches the product's words, from 0 to 1.5.</summary>
    internal static double Similarity(IReadOnlyList<string> wanted, string folder, IReadOnlySet<string>? ignore = null)
    {
        if (wanted.Count == 0)
        {
            return 0;
        }

        var norm = Norm(folder);
        if (string.Concat(wanted) == norm)
        {
            return 1.5;
        }

        // The folder names the product's first words run together: KeePass for KeePass Password Safe, VLC for VLC media player.
        for (var k = 1; k < wanted.Count; k++)
        {
            if (string.Concat(wanted.Take(k)) == norm)
            {
                return 1.0 + 0.1 * k;
            }
        }

        // FoxitReader from Foxit is compared as Reader, like the product's own words.
        var folderWords = FolderWords(folder);
        if (ignore is not null && folderWords.Any(w => !ignore.Contains(w)))
        {
            folderWords = folderWords.Where(w => !ignore.Contains(w)).ToList();
        }

        if (folderWords.Count == 0)
        {
            return 0;
        }

        // At least half of the folder's words must be the product's, so PowerAppsCLI isn't taken for Microsoft 365 Apps.
        var common = wanted.Count(folderWords.Contains);
        return 2 * common < folderWords.Count ? 0 : 0.5 * common / folderWords.Count + 0.5 * common / wanted.Count;
    }

    /// <summary>How well a package's name fits the app, whatever series it's for.</summary>
    private static double NameScore(string package, InstallerAnalysis a)
    {
        var parts = package.Split('/')[2..];
        var product = ProductTokens(a.BestName);
        var ignore = FolderWords(parts[0]).Concat(CompanyWords(a.BestPublisher)).ToHashSet();
        var wanted = product.Where(w => !ignore.Contains(w)).ToList();
        return Similarity(wanted.Count > 0 ? wanted : product, string.Concat(parts[1..].TakeWhile(p => !p.All(char.IsDigit))), ignore);
    }

    /// <summary>
    /// The packages the winget command found, the ones named like this app first. A search for Firefox also finds
    /// CrashFirefoxIntentionally, and packages for one series of the app, such as Xampp.8.1 and Xampp.8.2.
    /// </summary>
    internal static List<string> BestFirst(IReadOnlyList<string> packages, InstallerAnalysis a)
    {
        var version = TrimVersion(a.BestVersion);

        double Score(string package)
        {
            var series = string.Join('.', package.Split('/')[3..].SkipWhile(p => !p.All(char.IsDigit)));
            var score = NameScore(package, a);
            return series.Length == 0 ? score : (version + ".").StartsWith(series + ".", StringComparison.Ordinal) ? score + 0.1 : score - 1;
        }

        return packages.Select((package, index) => (package, index, score: Score(package)))
            .OrderByDescending(p => p.score).ThenByDescending(p => ProcessorFit(p.package, a)).ThenBy(p => p.index).Select(p => p.package).ToList();
    }

    /// <summary>
    /// Some apps have a package for each kind of processor, such as Contoso.Notes.x64 and Contoso.Notes.x86. 1 for the one that
    /// fits the installer, -1 for another, and 0 when nothing tells.
    /// </summary>
    private static int ProcessorFit(string package, InstallerAnalysis a)
    {
        static string Of(string text) => ExplicitArm64Name().IsMatch(text) ? "arm64" : ExplicitX86FileName().IsMatch(text) ? "x86" : X64FileName().IsMatch(text) ? "x64" : string.Empty;
        var theirs = Of(package[(package.LastIndexOf('/') + 1)..]);

        // Many 64-bit apps have a 32-bit setup program, so what the names say goes first, and x86 alone says nothing.
        var ours = new[] { Of(a.BestName), Of(a.FileName ?? string.Empty), a.Architecture is "x86" && a.Kind == InstallerKind.Exe ? string.Empty : a.Architecture }.FirstOrDefault(p => p.Length > 0) ?? string.Empty;
        return theirs.Length == 0 || ours.Length == 0 ? 0 : theirs == ours ? 1 : -1;
    }

    [GeneratedRegex(@"(?<![a-zA-Z0-9])(?:arm64|aarch64)(?![a-zA-Z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitArm64Name();

    /// <summary>
    /// Follows a package folder down to the one that holds versions. Some identifiers have more parts than
    /// publisher and package, such as Adobe.Acrobat.Reader.64-bit or Citrix.Workspace.LTSR.
    /// </summary>
    private static async Task<(string Package, List<string> Versions)?> ResolveAsync(string path, List<string> wanted, InstallerAnalysis a, string versionLeft, IWingetRepository repo, int depth, CancellationToken ct)
    {
        var entries = await repo.ListAsync(path, ct);

        // Python.Python.3.12 keeps its versions under 3/12: a bare number that starts the installer's version is a level, not a version.
        if (depth < 4 && !entries.Any(e => e.Contains('.'))
            && entries.FirstOrDefault(e => e.Length > 0 && e.All(char.IsDigit) && (versionLeft == e || versionLeft.StartsWith(e + ".", StringComparison.Ordinal))) is { } level)
        {
            var nextVersionLeft = versionLeft.Length > level.Length ? versionLeft[(level.Length + 1)..] : string.Empty;
            return await ResolveAsync($"{path}/{level}", wanted, a, nextVersionLeft, repo, depth + 1, ct);
        }

        var versions = entries.Where(IsVersion).ToList();
        var subs = entries.Where(e => !IsVersion(e) && !e.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)).ToList();
        if (depth >= 3 || subs.Count == 0)
        {
            return versions.Count > 0 ? (path, versions) : null;
        }

        var used = path.Split('/').Skip(2).SelectMany(FolderWords).ToHashSet();
        var remaining = wanted.Where(w => !used.Contains(w)).ToList();
        var x64 = a.Architecture is "x64" or "arm64" || SuggestsX64FileName(a.FileName);
        var best = subs
            .Select(sub => (sub, score: remaining.Count > 0 ? Similarity(remaining, sub) : 0.0))
            .Where(x => x.score >= 1.0)
            .OrderByDescending(x => x.score)
            .Select(x => x.sub)
            .FirstOrDefault();
        if (best is null && versions.Count == 0)
        {
            best = subs.FirstOrDefault(s => Norm(s) is var n && (x64 ? n is "64bit" or "x64" : n is "32bit" or "x86"))
                ?? (subs.Count == 1 ? subs[0] : null);
        }

        if (best is not null)
        {
            return await ResolveAsync($"{path}/{best}", wanted, a, versionLeft, repo, depth + 1, ct) ?? (versions.Count > 0 ? (path, versions) : null);
        }

        return versions.Count > 0 ? (path, versions) : null;
    }

    // ------------------------------------------------------------------ versions and installers

    [GeneratedRegex(@"^v?\d+(\.[0-9A-Za-z]+)+([\-+][0-9A-Za-z.\-]+)?$|^\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"(?<![a-zA-Z0-9])(?:x86|win32|32-?bit|ia32)(?![a-zA-Z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitX86FileName();

    [GeneratedRegex(@"(?:x64|amd64|win64|64-?bit|(?<![.\d])64(?![.\d]))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex X64FileName();

    private static bool SuggestsX64FileName(string fileName) =>
        !string.IsNullOrEmpty(fileName) && !ExplicitX86FileName().IsMatch(fileName) && X64FileName().IsMatch(fileName);

    private static bool IsVersion(string name) => VersionPattern().IsMatch(name);

    /// <summary>The catalogue folder of a package identifier: Citrix.Workspace is manifests/c/Citrix/Workspace.</summary>
    public static string? PathOf(string id)
    {
        id = id.Trim();
        if (id.Length < 3 || !char.IsAsciiLetterOrDigit(id[0]) || !id.Contains('.') || id.Contains('/') || id.Contains('\\') || id.EndsWith('…'))
        {
            return null;
        }

        var parts = id.Split('.');
        if (parts.Length < 2 || parts.Any(p => p.Length == 0))
        {
            return null;
        }

        return $"manifests/{char.ToLowerInvariant(id[0])}/{string.Join('/', parts)}";
    }

    private static string IdOf(string packagePath) => string.Join('.', packagePath.Split('/').Skip(2));

    private static string TrimVersion(string v) => Regex.Replace((v ?? string.Empty).Trim().TrimStart('v', 'V'), @"(\.0)+$", string.Empty);

    /// <summary>True when the catalogue entry is for the installer's own version, so its codes and versions are the installer's too.</summary>
    public static bool IsForInstaller(WingetFinding finding, InstallerAnalysis analysis) =>
        finding.Found && (finding.ExactFile || finding.VersionMatched || SameVersion(finding.Version, analysis.BestVersion));

    private static bool SameVersion(string a, string b) =>
        !string.IsNullOrWhiteSpace(b) && string.Equals(TrimVersion(a), TrimVersion(b), StringComparison.OrdinalIgnoreCase);

    private static string SeriesOf(string v)
    {
        var clean = (v ?? string.Empty).Trim().TrimStart('v', 'V').Split('-', '+')[0];
        if (clean.Length == 0)
        {
            return string.Empty;
        }

        var parts = clean.Split('.', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length switch
        {
            0 => string.Empty,
            1 => $"{parts[0]}.0",
            _ => $"{parts[0]}.{parts[1]}",
        };
    }

    /// <summary>The version that matches the installer, or else the newest one in the same series, or else the newest.</summary>
    internal static string? PickVersion(IReadOnlyList<string> versions, string wanted)
    {
        if (versions.Count == 0)
        {
            return null;
        }

        var exact = versions.FirstOrDefault(v => SameVersion(v, wanted));
        if (exact is not null)
        {
            return exact;
        }

        var ordered = versions.OrderByDescending(v => v, VersionComparer.Instance).ToList();
        var series = SeriesOf(wanted);
        return ordered.FirstOrDefault(v => series.Length > 0 && SeriesOf(v) == series) ?? ordered[0];
    }

    private static int TypeRank(string type, bool holdsMsi) => holdsMsi
        ? type is "msi" or "wix" ? 0 : 1
        : type switch
        {
            "exe" or "inno" or "nullsoft" or "burn" => 0,
            "zip" or "portable" => 2,
            "msi" or "wix" or "msix" or "appx" => 3,
            _ => 1,
        };

    private static WingetInstaller? PickInstaller(IReadOnlyList<WingetInstaller> installers, InstallerAnalysis a, string hash, bool forOneUser, out bool exact)
    {
        var otherScope = forOneUser ? "machine" : "user";
        exact = false;
        if (installers.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(hash) && installers.Where(i => string.Equals(i.Sha256, hash, StringComparison.OrdinalIgnoreCase))
            .OrderBy(i => i.Scope == otherScope ? 1 : 0).ThenBy(i => ArchitectureRank(i.Architecture, a)).FirstOrDefault() is { } same)
        {
            exact = true;
            return same;
        }

        // An EXE is best matched by an EXE-style entry, never by the vendor's MSI or a zip.
        var holdsMsi = a.Kind is InstallerKind.Msi;
        return installers
            .OrderBy(i => TypeRank(i.InstallerType, holdsMsi))
            .ThenBy(i => SameFileName(i.Url, a.FileName) ? 0 : 1)
            .ThenBy(i => i.Scope == otherScope ? 1 : 0)
            .ThenBy(i => ArchitectureRank(i.Architecture, a))
            .First();
    }

    private static bool SameFileName(string url, string fileName)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var urlName = Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath));
        return string.Equals(urlName, fileName, StringComparison.OrdinalIgnoreCase);
    }

    private static int ArchitectureRank(string arch, InstallerAnalysis a)
    {
        var mine = a.Architecture is "x86" && SuggestsX64FileName(a.FileName) ? "x64" : a.Architecture;
        var lower = (arch ?? string.Empty).ToLowerInvariant();
        return string.Equals(lower, mine, StringComparison.OrdinalIgnoreCase) ? 0 : lower is "x64" ? 1 : lower is "x86" or "neutral" ? 2 : 3;
    }

    private static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
            return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
        }
        catch (IOException)
        {
            return string.Empty;
        }
        catch (UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private sealed class VersionComparer : IComparer<string>
    {
        public static readonly VersionComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            var (mainA, preA) = SplitPreRelease(x);
            var (mainB, preB) = SplitPreRelease(y);
            var a = mainA.Split('.', StringSplitOptions.RemoveEmptyEntries);
            var b = mainB.Split('.', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
            {
                var pa = i < a.Length ? a[i] : "0";
                var pb = i < b.Length ? b[i] : "0";
                var c = CompareSegment(pa, pb);
                if (c != 0)
                {
                    return c;
                }
            }

            if (preA.Length == 0 && preB.Length == 0)
            {
                return 0;
            }

            if (preA.Length == 0)
            {
                return 1;
            }

            if (preB.Length == 0)
            {
                return -1;
            }

            var qa = preA.Split(['.', '-'], StringSplitOptions.RemoveEmptyEntries);
            var qb = preB.Split(['.', '-'], StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < Math.Max(qa.Length, qb.Length); i++)
            {
                if (i >= qa.Length)
                {
                    return -1;
                }

                if (i >= qb.Length)
                {
                    return 1;
                }

                var c = CompareSegment(qa[i], qb[i]);
                if (c != 0)
                {
                    return c;
                }
            }

            return 0;
        }

        private static (string Main, string PreRelease) SplitPreRelease(string? v)
        {
            var clean = (v ?? string.Empty).Trim().TrimStart('v', 'V');
            var plus = clean.IndexOf('+');
            if (plus >= 0)
            {
                clean = clean[..plus];
            }

            var dash = clean.IndexOf('-');
            return dash >= 0 ? (clean[..dash], clean[(dash + 1)..]) : (clean, string.Empty);
        }

        private static int CompareSegment(string pa, string pb) =>
            long.TryParse(pa, NumberStyles.Integer, CultureInfo.InvariantCulture, out var na)
                && long.TryParse(pb, NumberStyles.Integer, CultureInfo.InvariantCulture, out var nb)
                ? na.CompareTo(nb)
                : string.Compare(pa, pb, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ the winget command

    /// <summary>Package identifiers from the output of "winget search", best first. Cut-off identifiers are left out.</summary>
    public static List<string> ParseSearchOutput(string output)
    {
        var lines = output.Replace("\r\n", "\n").Split('\n').Select(l => l.Contains('\r') ? l[(l.LastIndexOf('\r') + 1)..] : l).ToList();
        var separator = lines.FindIndex(l => Regex.IsMatch(l, @"^\s*-{10,}\s*$"));
        var header = separator > 0 ? separator - 1 : lines.FindIndex(l => Regex.IsMatch(l, @"^\s*\S+\s+Id\s+", RegexOptions.IgnoreCase));
        var ids = new List<string>();
        if (header < 0)
        {
            return ids;
        }

        // Locale-independent: the Id column is the second column in the header row above the horizontal rule.
        var idStart = 0;
        var secondCol = Regex.Match(lines[header], @"^\s*\S+\s+");
        if (secondCol.Success)
        {
            idStart = secondCol.Length;
        }

        var dataStart = separator > header ? separator + 1 : header + 1;
        foreach (var line in lines.Skip(dataStart))
        {
            if (line.TrimStart().StartsWith('-') || line.Length <= idStart)
            {
                continue;
            }

            // Names with wide characters shift the columns, so the identifier is the first dotted word from the Id column on.
            var rest = line[Math.Max(0, Math.Min(idStart, line.Length) - 2)..];
            if (Regex.IsMatch(rest, @"^\s*\S+…(?:\s|$)"))
            {
                continue;
            }

            var match = Regex.Match(rest, @"(?<=^|\s)([A-Za-z0-9][\w\-+]*(?:\.[\w\-+]+)+)(…)?(?=\s|$)");
            if (match.Success && !match.Groups[2].Success
                && !Regex.IsMatch(match.Groups[1].Value, @"^\d+(?:\.\d+)+(?:[-+][A-Za-z0-9.-]+|[A-Za-z])?$")
                && !ids.Contains(match.Groups[1].Value, StringComparer.OrdinalIgnoreCase))
            {
                ids.Add(match.Groups[1].Value);
            }
        }

        return ids;
    }

    [GeneratedRegex(@"\([^()]*(?<![a-z0-9])(?:x64|x86|64-?bit|32-?bit|amd64|arm64)(?![a-z0-9])[^()]*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProcessorNote();

    /// <summary>
    /// The first words of an app's name, without versions or installer noise. Kinds of processor go too, as the catalogue
    /// lists Zoom Workplace and not Zoom Workplace (64-bit), and Logi Options+ rather than Logi Options+ Installer.
    /// </summary>
    internal static string SearchWords(string? name)
    {
        var words = ProcessorNote().Replace(name ?? string.Empty, " ").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => (!w.Any(char.IsDigit) || w.Any(char.IsLetter)) && Norm(w) is not ("x64" or "x86" or "64bit" or "32bit" or "amd64" or "arm64"))
            .ToList();
        var filtered = words.Where(w => !NoiseWords.Contains(Norm(w))).ToList();
        return string.Join(' ', (filtered.Count > 0 ? filtered : words).Take(4));
    }

    /// <summary>Asks the winget command on this computer which packages match the app. Empty when winget isn't there.</summary>
    public static async Task<List<string>> SearchWithWingetAsync(InstallerAnalysis a, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(a.BestName))
        {
            return [];
        }

        var winget = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe");
        if (!File.Exists(winget))
        {
            return [];
        }

        var query = SearchWords(a.BestName);
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var start = new ProcessStartInfo(winget)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var arg in new[] { "search", "--name", query, "--source", "winget", "--accept-source-agreements", "--disable-interactivity" })
        {
            start.ArgumentList.Add(arg);
        }

        try
        {
            using var process = Process.Start(start);
            if (process is null)
            {
                return [];
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            string text;
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                text = await output;
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Already exited.
                }

                await Task.WhenAll(
                    output.ContinueWith(_ => { }, TaskContinuationOptions.ExecuteSynchronously),
                    error.ContinueWith(_ => { }, TaskContinuationOptions.ExecuteSynchronously));
                return [];
            }

            await error.ContinueWith(_ => { }, TaskContinuationOptions.ExecuteSynchronously);
            var ids = ParseSearchOutput(text);
            var company = CompanyWords(a.BestPublisher);

            // Prefer identifiers whose publisher part matches the installer's company.
            return ids.OrderByDescending(id => company.Any(w => id.Split('.')[0].Contains(w, StringComparison.OrdinalIgnoreCase)) ? 1 : 0).ToList();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return [];
        }
    }
}
