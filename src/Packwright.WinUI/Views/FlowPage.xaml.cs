using System.ComponentModel;
using System.Windows.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Packwright.App.ViewModels;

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

    private void OnMoveUp(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) => RunStepCommand(Vm.MoveUpCommand, args);

    private void OnMoveDown(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) => RunStepCommand(Vm.MoveDownCommand, args);

    private void OnDuplicate(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) => RunStepCommand(Vm.DuplicateCommand, args);

    private void OnEscape(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (Vm.Palette.IsOpen)
        {
            Vm.Palette.CloseCommand.Execute(null);
            args.Handled = true;
        }
    }

    private bool IsTextInputFocused()
    {
        if (XamlRoot is null)
        {
            return false;
        }

        return FocusManager.GetFocusedElement(XamlRoot) is TextBox or RichEditBox or PasswordBox or AutoSuggestBox or NumberBox;
    }

    private void RunStepCommand(ICommand command, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (Vm.Palette.IsOpen || !Vm.HasSelection || IsTextInputFocused())
        {
            return;
        }

        if (command.CanExecute(null))
        {
            command.Execute(null);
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
