using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;

namespace Packwright.WinUI.Views.Dialogs;

/// <summary>Scope, scanning and optional signing choices before bulk removal remediation generation.</summary>
public sealed partial class BulkRemediationDialogView : UserControl, IStoppableView
{
    public BulkRemediationDialogView(BulkRemediationDialogViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
    }

    public BulkRemediationDialogViewModel Vm { get; }

    public string ScopeGroup { get; } = $"BulkRemovalScope-{Guid.NewGuid():N}";

    public void StopTracking() => Bindings.StopTracking();
}
