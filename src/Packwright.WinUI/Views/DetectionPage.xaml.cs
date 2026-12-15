using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;
using Packwright.Core.Models;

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

    private void OnOperatorChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { SelectedItem: EnumChoice<ComparisonOperator> chosen } &&
            Vm.SelectedRule is { } rule &&
            rule.SelectedOperator.Value != chosen.Value)
        {
            rule.SelectedOperator = chosen;
        }
    }

    private void OnFileTypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { SelectedItem: EnumChoice<FileDetectionType> chosen } &&
            Vm.SelectedRule is { } rule &&
            rule.SelectedFileType.Value != chosen.Value)
        {
            rule.SelectedFileType = chosen;
        }
    }

    private void OnRegistryTypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { SelectedItem: EnumChoice<RegistryDetectionType> chosen } &&
            Vm.SelectedRule is { } rule &&
            rule.SelectedRegistryType.Value != chosen.Value)
        {
            rule.SelectedRegistryType = chosen;
        }
    }
}
