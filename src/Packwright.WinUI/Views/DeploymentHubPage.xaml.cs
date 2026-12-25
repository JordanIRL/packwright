using System.ComponentModel;
using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;
using Packwright.WinUI.Controls;

namespace Packwright.WinUI.Views;

/// <summary>Deployment workspace hub combining the Install, Uninstall and Repair flows, the upgrade rules and the generated Script.</summary>
public sealed partial class DeploymentHubPage : UserControl, IStoppableView
{
    private bool _syncingTab = true;
    private FlowPage? _installView;
    private FlowPage? _uninstallView;
    private FlowPage? _repairView;
    private UpgradePage? _upgradeView;
    private ScriptPage? _scriptView;

    public DeploymentHubPage(DeploymentHubViewModel vm)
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

    public DeploymentHubViewModel Vm { get; }

    public void StopTracking()
    {
        Vm.PropertyChanged -= OnViewModelChanged;
        _installView?.StopTracking();
        _uninstallView?.StopTracking();
        _repairView?.StopTracking();
        _upgradeView?.StopTracking();
        _scriptView?.StopTracking();
        Bindings.StopTracking();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(DeploymentHubViewModel.SelectedTab):
                SyncTab();
                break;
            case nameof(DeploymentHubViewModel.Install):
                ReplaceFlow(ref _installView, InstallSlot, Vm.Install, Vm.IsInstallTab);
                break;
            case nameof(DeploymentHubViewModel.Uninstall):
                ReplaceFlow(ref _uninstallView, UninstallSlot, Vm.Uninstall, Vm.IsUninstallTab);
                break;
            case nameof(DeploymentHubViewModel.Repair):
                ReplaceFlow(ref _repairView, RepairSlot, Vm.Repair, Vm.IsRepairTab);
                break;
        }
    }

    private static void ReplaceFlow(ref FlowPage? view, ContentControl slot, FlowPageViewModel vm, bool createNow)
    {
        view?.StopTracking();
        view = null;
        slot.Content = null;
        if (createNow)
        {
            view = new FlowPage(vm);
            slot.Content = view;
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
            case DeploymentHubTab.Install:
                if (_installView is null || !ReferenceEquals(_installView.Vm, Vm.Install))
                {
                    ReplaceFlow(ref _installView, InstallSlot, Vm.Install, createNow: true);
                }

                break;
            case DeploymentHubTab.Uninstall:
                if (_uninstallView is null || !ReferenceEquals(_uninstallView.Vm, Vm.Uninstall))
                {
                    ReplaceFlow(ref _uninstallView, UninstallSlot, Vm.Uninstall, createNow: true);
                }

                break;
            case DeploymentHubTab.Repair:
                if (_repairView is null || !ReferenceEquals(_repairView.Vm, Vm.Repair))
                {
                    ReplaceFlow(ref _repairView, RepairSlot, Vm.Repair, createNow: true);
                }

                break;
            case DeploymentHubTab.Upgrade:
                if (_upgradeView is null)
                {
                    _upgradeView = new UpgradePage(Vm.Upgrade);
                    UpgradeSlot.Content = _upgradeView;
                }

                break;
            default:
                if (_scriptView is null)
                {
                    _scriptView = new ScriptPage(Vm.Script);
                    ScriptSlot.Content = _scriptView;
                }

                break;
        }
    }

    private void OnTabSelected(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_syncingTab && sender.SelectedItem?.Tag is string tag && Enum.TryParse<DeploymentHubTab>(tag, out var tab))
        {
            Vm.SelectedTab = tab;
        }
    }
}
