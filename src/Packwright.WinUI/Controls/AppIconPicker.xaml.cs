using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;
using Windows.ApplicationModel.DataTransfer;

namespace Packwright.WinUI.Controls;

/// <summary>Reusable drag-and-drop app icon picker with compact tile and full card presentations.</summary>
public sealed partial class AppIconPicker : UserControl, IStoppableView
{
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(nameof(ViewModel), typeof(AppIconViewModel), typeof(AppIconPicker), new PropertyMetadata(null));

    public static readonly DependencyProperty CompactProperty =
        DependencyProperty.Register(nameof(Compact), typeof(bool), typeof(AppIconPicker), new PropertyMetadata(false));

    public AppIconPicker() => InitializeComponent();

    public AppIconViewModel? ViewModel
    {
        get => (AppIconViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    public bool Compact
    {
        get => (bool)GetValue(CompactProperty);
        set => SetValue(CompactProperty, value);
    }

    public void StopTracking() => Bindings.StopTracking();

    private void SetDropOverlay(bool visible)
    {
        var state = visible ? Visibility.Visible : Visibility.Collapsed;
        CompactDropOverlay.Visibility = state;
        FullDropOverlay.Visibility = state;
    }

    private void OnIconDragOver(object sender, DragEventArgs e)
    {
        if (ViewModel is null || !e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "Use as app icon";
        SetDropOverlay(true);
    }

    private void OnIconDragLeave(object sender, DragEventArgs e) => SetDropOverlay(false);

    private async void OnIconDrop(object sender, DragEventArgs e)
    {
        SetDropOverlay(false);
        if (ViewModel is not { } vm || !e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var path = items.Select(i => i.Path).FirstOrDefault(p => !string.IsNullOrEmpty(p));
            if (path is not null)
            {
                vm.TrySetPath(path);
            }
        }
        catch (Exception)
        {
            // Ignore unreadable or virtual shell items dragged from other apps.
        }
    }
}
