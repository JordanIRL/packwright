using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Packwright.Core.Analysis;
using Packwright.Core.Generation;
using Packwright.Core.Models;

namespace Packwright.Core.Packaging;

/// <summary>What the library knows about one app's remediation, kept in Remediation.json beside its scripts.</summary>
public sealed class RemediationRecord
{
    public string AppName { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    /// <summary>The app's own publisher, which tells it from another company's app with the same name. Null in older records.</summary>
    public string? Publisher { get; set; }

    /// <summary>The MSI codes of the app's own installers. Its scripts can list more, such as a plug-in's. Null in older records.</summary>
    public List<string>? Codes { get; set; }

    /// <summary>Which copies it removes, as Packwright describes them.</summary>
    public string Scope { get; set; } = string.Empty;

    /// <summary>The project it was last built or exported from, when it was saved.</summary>
    public string ProjectPath { get; set; } = string.Empty;

    /// <summary>True when the scripts were built or exported from a project, saved or not. Older records only have its path.</summary>
    public bool FromProject { get; set; }

    [JsonIgnore]
    public bool IsFromProject => FromProject || ProjectPath.Length > 0;

    /// <summary>The installers a bulk run read to make the scripts. Null when they're from a project, and in older records.</summary>
    public List<string>? SourcePaths { get; set; }

    public DateTimeOffset Saved { get; set; }

    /// <summary>Each publish to Intune, from a project or from the library, oldest first.</summary>
    public List<PublishedRemediation> Published { get; set; } = [];
}

/// <summary>An app's remediation in the library.</summary>
public sealed record RemediationEntry(string Folder, RemediationRecord Record);

/// <summary>
/// A folder that keeps the latest removal remediation of every app, one subfolder per app. Each build or export
/// replaces the app's copy.
/// </summary>
public static class RemediationLibrary
{
    public const string RecordFile = "Remediation.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>The apps' remediations in the library, the most recently saved first.</summary>
    public static IReadOnlyList<RemediationEntry> List(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            return [];
        }

        var entries = new List<RemediationEntry>();
        foreach (var folder in Directory.EnumerateDirectories(root))
        {
            if (Path.GetFileName(folder).StartsWith(".packwright-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (File.Exists(Path.Combine(folder, RemovalRemediation.DetectionFile))
                && File.Exists(Path.Combine(folder, RemovalRemediation.RemediationFile)))
            {
                entries.Add(new RemediationEntry(folder, ReadRecord(folder)));
            }
        }

        return entries.OrderByDescending(e => e.Record.Saved).ThenBy(e => e.Record.AppName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The record in <paramref name="folder"/>, or one made from the folder when there is none.</summary>
    public static RemediationRecord ReadRecord(string folder)
    {
        var scripts = Path.Combine(folder, RemovalRemediation.RemediationFile);
        var folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        var record = ReadSavedRecord(folder) ?? new RemediationRecord
        {
            AppName = folderName,
            DisplayName = $"Remove {folderName}",
            Saved = File.Exists(scripts) ? File.GetLastWriteTimeUtc(scripts) : DateTimeOffset.MinValue,
        };

        if (IntunePublisher.ReadManualResult(folder) is { Succeeded: true, ScriptId.Length: > 0 } manual)
        {
            var manualPub = SanitizePublication(manual.ToPublishedRemediation(InferScope(folder, record)));
            if (manualPub.ScriptsHash.Length == 0)
            {
                manualPub.ScriptsHash = ScriptsHash(folder);
            }

            MergePublication(record.Published, manualPub);
            record.Published = record.Published.OrderBy(p => p.PublishedAt).ToList();
        }

        return record;
    }

    internal static RemediationRecord? ReadSavedRecord(string folder)
    {
        try
        {
            var path = Path.Combine(folder, RecordFile);
            if (File.Exists(path) && JsonSerializer.Deserialize<RemediationRecord>(File.ReadAllText(path), JsonOptions) is { } record)
            {
                SanitizeRecord(folder, record);
                return record;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        return null;
    }

    private static void SanitizeRecord(string folder, RemediationRecord record)
    {
        var fallbackName = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        record.AppName = string.IsNullOrWhiteSpace(record.AppName) ? fallbackName : record.AppName;
        record.DisplayName ??= string.Empty;
        record.Scope ??= string.Empty;
        record.ProjectPath ??= string.Empty;
        record.SourcePaths = record.SourcePaths?.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        record.Published = (record.Published ?? [])
            .Where(p => p is not null && !string.IsNullOrWhiteSpace(p.ScriptId))
            .Select(SanitizePublication)
            .ToList();
    }

    private static PublishedRemediation SanitizePublication(PublishedRemediation p)
    {
        p.TenantId = (p.TenantId ?? string.Empty).Trim();
        p.ScriptId = (p.ScriptId ?? string.Empty).Trim();
        p.DisplayName ??= string.Empty;
        p.ScriptsHash ??= string.Empty;
        p.Scope = (p.Scope ?? string.Empty).Trim();
        return p;
    }

    private static RemovalScope? InferScope(string folder, RemediationRecord? record)
    {
        if (!string.IsNullOrWhiteSpace(record?.Scope))
        {
            if (record.Scope.Contains("user profile", StringComparison.OrdinalIgnoreCase)
                || string.Equals(record.Scope, nameof(RemovalScope.InstalledByUsers), StringComparison.OrdinalIgnoreCase))
            {
                return RemovalScope.InstalledByUsers;
            }

            if (record.Scope.Contains("every copy", StringComparison.OrdinalIgnoreCase)
                || string.Equals(record.Scope, nameof(RemovalScope.Everywhere), StringComparison.OrdinalIgnoreCase))
            {
                return RemovalScope.Everywhere;
            }
        }

        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        return name.EndsWith(" (User profiles)", StringComparison.OrdinalIgnoreCase)
            ? RemovalScope.InstalledByUsers
            : null;
    }

    private static bool MergePublication(List<PublishedRemediation> list, PublishedRemediation incoming)
    {
        var existing = list.FirstOrDefault(p => Same(p, incoming));
        if (existing is null)
        {
            list.Add(incoming);
            return true;
        }

        var updated = false;
        if (existing.ScriptsHash.Length == 0 && incoming.ScriptsHash.Length > 0)
        {
            existing.ScriptsHash = incoming.ScriptsHash;
            updated = true;
        }

        if (existing.Scope.Length == 0 && incoming.Scope.Length > 0)
        {
            existing.Scope = incoming.Scope;
            updated = true;
        }

        if (existing.TenantId.Length == 0 && incoming.TenantId.Length > 0)
        {
            existing.TenantId = incoming.TenantId;
            updated = true;
        }

        if (existing.DisplayName.Length == 0 && incoming.DisplayName.Length > 0)
        {
            existing.DisplayName = incoming.DisplayName;
            updated = true;
        }

        return updated;
    }

    private static void WriteRecord(string folder, RemediationRecord record)
    {
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, RecordFile);
        var temp = Path.Combine(folder, $".packwright-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(record, JsonOptions), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            ClearReadOnlyIfPresent(target);
            File.Move(temp, target, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            throw;
        }
    }

    /// <summary>Adds a publish to the record in <paramref name="folder"/>, unless it's there already.</summary>
    public static void AddPublication(string folder, PublishedRemediation publication)
    {
        if (publication is null || string.IsNullOrWhiteSpace(publication.ScriptId))
        {
            return;
        }

        var saved = ReadSavedRecord(folder);
        var record = ReadRecord(folder);
        SanitizePublication(publication);
        if (publication.Scope.Length == 0 && InferScope(folder, record) is { } inferred)
        {
            publication.Scope = inferred.ToString();
        }

        var changed = MergePublication(record.Published, publication);
        var alreadyPersisted = saved is not null && saved.Published.Any(p => Same(p, publication));
        if (!alreadyPersisted && publication.ScriptsHash.Length > 0
            && record.Published.FirstOrDefault(p => Same(p, publication)) is { } added && added.ScriptsHash != publication.ScriptsHash)
        {
            // The record took the hash of the scripts in the folder now. They can have changed since these were sent.
            added.ScriptsHash = publication.ScriptsHash;
            changed = true;
        }

        if (changed || !alreadyPersisted)
        {
            record.Published = record.Published.OrderBy(p => p.PublishedAt).ToList();
            WriteRecord(folder, record);
        }
    }

    /// <summary>True when both describe the same publish.</summary>
    public static bool Same(PublishedRemediation a, PublishedRemediation b) =>
        a is not null && b is not null
        && string.Equals(a.ScriptId?.Trim(), b.ScriptId?.Trim(), StringComparison.OrdinalIgnoreCase)
        && a.PublishedAt == b.PublishedAt;

    /// <summary>Deletes an app's folder from the library. Only folders directly inside <paramref name="root"/> go.</summary>
    public static void Delete(string root, string folder)
    {
        var fullFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var parent = Path.GetDirectoryName(fullFolder);
        if (!string.Equals(parent, Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Only a folder in the remediations folder can be deleted from it.");
        }

        if (!Directory.Exists(fullFolder))
        {
            return;
        }

        FileTree.Delete(fullFolder);
    }

    internal static bool IsReparsePoint(DirectoryInfo info) =>
        info.LinkTarget is not null || (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0);

    internal static string EffectiveAppName(RemovalPlan plan) =>
        string.IsNullOrWhiteSpace(plan.AppName) ? "Remediation" : plan.AppName.Trim();

    internal static void ClearReadOnlyIfPresent(string path)
    {
        var file = new FileInfo(path);
        if (file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0 && (file.Attributes & FileAttributes.ReadOnly) != 0)
        {
            file.Attributes &= ~FileAttributes.ReadOnly;
        }
    }

    /// <summary>
    /// The app's folder in the library, separated by scope so user-only and PC-wide scripts stay distinct. Another app with
    /// the same name keeps its own folder, as its scripts can be assigned in Intune.
    /// </summary>
    /// <param name="projectPath">The project the plan is from, when it's saved. It keeps its folder when its publisher is corrected.</param>
    public static string FolderFor(string root, RemovalPlan plan, string? projectPath = null) => FolderFor(root, plan, projectPath, claimed: null);

    /// <param name="claimed">Folders other apps in the same run already have.</param>
    internal static string FolderFor(string root, RemovalPlan plan, string? projectPath, IReadOnlySet<string>? claimed)
    {
        bool IsClaimed(string folder) => claimed?.Contains(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder))) == true;

        // The app's folder can come after one that has been deleted since, so look at all of them before taking a free name.
        var saved = SavedFolders(root, plan).Where(f => !IsClaimed(f)).ToList();
        if ((saved.FirstOrDefault(f => IsFromProject(f, plan, projectPath)) ?? saved.FirstOrDefault(f => HasPublisherOf(f, plan))
            ?? saved.FirstOrDefault(f => IsFor(f, plan))) is { } existing)
        {
            return existing;
        }

        for (var index = 1; ; index++)
        {
            var candidate = NumberedFolder(root, plan, index);
            if (!IsClaimed(candidate) && ReadSavedRecord(candidate) is null && !File.Exists(Path.Combine(candidate, RemovalRemediation.DetectionFile)))
            {
                return candidate;
            }
        }
    }

    /// <summary>The folder the app gets when no other app has its name.</summary>
    internal static string NumberedFolder(string root, RemovalPlan plan, int index = 1)
    {
        var name = BaseName(plan);
        var stem = index == 1 ? name : $"{name} ({index})";
        return Path.Combine(root, plan.Scope == RemovalScope.InstalledByUsers ? $"{stem} (User profiles)" : stem);
    }

    private static string BaseName(RemovalPlan plan) =>
        PackageBuilder.SafeFileName(plan.AppName) is { Length: > 0 } name ? name : "Remediation";

    /// <summary>The folders in the library with the app's name, whichever company's app they're for.</summary>
    private static List<string> SavedFolders(string root, RemovalPlan plan)
    {
        var suffix = plan.Scope == RemovalScope.InstalledByUsers ? Regex.Escape(" (User profiles)") : string.Empty;
        var pattern = $@"^{Regex.Escape(BaseName(plan))}(?: \((?<index>[2-9]|[1-9]\d{{1,5}})\))?{suffix}$";
        try
        {
            return !Directory.Exists(root) ? [] : Directory.EnumerateDirectories(root)
                .Select(f => Regex.Match(Path.GetFileName(f), pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                .Where(m => m.Success)
                .Select(m => m.Groups["index"].Success ? int.Parse(m.Groups["index"].Value) : 1)
                .Order()
                .Select(index => NumberedFolder(root, plan, index))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool IsFromProject(string folder, RemovalPlan plan, string? projectPath) =>
        !string.IsNullOrWhiteSpace(projectPath) && ReadSavedRecord(folder) is { } record && IsNamed(record.AppName, plan)
        && string.Equals(record.ProjectPath, projectPath, StringComparison.OrdinalIgnoreCase);

    private static bool HasPublisherOf(string folder, RemovalPlan plan) =>
        ReadSavedRecord(folder) is { Publisher: { } publisher } record && IsNamed(record.AppName, plan)
        && RemovalPlan.SamePublisher(publisher, plan.Publisher);

    private static bool IsNamed(string appName, RemovalPlan plan) =>
        string.Equals(appName.Trim(), EffectiveAppName(plan), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when the remediation in <paramref name="folder"/> is for the plan's app: it has the same name, and the same
    /// publisher or one of the app's own codes. When that can't be told it's false, because replacing another app's scripts
    /// would make a remediation that's assigned in Intune remove the wrong app.
    /// </summary>
    private static bool IsFor(string folder, RemovalPlan plan)
    {
        if (HasPublisherOf(folder, plan))
        {
            return true;
        }

        var record = ReadSavedRecord(folder);
        if (record is not null && !IsNamed(record.AppName, plan))
        {
            return false;
        }

        if (record?.Codes is { } own && plan.OwnCodes.Intersect(own, StringComparer.OrdinalIgnoreCase).Any())
        {
            return true;
        }

        if (SavedRemovalScript.Read(folder) is not { } script || (record is null && !IsNamed(script.AppName, plan)))
        {
            return false;
        }

        // Older records don't name the publisher, but the rule that finds the app does. The rules for its plug-ins name
        // the companies that make those.
        var companies = KnownCompanies.NamesOf(plan.Publisher);
        bool IsPublisher(string pattern) => companies.Count == 0
            ? pattern.Length == 0
            : pattern.Length > 0 && companies.Any(c => RemovalPlan.Matches(pattern, c));
        var patterns = plan.Names.Where(r => IsPublisher(r.Publisher)).Select(r => r.Pattern).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = companies.Select(c => $"{c} {plan.AppName}").Prepend(plan.AppName).ToList();
        var ownRules = script.Rules.Where(r => patterns.Contains(r.Pattern) || names.Any(n => RemovalPlan.Matches(r.Pattern, n))).ToList();
        if (record?.Publisher is null && ownRules.Any(r => IsPublisher(r.Publisher)))
        {
            return true;
        }

        // An older script lists its app's codes together with those of other apps it removes. They only count when it doesn't
        // name another company.
        var savedPublisherIsKnown = record?.Publisher is { Length: > 0 } || ownRules.Any(r => r.Publisher.Length > 0);
        if (record?.Codes is null && !savedPublisherIsKnown && plan.OwnCodes.Intersect(script.Codes, StringComparer.OrdinalIgnoreCase).Any())
        {
            return true;
        }

        // Two companies can give their MSIX packages the same name, so it only counts when a publisher is missing.
        return (companies.Count == 0 || !savedPublisherIsKnown)
            && plan.OwnMsixPackages.Intersect(script.MsixPackages, StringComparer.OrdinalIgnoreCase).Any();
    }

    /// <summary>
    /// Copies Detect.ps1, Remediate.ps1, Publish-Remediation.ps1 and README.txt from <paramref name="source"/> into the
    /// app's folder in the library, replacing the copy there. Returns the folder, or null when the source is that folder.
    /// </summary>
    public static string? Save(string root, string source, RemovalPlan plan, string? projectPath = null, IEnumerable<PublishedRemediation>? published = null)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(FolderFor(fullRoot, plan, projectPath)));
        if (!string.Equals(Path.GetDirectoryName(target), fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The remediation folder must be directly inside the remediations folder.");
        }

        if (string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)), target, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (IsReparsePoint(new DirectoryInfo(target)))
        {
            throw new IOException($"'{target}' is a link. Choose another remediations folder in Settings.");
        }

        foreach (var name in RemovalRemediation.OutputFiles)
        {
            var sourceFile = Path.Combine(source, name);
            if (!File.Exists(sourceFile))
            {
                throw new FileNotFoundException($"Missing remediation file '{name}'.", sourceFile);
            }
        }

        // Read the existing record (and any manual Publish-Result.json for the previous scripts) before replacing files.
        var record = Directory.Exists(target) ? ReadRecord(target) : new RemediationRecord();

        Directory.CreateDirectory(target);
        var stage = Directory.CreateDirectory(Path.Combine(target, $".packwright-{Guid.NewGuid():N}")).FullName;
        try
        {
            foreach (var name in RemovalRemediation.OutputFiles)
            {
                FileTree.Copy(Path.Combine(source, name), Path.Combine(stage, name));
            }

            foreach (var name in RemovalRemediation.OutputFiles)
            {
                var destination = Path.Combine(target, name);
                ClearReadOnlyIfPresent(destination);
                File.Move(Path.Combine(stage, name), destination, overwrite: true);
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(stage))
                {
                    Directory.Delete(stage, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        // A result from publishing the copy that was here before doesn't belong to these scripts.
        FileTree.DeleteFile(Path.Combine(target, IntunePublisher.ResultName));

        SaveRecord(target, record, plan, projectPath, published, fromProject: true);
        return target;
    }

    /// <summary>
    /// Writes or updates Remediation.json for scripts already written directly into <paramref name="folder"/> inside
    /// <paramref name="root"/>.
    /// </summary>
    public static void UpdateRecord(string root, string folder, RemovalPlan plan, string? projectPath = null, IEnumerable<PublishedRemediation>? published = null)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (!string.Equals(Path.GetDirectoryName(target), fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The remediation folder must be directly inside the remediations folder.");
        }

        if (IsReparsePoint(new DirectoryInfo(target)))
        {
            throw new IOException($"'{target}' is a link. Choose another remediations folder in Settings.");
        }

        foreach (var name in RemovalRemediation.OutputFiles)
        {
            var file = Path.Combine(target, name);
            if (!File.Exists(file))
            {
                throw new FileNotFoundException($"Missing remediation file '{name}'.", file);
            }
        }

        var record = Directory.Exists(target) ? ReadRecord(target) : new RemediationRecord();
        SaveRecord(target, record, plan, projectPath, published, fromProject: true);
    }

    /// <summary>Notes the installers of scripts that a bulk run found unchanged, such as after they moved to another folder.</summary>
    internal static void UpdateSourcePaths(string folder, IReadOnlyList<string> sourcePaths)
    {
        if (ReadSavedRecord(folder) is not { IsFromProject: false } record
            || record.SourcePaths?.SequenceEqual(sourcePaths, StringComparer.OrdinalIgnoreCase) == true)
        {
            return;
        }

        try
        {
            record.SourcePaths = [.. sourcePaths];
            WriteRecord(folder, record);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The scripts are up to date without it.
        }
    }

    internal static string ScopeLabel(RemovalScope scope) =>
        scope == RemovalScope.Everywhere ? "Removes every copy" : "Removes copies installed in user profiles";

    internal static void SaveRecord(string target, RemediationRecord record, RemovalPlan plan, string? projectPath, IEnumerable<PublishedRemediation>? published, bool fromProject, IReadOnlyList<string>? sourcePaths = null)
    {
        // The record keeps every publish for this scope, from the project and from the library.
        var scopeName = plan.Scope.ToString();
        record.Published = record.Published.Where(p => p.MatchesScope(plan.Scope)).ToList();
        foreach (var publication in (published ?? []).Where(p => p is not null && !string.IsNullOrWhiteSpace(p.ScriptId) && p.MatchesScope(plan.Scope)))
        {
            MergePublication(record.Published, SanitizePublication(publication));
        }

        foreach (var p in record.Published)
        {
            if (p.Scope.Length == 0)
            {
                p.Scope = scopeName;
            }
        }

        record.Published = record.Published.OrderBy(p => p.PublishedAt).ToList();
        record.AppName = EffectiveAppName(plan);
        record.DisplayName = plan.DisplayName;
        record.Publisher = plan.Publisher;
        record.Codes = [.. plan.OwnCodes];
        record.FromProject = fromProject;
        record.SourcePaths = sourcePaths?.ToList();
        record.Scope = ScopeLabel(plan.Scope);
        record.ProjectPath = projectPath ?? record.ProjectPath;
        record.Saved = DateTimeOffset.UtcNow;
        WriteRecord(target, record);
    }

    /// <summary>
    /// A hash of the scripts Intune runs, Detect.ps1 and Remediate.ps1, so a rebuild that leaves them unchanged
    /// doesn't publish them again. Signing the same script again with the same certificate doesn't count as a change.
    /// Empty when either is missing.
    /// </summary>
    public static string ScriptsHash(string folder)
    {
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var name in new[] { RemovalRemediation.DetectionFile, RemovalRemediation.RemediationFile })
            {
                var content = File.ReadAllBytes(Path.Combine(folder, name));
                var encoding = ScriptSigning.EncodingOf(content);
                var text = encoding.GetString(content);
                if (ScriptSigning.SignerId(text) is { Length: > 0 } signer)
                {
                    content = encoding.GetBytes(ScriptSigning.WithoutSignature(text) + "\0" + signer);
                }

                hash.AppendData(content);
                hash.AppendData([0]);
            }

            return Convert.ToHexString(hash.GetHashAndReset());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }
}
