using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Packwright.App.Views;
using Packwright.Core;

namespace Packwright.App.Services;

/// <summary>File pickers and simple questions from Avalonia, shown over the main window.</summary>
public sealed class Dialogs(Func<TopLevel?> topLevel) : IDialogs
{
    private static List<FilePickerFileType> ToAvalonia(FileType[] types) =>
        types.Select(t => new FilePickerFileType(t.Name) { Patterns = t.Patterns }).ToList();

    public async Task<string?> OpenFileAsync(string title, params FileType[] types)
    {
        if (topLevel()?.StorageProvider is not { CanOpen: true } storage)
        {
            return null;
        }

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = false, FileTypeFilter = types.Length == 0 ? null : ToAvalonia(types) });
        return files.Count == 0 ? null : files[0].TryGetLocalPath();
    }

    public async Task<string?> SaveFileAsync(string title, string suggestedName, string extension, params FileType[] types)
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
            FileTypeChoices = types.Length == 0 ? null : ToAvalonia(types),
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
