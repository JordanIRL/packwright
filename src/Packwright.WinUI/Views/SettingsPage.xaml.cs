using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Packwright.App.ViewModels;
using Packwright.Core.Packaging;
using Packwright.WinUI.Controls;
using Windows.System;

namespace Packwright.WinUI.Views;

/// <summary>Preferences and the library of toolkit versions used to build packages.</summary>
public sealed partial class SettingsPage : UserControl, IStoppableView
{
    private bool _syncing;

    public SettingsPage(SettingsPageViewModel vm)
    {
        Vm = vm;
        InitializeComponent();

        _syncing = true;
        try
        {
            foreach (var theme in vm.Themes)
            {
                ThemeBar.Items.Add(new SelectorBarItem
                {
                    Text = theme.Display,
                    Tag = theme.Value,
                });
            }
        }
        finally
        {
            _syncing = false;
        }

        SyncThemeSelection();

        Loaded += (_, _) =>
        {
            Vm.PropertyChanged -= OnViewModelChanged;
            Vm.PropertyChanged += OnViewModelChanged;
            SyncThemeSelection();
        };
        Unloaded += (_, _) => Vm.PropertyChanged -= OnViewModelChanged;
    }

    public SettingsPageViewModel Vm { get; }

    public void StopTracking()
    {
        Vm.PropertyChanged -= OnViewModelChanged;
        Bindings.StopTracking();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsPageViewModel.SelectedTheme))
        {
            SyncThemeSelection();
        }
    }

    private void SyncThemeSelection() =>
        SelectorBarSync.SelectTag(ThemeBar, Vm.SelectedTheme.Value, ref _syncing);

    private void OnThemeSelected(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_syncing && sender.SelectedItem?.Tag is string value
            && Vm.Themes.FirstOrDefault(t => string.Equals(t.Value, value, StringComparison.OrdinalIgnoreCase)) is { } choice)
        {
            Vm.SelectedTheme = choice;
        }
    }

    private void OnDownloadRelease(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ToolkitRelease release } && Vm.DownloadCommand.CanExecute(release))
        {
            Vm.DownloadCommand.Execute(release);
        }
    }

    private void OnDefaultAccentKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && sender is TextBox box)
        {
            Vm.DefaultAccentColor = box.Text;
            e.Handled = true;
        }
    }

    private void OnDefaultDarkAccentKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && sender is TextBox box)
        {
            Vm.DefaultDarkAccentColor = box.Text;
            e.Handled = true;
        }
    }

    private void OnUseDefaultSwatch(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string hex })
        {
            Vm.UseDefaultAccentSwatchCommand.Execute(hex);
        }
    }
}
