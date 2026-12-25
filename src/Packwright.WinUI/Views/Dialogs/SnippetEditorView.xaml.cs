using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;

namespace Packwright.WinUI.Views.Dialogs;

/// <summary>Sets up a snippet's name, prefix, tags and PowerShell.</summary>
public sealed partial class SnippetEditorView : UserControl, IStoppableView
{
    public SnippetEditorView(SnippetEditorViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
    }

    public SnippetEditorViewModel Vm { get; }

    public void StopTracking() => Bindings.StopTracking();
}
