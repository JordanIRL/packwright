using Avalonia;
using Avalonia.Controls;
using Packwright.App.ViewModels;

namespace Packwright.App.Views;

public sealed partial class BuildView : UserControl
{
    private BuildPageViewModel? _viewModel;

    public BuildView()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel is not null)
        {
            _viewModel.FocusRequested -= OnFocusRequested;
        }

        _viewModel = DataContext as BuildPageViewModel;
        if (_viewModel is not null)
        {
            _viewModel.FocusRequested += OnFocusRequested;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_viewModel is not null)
        {
            _viewModel.FocusRequested -= OnFocusRequested;
            _viewModel = null;
        }
    }

    private void OnFocusRequested(object? sender, string section)
    {
        Control? target = section switch
        {
            "test" => ResultsCard.IsVisible && _viewModel?.IsHistoricalReport == false ? ResultsCard : TestCard,
            _ => BuildCard,
        };
        if (target is { IsVisible: true })
        {
            target.BringIntoView();
        }
    }
}
