using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;

namespace Packwright.WinUI.Views;

/// <summary>Application name, version, exit codes and toolkit settings.</summary>
public sealed partial class ApplicationPage : UserControl
{
    public ApplicationPage(ApplicationPageViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
    }

    public ApplicationPageViewModel Vm { get; }
}
