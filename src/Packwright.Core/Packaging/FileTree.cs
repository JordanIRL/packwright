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
        var existing = new FileInfo(target);
        if (existing.Exists && (existing.Attributes & FileAttributes.ReparsePoint) == 0)
        {
            MakeWritable(existing);
        }

        File.Copy(source, target, overwrite: true);
        MakeWritable(new FileInfo(target));
    }

    /// <summary>Deletes a file if it exists, clearing any read-only mark on it first.</summary>
    public static void DeleteFile(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists && file.LinkTarget is null)
        {
            return;
        }

        if (file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0)
        {
            MakeWritable(file);
        }

        file.Delete();
    }

    /// <summary>Deletes a folder with everything in it. A linked folder goes without what it points to.</summary>
    public static void Delete(string folder)
    {
        var root = new DirectoryInfo(folder);
        if (IsLink(root))
        {
            MakeWritable(root);
            root.Delete();
            return;
        }

        if (!root.Exists)
        {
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
