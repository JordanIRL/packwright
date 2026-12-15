using System.ComponentModel;
using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;
using Packwright.WinUI.Controls;

namespace Packwright.WinUI.Views;

/// <summary>Two-tab workspace hub combining installer switches/options and package files.</summary>
public sealed partial class InstallerHubPage : UserControl, IStoppableView
{
    private bool _syncingTab = true;
    private InstallerPage? _installerView;
    private FilesPage? _filesView;

    public InstallerHubPage(InstallerHubViewModel vm)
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

    public InstallerHubViewModel Vm { get; }

    public void StopTracking()
    {
        Vm.PropertyChanged -= OnViewModelChanged;
        _installerView?.StopTracking();
        _filesView?.StopTracking();
        Bindings.StopTracking();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(InstallerHubViewModel.SelectedTab))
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
        if (Vm.SelectedTab == InstallerHubTab.Installer)
        {
            if (_installerView is null)
            {
                _installerView = new InstallerPage(Vm.Installer);
                InstallerSlot.Content = _installerView;
            }
        }
        else
        {
            if (_filesView is null)
            {
                _filesView = new FilesPage(Vm.Files);
                FilesSlot.Content = _filesView;
            }
        }
    }

    private void OnTabSelected(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_syncingTab && sender.SelectedItem?.Tag is string tag && Enum.TryParse<InstallerHubTab>(tag, out var tab))
        {
            Vm.SelectedTab = tab;
        }
    }
}
