using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Threading;
using Packwright.App.ViewModels;

namespace Packwright.App.Views;

public sealed partial class FlowView : UserControl
{
    private StepPaletteViewModel? _palette;

    public FlowView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_palette is not null)
            {
                _palette.PropertyChanged -= OnPaletteChanged;
            }

            _palette = (DataContext as FlowPageViewModel)?.Palette;
            if (_palette is not null)
            {
                _palette.PropertyChanged += OnPaletteChanged;
            }
        };
    }

    private void OnPaletteChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(StepPaletteViewModel.IsOpen) && _palette?.IsOpen == true)
        {
            Dispatcher.UIThread.Post(() => PaletteSearch.Focus(), DispatcherPriority.Background);
        }
    }
}
