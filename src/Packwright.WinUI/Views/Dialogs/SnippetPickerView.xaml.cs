using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;

namespace Packwright.WinUI.Views.Dialogs;

/// <summary>Finds a snippet to insert, and tidies up saved ones. The preview is read-only.</summary>
public sealed partial class SnippetPickerView : UserControl, IStoppableView
{
    public SnippetPickerView(SnippetPickerViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
    }

    public SnippetPickerViewModel Vm { get; }

    public void StopTracking() => Bindings.StopTracking();

    public object? Selected(SnippetRowViewModel? row) => row;

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // The list reports an empty selection while its items are replaced.
        if (sender is ListView { SelectedItem: SnippetRowViewModel row } && !ReferenceEquals(row, Vm.Selected))
        {
            Vm.Selected = row;
        }
    }
}
