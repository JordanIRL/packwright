using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;
using Packwright.Core.Packaging;

namespace Packwright.WinUI.Views;

/// <summary>Preferences and the library of toolkit versions used to build packages.</summary>
public sealed partial class SettingsPage : UserControl
{
    private bool _syncing;

    public SettingsPage(SettingsPageViewModel vm)
    {
        Vm = vm;
        InitializeComponent();

        foreach (var theme in vm.Themes)
        {
            ThemeBar.Items.Add(new SelectorBarItem
            {
                Text = theme.Display,
                Tag = theme,
                IsSelected = theme == vm.SelectedTheme,
            });
        }

        Loaded += (_, _) =>
        {
            Vm.PropertyChanged -= OnViewModelChanged;
            Vm.PropertyChanged += OnViewModelChanged;
            SyncThemeSelection();
        };
        Unloaded += (_, _) => Vm.PropertyChanged -= OnViewModelChanged;
    }

    public SettingsPageViewModel Vm { get; }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsPageViewModel.SelectedTheme))
        {
            SyncThemeSelection();
        }
    }

    private void SyncThemeSelection()
    {
        _syncing = true;
        try
        {
            var match = ThemeBar.Items.FirstOrDefault(i => Equals(i.Tag, Vm.SelectedTheme));
            if (match is not null && !ReferenceEquals(ThemeBar.SelectedItem, match))
            {
                ThemeBar.SelectedItem = match;
            }
        }
        finally
        {
            _syncing = false;
        }
    }

    private void OnThemeSelected(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_syncing && sender.SelectedItem?.Tag is ChoiceItem choice)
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
}
