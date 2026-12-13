using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Packwright.App.ViewModels;

namespace Packwright.App.Views;

public sealed partial class HomeView : UserControl
{
    public HomeView()
    {
        InitializeComponent();
        AddHandler(DragDrop.DragEnterEvent, OnDragEnter);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    private HomeViewModel? Vm => DataContext as HomeViewModel;

    private void OnDragEnter(object? sender, DragEventArgs e)
    {
        if (Vm is { } vm)
        {
            vm.IsDropTarget = true;
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e) => e.DragEffects = DragDropEffects.Copy;

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        if (Vm is { } vm)
        {
            vm.IsDropTarget = false;
        }
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (Vm is not { } vm)
        {
            return;
        }

        vm.IsDropTarget = false;
        var path = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).FirstOrDefault(p => p is not null);
        if (path is not null)
        {
            await vm.OpenDroppedAsync(path);
        }
    }
}
