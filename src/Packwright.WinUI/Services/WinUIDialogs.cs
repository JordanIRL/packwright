using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Packwright.App.Services;
using Packwright.Core;
using Windows.ApplicationModel.DataTransfer;

namespace Packwright.WinUI.Services;

/// <summary>File pickers and questions from WinUI, shown over the main window.</summary>
public sealed class WinUIDialogs(Func<Window?> window) : IDialogs
{
    private bool _dialogOpen;

    public async Task<string?> OpenFileAsync(string title, params FileType[] types)
    {
        if (window() is not { } owner)
        {
            return null;
        }

        var picker = new FileOpenPicker(owner.AppWindow.Id) { Title = title };
        foreach (var (name, extensions) in Choices(types))
        {
            picker.FileTypeChoices.Add(name, extensions);
        }

        var result = await picker.PickSingleFileAsync();
        return result?.Path;
    }

    public async Task<string?> SaveFileAsync(string title, string suggestedName, string extension, params FileType[] types)
    {
        if (window() is not { } owner)
        {
            return null;
        }

        var dotExtension = "." + extension.TrimStart('.');
        var picker = new FileSavePicker(owner.AppWindow.Id)
        {
            Title = title,
            SuggestedFileName = string.Equals(Path.GetExtension(suggestedName), dotExtension, StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileNameWithoutExtension(suggestedName)
                : suggestedName,
            DefaultFileExtension = dotExtension,
            ShowOverwritePrompt = true,
        };

        // A save picker lists real extensions only, so "All files" is left out.
        foreach (var (name, extensions) in Choices(types).Where(c => !c.Extensions.Contains("*")))
        {
            picker.FileTypeChoices.Add(name, extensions);
        }

        var result = await picker.PickSaveFileAsync();
        return result?.Path;
    }

    public async Task<string?> PickFolderAsync(string title)
    {
        if (window() is not { } owner)
        {
            return null;
        }

        var result = await new FolderPicker(owner.AppWindow.Id) { Title = title }.PickSingleFolderAsync();
        return result?.Path;
    }

    /// <summary>The first button is the default. With two or more, the last one cancels.</summary>
    public async Task<int> AskAsync(string title, string message, params string[] buttons)
    {
        var dialog = CreateDialog(title, new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        if (dialog is null || buttons.Length == 0)
        {
            return -1;
        }

        dialog.PrimaryButtonText = buttons[0];
        if (buttons.Length == 2)
        {
            dialog.CloseButtonText = buttons[1];
        }
        else if (buttons.Length >= 3)
        {
            dialog.SecondaryButtonText = buttons[1];
            dialog.CloseButtonText = buttons[^1];
        }

        return await ShowAsync(dialog) switch
        {
            ContentDialogResult.Primary => 0,
            ContentDialogResult.Secondary => 1,
            _ when buttons.Length >= 2 && dialog.CloseButtonText.Length > 0 => buttons.Length - 1,
            _ => -1,
        };
    }

    public async Task<bool> ConfirmInstallerUpdateAsync(InstallerUpdate update)
    {
        var content = new StackPanel { Spacing = 12, MaxWidth = 640 };
        content.Children.Add(new TextBlock { Text = update.Updated.App.DisplayTitle, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
        foreach (var change in update.Changes)
        {
            content.Children.Add(new TextBlock
            {
                Text = $"{change.Label}: {change.Current} → {change.Selected}",
                TextWrapping = TextWrapping.Wrap,
            });
        }

        foreach (var warning in update.Warnings)
        {
            content.Children.Add(new InfoBar { IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Warning, Message = warning });
        }

        content.Children.Add(new TextBlock
        {
            Text = "Your switches, prompts and supporting files stay in place. Changes stay in the open project until you save.",
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["CaptionStyle"],
        });

        var dialog = CreateDialog("Review installer update", new ScrollViewer { Content = content });
        if (dialog is null)
        {
            return false;
        }

        dialog.PrimaryButtonText = "Apply update";
        dialog.CloseButtonText = "Cancel";
        return await ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    public Task CopyTextAsync(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
        return Task.CompletedTask;
    }

    private ContentDialog? CreateDialog(string title, UIElement content)
    {
        if (window()?.Content is not FrameworkElement root || root.XamlRoot is null)
        {
            return null;
        }

        return new ContentDialog
        {
            XamlRoot = root.XamlRoot,
            RequestedTheme = root.ActualTheme,
            Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"],
            Title = title,
            Content = content,
            DefaultButton = ContentDialogButton.Primary,
        };
    }

    /// <summary>WinUI shows one dialog at a time, so a second question while one is open counts as closed.</summary>
    private async Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
    {
        if (_dialogOpen)
        {
            return ContentDialogResult.None;
        }

        _dialogOpen = true;
        try
        {
            return await dialog.ShowAsync();
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    /// <summary>Picker choices, each a list of extensions. Patterns that name a whole file, such as Deploy-Application.ps1, become their extension.</summary>
    private static IEnumerable<(string Name, List<string> Extensions)> Choices(FileType[] types) =>
        types.Select(t => (t.Name, t.Patterns
            .Select(p => p == "*" ? "*" : Path.GetExtension(p).ToLowerInvariant())
            .Where(e => e.Length > 0)
            .Distinct()
            .ToList()));
}
