using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Packwright.Core.Packaging;

/// <summary>A PSAppDeployToolkit v4 template folder available to build packages from.</summary>
public sealed record ToolkitInfo(string Version, string Path, bool IsPrerelease)
{
    public string Display => IsPrerelease ? $"{Version} (pre-release)" : Version;
}

public sealed record ToolkitRelease(string Tag, string Name, bool IsPrerelease, DateTimeOffset Published, string AssetName, string DownloadUrl, long Size);

/// <summary>
/// Keeps downloaded or imported toolkit templates under the user's local app data folder so that every
/// package is built from a known, unmodified copy of the toolkit.
/// </summary>
public sealed partial class ToolkitLibrary
{
    public const string ReleasesApi = "https://api.github.com/repos/PSAppDeployToolkit/PSAppDeployToolkit/releases?per_page=30";

    public ToolkitLibrary(string? root = null)
    {
        Root = root ?? DefaultRoot;
        Directory.CreateDirectory(Root);
    }

    public static string DefaultRoot => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create),
        "Packwright",
        "Toolkits");

    public string Root { get; }

    public IReadOnlyList<ToolkitInfo> List()
    {
        var result = new List<ToolkitInfo>();
        foreach (var dir in Directory.EnumerateDirectories(Root))
        {
            if (System.IO.Path.GetFileName(dir).StartsWith(".packwright-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (Inspect(dir) is { } info)
            {
                result.Add(info);
            }
        }

        return result
            .OrderByDescending(t => ParseVersion(t.Version))
            .ThenBy(t => t.IsPrerelease ? 1 : 0)
            .ThenByDescending(t => t.Version, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public ToolkitInfo? Find(string version) =>
        List().FirstOrDefault(t => string.Equals(t.Version, version, StringComparison.OrdinalIgnoreCase));

    public ToolkitInfo? Latest(bool includePrerelease = false) =>
        List().FirstOrDefault(t => includePrerelease || !t.IsPrerelease);

    /// <summary>Checks that a folder is a v4 template and reads its module version.</summary>
    public static ToolkitInfo? Inspect(string dir)
    {
        var psd1 = System.IO.Path.Combine(dir, "PSAppDeployToolkit", "PSAppDeployToolkit.psd1");
        var exe = System.IO.Path.Combine(dir, "Invoke-AppDeployToolkit.exe");
        if (!File.Exists(psd1) || !File.Exists(exe))
        {
            return null;
        }

        var text = File.ReadAllText(psd1);
        var version = ModuleVersion().Match(text) is { Success: true } m ? m.Groups[1].Value : "0.0.0";
        var pre = PrereleaseTag().Match(text) is { Success: true } p && !string.IsNullOrWhiteSpace(p.Groups[1].Value) ? p.Groups[1].Value : string.Empty;
        var display = pre.Length > 0 ? $"{version}-{pre}" : version;
        return new ToolkitInfo(display, dir, pre.Length > 0);
    }

    [GeneratedRegex(@"^\s*ModuleVersion\s*=\s*'([^']+)'", RegexOptions.Multiline)]
    private static partial Regex ModuleVersion();

    [GeneratedRegex(@"^\s*Prerelease\s*=\s*'([^']*)'", RegexOptions.Multiline)]
    private static partial Regex PrereleaseTag();

    private static Version ParseVersion(string v) => Version.TryParse(v.Split('-')[0], out var parsed) ? parsed : new Version(0, 0);

    /// <summary>Imports a template from a folder (for example one created with New-ADTTemplate) or a release zip.</summary>
    public ToolkitInfo Import(string source)
    {
        var temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "packwright-toolkit-" + Guid.NewGuid().ToString("N"));
        try
        {
            string root;
            if (File.Exists(source) && source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                ZipFile.ExtractToDirectory(source, temp);
                root = FindTemplateRoot(temp) ?? throw new InvalidDataException("The zip doesn't contain a PSAppDeployToolkit v4 template (Invoke-AppDeployToolkit.exe and the PSAppDeployToolkit module folder).");
            }
            else if (Directory.Exists(source))
            {
                root = FindTemplateRoot(source) ?? throw new InvalidDataException("The folder isn't a PSAppDeployToolkit v4 template. Create one with New-ADTTemplate, or download a release.");
            }
            else
            {
                throw new FileNotFoundException("Toolkit source not found.", source);
            }

            var info = Inspect(root)!;
            if (string.IsNullOrWhiteSpace(info.Version) || info.Version is "." or ".." || info.Version.IndexOfAny(['\\', '/', ':']) >= 0)
            {
                throw new InvalidDataException("The toolkit version in PSAppDeployToolkit.psd1 isn't a valid folder name.");
            }

            var target = System.IO.Path.Combine(Root, info.Version);
            if (!IsChildOfRoot(target))
            {
                throw new InvalidDataException("The toolkit version in PSAppDeployToolkit.psd1 isn't a valid folder name.");
            }

            if (string.Equals(
                System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(root)),
                System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(target)),
                StringComparison.OrdinalIgnoreCase))
            {
                return info;
            }

            var staged = System.IO.Path.Combine(Root, ".packwright-import-" + Guid.NewGuid().ToString("N"));
            string? backup = null;
            try
            {
                CopyDirectory(root, staged);
                if (Directory.Exists(target))
                {
                    backup = System.IO.Path.Combine(Root, ".packwright-backup-" + Guid.NewGuid().ToString("N"));
                    Directory.Move(target, backup);
                }

                Directory.Move(staged, target);
                if (backup is not null)
                {
                    TryDeleteDirectory(backup);
                }

                return Inspect(target)!;
            }
            catch
            {
                if (backup is not null && !Directory.Exists(target) && Directory.Exists(backup))
                {
                    try
                    {
                        Directory.Move(backup, target);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }

                TryDeleteDirectory(staged);
                throw;
            }
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public void Remove(ToolkitInfo toolkit)
    {
        if (IsChildOfRoot(toolkit.Path) && Directory.Exists(toolkit.Path))
        {
            Directory.Delete(toolkit.Path, recursive: true);
        }
    }

    private bool IsChildOfRoot(string path)
    {
        var root = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(Root)) + System.IO.Path.DirectorySeparatorChar;
        var full = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && full.Length > root.Length;
    }

    public static string? FindTemplateRoot(string dir)
    {
        if (Inspect(dir) is not null)
        {
            return dir;
        }

        foreach (var exe in Directory.EnumerateFiles(dir, "Invoke-AppDeployToolkit.exe", SearchOption.AllDirectories))
        {
            var candidate = System.IO.Path.GetDirectoryName(exe)!;
            if (Inspect(candidate) is not null)
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>Lists toolkit releases on GitHub that ship a v4 template zip.</summary>
    public static async Task<IReadOnlyList<ToolkitRelease>> GetReleasesAsync(HttpClient http, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ReleasesApi);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Packwright", "1.0"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        var releases = new List<ToolkitRelease>();
        foreach (var rel in doc.RootElement.EnumerateArray())
        {
            if (rel.TryGetProperty("draft", out var draft) && draft.GetBoolean())
            {
                continue;
            }

            var tag = rel.GetProperty("tag_name").GetString() ?? string.Empty;
            var name = rel.TryGetProperty("name", out var n) ? n.GetString() ?? tag : tag;
            var pre = rel.TryGetProperty("prerelease", out var p) && p.GetBoolean();
            var published = rel.TryGetProperty("published_at", out var pub) && pub.ValueKind == JsonValueKind.String ? pub.GetDateTimeOffset() : DateTimeOffset.MinValue;
            var assets = rel.GetProperty("assets").EnumerateArray()
                .Select(a => (Name: a.GetProperty("name").GetString() ?? string.Empty, Url: a.GetProperty("browser_download_url").GetString() ?? string.Empty, Size: a.TryGetProperty("size", out var s) ? s.GetInt64() : 0))
                .ToList();
            var template = assets.FirstOrDefault(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && a.Name.Contains("Template", StringComparison.OrdinalIgnoreCase) && a.Name.Contains("v4", StringComparison.OrdinalIgnoreCase));
            if (template.Name is null or "")
            {
                continue;
            }

            releases.Add(new ToolkitRelease(tag, name, pre, published, template.Name, template.Url, template.Size));
        }

        return releases;
    }

    /// <summary>Downloads a release's v4 template and adds it to the library.</summary>
    public async Task<ToolkitInfo> DownloadAsync(HttpClient http, ToolkitRelease release, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var zip = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"packwright-{Guid.NewGuid():N}.zip");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, release.DownloadUrl);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Packwright", "1.0"));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? release.Size;
            await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var output = File.Create(zip))
            {
                var buffer = new byte[81920];
                long read = 0;
                int n;
                while ((n = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    read += n;
                    if (total > 0)
                    {
                        progress?.Report((double)read / total);
                    }
                }
            }

            return Import(zip);
        }
        finally
        {
            try
            {
                if (File.Exists(zip))
                {
                    File.Delete(zip);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    public static void CopyDirectory(string source, string target, Func<string, bool>? include = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(target);
        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var rel = System.IO.Path.GetRelativePath(source, dir);
            if (include is null || include(rel))
            {
                Directory.CreateDirectory(System.IO.Path.Combine(target, rel));
            }
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var rel = System.IO.Path.GetRelativePath(source, file);
            if (include is not null && !include(rel))
            {
                continue;
            }

            var dest = System.IO.Path.Combine(target, rel);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
        }
    }
}
