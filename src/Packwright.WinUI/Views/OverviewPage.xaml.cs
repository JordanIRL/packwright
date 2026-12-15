using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;
using Packwright.WinUI.Controls;

namespace Packwright.WinUI.Views;

/// <summary>Overview hub: Summary executive dashboard and App &amp; toolkit details tab.</summary>
public sealed partial class OverviewPage : UserControl, IStoppableView
{
    private readonly ApplicationPage _detailsView;
    private bool _syncingTab;

    public OverviewPage(OverviewPageViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
        _detailsView = new ApplicationPage(vm.Application);
        DetailsHost.Content = _detailsView;
        SyncTabSelection();

        Loaded += (_, _) =>
        {
            Vm.PropertyChanged -= OnViewModelChanged;
            Vm.PropertyChanged += OnViewModelChanged;
            SyncTabSelection();
        };
        Unloaded += (_, _) => Vm.PropertyChanged -= OnViewModelChanged;
    }

    public OverviewPageViewModel Vm { get; }

    public void StopTracking()
    {
        Vm.PropertyChanged -= OnViewModelChanged;
        AppIconTile.StopTracking();
        _detailsView.StopTracking();
        Bindings.StopTracking();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(OverviewPageViewModel.SelectedTab))
        {
            SyncTabSelection();
        }
    }

    private void SyncTabSelection() =>
        SelectorBarSync.SelectTag(OverviewBar, Vm.SelectedTab.ToString(), ref _syncingTab);

    private void OnTabSelected(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_syncingTab && sender.SelectedItem?.Tag is string tag && Enum.TryParse<OverviewTab>(tag, out var tab))
        {
            Vm.SelectedTab = tab;
        }
    }

    private void OnOpenDetails(object sender, RoutedEventArgs e) => Vm.SelectDetails();

    private void FocusName(object sender, RoutedEventArgs e)
    {
        Vm.SelectSummary();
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

    private void OnGoToIssue(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ValidationIssueView issue })
        {
            Vm.GoToIssueCommand.Execute(issue);
        }
    }
}
