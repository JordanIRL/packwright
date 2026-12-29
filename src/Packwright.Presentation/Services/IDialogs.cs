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

    Task<bool> ConfirmInstallerUpdateAsync(InstallerUpdate update);

    /// <summary>Shows a dialog with its own content. Returns true when the person confirmed it.</summary>
    Task<bool> ShowAsync(DialogViewModel dialog);

    Task CopyTextAsync(string text);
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
