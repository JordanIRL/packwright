using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;

namespace Packwright.WinUI.Views;

/// <summary>Every project in the Projects folder, and others opened lately.</summary>
public sealed partial class PackagesPage : UserControl, IStoppableView
{
    public PackagesPage(PackagesPageViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
    }

    public PackagesPageViewModel Vm { get; }

    public void StopTracking() => Bindings.StopTracking();
}
