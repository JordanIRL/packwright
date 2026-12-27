using System.Runtime.CompilerServices;
using Packwright.Core.Analysis;

namespace Packwright.Core.Tests;

/// <summary>A winget catalogue with the entries a test gives it. Every test gets an empty one, so none goes online.</summary>
internal sealed class FakeCatalogue : IWingetRepository
{
    private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);

    [ModuleInitializer]
    internal static void StayOffline() => WingetLookup.Default = new FakeCatalogue().Lookup;

    public WingetLookup Lookup => new(this, (_, _) => Task.FromResult(new List<string>()));

    /// <summary>What was asked for, in order.</summary>
    public List<string> Asked { get; } = [];

    /// <summary>When set, the catalogue can't be reached, for this reason.</summary>
    public string? Problem { get; set; }

    /// <summary>When set, answers wait for it.</summary>
    public TaskCompletionSource? Hold { get; set; }

    /// <summary>Adds a file to the folder of a package's version.</summary>
    public FakeCatalogue Add(string id, string version, string file, string yaml)
    {
        _files[$"{WingetCatalog.PathOf(id)}/{version}/{id}{file}.yaml"] = yaml;
        return this;
    }

    /// <summary>Contoso Notes 2.4.1, which the tests' packages install.</summary>
    public static FakeCatalogue Notes(string details = "ShortDescription: Takes notes and keeps them in order.\nPackageUrl: https://notes.contoso.example/\nPrivacyUrl: https://contoso.example/privacy",
        string publisher = "Contoso", string name = "Contoso Notes") => new FakeCatalogue()
            .Add("Contoso.Notes", "2.4.1", ".installer", "PackageIdentifier: Contoso.Notes\nPackageVersion: 2.4.1\nInstallers:\n- Architecture: x64\n  InstallerType: nullsoft\n  InstallerUrl: https://contoso.example/notes.exe\n  InstallerSha256: 00\n")
            .Add("Contoso.Notes", "2.4.1", ".locale.en-US", $"PackageIdentifier: Contoso.Notes\nPackageVersion: 2.4.1\nPackageLocale: en-US\nPublisher: {publisher}\nPackageName: {name}\n{details}\nManifestType: defaultLocale\n");

    public async Task<IReadOnlyList<string>> ListAsync(string path, CancellationToken ct)
    {
        await NoteAsync(path, ct);
        return (_files.Keys.Where(f => f.StartsWith(path + "/", StringComparison.Ordinal))
            .Select(f => f[(path.Length + 1)..].Split('/')[0]).Distinct().ToList());
    }

    public async Task<string?> ReadAsync(string path, CancellationToken ct)
    {
        await NoteAsync(path, ct);
        return _files.GetValueOrDefault(path);
    }

    public string UrlOf(string path) => "https://example.test/" + path;

    private async Task NoteAsync(string path, CancellationToken ct)
    {
        Asked.Add(path);
        if (Hold is not null)
        {
            await Hold.Task.WaitAsync(ct);
        }

        if (Problem is not null)
        {
            throw new WingetUnavailableException(Problem);
        }
    }
}

/// <summary>The winget community repository as the folders and files a test sets.</summary>
internal sealed class FakeRepo : IWingetRepository
{
    public Dictionary<string, string[]> Folders { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

    public Task<IReadOnlyList<string>> ListAsync(string path, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>(Folders.TryGetValue(path, out var f) ? f : []);

    public Task<string?> ReadAsync(string path, CancellationToken ct) => Task.FromResult(Files.GetValueOrDefault(path));

    public string UrlOf(string path) => "https://example.test/" + path;
}
