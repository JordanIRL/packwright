using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;
using Packwright.Core.Models;

namespace Packwright.WinUI.Views;

/// <summary>Company Portal metadata, install experience, removal remediation and return codes.</summary>
public sealed partial class IntunePage : UserControl
{
    public IntunePage(IntunePageViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
    }

    public IntunePageViewModel Vm { get; }

    private void OnRemoveReturnCode(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ReturnCodeEntry entry } && Vm.RemoveReturnCodeCommand.CanExecute(entry))
        {
            Vm.RemoveReturnCodeCommand.Execute(entry);
        }
    }
}
