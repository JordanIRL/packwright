using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;
using Packwright.Core.Packaging;
using Packwright.WinUI.Controls;

namespace Packwright.WinUI.Views;

/// <summary>Validation checks, building, Windows Sandbox tests, leftover review and Intune publication.</summary>
public sealed partial class BuildPage : UserControl, IStoppableView
{
    private bool _syncingTab = true;
    private bool _syncingReport;

    public BuildPage(BuildPageViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
        SyncTab();
        SyncReport();

        Loaded += (_, _) =>
        {
            Vm.FocusRequested -= OnFocusRequested;
            Vm.FocusRequested += OnFocusRequested;
            Vm.PropertyChanged -= OnViewModelChanged;
            Vm.PropertyChanged += OnViewModelChanged;
            SyncTab();
            SyncReport();
        };
        Unloaded += (_, _) =>
        {
            Vm.FocusRequested -= OnFocusRequested;
            Vm.PropertyChanged -= OnViewModelChanged;
        };
    }

    public BuildPageViewModel Vm { get; }

    public void StopTracking()
    {
        Vm.FocusRequested -= OnFocusRequested;
        Vm.PropertyChanged -= OnViewModelChanged;
        SigningPanel.StopTracking();
        Bindings.StopTracking();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BuildPageViewModel.SelectedTab))
        {
            SyncTab();
        }
        else if (e.PropertyName == nameof(BuildPageViewModel.SelectedReport))
        {
            SyncReport();
        }
    }

    private void SyncTab() =>
        SelectorBarSync.SelectTag(TabBar, Vm.SelectedTab.ToString(), ref _syncingTab);

    private void SyncReport()
    {
        _syncingReport = true;
        try
        {
            if (!ReferenceEquals(ReportCombo.SelectedItem, Vm.SelectedReport))
            {
                ReportCombo.SelectedItem = Vm.SelectedReport;
            }
        }
        finally
        {
            _syncingReport = false;
        }
    }

    private void OnTabSelected(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_syncingTab && sender.SelectedItem?.Tag is string tag && Enum.TryParse<BuildTab>(tag, out var tab))
        {
            Vm.SelectedTab = tab;
        }
    }

    private void OnSelectScenario(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: TestScenarioOption option })
        {
            Vm.SelectedScenario = option;
        }
    }

    private void OnReportSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingReport && sender is ComboBox { SelectedItem: TestReport report } && !ReferenceEquals(Vm.SelectedReport, report))
        {
            Vm.SelectedReport = report;
        }
    }

    private void OnFocusRequested(object? sender, string section)
    {
        FrameworkElement? target = section switch
        {
            "test" => ResultsCard.Visibility == Visibility.Visible && !Vm.IsHistoricalReport ? ResultsCard : TestCard,
            "publish" or "signing" => null,
            _ => BuildCard,
        };
        if (target is { Visibility: Visibility.Visible })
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
