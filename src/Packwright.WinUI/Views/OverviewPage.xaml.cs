using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;

namespace Packwright.WinUI.Views;

/// <summary>Review the package defaults and perform the next action without visiting every editor.</summary>
public sealed partial class OverviewPage : UserControl
{
    public OverviewPage(OverviewPageViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
    }

    public OverviewPageViewModel Vm { get; }

    private void FocusName(object sender, RoutedEventArgs e)
    {
        AppName.Focus(FocusState.Programmatic);
        AppName.SelectAll();
    }

    private void OnRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PackageRow row })
        {
            Vm.OpenCommand.Execute(row.Key);
        }
    }
}
