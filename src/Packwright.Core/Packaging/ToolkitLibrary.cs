using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Packwright.Core.Import;
using SharpCompress.Archives.SevenZip;

namespace Packwright.Core.Packaging;

/// <summary>A PSAppDeployToolkit v4 template folder available to build packages from.</summary>
public sealed record ToolkitInfo(string Version, string Path, bool IsPrerelease)
{
    public string Display => IsPrerelease ? $"{Version} (pre-release)" : Version;

    /// <summary>The numeric module version without any pre-release suffix, for example 4.2.0.</summary>
    public string CoreVersionText => ToolkitLibrary.CoreVersionText(Version);

    public Version CoreVersion => ToolkitLibrary.ParseCoreVersion(Version);

    public bool IsAtLeast(int major, int minor = 0, int build = 0) =>
        CoreVersion >= new Version(major, minor, build, 0);
}

public sealed record ToolkitRelease(string Tag, string Name, bool IsPrerelease, DateTimeOffset Published, string AssetName, string DownloadUrl, long Size)
{
    /// <summary>The release version tag without any leading 'v', for example 4.2.0-rc2.</summary>
    public string Version => Tag.Trim().TrimStart('v', 'V');
}

/// <summary>
/// Keeps downloaded or imported toolkit templates under the user's local app data folder so that every
/// package is built from a known, unmodified copy of the toolkit.
/// </summary>
public sealed partial class ToolkitLibrary
{
    public const string ReleasesApi = "https://api.github.com/repos/PSAppDeployToolkit/PSAppDeployToolkit/releases?per_page=30";

    public static readonly string[] SupportedArchiveExtensions = [".zip", ".7z"];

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

    public static bool IsSupportedArchive(string path) =>
        SupportedArchiveExtensions.Any(ext => path.EndsWith(ext, StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<ToolkitInfo> List()
    {
        if (!Directory.Exists(Root))
        {
            return [];
        }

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

        result.Sort((a, b) => CompareVersions(b.Version, a.Version));
        return result;
    }

    public ToolkitInfo? Find(string version) =>
        List().FirstOrDefault(t => string.Equals(t.Version, version, StringComparison.OrdinalIgnoreCase));

    public ToolkitInfo? Latest(bool includePrerelease = false) =>
        List().FirstOrDefault(t => includePrerelease || !t.IsPrerelease);

    /// <summary>Checks that a folder is a v4 template and reads its module version.</summary>
    public static ToolkitInfo? Inspect(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
        {
            return null;
        }

        var psd1 = System.IO.Path.Combine(dir, "PSAppDeployToolkit", "PSAppDeployToolkit.psd1");
        var exe = System.IO.Path.Combine(dir, "Invoke-AppDeployToolkit.exe");
        if (!File.Exists(psd1) || !File.Exists(exe))
        {
            return null;
        }

        string text;
        try
        {
            text = File.ReadAllText(psd1);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        var data = Psd1Reader.Read(text);
        string version;
        string pre;
        if (data.Count > 0)
        {
            version = Psd1Reader.GetString(data, "ModuleVersion")?.Trim() is { Length: > 0 } mv ? mv : "0.0.0";
            pre = (Psd1Reader.GetString(data, "PrivateData.PSData.Prerelease")
                ?? Psd1Reader.GetString(data, "Prerelease"))?.Trim() ?? string.Empty;
        }
        else
        {
            version = ModuleVersion().Match(text) is { Success: true } m ? m.Groups[1].Value.Trim() : "0.0.0";
            pre = PrereleaseTag().Match(text) is { Success: true } p && !string.IsNullOrWhiteSpace(p.Groups[1].Value)
                ? p.Groups[1].Value.Trim()
                : string.Empty;
        }

        var display = pre.Length > 0 ? $"{version}-{pre}" : version;
        return new ToolkitInfo(display, dir, pre.Length > 0);
    }

    [GeneratedRegex(@"^\s*ModuleVersion\s*=\s*['""]([^'""]+)['""]", RegexOptions.Multiline)]
    private static partial Regex ModuleVersion();

    [GeneratedRegex(@"^\s*Prerelease\s*=\s*['""]([^'""]*)['""]", RegexOptions.Multiline)]
    private static partial Regex PrereleaseTag();

    [GeneratedRegex(@"\d+|[^\d.\-]+")]
    private static partial Regex PrereleaseToken();

    public static string CoreVersionText(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return "0.0.0";
        }

        var dash = version.IndexOf('-');
        return (dash >= 0 ? version[..dash] : version).Trim().TrimStart('v', 'V');
    }

    public static Version ParseCoreVersion(string version)
    {
        if (!Version.TryParse(CoreVersionText(version), out var parsed))
        {
            return new Version(0, 0, 0, 0);
        }

        return new Version(
            parsed.Major,
            Math.Max(0, parsed.Minor),
            Math.Max(0, parsed.Build),
            Math.Max(0, parsed.Revision));
    }

    /// <summary>True when <paramref name="version"/> is at least <paramref name="minimumVersion"/> (comparing core numeric parts).</summary>
    public static bool MeetsMinimumVersion(string? version, string? minimumVersion)
    {
        if (string.IsNullOrWhiteSpace(minimumVersion))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(version))
        {
            return false;
        }

        return ParseCoreVersion(version) >= ParseCoreVersion(minimumVersion);
    }

    /// <summary>
    /// Compares two toolkit version strings using SemVer-style ordering: higher core version first,
    /// stable release before pre-release of the same core version, and numeric pre-release parts
    /// compared as numbers (so 4.2.0 &gt; 4.2.0-rc10 &gt; 4.2.0-rc2 &gt; 4.2.0-rc1 &gt; 4.2.0-beta1).
    /// </summary>
    public static int CompareVersions(string left, string right)
    {
        var core = ParseCoreVersion(left).CompareTo(ParseCoreVersion(right));
        if (core != 0)
        {
            return core;
        }

        var leftPre = PrereleasePart(left);
        var rightPre = PrereleasePart(right);
        if (leftPre.Length == 0 && rightPre.Length == 0)
        {
            return 0;
        }

        if (leftPre.Length == 0)
        {
            return 1;
        }

        if (rightPre.Length == 0)
        {
            return -1;
        }

        var leftTokens = PrereleaseToken().Matches(leftPre).Select(m => m.Value).ToList();
        var rightTokens = PrereleaseToken().Matches(rightPre).Select(m => m.Value).ToList();
        var count = Math.Min(leftTokens.Count, rightTokens.Count);
        for (var i = 0; i < count; i++)
        {
            var lt = leftTokens[i];
            var rt = rightTokens[i];
            var ln = long.TryParse(lt, NumberStyles.None, CultureInfo.InvariantCulture, out var lv);
            var rn = long.TryParse(rt, NumberStyles.None, CultureInfo.InvariantCulture, out var rv);
            var cmp = (ln, rn) switch
            {
                (true, true) => lv.CompareTo(rv),
                (true, false) => -1,
                (false, true) => 1,
                _ => StringComparer.OrdinalIgnoreCase.Compare(lt, rt),
            };
            if (cmp != 0)
            {
                return cmp;
            }
        }

        if (leftTokens.Count != rightTokens.Count)
        {
            return leftTokens.Count.CompareTo(rightTokens.Count);
        }

        return StringComparer.OrdinalIgnoreCase.Compare(leftPre, rightPre);
    }

    private static string PrereleasePart(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return string.Empty;
        }

        var dash = version.IndexOf('-');
        return dash >= 0 ? version[(dash + 1)..].Trim() : string.Empty;
    }

    /// <summary>Imports a template from a folder (for example one created with New-ADTTemplate) or a release archive (.zip or .7z).</summary>
    public ToolkitInfo Import(string source)
    {
        var temp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "packwright-toolkit-" + Guid.NewGuid().ToString("N"));
        try
        {
            string root;
            if (File.Exists(source) && IsSupportedArchive(source))
            {
                Directory.CreateDirectory(temp);
                ExtractArchive(source, temp);
                root = FindTemplateRoot(temp) ?? throw new InvalidDataException("The archive doesn't contain a PSAppDeployToolkit v4 template (Invoke-AppDeployToolkit.exe and the PSAppDeployToolkit module folder).");
            }
            else if (Directory.Exists(source))
            {
                root = FindTemplateRoot(source) ?? throw new InvalidDataException("The folder isn't a PSAppDeployToolkit v4 template. Create one with New-ADTTemplate, or download a release.");
            }
            else if (File.Exists(source))
            {
                throw new InvalidDataException("Choose a .zip or .7z template archive, or an extracted PSAppDeployToolkit v4 folder.");
            }
            else
            {
                throw new FileNotFoundException("Toolkit source not found.", source);
            }

            var info = Inspect(root)!;
            if (string.IsNullOrWhiteSpace(info.Version)
                || info.Version is "." or ".."
                || info.Version.EndsWith('.')
                || info.Version.IndexOfAny(['\\', '/', ':']) >= 0
                || info.Version.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0
                || PackageBuilder.IsReservedDeviceName(info.Version))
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

    internal static void ExtractArchive(string source, string destination)
    {
        var destRoot = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(destination))
            + System.IO.Path.DirectorySeparatorChar;

        static bool IsRootDirectoryEntry(string entryKey)
        {
            var trimmed = entryKey.Replace('/', System.IO.Path.DirectorySeparatorChar)
                .Trim(System.IO.Path.DirectorySeparatorChar);
            return trimmed.Length == 0 || trimmed == ".";
        }

        string SafePath(string entryKey)
        {
            var normalized = entryKey.Replace('/', System.IO.Path.DirectorySeparatorChar).TrimStart(System.IO.Path.DirectorySeparatorChar);
            if (normalized.Contains(':'))
            {
                throw new InvalidDataException($"The archive contains an unsafe path '{entryKey}'.");
            }

            foreach (var segment in normalized.Split(System.IO.Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                if (PackageBuilder.IsReservedDeviceName(segment))
                {
                    throw new InvalidDataException($"The archive contains an unsafe path '{entryKey}'.");
                }
            }

            string full;
            try
            {
                full = System.IO.Path.GetFullPath(System.IO.Path.Combine(destination, normalized));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new InvalidDataException($"The archive contains an invalid path '{entryKey}'.", ex);
            }

            if (!full.StartsWith(destRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"The archive contains an unsafe path '{entryKey}'.");
            }

            return full;
        }

        static bool HasLinkAttributes(uint attrib)
        {
            const uint winReparsePoint = 0x0400u;
            const uint posixTypeMask = 0xF000u;
            const uint posixSymlink = 0xA000u;
            return (attrib & winReparsePoint) != 0 || ((attrib >> 16) & posixTypeMask) == posixSymlink;
        }

        if (source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(source);
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.FullName)
                    || IsRootDirectoryEntry(entry.FullName)
                    || HasLinkAttributes(unchecked((uint)entry.ExternalAttributes)))
                {
                    continue;
                }

                var full = SafePath(entry.FullName);
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                {
                    Directory.CreateDirectory(full);
                    continue;
                }

                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
                entry.ExtractToFile(full, overwrite: true);
            }

            return;
        }

        static bool IsLinkEntry(SharpCompress.Common.IEntry entry)
        {
            if (!string.IsNullOrEmpty(entry.LinkTarget))
            {
                return true;
            }

            var rawAttrib = (entry as SharpCompress.Common.SevenZip.SevenZipEntry)?.ExtendedAttrib ?? entry.Attrib;
            return rawAttrib is { } value && HasLinkAttributes(unchecked((uint)value));
        }

        if (source.EndsWith(".7z", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var archive = SevenZipArchive.Open(source);
                using var reader = archive.ExtractAllEntries();
                while (reader.MoveToNextEntry())
                {
                    var entry = reader.Entry;
                    if (string.IsNullOrEmpty(entry.Key) || IsLinkEntry(entry) || IsRootDirectoryEntry(entry.Key))
                    {
                        continue;
                    }

                    var full = SafePath(entry.Key);
                    if (entry.IsDirectory)
                    {
                        Directory.CreateDirectory(full);
                        continue;
                    }

                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
                    using var output = File.Create(full);
                    reader.WriteEntryTo(output);
                }
            }
            catch (Exception ex) when (ex is SharpCompress.Common.ArchiveException or EndOfStreamException or InvalidOperationException)
            {
                throw new InvalidDataException($"The 7z archive couldn't be read: {ex.Message}", ex);
            }

            return;
        }

        throw new InvalidDataException("Unsupported toolkit archive format. Choose a .zip or .7z file.");
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                FileTree.Delete(path);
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
            FileTree.Delete(toolkit.Path);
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

    /// <summary>Lists toolkit releases on GitHub that ship a v4 template archive (.zip or .7z).</summary>
    public static async Task<IReadOnlyList<ToolkitRelease>> GetReleasesAsync(HttpClient http, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ReleasesApi);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Packwright", "1.0"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        return ParseReleases(doc.RootElement);
    }

    internal static IReadOnlyList<ToolkitRelease> ParseReleasesJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return ParseReleases(doc.RootElement);
    }

    private static IReadOnlyList<ToolkitRelease> ParseReleases(JsonElement root)
    {
        var releases = new List<ToolkitRelease>();
        foreach (var rel in root.EnumerateArray())
        {
            if (rel.TryGetProperty("draft", out var draft) && draft.GetBoolean())
            {
                continue;
            }

            var tag = rel.GetProperty("tag_name").GetString() ?? string.Empty;
            var name = rel.TryGetProperty("name", out var n) ? n.GetString() ?? tag : tag;
            var pre = rel.TryGetProperty("prerelease", out var p) && p.GetBoolean();
            var published = rel.TryGetProperty("published_at", out var pub) && pub.ValueKind == JsonValueKind.String ? pub.GetDateTimeOffset() : DateTimeOffset.MinValue;
            if (!rel.TryGetProperty("assets", out var assetsProp) || assetsProp.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var assets = assetsProp.EnumerateArray()
                .Select(a => (
                    Name: a.TryGetProperty("name", out var an) ? an.GetString() ?? string.Empty : string.Empty,
                    Url: a.TryGetProperty("browser_download_url", out var au) ? au.GetString() ?? string.Empty : string.Empty,
                    Size: a.TryGetProperty("size", out var s) ? s.GetInt64() : 0))
                .ToList();
            var template = SelectTemplateAsset(assets);
            if (template is null)
            {
                continue;
            }

            releases.Add(new ToolkitRelease(tag, name, pre, published, template.Value.Name, template.Value.Url, template.Value.Size));
        }

        return releases;
    }

    internal static (string Name, string Url, long Size)? SelectTemplateAsset(IReadOnlyList<(string Name, string Url, long Size)> assets)
    {
        var candidates = assets
            .Where(a => !string.IsNullOrWhiteSpace(a.Name)
                && !string.IsNullOrWhiteSpace(a.Url)
                && IsSupportedArchive(a.Name)
                && a.Name.Contains("Template", StringComparison.OrdinalIgnoreCase)
                && a.Name.Contains("v4", StringComparison.OrdinalIgnoreCase)
                && !a.Name.Contains("ZeroConfig", StringComparison.OrdinalIgnoreCase))
            .OrderBy(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(a => a.Name.Length)
            .ToList();
        return candidates.Count > 0 ? candidates[0] : null;
    }

    /// <summary>Downloads a release's v4 template and adds it to the library.</summary>
    public async Task<ToolkitInfo> DownloadAsync(HttpClient http, ToolkitRelease release, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var extension = SupportedArchiveExtensions.FirstOrDefault(ext => release.AssetName.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) ?? ".zip";
        var archive = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"packwright-{Guid.NewGuid():N}{extension}");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, release.DownloadUrl);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Packwright", "1.0"));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? release.Size;
            await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var output = File.Create(archive))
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

            return Import(archive);
        }
        finally
        {
            try
            {
                if (File.Exists(archive))
                {
                    File.Delete(archive);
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
        var pending = new Queue<DirectoryInfo>();
        pending.Enqueue(new DirectoryInfo(source));
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var current = pending.Dequeue();
            foreach (var entry in current.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                var rel = System.IO.Path.GetRelativePath(source, entry.FullName);
                if (entry is DirectoryInfo subDir)
                {
                    if ((subDir.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    if (include is null || include(rel))
                    {
                        Directory.CreateDirectory(System.IO.Path.Combine(target, rel));
                    }

                    pending.Enqueue(subDir);
                }
                else if (entry is FileInfo file)
                {
                    if (include is not null && !include(rel))
                    {
                        continue;
                    }

                    var dest = System.IO.Path.Combine(target, rel);
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dest)!);
                    FileTree.Copy(file.FullName, dest);
                }
            }
        }
    }
}
