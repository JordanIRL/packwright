using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;

namespace Packwright.WinUI.Views;

/// <summary>How Intune detects whether the app is installed, and device requirements.</summary>
public sealed partial class DetectionPage : UserControl
{
    public DetectionPage(DetectionPageViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
    }

    public DetectionPageViewModel Vm { get; }

    private void OnUseMsiCandidate(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: MsiCandidateViewModel candidate })
        {
            Vm.UseMsiCandidateCommand.Execute(candidate);
        }
    }
}
