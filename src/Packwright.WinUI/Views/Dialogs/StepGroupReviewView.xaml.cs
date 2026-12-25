using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;

namespace Packwright.WinUI.Views.Dialogs;

/// <summary>Shows the steps of a group with their PowerShell and problems, to save, import or add to a package.</summary>
public sealed partial class StepGroupReviewView : UserControl, IStoppableView
{
    public StepGroupReviewView(StepGroupReviewViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
    }

    public StepGroupReviewViewModel Vm { get; }

    public void StopTracking() => Bindings.StopTracking();
}
