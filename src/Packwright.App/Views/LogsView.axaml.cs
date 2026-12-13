using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Packwright.App.ViewModels;

namespace Packwright.App.Views;

public sealed partial class LogsView : UserControl
{
    private LogsPageViewModel? _vm;

    public LogsView()
    {
        InitializeComponent();
        AddHandler(DragDrop.DragEnterEvent, (_, _) => SetDropping(true));
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => SetDropping(false));
        AddHandler(DragDrop.DragOverEvent, (_, e) => e.DragEffects = DragDropEffects.Copy);
        AddHandler(DragDrop.DropEvent, OnDrop);
        DataContextChanged += (_, _) =>
        {
            if (_vm is not null)
            {
                _vm.ScrollRequested -= OnScrollRequested;
            }

            _vm = DataContext as LogsPageViewModel;
            if (_vm is not null)
            {
                _vm.ScrollRequested += OnScrollRequested;
            }
        };
    }

    private void OnScrollRequested(object? sender, LogRow row) => Grid.ScrollIntoView(row, null);

    private void SetDropping(bool value)
    {
        if (_vm is not null)
        {
            _vm.IsDropTarget = value;
        }
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        SetDropping(false);
        var path = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).FirstOrDefault(p => p is not null);
        if (path is not null && _vm is not null)
        {
            await _vm.OpenAsync(path);
        }
    }
}
