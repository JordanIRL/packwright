using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Packwright.Core.Library;
using Packwright.Core.Models;
using Packwright.Core.Serialization;

namespace Packwright.App.Services;

/// <summary>Unsaved work that a Packwright window left behind when it stopped without closing its project.</summary>
/// <param name="ProjectPath">The project file it belongs to. Null when it was never saved.</param>
/// <param name="FileTime">When that file was written when the work began. Null when there was no file.</param>
internal sealed record RecoveryCopy(string Id, PackageProject Project, string? ProjectPath, DateTime? FileTime, DateTimeOffset SavedAt);

/// <summary>
/// Keeps a copy of a window's unsaved work, for when Packwright stops without closing the project. Each window has a file
/// of its own, which goes once the work is saved or discarded. Project files are never written from here.
/// </summary>
/// <param name="enabled">False keeps and finds nothing.</param>
internal sealed class RecoveryStore(string folder, bool enabled)
{
    private const string Extension = ".json";

    private static readonly Lazy<DateTime> s_started = new(() =>
    {
        using var process = Process.GetCurrentProcess();
        return process.StartTime.ToUniversalTime();
    });

    private readonly object _gate = new();
    private string? _current;
    private int _ticket;

    /// <summary>Changes when the copy is cleared, so a write that began before then can't bring it back.</summary>
    public int Ticket
    {
        get
        {
            lock (_gate)
            {
                return _ticket;
            }
        }
    }

    /// <summary>Replaces this window's copy. Returns false when it wasn't written.</summary>
    /// <param name="snapshot">The project as <see cref="ProjectSerializer.Serialize"/> writes it.</param>
    public bool Write(int ticket, string snapshot, string? projectPath, DateTime? fileTime)
    {
        if (!enabled)
        {
            return false;
        }

        try
        {
            var project = ProjectSerializer.Deserialize(snapshot);
            project.FilePath = projectPath;
            UseFullPaths(project);
            var copy = new JsonObject
            {
                ["savedAt"] = DateTimeOffset.Now,
                ["projectPath"] = projectPath,
                ["fileTime"] = fileTime,
                ["project"] = JsonNode.Parse(ProjectSerializer.Serialize(project)),
            };
            Own(copy);
            lock (_gate)
            {
                if (ticket != _ticket)
                {
                    return false;
                }

                var id = _current ?? Guid.NewGuid().ToString("N");
                WhileInUse(() => AtomicFile.WriteAllText(PathOf(id), copy.ToJsonString()));
                _current = id;
                return true;
            }
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            // It's a safety net. Not having one must not get in the way of the work itself.
            return false;
        }
    }

    /// <summary>Deletes this window's copy, once its work is saved or discarded.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _ticket++;
            if (_current is not { } id)
            {
                return;
            }

            try
            {
                WhileInUse(() => File.Delete(PathOf(id)));
                _current = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The next clear tries again.
            }
        }
    }

    /// <summary>The copies whose window is gone, newest first. Those that can't be read are left out and left alone.</summary>
    public IReadOnlyList<RecoveryCopy> List()
    {
        if (!enabled || !Directory.Exists(folder))
        {
            return [];
        }

        try
        {
            return Directory.EnumerateFiles(folder, "*" + Extension)
                .Select(f => Find(Path.GetFileNameWithoutExtension(f)))
                .OfType<RecoveryCopy>()
                .OrderByDescending(c => c.SavedAt)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>One copy whose window is gone. Null when it can't be read, or when a running window has it.</summary>
    public RecoveryCopy? Find(string id)
    {
        try
        {
            if (!enabled || Read(id) is not { } copy || IsOwned(copy) || copy["project"] is not JsonObject json)
            {
                return null;
            }

            var project = ProjectSerializer.Deserialize(json.ToJsonString());
            var path = (string?)copy["projectPath"];
            project.FilePath = path;
            return new(id, project, path, (DateTime?)copy["fileTime"], (DateTimeOffset)Required(copy, "savedAt"));
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return null;
        }
    }

    /// <summary>
    /// Reserves a copy for this window, so no other window offers it. Returns false when another window was first.
    /// </summary>
    public bool Claim(string id) => WhenLeftBehind(id, copy =>
    {
        Own(copy);
        WhileInUse(() => AtomicFile.WriteAllText(PathOf(id), copy.ToJsonString()));
    });

    /// <summary>
    /// Goes on with a claimed copy as this window's own, now that its work is open. <see cref="Clear"/> has to have
    /// deleted the copy of the work that was open before.
    /// </summary>
    public void Adopt(string id)
    {
        lock (_gate)
        {
            _current = id;
        }
    }

    /// <summary>Deletes a copy someone doesn't want. Returns false when a running window has it.</summary>
    public bool Delete(string id) => WhenLeftBehind(id, _ => WhileInUse(() => File.Delete(PathOf(id))));

    /// <summary>Does something with a copy that no window has, while no other window can.</summary>
    private bool WhenLeftBehind(string id, Action<JsonObject> work)
    {
        try
        {
            using var turn = new FileStream(PathOf(id) + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            if (Read(id) is not { } copy || IsOwned(copy))
            {
                return false;
            }

            work(copy);
            return true;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return false;
        }
    }

    private string PathOf(string id) => Path.Combine(folder, id + Extension);

    /// <summary>Reads a copy without keeping its window from replacing or deleting it meanwhile.</summary>
    private JsonObject? Read(string id)
    {
        JsonObject? copy = null;
        WhileInUse(() =>
        {
            using var file = new FileStream(PathOf(id), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            copy = JsonNode.Parse(file) as JsonObject;
        });
        return copy;
    }

    /// <summary>
    /// Tries again for a moment while a virus scanner has the file open. A copy that stays behind would offer saved work again.
    /// </summary>
    private static void WhileInUse(Action work)
    {
        for (var wait = 10; ; wait *= 2)
        {
            try
            {
                work();
                return;
            }
            catch (Exception ex) when (wait <= 80 && ex is (IOException or UnauthorizedAccessException) and not (FileNotFoundException or DirectoryNotFoundException))
            {
                Thread.Sleep(wait);
            }
        }
    }

    private static JsonNode Required(JsonObject copy, string name) =>
        copy[name] ?? throw new FormatException($"The recovery copy has no {name}.");

    private static void Own(JsonObject copy)
    {
        copy["processId"] = Environment.ProcessId;
        copy["processStarted"] = s_started.Value;
    }

    /// <summary>True while the window that wrote the copy may still be running. Another process can have its ID by now.</summary>
    private static bool IsOwned(JsonObject copy)
    {
        var id = (int)Required(copy, "processId");
        var started = (DateTime)Required(copy, "processStarted");
        try
        {
            using var process = Process.GetProcessById(id);
            using var self = Process.GetCurrentProcess();
            if (!string.Equals(process.ProcessName, self.ProcessName, StringComparison.OrdinalIgnoreCase))
            {
                // A service can have the ID after a restart, and Windows doesn't say when those started.
                return false;
            }

            return Math.Abs((process.StartTime.ToUniversalTime() - started.ToUniversalTime()).TotalSeconds) < 2;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Exception)
        {
            // Windows doesn't say when an elevated process started. Never offer work that may be open.
            return true;
        }
    }

    /// <summary>The copy isn't beside the project, and the project may have moved by the time it's needed.</summary>
    private static void UseFullPaths(PackageProject project)
    {
        foreach (var file in project.Files)
        {
            file.SourcePath = project.ResolvePath(file.SourcePath);
        }

        project.App.IconPath = project.ResolvePath(project.App.IconPath);
        project.App.DarkIconPath = project.ResolvePath(project.App.DarkIconPath);
        project.App.TaskbarIconPath = project.ResolvePath(project.App.TaskbarIconPath);
        project.Toolkit.BannerPath = project.ResolvePath(project.Toolkit.BannerPath);
        for (var i = 0; i < project.Toolkit.Extensions.Count; i++)
        {
            // Without a folder it's the name of one in the extension library.
            if (project.Toolkit.Extensions[i].AsSpan().ContainsAny('\\', '/'))
            {
                project.Toolkit.Extensions[i] = project.ResolvePath(project.Toolkit.Extensions[i]);
            }
        }
    }

    private static bool IsExpected(Exception ex) => ex is IOException or UnauthorizedAccessException or ArgumentException
        or NotSupportedException or JsonException or InvalidOperationException or FormatException;
}
