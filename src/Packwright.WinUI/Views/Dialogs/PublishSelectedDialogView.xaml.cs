using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;

namespace Packwright.WinUI.Views.Dialogs;

/// <summary>The remediations about to be published together, and what happens to each in Intune.</summary>
public sealed partial class PublishSelectedDialogView : UserControl, IStoppableView
{
    public PublishSelectedDialogView(PublishSelectedDialogViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
    }

    public PublishSelectedDialogViewModel Vm { get; }

    public void StopTracking() => Bindings.StopTracking();
}
