using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Packwright.App.ViewModels;
using Packwright.Core.Import;
using Packwright.Core.Models;
using Packwright.Core.Workflow;
using Packwright.WinUI.Services;
using Windows.ApplicationModel.DataTransfer;

namespace Packwright.WinUI.Views;

/// <summary>Install, uninstall or repair route with pre, main and post steps and step editor.</summary>
public sealed partial class FlowPage : UserControl, IStoppableView
{
    public FlowPage(FlowPageViewModel vm)
    {
        Vm = vm;
        InitializeComponent();

        Loaded += (_, _) =>
        {
            Vm.Palette.PropertyChanged -= OnPaletteChanged;
            Vm.Palette.PropertyChanged += OnPaletteChanged;
        };
        Unloaded += (_, _) => Vm.Palette.PropertyChanged -= OnPaletteChanged;
    }

    public FlowPageViewModel Vm { get; }

    public void StopTracking()
    {
        Vm.Palette.PropertyChanged -= OnPaletteChanged;
        Bindings.StopTracking();
    }

    private void OnPaletteChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(StepPaletteViewModel.IsOpen) && Vm.Palette.IsOpen)
        {
            DispatcherQueue.TryEnqueue(() => PaletteSearch.Focus(FocusState.Programmatic));
        }
    }

    private void OnBackdropPressed(object sender, PointerRoutedEventArgs e)
    {
        if (Vm.Palette.IsOpen)
        {
            Vm.Palette.CloseCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnModalCardPressed(object sender, PointerRoutedEventArgs e) => e.Handled = true;

    private void OnSelectStep(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: StepViewModel step })
        {
            Vm.SelectStepCommand.Execute(step);
        }
    }

    private void OnEditToolkitAction(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ToolkitAction action })
        {
            Vm.EditToolkitActionCommand.Execute(action);
        }
    }

    private void OnRegistryDragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.Handled = true;
    }

    private async void OnRegistryDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        try
        {
            await ReviewRegistry(async () =>
            {
                var files = await e.DataView.GetStorageItemsAsync();
                return files.Count == 1 ? files[0].Path : throw new FormatException("Drop one .reg file here.");
            });
        }
        catch (Exception)
        {
            // Guard async void against unexpected dialog failures.
        }
    }

    private async void OnImportRegistry(object sender, RoutedEventArgs e)
    {
        try
        {
            await ReviewRegistry(Vm.PickRegistryFileAsync);
        }
        catch (Exception)
        {
            // Guard async void against unexpected dialog failures.
        }
    }

    private async Task ReviewRegistry(Func<Task<string?>> pick)
    {
        IReadOnlyList<RegistryEntry> entries;
        try
        {
            if (await pick() is not { } path) return;
            if (!path.EndsWith(".reg", StringComparison.OrdinalIgnoreCase)) throw new FormatException("Choose a .reg file.");
            entries = await Task.Run(() => RegistryImport.Read(path));
        }
        catch (Exception ex)
        {
            if (!IsLoaded || XamlRoot is not { } errorRoot) return;
            var errorDialog = new ContentDialog
            {
                XamlRoot = errorRoot,
                RequestedTheme = ActualTheme,
                Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"],
                Title = "Import registry values",
                Content = new TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap },
                CloseButtonText = "Close",
                DefaultButton = ContentDialogButton.Close,
            };
            await WinUIDialogs.TryShowDialogAsync(errorDialog);
            return;
        }

        if (!IsLoaded || !Vm.Palette.IsOpen || XamlRoot is not { } root) return;
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = ActualTheme,
            Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"],
            Title = "Import registry values",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = $"{PackageWorkflow.Plural(entries.Count, "value")}. Each becomes an editable step. Existing values will be overwritten. Empty keys are skipped.",
            TextWrapping = TextWrapping.Wrap,
        });
        var preview = new TextBlock
        {
            Text = string.Join("\n\n", entries.Select(v => $"{v.Key}\n{v.Name}  ·  {v.Type}  ·  {v.Value}")),
            TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = 13,
        };
        panel.Children.Add(new ScrollViewer { Content = preview, MaxHeight = 225 });
        bool system = !string.Equals(Vm.Session.Project.Intune.InstallExperience, "user", StringComparison.OrdinalIgnoreCase);
        var scope = new ComboBox { Header = "Apply HKEY_CURRENT_USER values to", HorizontalAlignment = HorizontalAlignment.Stretch };
        if (entries.Any(v => v.User))
        {
            scope.Items.Add(system ? "SYSTEM account only" : "Current user");
            if (system) scope.Items.Add("Every user, including new profiles");
            scope.SelectedIndex = system ? -1 : 0;
            scope.PlaceholderText = "Choose who receives these settings";
            scope.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = scope.SelectedIndex >= 0;
            dialog.IsPrimaryButtonEnabled = scope.SelectedIndex >= 0;
            panel.Children.Add(scope);
        }
        var cleanup = new CheckBox { Content = "Delete these values after uninstall" };
        if (Vm.Type == DeploymentType.Install)
        {
            panel.Children.Add(cleanup);
            panel.Children.Add(new TextBlock { Text = "Cleanup also deletes pre-existing or changed values. It cannot restore their previous data.", TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        }
        dialog.Content = panel;
        dialog.PrimaryButtonText = "Add steps";
        if (await WinUIDialogs.TryShowDialogAsync(dialog) == ContentDialogResult.Primary)
            Vm.ImportRegistry(entries, scope.SelectedIndex == 1, cleanup.IsChecked == true);
    }

    private void OnPickPaletteItem(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PaletteItem item })
        {
            Vm.Palette.PickCommand.Execute(item);
        }
    }

    private void OnPickPaletteCategory(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PaletteCategoryChip chip })
        {
            Vm.Palette.SelectCategoryCommand.Execute(chip);
        }
    }

    private void OnEscape(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (Vm.Palette.IsOpen)
        {
            Vm.Palette.CloseCommand.Execute(null);
            args.Handled = true;
        }
    }


    private void OnChoiceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { Tag: FieldViewModel field, SelectedItem: ChoiceItem chosen } &&
            !string.Equals(field.SelectedChoice?.Value, chosen.Value, StringComparison.OrdinalIgnoreCase))
        {
            field.SelectedChoice = chosen;
        }
    }

    private void OnConditionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { SelectedItem: ConditionOption chosen } &&
            Vm.SelectedStep is { } step &&
            step.SelectedCondition.Kind != chosen.Kind)
        {
            step.SelectedCondition = chosen;
        }
    }

    private void OnFileSuggestGotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is AutoSuggestBox box && box.Tag is FieldViewModel field)
        {
            var count = UpdateFileSuggestions(box, field, box.Text);
            box.IsSuggestionListOpen = count > 0;
        }
    }

    private void OnFileSuggestTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (sender.Tag is not FieldViewModel field)
        {
            return;
        }

        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            field.Value = sender.Text;
            UpdateFileSuggestions(sender, field, sender.Text);
        }
    }

    private void OnFileSuggestChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (sender.Tag is FieldViewModel field && args.SelectedItem is string chosen)
        {
            field.Value = chosen;
        }
    }

    private static int UpdateFileSuggestions(AutoSuggestBox box, FieldViewModel field, string query)
    {
        var items = field.FileSuggestions;
        var filtered = string.IsNullOrWhiteSpace(query)
            ? items.ToList()
            : items.Where(s => s.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        box.ItemsSource = filtered;
        return filtered.Count;
    }
}
