using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;

namespace Packwright.WinUI.Views;

/// <summary>The generated deployment script and the other files the build writes, read-only.</summary>
public sealed partial class ScriptPage : UserControl
{
    public ScriptPage(ScriptPageViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
        foreach (var file in vm.Files)
        {
            var item = new SelectorBarItem { Text = file.Name, Tag = file, IsSelected = file == vm.SelectedFile };
            ToolTipService.SetToolTip(item, file.Description);
            FileBar.Items.Add(item);
        }

        Loaded += (_, _) =>
        {
            Vm.LineRequested -= OnLineRequested;
            Vm.LineRequested += OnLineRequested;
        };
        Unloaded += (_, _) => Vm.LineRequested -= OnLineRequested;
    }

    public ScriptPageViewModel Vm { get; }

    private void OnFileSelected(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem?.Tag is GeneratedFile file)
        {
            Vm.SelectedFile = file;
        }
    }

    private void OnProblemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ScriptProblemViewModel problem)
        {
            Vm.GoToLineCommand.Execute(problem);
        }
    }

    private void OnLineRequested(object? sender, int line) => Code.GoToLine(line);
}
