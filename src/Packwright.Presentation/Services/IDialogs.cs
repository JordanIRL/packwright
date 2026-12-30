using Packwright.App.ViewModels;
using Packwright.Core;
using Packwright.Core.Library;

namespace Packwright.App.Services;

/// <summary>File pickers and simple questions, shown over the main window.</summary>
public interface IDialogs
{
    Task<string?> OpenFileAsync(string title, params FileType[] types);

    Task<IReadOnlyList<string>> OpenFilesAsync(string title, params FileType[] types) => Task.FromResult<IReadOnlyList<string>>([]);

    Task<string?> SaveFileAsync(string title, string suggestedName, string extension, params FileType[] types);

    Task<string?> PickFolderAsync(string title);

    /// <summary>Returns the index of the chosen button, or -1 when the dialog was closed.</summary>
    Task<int> AskAsync(string title, string message, params string[] buttons);

    /// <summary>Shows what an installer update changes.</summary>
    /// <param name="keep">Offers to save the update as a project of its own, chosen unless the person clears it. Null when there's no earlier version to keep.</param>
    Task<InstallerUpdateChoice> ConfirmInstallerUpdateAsync(InstallerUpdate update, KeepPreviousOffer? keep);

    /// <summary>Shows a dialog with its own content. Returns true when the person confirmed it.</summary>
    Task<bool> ShowAsync(DialogViewModel dialog);

    Task CopyTextAsync(string text);
}

public enum InstallerUpdateChoice
{
    Cancel,

    /// <summary>Change the open project.</summary>
    Apply,

    /// <summary>Leave the project of the earlier version alone and save the update as a new one.</summary>
    KeepPrevious,
}

/// <summary>The offer to keep the project and package of the version before an installer update.</summary>
/// <param name="Label">The choice, such as "Keep 2.3.0 and save 2.4.1 as a new project".</param>
/// <param name="KeepNote">What happens when it's chosen.</param>
/// <param name="ReplaceNote">What happens when it isn't.</param>
public sealed record KeepPreviousOffer(string Label, string KeepNote, string ReplaceNote)
{
    /// <summary>The offer for <paramref name="session"/>. Null when it has no file, or the update keeps its version.</summary>
    internal static KeepPreviousOffer? For(ProjectSession session, InstallerUpdate update)
    {
        var (before, after) = (session.Project.App.Version.Trim(), update.Updated.App.Version.Trim());
        if (!File.Exists(session.FilePath) || before.Length == 0 || after.Length == 0 || string.Equals(before, after, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var status = session.Project.Status;
        var isBuilt = status.LastBuildId is not null && Directory.Exists(status.LastBuildOutput);
        return new(
            $"Keep {before} and save {after} as a new project",
            session.IsSavedAndClean
                ? $"The new project is saved straight away. The {before} project{(isBuilt ? " and its package stay" : " stays")} as {(isBuilt ? "they are" : "it is")}."
                : $"The new project is saved straight away, with your unsaved changes. The {before} project stays as you last saved it.",
            "Changes stay in the open project until you save. " + (isBuilt
                ? $"Saving replaces the {before} project, and the next build replaces its package."
                : $"Saving replaces the {before} project."));
    }
}

/// <summary>A choice in a file picker's type list, such as "Installers" with *.msi and *.exe.</summary>
public sealed record FileType(string Name, params string[] Patterns);

public static class FileTypes
{
    public static readonly FileType Installers = new("Installers", "*.msi", "*.exe", "*.msix", "*.msixbundle", "*.appx", "*.appxbundle", "*.msp");
    public static readonly FileType BulkRemediationInstallers = new("Installers", "*.msi", "*.exe", "*.msix", "*.msixbundle", "*.appx", "*.appxbundle");
    public static readonly FileType Projects = new("Packwright projects", "*.pwproj");
    public static readonly FileType Scripts = new("Deployment scripts", "Invoke-AppDeployToolkit.ps1", "Deploy-Application.ps1", "*.ps1");
    public static readonly FileType PowerShell = new("PowerShell script", "*.ps1");
    public static readonly FileType ToolkitArchives = new("Toolkit archives", "*.zip", "*.7z");
    public static readonly FileType Images = new("Images", "*.png", "*.jpg", "*.jpeg");
    public static readonly FileType TaskbarIcons = new("Icons & images", "*.png", "*.jpg", "*.jpeg", "*.ico");
    public static readonly FileType Templates = new("Packwright templates", "*" + TemplateFormat.FileExtension);
    public static readonly FileType StepGroups = new("Packwright step groups", "*" + StepGroupFormat.FileExtension);
    public static readonly FileType Snippets = new("Packwright snippets", "*" + SnippetFormat.FileExtension);
    public static readonly FileType AllFiles = new("All files", "*");
}
