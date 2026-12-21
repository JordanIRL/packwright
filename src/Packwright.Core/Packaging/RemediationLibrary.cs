using System.Security.Cryptography;
using System.Text.Json;
using Packwright.Core.Generation;
using Packwright.Core.Models;

namespace Packwright.Core.Packaging;

/// <summary>What the library knows about one app's remediation, kept in Remediation.json beside its scripts.</summary>
public sealed class RemediationRecord
{
    public string AppName { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    /// <summary>Which copies it removes, as Packwright describes them.</summary>
    public string Scope { get; set; } = string.Empty;

    /// <summary>The project it was last built or exported from, when it was saved.</summary>
    public string ProjectPath { get; set; } = string.Empty;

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
        if (!Directory.Exists(root))
        {
            return [];
        }

        var entries = new List<RemediationEntry>();
        foreach (var folder in Directory.EnumerateDirectories(root))
        {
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
        try
        {
            var path = Path.Combine(folder, RecordFile);
            if (File.Exists(path) && JsonSerializer.Deserialize<RemediationRecord>(File.ReadAllText(path), JsonOptions) is { } record)
            {
                record.AppName = record.AppName.Length > 0 ? record.AppName : Path.GetFileName(folder);
                record.Published ??= [];
                return record;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        var scripts = Path.Combine(folder, RemovalRemediation.RemediationFile);
        return new RemediationRecord
        {
            AppName = Path.GetFileName(folder),
            DisplayName = $"Remove {Path.GetFileName(folder)}",
            Saved = File.Exists(scripts) ? File.GetLastWriteTimeUtc(scripts) : DateTimeOffset.MinValue,
        };
    }

    private static void WriteRecord(string folder, RemediationRecord record) =>
        File.WriteAllText(Path.Combine(folder, RecordFile), JsonSerializer.Serialize(record, JsonOptions));

    /// <summary>Adds a publish to the record in <paramref name="folder"/>, unless it's there already.</summary>
    public static void AddPublication(string folder, PublishedRemediation publication)
    {
        var record = ReadRecord(folder);
        if (!record.Published.Any(p => Same(p, publication)))
        {
            record.Published.Add(publication);
            WriteRecord(folder, record);
        }
    }

    /// <summary>True when both describe the same publish.</summary>
    public static bool Same(PublishedRemediation a, PublishedRemediation b) =>
        string.Equals(a.ScriptId, b.ScriptId, StringComparison.OrdinalIgnoreCase) && a.PublishedAt == b.PublishedAt;

    /// <summary>Deletes an app's folder from the library. Only folders directly inside <paramref name="root"/> go.</summary>
    public static void Delete(string root, string folder)
    {
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)));
        if (!string.Equals(parent, Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Only a folder in the remediations folder can be deleted from it.");
        }

        Directory.Delete(folder, recursive: true);
    }
    /// <summary>The app's folder in the library, separated by scope so user-only and PC-wide scripts stay distinct.</summary>
    public static string FolderFor(string root, RemovalPlan plan)
    {
        var baseName = PackageBuilder.SafeFileName(plan.AppName) is { Length: > 0 } name ? name : "Remediation";
        var folderName = plan.Scope == RemovalScope.InstalledByUsers ? $"{baseName} (User profiles)" : baseName;
        return Path.Combine(root, folderName);
    }

    /// <summary>
    /// Copies Detect.ps1, Remediate.ps1, Publish-Remediation.ps1 and README.txt from <paramref name="source"/> into the
    /// app's folder in the library, replacing the copy there. Returns the folder, or null when the source is that folder.
    /// </summary>
    public static string? Save(string root, string source, RemovalPlan plan, string? projectPath = null, IEnumerable<PublishedRemediation>? published = null)
    {
        var target = Path.GetFullPath(FolderFor(root, plan));
        if (string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)), target, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (Directory.Exists(target) && new DirectoryInfo(target).LinkTarget is not null)
        {
            throw new IOException($"'{target}' is a link. Choose another remediations folder in Settings.");
        }

        Directory.CreateDirectory(target);
        foreach (var name in RemovalRemediation.OutputFiles)
        {
            File.Copy(Path.Combine(source, name), Path.Combine(target, name), overwrite: true);
        }

        // A result from publishing the copy that was here before doesn't belong to these scripts.
        File.Delete(Path.Combine(target, IntunePublisher.ResultName));

        // The record keeps every publish for this scope, from the project and from the library.
        var record = ReadRecord(target);
        record.Published = record.Published.Where(p => p.MatchesScope(plan.Scope)).ToList();
        foreach (var publication in (published ?? []).Where(p => p.MatchesScope(plan.Scope)))
        {
            if (!record.Published.Any(p => Same(p, publication)))
            {
                record.Published.Add(publication);
            }
        }

        record.Published = record.Published.OrderBy(p => p.PublishedAt).ToList();
        record.AppName = plan.AppName;
        record.DisplayName = plan.DisplayName;
        record.Scope = plan.Scope == RemovalScope.Everywhere ? "Removes every copy" : "Removes copies installed in user profiles";
        record.ProjectPath = projectPath ?? record.ProjectPath;
        record.Saved = DateTimeOffset.UtcNow;
        WriteRecord(target, record);
        return target;
    }

    /// <summary>
    /// A hash of the scripts Intune runs, Detect.ps1 and Remediate.ps1, so a rebuild that leaves them unchanged
    /// doesn't publish them again. Empty when either is missing.
    /// </summary>
    public static string ScriptsHash(string folder)
    {
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var name in new[] { RemovalRemediation.DetectionFile, RemovalRemediation.RemediationFile })
            {
                hash.AppendData(File.ReadAllBytes(Path.Combine(folder, name)));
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
