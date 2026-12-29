using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;
using Windows.ApplicationModel.DataTransfer;

namespace Packwright.WinUI.Views;

/// <summary>The start workspace: create from installer, open, import, toolkit status and recent packages.</summary>
public sealed partial class HomePage : UserControl, IStoppableView
{
    public HomePage(HomeViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
    }

    public HomeViewModel Vm { get; }

    public void StopTracking() => Bindings.StopTracking();

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "Open in Packwright";
        Vm.IsDropTarget = true;
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        Vm.IsDropTarget = false;
        Vm.IsRemediationDropTarget = false;
    }

    private void OnRemediationDragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "Create removal remediation";
        e.Handled = true;
        Vm.IsDropTarget = false;
        Vm.IsRemediationDropTarget = true;
    }

    private void OnRemediationDragLeave(object sender, DragEventArgs e) => Vm.IsRemediationDropTarget = false;

    private async void OnRemediationDrop(object sender, DragEventArgs e)
    {
        Vm.IsDropTarget = false;
        Vm.IsRemediationDropTarget = false;
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        e.Handled = true;
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList();
            if (paths.Count > 0)
            {
                await Vm.OpenDroppedForRemediationAsync(paths);
            }
        }
        catch (Exception)
        {
            // Ignore unreadable or virtual shell items dragged from other apps.
        }
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        Vm.IsDropTarget = false;
        Vm.IsRemediationDropTarget = false;
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var path = items.Select(i => i.Path).FirstOrDefault(p => !string.IsNullOrEmpty(p));
            if (path is not null)
            {
                await Vm.OpenDroppedAsync(path);
            }
        }
        catch (Exception)
        {
            // Ignore unreadable or virtual shell items dragged from other apps.
        }
    }
}
