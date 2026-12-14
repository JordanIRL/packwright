using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Packwright.App.Views;

public sealed partial class OverviewView : UserControl
{
    public OverviewView()
    {
        InitializeComponent();
    }

    private void FocusName(object? sender, RoutedEventArgs e)
    {
        AppName.Focus();
        AppName.SelectAll();
    }
}
