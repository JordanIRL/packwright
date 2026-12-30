using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Packwright.Core.Library;

/// <summary>Something saved under a name to reuse in other packages, such as a package template.</summary>
public abstract class SavedItem
{
    /// <summary>Identifies the item in its library. It comes from the file's name, so it isn't part of an exported file.</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    /// <summary>Clears what a copy in the same library can't share with the original.</summary>
    protected internal virtual void OnCopied()
    {
    }

    /// <summary>The text a search looks through.</summary>
    protected virtual IEnumerable<string> SearchText => [Name, Description];

    /// <summary>True when every word of <paramref name="query"/> appears somewhere in the item's text.</summary>
    public bool Matches(string? query)
    {
        var words = (query ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var text = SearchText.ToList();
        return words.All(word => text.Any(t => t.Contains(word, StringComparison.CurrentCultureIgnoreCase)));
    }
}

/// <summary>
/// Reads and writes one kind of saved item as a small versioned JSON file. Reading only ever returns data: nothing in a
/// file is run, and a file that can't be read completely is refused with a message that says why.
/// </summary>
public abstract class SavedFormat<T>
    where T : SavedItem
{
    private const int MaxDescriptionLength = 1000;
    public const long MaxFileSize = 2 * 1024 * 1024;

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        // The files are read as JSON only, never placed in a web page. Keep names such as Café readable.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        AllowTrailingCommas = true,
        AllowDuplicateProperties = false,
        CommentHandling = JsonCommentHandling.Skip,
        MaxDepth = 32,
    };

    /// <summary>Marks the file as this kind of item, for example "packwright-template".</summary>
    public abstract string Marker { get; }

    public abstract int CurrentVersion { get; }

    /// <summary>What the item is called in messages, for example "template".</summary>
    public abstract string Noun { get; }

    /// <summary>The extension of exported files, for example ".pwtemplate".</summary>
    public abstract string Extension { get; }

    /// <summary>Why an item can't be saved beside <paramref name="others"/>, apart from its name, or null when it can.</summary>
    public virtual string? Problem(T item, IReadOnlyList<T> others) => null;

    protected abstract void WriteBody(T item, JsonObject root);

    protected abstract T ReadBody(JsonObject root);

    public string Serialize(T item)
    {
        var root = new JsonObject
        {
            ["format"] = Marker,
            ["schemaVersion"] = CurrentVersion,
            ["name"] = item.Name,
        };
        if (item.Description.Length > 0)
        {
            root["description"] = item.Description;
        }

        WriteBody(item, root);
        return root.ToJsonString(WriteOptions);
    }

    /// <exception cref="FormatException">The text isn't this kind of item, or part of it isn't valid.</exception>
    /// <exception cref="NotSupportedException">A newer version of Packwright saved it.</exception>
    public T Deserialize(string json)
    {
        try
        {
            if (JsonNode.Parse(json, documentOptions: ReadOptions) is not JsonObject root
                || ReadString(root, "format") != Marker)
            {
                throw new FormatException($"This file isn't a Packwright {Noun}.");
            }

            // Check the version before anything else, so a newer file is never described as damaged.
            if (root["schemaVersion"] is not JsonValue number || !number.TryGetValue<int>(out var version) || version < 1)
            {
                throw new FormatException($"The {Noun} doesn't say which version it was saved with.");
            }

            if (version > CurrentVersion)
            {
                throw new NotSupportedException($"This {Noun} was saved by a newer version of Packwright.");
            }

            var name = SavedNames.Clean(ReadString(root, "name"));
            if (name.Length == 0)
            {
                throw new FormatException($"The {Noun} has no name.");
            }

            var item = ReadBody(root);
            item.Name = name.Length > SavedNames.MaxLength ? name[..SavedNames.MaxLength].Trim() : name;
            var description = ReadString(root, "description").Trim();
            item.Description = description.Length > MaxDescriptionLength ? description[..MaxDescriptionLength] : description;
            return item;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            throw new FormatException($"This file isn't a Packwright {Noun}, or it's damaged.", ex);
        }
    }

    /// <summary>Text saved under <paramref name="key"/>, or nothing when it's missing.</summary>
    protected string ReadString(JsonObject root, string key) => root[key] switch
    {
        null => string.Empty,
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        _ => throw new FormatException($"The {Noun}'s \"{key}\" isn't text."),
    };
}

/// <summary>Rules for the names people give saved items.</summary>
public static class SavedNames
{
    public const int MaxLength = 100;

    /// <summary>The name on one line, without spaces around it or characters that don't show.</summary>
    public static string Clean(string? name) =>
        string.Join(' ', new string((name ?? string.Empty).Select(c => char.IsControl(c) ? ' ' : c).ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Says what's wrong with a name, or null when it can be used.</summary>
    public static string? Problem(string? name, IEnumerable<string> taken, string noun)
    {
        var clean = Clean(name);
        return clean.Length == 0 ? $"Give the {noun} a name."
            : clean.Length > MaxLength ? $"Use a name of {MaxLength} characters or fewer."
            : taken.Any(t => Same(t, clean)) ? $"There's already a {noun} called \"{clean}\"."
            : null;
    }

    public static bool Same(string? a, string? b) => string.Equals(Clean(a), Clean(b), StringComparison.CurrentCultureIgnoreCase);

    /// <summary>The name itself, or with a number after it when it's taken.</summary>
    public static string Unique(string name, IEnumerable<string> taken)
    {
        var used = taken.ToList();
        var clean = Clean(name);
        var candidate = Fit(clean, string.Empty);
        for (var i = 2; used.Any(t => Same(t, candidate)); i++)
        {
            candidate = Fit(clean, $" ({i})");
        }

        return candidate;
    }

    private static string Fit(string name, string suffix)
    {
        var room = MaxLength - suffix.Length;
        return (name.Length > room ? name[..room].TrimEnd() : name) + suffix;
    }
}

/// <summary>Replaces a file in one step, so a failed write leaves the previous contents in place.</summary>
public static class AtomicFile
{
    /// <param name="beforeReplacing">Runs last, just before the new contents take the file's place. It can throw to keep the file.</param>
    public static void WriteAllText(string path, string text, bool overwriteReadOnly = false, Action? beforeReplacing = null)
    {
        var full = Path.GetFullPath(path);
        var folder = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(folder);
        var temporary = Path.Combine(folder, $".packwright-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                stream.Write(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text));
                stream.Flush(flushToDisk: true);
            }

            if (overwriteReadOnly)
            {
                var existing = new FileInfo(full);
                if (existing.Exists && (existing.Attributes & FileAttributes.ReparsePoint) == 0 && (existing.Attributes & FileAttributes.ReadOnly) != 0)
                {
                    existing.Attributes &= ~FileAttributes.ReadOnly;
                }
            }

            beforeReplacing?.Invoke();
            File.Move(temporary, full, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Keep the original error if the temporary file is locked.
            }

            throw;
        }
    }
}
