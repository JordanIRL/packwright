using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;

namespace Packwright.WinUI.Views.Dialogs;

/// <summary>The name and description of a template, step group or snippet.</summary>
public sealed partial class DetailsDialogView : UserControl, IStoppableView
{
    public DetailsDialogView(DetailsDialogViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
    }

    public DetailsDialogViewModel Vm { get; }

    public void StopTracking() => Bindings.StopTracking();
}
