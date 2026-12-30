using Packwright.Core.Models;

namespace Packwright.Core.Analysis;

public enum VersionCheckOutcome
{
    /// <summary>The catalogue has a later release.</summary>
    Newer,

    /// <summary>The catalogue has a version that may be later, but its number doesn't say for certain.</summary>
    PerhapsNewer,

    UpToDate,

    /// <summary>Nothing says for certain which entry of the catalogue is the app.</summary>
    Unsure,
}

/// <summary>What the catalogue says about later releases of an app.</summary>
/// <param name="Id">The app's package identifier. Empty when that isn't certain.</param>
/// <param name="Current">The version of the installer that was compared, as the catalogue writes it.</param>
/// <param name="Version">The later release, or the one that may be.</param>
/// <param name="ManifestUrl">Where that release is listed.</param>
public sealed record VersionCheck(VersionCheckOutcome Outcome, string Id = "", string Current = "", string Version = "", string ManifestUrl = "");

/// <summary>Looks apps up in the winget catalogue: first with the winget command on this computer, then in the catalogue itself.</summary>
/// <param name="search">Finds package identifiers for an app, best first.</param>
public sealed class WingetLookup(IWingetRepository repository, Func<InstallerAnalysis, CancellationToken, Task<List<string>>> search)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>What the app uses. Tests replace it, so they never go online.</summary>
    public static WingetLookup Default { get; internal set; } = new(new GitHubWingetRepository(Http), WingetCatalog.SearchWithWingetAsync);

    /// <param name="installerPath">The installer file, when it's on this computer.</param>
    /// <param name="forOneUser">True when the package installs as the signed-in user.</param>
    public async Task<WingetFinding> FindAsync(InstallerAnalysis analysis, string? installerPath, bool forOneUser, CancellationToken ct = default)
    {
        var ids = await search(analysis, ct);
        ct.ThrowIfCancellationRequested();
        return await WingetCatalog.FindAsync(analysis, installerPath, repository, ids, ct, forOneUser);
    }

    /// <summary>The description and links of the entry that was found. Empty when it isn't surely this app.</summary>
    public Task<AppDetails> FindDetailsAsync(InstallerAnalysis analysis, WingetFinding finding, CancellationToken ct = default) =>
        WingetCatalog.FindDetailsAsync(analysis, finding, repository, ct);

    /// <summary>
    /// Looks for a later release of the app. The entry has to be surely this app: one an earlier check settled on, or one that
    /// lists the installer's own version and agrees on what it is.
    /// </summary>
    /// <param name="installerPath">The installer file, when it's on this computer.</param>
    /// <param name="forOneUser">True when the package installs as the signed-in user.</param>
    /// <exception cref="WingetUnavailableException">The catalogue can't be reached.</exception>
    public async Task<VersionCheck> FindNewerAsync(InstallerAnalysis analysis, string? installerPath, bool forOneUser, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(analysis.WingetId)
            && await WingetCatalog.FindNewerAsync(analysis.WingetId, InstallerAnalysis.FirstNonEmpty(analysis.WingetVersion, analysis.BestVersion), repository, ct) is { } known)
        {
            return known;
        }

        // An EXE was looked up for its switches already.
        if (analysis.Winget is { } earlier && await CompareAsync(earlier) is { } saved)
        {
            return saved;
        }

        var finding = await FindAsync(analysis, installerPath, forOneUser, ct);
        if (finding.Failed)
        {
            throw new WingetUnavailableException(finding.Problem);
        }

        return await CompareAsync(finding) ?? new VersionCheck(VersionCheckOutcome.Unsure);

        // Compared as the catalogue numbers it, as some installers number their versions in another way.
        async Task<VersionCheck?> CompareAsync(WingetFinding entry) => await WingetCatalog.IsSurelyForAsync(analysis, entry, repository, ct)
            ? await WingetCatalog.FindNewerAsync(entry.Id, entry.Version, repository, ct) : null;
    }
}
