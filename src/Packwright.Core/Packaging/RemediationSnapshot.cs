using System.Security.Cryptography;
using Packwright.Core.Generation;
using Packwright.Core.Models;

namespace Packwright.Core.Packaging;

/// <summary>
/// A private copy of what a remediation in the library sends to Intune. A build or export can replace the scripts in the
/// library while the ones someone confirmed are still being published. Disposing it deletes the copy.
/// </summary>
public sealed class RemediationSnapshot : IDisposable
{
    private const string FolderPrefix = "packwright-publish-";
    private static readonly string[] SentFiles = [RemovalRemediation.DetectionFile, RemovalRemediation.RemediationFile, RemovalRemediation.PublishFile];

    private RemediationSnapshot(string folder, string copy)
    {
        Folder = folder;
        Copy = copy;
        Published = RemediationLibrary.ReadRecord(folder).Published;
        ScriptsHash = RemediationLibrary.ScriptsHash(copy);
        Fingerprint = FingerprintOf(copy, Published);
    }

    /// <summary>The remediation's folder in the library.</summary>
    public string Folder { get; }

    /// <summary>The folder with the copy of its scripts.</summary>
    public string Copy { get; }

    /// <summary>The publishes in its history when the copy was made. They decide what's updated.</summary>
    public IReadOnlyList<PublishedRemediation> Published { get; }

    /// <summary>The hash of the copied scripts, to keep with the publish.</summary>
    public string ScriptsHash { get; }

    /// <summary>What <see cref="FingerprintOf(string)"/> gives for the library folder when nothing changed since.</summary>
    public string Fingerprint { get; }

    /// <summary>Copies the scripts of the remediations in <paramref name="folders"/>. When one can't be copied, no copy stays.</summary>
    public static IReadOnlyList<RemediationSnapshot> Take(IEnumerable<string> folders)
    {
        DeleteForgotten();
        var copies = new List<RemediationSnapshot>();
        try
        {
            foreach (var folder in folders)
            {
                copies.Add(Take(folder));
            }

            return copies;
        }
        catch
        {
            copies.ForEach(c => c.Dispose());
            throw;
        }
    }

    private static RemediationSnapshot Take(string folder)
    {
        var copy = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), FolderPrefix + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            foreach (var name in SentFiles)
            {
                FileTree.Copy(Path.Combine(folder, name), Path.Combine(copy, name));
            }

            return new RemediationSnapshot(folder, copy);
        }
        catch
        {
            FileTree.TryDelete(copy);
            throw;
        }
    }

    /// <summary>
    /// Stands for the exact files that publishing the remediation in <paramref name="folder"/> would use and the remediations it
    /// would update. Empty when a file can't be read.
    /// </summary>
    public static string FingerprintOf(string folder) => FingerprintOf(folder, RemediationLibrary.ReadRecord(folder).Published);

    private static string FingerprintOf(string scripts, IEnumerable<PublishedRemediation> published)
    {
        try
        {
            var hashes = SentFiles.Select(name => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(scripts, name)))));
            return string.Join('|', [.. hashes, IntunePublisher.RemediationCommandText(published)]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    /// <summary>Deletes copies that stayed because Packwright closed during a publish. Their PowerShell window needed them until it finished.</summary>
    private static void DeleteForgotten()
    {
        try
        {
            foreach (var folder in Directory.EnumerateDirectories(Path.GetTempPath(), FolderPrefix + "*").Where(f => Directory.GetCreationTimeUtc(f) < DateTime.UtcNow.AddDays(-7)))
            {
                FileTree.TryDelete(folder);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public void Dispose() => FileTree.TryDelete(Copy);
}
