using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;

namespace Packwright.WinUI.Controls;

/// <summary>Chooses whether scripts are signed, with which certificate, and shows the exact files.</summary>
public sealed partial class SigningPanel : UserControl, IStoppableView
{
    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(nameof(ViewModel), typeof(SigningViewModel), typeof(SigningPanel), new PropertyMetadata(null));

    public SigningPanel() => InitializeComponent();

    public SigningViewModel? ViewModel
    {
        get => (SigningViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    public void StopTracking() => Bindings.StopTracking();
}