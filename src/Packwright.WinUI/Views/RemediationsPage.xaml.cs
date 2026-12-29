using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;
using Windows.ApplicationModel.DataTransfer;

namespace Packwright.WinUI.Views;

/// <summary>Every app's removal remediation in the remediations folder.</summary>
public sealed partial class RemediationsPage : UserControl, IStoppableView
{
    public RemediationsPage(RemediationsPageViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
    }

    public RemediationsPageViewModel Vm { get; }

    public void StopTracking() => Bindings.StopTracking();

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (Vm.IsGenerating || !e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "Generate removal remediations";
        Vm.IsDropTarget = true;
    }

    private void OnDragLeave(object sender, DragEventArgs e) => Vm.IsDropTarget = false;

    private async void OnDrop(object sender, DragEventArgs e)
    {
        Vm.IsDropTarget = false;
        if (Vm.IsGenerating || !e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList();
            if (paths.Count > 0)
            {
                await Vm.StartBulkFromPathsAsync(paths);
            }
        }
        catch (Exception)
        {
            // Ignore unreadable or virtual shell items dragged from other apps.
        }
    }
}
