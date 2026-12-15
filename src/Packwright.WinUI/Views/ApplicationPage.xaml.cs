using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;

namespace Packwright.WinUI.Views;

/// <summary>Application name, version, icon, notes, permissions, exit codes and toolkit settings.</summary>
public sealed partial class ApplicationPage : UserControl, IStoppableView
{
    public ApplicationPage(ApplicationPageViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
    }

    public ApplicationPageViewModel Vm { get; }

    public void StopTracking()
    {
        IconPicker.StopTracking();
        Bindings.StopTracking();
    }
}
