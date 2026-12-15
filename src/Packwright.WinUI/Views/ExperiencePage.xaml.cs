using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Packwright.App.ViewModels;
using Packwright.Core.Models;
using Windows.System;

namespace Packwright.WinUI.Views;

/// <summary>Closing apps, welcome dialog, progress, completion/restart prompts and branding preview.</summary>
public sealed partial class ExperiencePage : UserControl
{
    private bool _syncingType;
    private bool _syncingStyle;

    public ExperiencePage(ExperiencePageViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
        SyncTypeBar();
        SyncDialogStyleBar();

        Loaded += (_, _) =>
        {
            Vm.PropertyChanged -= OnViewModelChanged;
            Vm.PropertyChanged += OnViewModelChanged;
            Vm.Toolkit.PropertyChanged -= OnToolkitChanged;
            Vm.Toolkit.PropertyChanged += OnToolkitChanged;
            SyncTypeBar();
            SyncDialogStyleBar();
        };
        Unloaded += (_, _) =>
        {
            Vm.PropertyChanged -= OnViewModelChanged;
            Vm.Toolkit.PropertyChanged -= OnToolkitChanged;
        };
    }

    public ExperiencePageViewModel Vm { get; }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ExperiencePageViewModel.SelectedType))
        {
            SyncTypeBar();
        }
    }

    private void OnToolkitChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ToolkitOptions.DialogStyle))
        {
            SyncDialogStyleBar();
        }
    }

    private void SyncTypeBar()
    {
        _syncingType = true;
        try
        {
            var target = Vm.SelectedType.ToString();
            var item = TypeBar.Items.FirstOrDefault(i => string.Equals(i.Tag as string, target, StringComparison.OrdinalIgnoreCase));
            if (item is not null && !ReferenceEquals(TypeBar.SelectedItem, item))
            {
                TypeBar.SelectedItem = item;
            }
        }
        finally
        {
            _syncingType = false;
        }
    }

    private void SyncDialogStyleBar()
    {
        _syncingStyle = true;
        try
        {
            var target = string.Equals(Vm.Toolkit.DialogStyle, "Classic", StringComparison.OrdinalIgnoreCase) ? "Classic" : "Fluent";
            var item = DialogStyleBar.Items.FirstOrDefault(i => string.Equals(i.Tag as string, target, StringComparison.OrdinalIgnoreCase));
            if (item is not null && !ReferenceEquals(DialogStyleBar.SelectedItem, item))
            {
                DialogStyleBar.SelectedItem = item;
            }
        }
        finally
        {
            _syncingStyle = false;
        }
    }

    private void OnTypeSelected(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_syncingType && sender.SelectedItem?.Tag is string tag && Enum.TryParse<DeploymentType>(tag, out var type))
        {
            Vm.SelectedType = type;
        }
    }

    private void OnDialogStyleSelected(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_syncingStyle && sender.SelectedItem?.Tag is string style)
        {
            Vm.Toolkit.DialogStyle = style;
        }
    }

    private void OnNewProcessKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            Vm.AddProcessCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnRemoveProcess(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ProcessToClose process })
        {
            Vm.RemoveProcessCommand.Execute(process);
        }
    }

    private void OnUseSwatch(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string hex })
        {
            Vm.UseSwatchCommand.Execute(hex);
        }
    }
}
