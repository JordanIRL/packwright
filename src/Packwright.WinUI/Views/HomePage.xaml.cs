using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;
using Windows.ApplicationModel.DataTransfer;

namespace Packwright.WinUI.Views;

/// <summary>The start page: new package, open, import and recent packages.</summary>
public sealed partial class HomePage : UserControl
{
    public HomePage(HomeViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
    }

    public HomeViewModel Vm { get; }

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

    private void OnDragLeave(object sender, DragEventArgs e) => Vm.IsDropTarget = false;

    private async void OnDrop(object sender, DragEventArgs e)
    {
        Vm.IsDropTarget = false;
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
