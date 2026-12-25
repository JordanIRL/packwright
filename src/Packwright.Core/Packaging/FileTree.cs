namespace Packwright.Core.Packaging;

/// <summary>
/// Copies and deletes files that can be read-only, as those from a disc image or a file share often are. Windows keeps the
/// mark on a copy, and then nothing can sign, change or delete it.
/// </summary>
internal static class FileTree
{
    /// <summary>Copies a file over any that's there, and leaves a copy that can be changed.</summary>
    public static void Copy(string source, string target)
    {
        File.Copy(source, target, overwrite: true);
        MakeWritable(new FileInfo(target));
    }

    /// <summary>Deletes a folder with everything in it. A linked folder goes without what it points to.</summary>
    public static void Delete(string folder)
    {
        var root = new DirectoryInfo(folder);
        if (IsLink(root))
        {
            root.Delete();
            return;
        }

        foreach (var entry in root.EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true }))
        {
            MakeWritable(entry);
        }

        MakeWritable(root);
        root.Delete(recursive: true);
    }

    private static bool IsLink(DirectoryInfo folder) => folder.LinkTarget is not null || (folder.Exists && (folder.Attributes & FileAttributes.ReparsePoint) != 0);

    private static void MakeWritable(FileSystemInfo entry)
    {
        if ((entry.Attributes & FileAttributes.ReadOnly) != 0)
        {
            entry.Attributes &= ~FileAttributes.ReadOnly;
        }
    }
}
