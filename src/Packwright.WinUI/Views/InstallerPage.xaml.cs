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

    private void OnOptionChoiceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { Tag: InstallerOptionRowViewModel row, SelectedItem: OptionChoiceItem chosen } &&
            !string.Equals(row.Selected?.Value, chosen.Value, StringComparison.OrdinalIgnoreCase))
        {
            row.Selected = chosen;
        }
    }
}
