using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Packwright.App.ViewModels;

namespace Packwright.App.Views;

public sealed partial class FilesView : UserControl
{
    public FilesView()
    {
        InitializeComponent();
        AddHandler(DragDrop.DragEnterEvent, (_, _) => SetDropping(true));
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => SetDropping(false));
        AddHandler(DragDrop.DragOverEvent, (_, e) => e.DragEffects = DragDropEffects.Copy);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    private void SetDropping(bool value)
    {
        if (DataContext is FilesPageViewModel vm)
        {
            vm.IsDropTarget = value;
        }
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        SetDropping(false);
        if (DataContext is not FilesPageViewModel vm)
        {
            return;
        }

        var paths = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList() ?? [];
        if (paths.Count > 0)
        {
            await vm.AddPathsAsync(paths);
        }
    }
}
