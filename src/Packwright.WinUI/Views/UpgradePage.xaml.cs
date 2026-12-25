using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;

namespace Packwright.WinUI.Views;

/// <summary>What the package does when another version, or an app it replaces, is already installed.</summary>
public sealed partial class UpgradePage : UserControl, IStoppableView
{
    public UpgradePage(UpgradePageViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
    }

    public UpgradePageViewModel Vm { get; }

    public void StopTracking() => Bindings.StopTracking();
}
