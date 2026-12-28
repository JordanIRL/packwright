using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Packwright.App.ViewModels;
using Packwright.Core.Packaging;
using Packwright.WinUI.Controls;
using Windows.System;

namespace Packwright.WinUI.Views;

/// <summary>What the app is and where to read more, then preferences and the library of toolkit versions used to build packages.</summary>
public sealed partial class SettingsPage : UserControl, IStoppableView
{
    private bool _syncingTheme;
    private bool _syncingTab;

    public SettingsPage(SettingsPageViewModel vm)
    {
        Vm = vm;
        InitializeComponent();

        _syncingTheme = true;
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
            _syncingTheme = false;
        }

        SyncTabSelection();
        SyncThemeSelection();

        Loaded += (_, _) =>
        {
            Vm.PropertyChanged -= OnViewModelChanged;
            Vm.PropertyChanged += OnViewModelChanged;
            SyncTabSelection();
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
        else if (e.PropertyName == nameof(SettingsPageViewModel.SelectedTab))
        {
            SyncTabSelection();
            Scroller.ChangeView(null, 0, null, disableAnimation: true);
        }
    }

    private void SyncTabSelection() =>
        SelectorBarSync.SelectTag(SettingsBar, Vm.SelectedTab.ToString(), ref _syncingTab);

    private void SyncThemeSelection() =>
        SelectorBarSync.SelectTag(ThemeBar, Vm.SelectedTheme.Value, ref _syncingTheme);

    private void OnTabSelected(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_syncingTab && sender.SelectedItem?.Tag is string tag && Enum.TryParse<SettingsTab>(tag, out var tab))
        {
            Vm.SelectedTab = tab;
        }
    }

    private void OnThemeSelected(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_syncingTheme && sender.SelectedItem?.Tag is string value
            && Vm.Themes.FirstOrDefault(t => string.Equals(t.Value, value, StringComparison.OrdinalIgnoreCase)) is { } choice)
        {
            Vm.SelectedTheme = choice;
        }
    }

    private async void OnAutomaticUpdatesToggled(object sender, RoutedEventArgs e)
    {
        if (AutomaticUpdatesSwitch.IsOn != Vm.UpdateIntuneAutomatically)
        {
            await Vm.SetUpdateIntuneAutomaticallyAsync(AutomaticUpdatesSwitch.IsOn);

            // Cancelling the warning leaves the setting as it was, so the switch goes back.
            AutomaticUpdatesSwitch.IsOn = Vm.UpdateIntuneAutomatically;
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
