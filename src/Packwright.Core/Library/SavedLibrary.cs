using System.Text;

namespace Packwright.Core.Library;

/// <summary>A file in the library that couldn't be read. It stays where it is.</summary>
public sealed record UnreadableFile(string Path, string Reason);

public sealed record SavedListing<T>(IReadOnlyList<T> Items, IReadOnlyList<UnreadableFile> Unreadable);

/// <summary>
/// A folder of saved items, one file each. The file's name is the item's ID, so renaming an item replaces one file and
/// a copy of a file placed there never stands in for another item.
/// </summary>
public sealed class SavedLibrary<T>(string root, SavedFormat<T> format)
    where T : SavedItem
{
    private const string FileExtension = ".json";

    public string Root { get; } = root;

    public SavedFormat<T> Format { get; } = format;

    /// <summary>The saved items by name, and the files that couldn't be read.</summary>
    public SavedListing<T> List()
    {
        var items = new List<T>();
        var unreadable = new List<UnreadableFile>();
        if (Directory.Exists(Root))
        {
            foreach (var path in Directory.EnumerateFiles(Root, "*" + FileExtension))
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id))
                {
                    continue;
                }

                try
                {
                    items.Add(Load(path, id));
                }
                catch (Exception ex) when (IsReadError(ex))
                {
                    unreadable.Add(new UnreadableFile(path, ex.Message));
                }
            }
        }

        return new SavedListing<T>(
            items.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(i => i.Id).ToList(),
            unreadable.OrderBy(u => u.Path, StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>The item as it's saved now, or null when it isn't in the library any more.</summary>
    public T? Find(Guid id)
    {
        try
        {
            return Load(PathOf(id), id);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Adds the item, or replaces the one with its ID. Names are unique in the library.</summary>
    public void Save(T item)
    {
        var others = List().Items.Where(i => i.Id != item.Id).ToList();
        if ((SavedNames.Problem(item.Name, others.Select(i => i.Name), Format.Noun) ?? Format.Problem(item, others)) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        item.Name = SavedNames.Clean(item.Name);
        item.Description = item.Description.Trim();

        // Read the text back first. Anything this version couldn't open again must not replace a saved item.
        var text = Format.Serialize(item);
        _ = Format.Deserialize(text);
        CheckSize(Encoding.UTF8.GetByteCount(text));
        AtomicFile.WriteAllText(PathOf(item.Id), text);
    }

    public T Rename(Guid id, string name, string? description = null)
    {
        var item = Find(id) ?? throw new FileNotFoundException($"The {Format.Noun} isn't there any more.");
        item.Name = name;
        item.Description = description ?? item.Description;
        Save(item);
        return item;
    }

    public T Duplicate(Guid id)
    {
        var copy = Find(id) ?? throw new FileNotFoundException($"The {Format.Noun} isn't there any more.");
        copy.Id = Guid.NewGuid();
        copy.OnCopied();
        copy.Name = UniqueName($"{copy.Name} copy");
        Save(copy);
        return copy;
    }

    public void Delete(Guid id)
    {
        if (File.Exists(PathOf(id)))
        {
            File.Delete(PathOf(id));
        }
    }

    public string UniqueName(string name) => SavedNames.Unique(name, List().Items.Select(i => i.Name));

    /// <summary>
    /// Reads an exported file as a new item with a name that's free here. Nothing is added to the library until the item
    /// is saved, so a file that can't be read changes nothing.
    /// </summary>
    public T ReadExported(string path)
    {
        var item = Load(path, Guid.NewGuid());
        item.Name = UniqueName(item.Name);
        return item;
    }

    public void Export(T item, string path)
    {
        var text = Format.Serialize(item);
        CheckSize(Encoding.UTF8.GetByteCount(text));
        AtomicFile.WriteAllText(path, text);
    }

    /// <summary>True for the errors a missing, locked, damaged or newer file causes.</summary>
    public static bool IsReadError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or FormatException or NotSupportedException;

    internal string PathOf(Guid id) => Path.Combine(Root, id.ToString("N") + FileExtension);

    private void CheckSize(long bytes)
    {
        if (bytes > SavedFormat<T>.MaxFileSize)
        {
            throw new FormatException($"It's larger than {SavedFormat<T>.MaxFileSize / (1024 * 1024)} MB, which is too big for a {Format.Noun}.");
        }
    }

    private T Load(string path, Guid id)
    {
        using var stream = File.OpenRead(path);
        CheckSize(stream.Length);

        using var reader = new StreamReader(stream);
        var item = Format.Deserialize(reader.ReadToEnd());
        item.Id = id;
        return item;
    }
}
