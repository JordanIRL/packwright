using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;

namespace Packwright.WinUI.Views;

/// <summary>Every app's removal remediation in the remediations folder.</summary>
public sealed partial class RemediationsPage : UserControl, IStoppableView
{
    public RemediationsPage(RemediationsPageViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
    }

    public RemediationsPageViewModel Vm { get; }

    public void StopTracking() => Bindings.StopTracking();
}
