using Packwright.Core.Models;

namespace Packwright.Core.Analysis;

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
}
