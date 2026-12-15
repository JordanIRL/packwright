using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;
using Packwright.Core.Models;
using Packwright.WinUI.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace Packwright.WinUI.Views;

/// <summary>Installers and supporting files copied into the package.</summary>
public sealed partial class FilesPage : UserControl, IStoppableView
{
    private bool _syncingFolder;

    public FilesPage(FilesPageViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
        SyncFolderSelection();

        Loaded += (_, _) =>
        {
            Vm.PropertyChanged -= OnViewModelChanged;
            Vm.PropertyChanged += OnViewModelChanged;
            SyncFolderSelection();
        };
        Unloaded += (_, _) => Vm.PropertyChanged -= OnViewModelChanged;
    }

    public FilesPageViewModel Vm { get; }

    public void StopTracking()
    {
        Vm.PropertyChanged -= OnViewModelChanged;
        Bindings.StopTracking();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FilesPageViewModel.SelectedFile))
        {
            SyncFolderSelection();
        }
    }

    private void SyncFolderSelection()
    {
        if (Vm.SelectedFile is { } file)
        {
            SelectorBarSync.SelectTag(FolderBar, file.Folder.ToString(), ref _syncingFolder);
        }
    }

    private void OnFolderSelected(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_syncingFolder && Vm.SelectedFile is { } file
            && sender.SelectedItem?.Tag is string tag
            && Enum.TryParse<PackageFolder>(tag, out var folder))
        {
            file.Folder = folder;
        }
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "Add to package";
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
            var paths = items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList();
            if (paths.Count > 0)
            {
                await Vm.AddPathsAsync(paths);
            }
        }
        catch (Exception)
        {
            // Ignore unreadable or virtual shell items dragged from other apps.
        }
    }
}
