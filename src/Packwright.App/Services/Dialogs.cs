using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Packwright.App.Views;
using Packwright.Core;

namespace Packwright.App.Services;

/// <summary>File pickers and simple questions, shown over the main window.</summary>
public interface IDialogs
{
    Task<string?> OpenFileAsync(string title, params FilePickerFileType[] types);

    Task<string?> SaveFileAsync(string title, string suggestedName, string extension, params FilePickerFileType[] types);

    Task<string?> PickFolderAsync(string title);

    /// <summary>Returns the index of the chosen button, or -1 when the dialog was closed.</summary>
    Task<int> AskAsync(string title, string message, params string[] buttons);

    Task<bool> ConfirmInstallerUpdateAsync(InstallerUpdate update);

    Task CopyTextAsync(string text);
}

public sealed class Dialogs(Func<TopLevel?> topLevel) : IDialogs
{
    public static readonly FilePickerFileType Installers = new("Installers") { Patterns = ["*.msi", "*.exe", "*.msix", "*.msixbundle", "*.appx", "*.appxbundle", "*.msp"] };
    public static readonly FilePickerFileType Projects = new("Packwright projects") { Patterns = ["*.pwproj"] };
    public static readonly FilePickerFileType Scripts = new("Deployment scripts") { Patterns = ["Invoke-AppDeployToolkit.ps1", "Deploy-Application.ps1", "*.ps1"] };
    public static readonly FilePickerFileType PowerShell = new("PowerShell script") { Patterns = ["*.ps1"] };
    public static readonly FilePickerFileType Zip = new("ZIP archives") { Patterns = ["*.zip"] };
    public static readonly FilePickerFileType Images = new("Images") { Patterns = ["*.png", "*.jpg", "*.jpeg"] };
    public static readonly FilePickerFileType AllFiles = new("All files") { Patterns = ["*"] };

    public async Task<string?> OpenFileAsync(string title, params FilePickerFileType[] types)
    {
        if (topLevel()?.StorageProvider is not { CanOpen: true } storage)
        {
            return null;
        }

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = false, FileTypeFilter = types.Length == 0 ? null : types });
        return files.Count == 0 ? null : files[0].TryGetLocalPath();
    }

    public async Task<string?> SaveFileAsync(string title, string suggestedName, string extension, params FilePickerFileType[] types)
    {
        if (topLevel()?.StorageProvider is not { CanSave: true } storage)
        {
            return null;
        }

        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            DefaultExtension = extension,
            FileTypeChoices = types.Length == 0 ? null : types,
            ShowOverwritePrompt = true,
        });
        return file?.TryGetLocalPath();
    }

    public async Task<string?> PickFolderAsync(string title)
    {
        if (topLevel()?.StorageProvider is not { CanPickFolder: true } storage)
        {
            return null;
        }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        return folders.Count == 0 ? null : folders[0].TryGetLocalPath();
    }

    public async Task<int> AskAsync(string title, string message, params string[] buttons)
    {
        if (topLevel() is not Window owner)
        {
            return -1;
        }

        var dialog = new QuestionWindow(title, message, buttons);
        return await dialog.ShowDialog<int>(owner);
    }

    public async Task<bool> ConfirmInstallerUpdateAsync(InstallerUpdate update) =>
        topLevel() is Window owner && await new InstallerUpdateWindow(update).ShowDialog<bool>(owner);

    public async Task CopyTextAsync(string text)
    {
        if (topLevel()?.Clipboard is { } clipboard)
        {
            await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, text);
        }
    }
}
