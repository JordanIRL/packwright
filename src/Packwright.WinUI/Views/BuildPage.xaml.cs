using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;

namespace Packwright.WinUI.Views;

/// <summary>Validation checks, building, Windows Sandbox tests, leftover review and Intune publication.</summary>
public sealed partial class BuildPage : UserControl
{
    public BuildPage(BuildPageViewModel vm)
    {
        Vm = vm;
        InitializeComponent();

        Loaded += (_, _) =>
        {
            Vm.FocusRequested -= OnFocusRequested;
            Vm.FocusRequested += OnFocusRequested;
        };
        Unloaded += (_, _) => Vm.FocusRequested -= OnFocusRequested;
    }

    public BuildPageViewModel Vm { get; }

    private void OnFocusRequested(object? sender, string section)
    {
        FrameworkElement target = section switch
        {
            "test" => ResultsCard.Visibility == Visibility.Visible && !Vm.IsHistoricalReport ? ResultsCard : TestCard,
            _ => BuildCard,
        };
        if (target.Visibility == Visibility.Visible)
        {
            target.StartBringIntoView();
        }
    }

    private void OnGoToIssue(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ValidationIssueView issue })
        {
            Vm.GoToCommand.Execute(issue);
        }
    }

    private void OnApplyLeftoverFix(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: LeftoverGroupView group })
        {
            Vm.ApplyLeftoverFixCommand.Execute(group);
        }
    }
}
