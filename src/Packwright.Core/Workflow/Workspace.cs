using Packwright.Core.Models;
using Packwright.Core.Serialization;
using Packwright.Core.Validation;

namespace Packwright.Core.Workflow;

/// <summary>A package project found on disk, with where it is in the workflow.</summary>
public sealed class WorkspaceApp
{
    public required string Path { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Vendor { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string IconPath { get; init; } = string.Empty;
    public DateTime Modified { get; init; }
    public WorkflowState? State { get; init; }

    /// <summary>Why the project couldn't be read, when it couldn't.</summary>
    public string Error { get; init; } = string.Empty;

    public WorkflowStage Stage => State?.Stage ?? WorkflowStage.SettingUp;
}

/// <summary>Finds and summarises the package projects in the folders you keep them in.</summary>
public static class Workspace
{
    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase) { "Output", "bin", "obj", ".git", "node_modules", "Package", "Intune", "Sandbox" };

    /// <summary>Project files in <paramref name="folders"/> (up to <paramref name="depth"/> levels down) plus <paramref name="files"/>.</summary>
    public static IReadOnlyList<string> FindProjects(IEnumerable<string> folders, IEnumerable<string> files, int depth = 3)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files.Where(File.Exists))
        {
            found.Add(System.IO.Path.GetFullPath(file));
        }

        foreach (var folder in folders.Where(Directory.Exists))
        {
            Walk(folder, depth, found);
        }

        return found.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void Walk(string folder, int depth, HashSet<string> found)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*" + ProjectSerializer.Extension))
            {
                found.Add(System.IO.Path.GetFullPath(file));
            }

            if (depth <= 0)
            {
                return;
            }

            foreach (var sub in Directory.EnumerateDirectories(folder))
            {
                if (!SkippedFolders.Contains(System.IO.Path.GetFileName(sub)))
                {
                    Walk(sub, depth - 1, found);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static WorkspaceApp Load(string path) => Load(path, CancellationToken.None);

    public static WorkspaceApp Load(string path, CancellationToken ct, PackageProject? snapshot = null)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var project = snapshot ?? ProjectSerializer.Load(path);
            var issues = ProjectValidator.Validate(project, checkFilesOnDisk: true, checkGeneratedScript: false);
            return new WorkspaceApp
            {
                Path = path,
                Title = string.IsNullOrWhiteSpace(project.App.Name) ? System.IO.Path.GetFileNameWithoutExtension(path) : project.App.Name,
                Vendor = project.App.Vendor,
                Version = project.App.Version,
                IconPath = string.IsNullOrWhiteSpace(project.Intune.IconPath) ? string.Empty : project.ResolvePath(project.Intune.IconPath),
                Modified = File.GetLastWriteTime(path),
                State = PackageWorkflow.Evaluate(project, issues, ct: ct),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or NotSupportedException)
        {
            return new WorkspaceApp
            {
                Path = path,
                Title = System.IO.Path.GetFileNameWithoutExtension(path),
                Modified = File.Exists(path) ? File.GetLastWriteTime(path) : DateTime.MinValue,
                Error = ex.Message,
            };
        }
    }
}
