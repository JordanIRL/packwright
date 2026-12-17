using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Packwright.App.ViewModels;
using Packwright.Core.Models;
using Packwright.WinUI.Controls;
using Windows.System;

namespace Packwright.WinUI.Views;

/// <summary>Closing apps, welcome dialog, progress, completion/restart prompts, branding and messages.</summary>
public sealed partial class ExperiencePage : UserControl, IStoppableView
{
    private bool _syncingSection;
    private bool _syncingType;
    private bool _syncingPreviewTheme;

    public ExperiencePage(ExperiencePageViewModel vm)
    {
        Vm = vm;
        _syncingSection = _syncingType = _syncingPreviewTheme = true;
        InitializeComponent();
        _syncingSection = _syncingType = _syncingPreviewTheme = false;

        SyncSectionBar();
        SyncTypeBars();
        SyncPreviewTheme();

        Loaded += (_, _) =>
        {
            Vm.PropertyChanged -= OnViewModelChanged;
            Vm.PropertyChanged += OnViewModelChanged;
            SyncSectionBar();
            SyncTypeBars();
            SyncPreviewTheme();
        };
        Unloaded += (_, _) => Vm.PropertyChanged -= OnViewModelChanged;
    }

    public ExperiencePageViewModel Vm { get; }

    public void StopTracking()
    {
        Vm.PropertyChanged -= OnViewModelChanged;
        Bindings.StopTracking();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ExperiencePageViewModel.SelectedTab))
        {
            SyncSectionBar();
        }
        else if (e.PropertyName == nameof(ExperiencePageViewModel.SelectedType))
        {
            SyncTypeBars();
        }
        else if (e.PropertyName == nameof(ExperiencePageViewModel.PreviewDarkMode))
        {
            SyncPreviewTheme();
        }
    }

    private void SyncSectionBar() =>
        SelectorBarSync.SelectTag(SectionBar, Vm.SelectedTab.ToString(), ref _syncingSection);

    private void SyncTypeBars()
    {
        var tag = Vm.SelectedType.ToString();
        SelectorBarSync.SelectTag(TypeBar, tag, ref _syncingType);
        SelectorBarSync.SelectTag(ProgressTypeBar, tag, ref _syncingType);
    }

    private void SyncPreviewTheme()
    {
        var target = Vm.PreviewDarkMode ? "Dark" : "Light";
        SelectorBarSync.SelectTag(PreviewThemeBar, target, ref _syncingPreviewTheme);
        PreviewSurface.RequestedTheme = Vm.PreviewDarkMode ? ElementTheme.Dark : ElementTheme.Light;
    }

    private void OnSectionSelected(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_syncingSection && sender.SelectedItem?.Tag is string tag && Enum.TryParse<ExperienceTab>(tag, out var tab))
        {
            Vm.SelectedTab = tab;
        }
    }

    private void OnTypeSelected(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_syncingType && sender.SelectedItem?.Tag is string tag && Enum.TryParse<DeploymentType>(tag, out var type))
        {
            Vm.SelectedType = type;
        }
    }

    private void OnPreviewThemeSelected(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_syncingPreviewTheme && sender.SelectedItem?.Tag is string tag)
        {
            Vm.PreviewDarkMode = string.Equals(tag, "Dark", StringComparison.OrdinalIgnoreCase);
        }
    }

    private void OnAccentColorKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && sender is TextBox box)
        {
            Vm.AccentColor = box.Text;
            e.Handled = true;
        }
    }

    private void OnDarkAccentColorKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && sender is TextBox box)
        {
            Vm.DarkAccentColor = box.Text;
            e.Handled = true;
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

    private void OnSelectPreset(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PresetOptionViewModel preset })
        {
            Vm.SelectedPreset = preset;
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
