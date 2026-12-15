using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;

namespace Packwright.WinUI.Views;

/// <summary>Installer detection, silent switches, switch sources and packed options.</summary>
public sealed partial class InstallerPage : UserControl
{
    public InstallerPage(InstallerPageViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
    }

    public InstallerPageViewModel Vm { get; }

    private void OnUseCandidate(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SwitchCandidateViewModel candidate })
        {
            Vm.UseCandidateCommand.Execute(candidate);
        }
    }
}
