using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using Packwright.App.Services;
using Packwright.App.ViewModels;
using Packwright.Core;
using Packwright.Core.Workflow;
using Packwright.WinUI.Controls;
using Packwright.WinUI.Views.Dialogs;
using Windows.ApplicationModel.DataTransfer;

namespace Packwright.WinUI.Services;

/// <summary>File pickers and questions from WinUI, shown over the main window.</summary>
public sealed class WinUIDialogs(Func<Window?> window) : IDialogs
{
    private static bool s_dialogOpen;
    private static bool s_pickerOpen;

    /// <summary>True while a modal ContentDialog or file/folder picker is open.</summary>
    public static bool IsModalActive => s_dialogOpen || s_pickerOpen;

    public async Task<string?> OpenFileAsync(string title, params FileType[] types)
    {
        if (IsModalActive || window() is not { } owner || HasOpenContentDialog(owner))
        {
            return null;
        }

        s_pickerOpen = true;
        try
        {
            var picker = new FileOpenPicker(owner.AppWindow.Id) { Title = title };
            foreach (var (name, extensions) in Choices(types))
            {
                picker.FileTypeChoices.Add(name, extensions);
            }

            var result = await picker.PickSingleFileAsync();
            return result?.Path;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            s_pickerOpen = false;
        }
    }

    public async Task<IReadOnlyList<string>> OpenFilesAsync(string title, params FileType[] types)
    {
        if (IsModalActive || window() is not { } owner || HasOpenContentDialog(owner))
        {
            return [];
        }

        s_pickerOpen = true;
        try
        {
            var picker = new FileOpenPicker(owner.AppWindow.Id) { Title = title };
            foreach (var (name, extensions) in Choices(types))
            {
                picker.FileTypeChoices.Add(name, extensions);
            }

            var results = await picker.PickMultipleFilesAsync();
            return results is null
                ? []
                : results.Select(r => r.Path).Where(p => !string.IsNullOrEmpty(p)).ToList();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            return [];
        }
        finally
        {
            s_pickerOpen = false;
        }
    }

    public async Task<string?> SaveFileAsync(string title, string suggestedName, string extension, params FileType[] types)
    {
        if (IsModalActive || window() is not { } owner || HasOpenContentDialog(owner))
        {
            return null;
        }

        s_pickerOpen = true;
        try
        {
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

            if (picker.FileTypeChoices.Count == 0 && dotExtension.Length > 1)
            {
                picker.FileTypeChoices.Add($"{dotExtension.TrimStart('.').ToUpperInvariant()} files", [dotExtension]);
            }

            var result = await picker.PickSaveFileAsync();
            return result?.Path;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            s_pickerOpen = false;
        }
    }

    public async Task<string?> PickFolderAsync(string title)
    {
        if (IsModalActive || window() is not { } owner || HasOpenContentDialog(owner))
        {
            return null;
        }

        s_pickerOpen = true;
        try
        {
            var result = await new FolderPicker(owner.AppWindow.Id) { Title = title }.PickSingleFolderAsync();
            return result?.Path;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            s_pickerOpen = false;
        }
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

        return await TryShowDialogAsync(dialog) switch
        {
            null => -1,
            ContentDialogResult.Primary => 0,
            ContentDialogResult.Secondary => 1,
            _ when buttons.Length >= 2 && dialog.CloseButtonText.Length > 0 => buttons.Length - 1,
            _ => -1,
        };
    }

    public async Task<InstallerUpdateChoice> ConfirmInstallerUpdateAsync(InstallerUpdate update, KeepPreviousOffer? keep)
    {
        var content = new StackPanel { Spacing = 14 };
        if (!string.IsNullOrWhiteSpace(update.Updated.App.NameWithVersion))
        {
            content.Children.Add(new TextBlock
            {
                Text = update.Updated.App.NameWithVersion,
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                TextWrapping = TextWrapping.Wrap,
            });
        }

        var tableStack = new StackPanel();
        var header = new Grid { ColumnSpacing = 12, Margin = new Thickness(0, 0, 0, 6) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(118) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var currentHeader = new TextBlock { Text = "Current installer", Style = (Style)Application.Current.Resources["CaptionStyle"], FontWeight = FontWeights.SemiBold };
        Grid.SetColumn(currentHeader, 1);
        header.Children.Add(currentHeader);

        var selectedHeader = new TextBlock { Text = "Selected installer", Style = (Style)Application.Current.Resources["AccentCaptionStyle"] };
        Grid.SetColumn(selectedHeader, 3);
        header.Children.Add(selectedHeader);
        tableStack.Children.Add(header);

        foreach (var change in update.Changes)
        {
            tableStack.Children.Add(new Border { Style = (Style)Application.Current.Resources["HorizontalDividerStyle"] });

            var row = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 10, 0, 10) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(118) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var label = new TextBlock { Text = change.Label, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
            row.Children.Add(label);

            var current = new TextBlock { Text = change.Current, Style = (Style)Application.Current.Resources["CaptionStyle"], FontSize = 13, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(current, 1);
            row.Children.Add(current);

            var arrow = new GlyphIcon { IconKey = "arrow-right", GlyphSize = 14, Tone = "Muted", VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
            Grid.SetColumn(arrow, 2);
            row.Children.Add(arrow);

            var selected = new TextBlock { Text = change.Selected, FontWeight = FontWeights.SemiBold, FontSize = 13, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(selected, 3);
            row.Children.Add(selected);

            tableStack.Children.Add(row);
        }

        content.Children.Add(new Border
        {
            Style = (Style)Application.Current.Resources["SunkenCardStyle"],
            Padding = new Thickness(14, 12, 14, 4),
            Child = tableStack,
        });

        var changes = new List<string>();
        if (update.StepsChanged > 0)
        {
            changes.Add(PackageWorkflow.Plural(update.StepsChanged, "deployment step"));
        }

        if (update.RulesChanged > 0)
        {
            changes.Add(PackageWorkflow.Plural(update.RulesChanged, "detection rule"));
        }

        var summaryPanel = new StackPanel { Spacing = 4 };
        summaryPanel.Children.Add(new TextBlock
        {
            Text = changes.Count == 0 ? "Deployment steps and detection stay the same." : $"Packwright will update {string.Join(" and ", changes)}.",
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        summaryPanel.Children.Add(new TextBlock
        {
            Text = "Your switches, prompts and supporting files stay in place.",
            Style = (Style)Application.Current.Resources["CaptionStyle"],
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
        });
        content.Children.Add(summaryPanel);

        foreach (var warning in update.Warnings)
        {
            content.Children.Add(new InfoBar { IsOpen = true, IsClosable = false, Severity = InfoBarSeverity.Warning, Message = warning });
        }

        var note = new TextBlock
        {
            Text = keep?.KeepNote ?? "Changes stay in the open project until you save.",
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["CaptionStyle"],
        };
        CheckBox? keepBox = null;
        if (keep is not null)
        {
            keepBox = new CheckBox { IsChecked = true, Content = new TextBlock { Text = keep.Label, TextWrapping = TextWrapping.Wrap } };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(keepBox, keep.Label);
            keepBox.Checked += (_, _) => note.Text = keep.KeepNote;
            keepBox.Unchecked += (_, _) => note.Text = keep.ReplaceNote;
        }

        // Outside the part that scrolls, as it decides which project the update goes into.
        var layout = new StackPanel { Spacing = 12 };
        layout.Children.Add(new ScrollViewer { Content = content, MaxHeight = 360 });
        if (keepBox is not null)
        {
            layout.Children.Add(keepBox);
        }

        layout.Children.Add(note);

        var dialog = CreateDialog("Review installer update", layout);
        if (dialog is null)
        {
            return InstallerUpdateChoice.Cancel;
        }

        dialog.Resources["ContentDialogMaxWidth"] = 760.0;
        dialog.PrimaryButtonText = "Apply update";
        dialog.CloseButtonText = "Cancel";
        return await TryShowDialogAsync(dialog) != ContentDialogResult.Primary ? InstallerUpdateChoice.Cancel
            : keepBox?.IsChecked == true ? InstallerUpdateChoice.KeepPrevious
            : InstallerUpdateChoice.Apply;
    }

    public async Task<bool> ShowAsync(DialogViewModel model)
    {
        UserControl view = model switch
        {
            TemplateReviewViewModel template => new TemplateReviewView(template),
            StepGroupReviewViewModel steps => new StepGroupReviewView(steps),
            DetailsDialogViewModel details => new DetailsDialogView(details),
            SnippetPickerViewModel picker => new SnippetPickerView(picker),
            SnippetEditorViewModel editor => new SnippetEditorView(editor),
            BulkRemediationDialogViewModel bulk => new BulkRemediationDialogView(bulk),
            PublishSelectedDialogViewModel publish => new PublishSelectedDialogView(publish),
            _ => throw new ArgumentException($"There's no dialog for {model.GetType().Name}.", nameof(model)),
        };
        if (CreateDialog(model.Title, view) is not { } dialog)
        {
            return false;
        }

        void Sync()
        {
            dialog.PrimaryButtonText = model.ConfirmLabel;
            dialog.IsPrimaryButtonEnabled = model.CanConfirm;
            dialog.CloseButtonText = model.CloseLabel;
            dialog.DefaultButton = model.ConfirmLabel.Length == 0 ? ContentDialogButton.Close : ContentDialogButton.Primary;
        }

        void OnModelChanged(object? sender, PropertyChangedEventArgs e) => Sync();

        void OnCloseRequested() => dialog.Hide();

        dialog.Resources["ContentDialogMaxWidth"] = model is SnippetPickerViewModel ? 900.0 : 760.0;
        Sync();
        model.PropertyChanged += OnModelChanged;
        model.CloseRequested += OnCloseRequested;
        try
        {
            return await TryShowDialogAsync(dialog) == ContentDialogResult.Primary;
        }
        finally
        {
            model.PropertyChanged -= OnModelChanged;
            model.CloseRequested -= OnCloseRequested;
            (view as IStoppableView)?.StopTracking();
        }
    }

    public Task CopyTextAsync(string text)
    {
        var package = new DataPackage();
        package.SetText(text ?? string.Empty);
        try
        {
            Clipboard.SetContent(package);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            // Another process briefly held the Windows clipboard lock or no UI window was ready.
        }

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

    /// <summary>
    /// Shows <paramref name="dialog"/> only when no other WinUI ContentDialog or picker is open on its XamlRoot.
    /// Returns null when suppressed so callers treat overlapping requests as unanswered rather than a button press.
    /// </summary>
    internal static async Task<ContentDialogResult?> TryShowDialogAsync(ContentDialog dialog)
    {
        if (IsModalActive || dialog.XamlRoot is null || HasOpenContentDialog(dialog.XamlRoot))
        {
            return null;
        }

        s_dialogOpen = true;
        try
        {
            return await dialog.ShowAsync();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            s_dialogOpen = false;
        }
    }

    private static bool HasOpenContentDialog(Window owner) =>
        owner.Content is FrameworkElement { XamlRoot: { } root } && HasOpenContentDialog(root);

    private static bool HasOpenContentDialog(XamlRoot root)
    {
        try
        {
            return VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(p => p.Child is ContentDialog);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Picker choices, each a list of extensions. Patterns that name a whole file, such as Deploy-Application.ps1, become their extension.</summary>
    private static IEnumerable<(string Name, List<string> Extensions)> Choices(FileType[] types) =>
        types.Select(t => (t.Name, Extensions: t.Patterns
            .Select(p => p is "*" or "*.*" ? "*" : Path.GetExtension(p).ToLowerInvariant())
            .Where(e => e == "*" || e.Length > 1)
            .Distinct()
            .ToList()))
            .Where(c => c.Extensions.Count > 0);
}
