using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;

namespace Packwright.WinUI.Views.Dialogs;

/// <summary>Shows what a template holds, with its name and the groups to keep when they can be changed.</summary>
public sealed partial class TemplateReviewView : UserControl, IStoppableView
{
    public TemplateReviewView(TemplateReviewViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
    }

    public TemplateReviewViewModel Vm { get; }

    public void StopTracking() => Bindings.StopTracking();
}
