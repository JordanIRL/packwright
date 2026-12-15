using System.ComponentModel;
using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;
using Packwright.WinUI.Controls;

namespace Packwright.WinUI.Views;

/// <summary>Three-tab workspace hub combining detection &amp; requirements, Company Portal &amp; runtime, and removal remediation.</summary>
public sealed partial class IntuneHubPage : UserControl, IStoppableView
{
    private bool _syncingTab = true;
    private DetectionPage? _detectionView;
    private IntunePage? _portalView;
    private IntunePage? _remediationView;

    public IntuneHubPage(IntuneHubViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
        SyncTab();

        Loaded += (_, _) =>
        {
            Vm.PropertyChanged -= OnViewModelChanged;
            Vm.PropertyChanged += OnViewModelChanged;
            SyncTab();
        };
        Unloaded += (_, _) => Vm.PropertyChanged -= OnViewModelChanged;
    }

    public IntuneHubViewModel Vm { get; }

    public void StopTracking()
    {
        Vm.PropertyChanged -= OnViewModelChanged;
        _detectionView?.StopTracking();
        _portalView?.StopTracking();
        _remediationView?.StopTracking();
        Bindings.StopTracking();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IntuneHubViewModel.SelectedTab))
        {
            SyncTab();
        }
    }

    private void SyncTab()
    {
        EnsureActiveView();
        SelectorBarSync.SelectTag(TabBar, Vm.SelectedTab.ToString(), ref _syncingTab);
    }

    private void EnsureActiveView()
    {
        switch (Vm.SelectedTab)
        {
            case IntuneHubTab.Detection:
                if (_detectionView is null)
                {
                    _detectionView = new DetectionPage(Vm.Detection);
                    DetectionSlot.Content = _detectionView;
                }

                break;
            case IntuneHubTab.CompanyPortal:
                if (_portalView is null)
                {
                    _portalView = new IntunePage(Vm.Intune, IntuneSection.CompanyPortal);
                    PortalSlot.Content = _portalView;
                }

                break;
            case IntuneHubTab.Remediation:
                if (_remediationView is null)
                {
                    _remediationView = new IntunePage(Vm.Intune, IntuneSection.Remediation);
                    RemediationSlot.Content = _remediationView;
                }

                break;
        }
    }

    private void OnTabSelected(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_syncingTab && sender.SelectedItem?.Tag is string tag && Enum.TryParse<IntuneHubTab>(tag, out var tab))
        {
            Vm.SelectedTab = tab;
        }
    }
}
