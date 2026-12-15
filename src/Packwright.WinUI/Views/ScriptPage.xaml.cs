using System.ComponentModel;
using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;
using Packwright.WinUI.Controls;

namespace Packwright.WinUI.Views;

/// <summary>The generated deployment script and the other files the build writes, read-only.</summary>
public sealed partial class ScriptPage : UserControl, IStoppableView
{
    private bool _syncingFile;

    public ScriptPage(ScriptPageViewModel vm)
    {
        Vm = vm;
        InitializeComponent();

        _syncingFile = true;
        try
        {
            foreach (var file in vm.Files)
            {
                var item = new SelectorBarItem { Text = file.Name, Tag = file.Kind.ToString() };
                ToolTipService.SetToolTip(item, file.Description);
                FileBar.Items.Add(item);
            }
        }
        finally
        {
            _syncingFile = false;
        }

        SyncSelectedFile();

        Loaded += (_, _) =>
        {
            Vm.LineRequested -= OnLineRequested;
            Vm.LineRequested += OnLineRequested;
            Vm.PropertyChanged -= OnViewModelChanged;
            Vm.PropertyChanged += OnViewModelChanged;
            SyncSelectedFile();
        };
        Unloaded += (_, _) =>
        {
            Vm.LineRequested -= OnLineRequested;
            Vm.PropertyChanged -= OnViewModelChanged;
        };
    }

    public ScriptPageViewModel Vm { get; }

    public void StopTracking()
    {
        Vm.LineRequested -= OnLineRequested;
        Vm.PropertyChanged -= OnViewModelChanged;
        Bindings.StopTracking();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ScriptPageViewModel.SelectedFile))
        {
            SyncSelectedFile();
        }
    }

    private void SyncSelectedFile() =>
        SelectorBarSync.SelectTag(FileBar, Vm.SelectedFile.Kind.ToString(), ref _syncingFile);

    private void OnFileSelected(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_syncingFile && sender.SelectedItem?.Tag is string tag && Enum.TryParse<GeneratedFileKind>(tag, out var kind))
        {
            var match = Vm.Files.FirstOrDefault(f => f.Kind == kind);
            if (match is not null && match != Vm.SelectedFile)
            {
                Vm.SelectedFile = match;
            }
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
