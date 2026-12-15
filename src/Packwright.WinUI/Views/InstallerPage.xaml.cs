using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Packwright.App.ViewModels;
using Packwright.WinUI.Controls;
using Windows.System;

namespace Packwright.WinUI.Views;

/// <summary>Picks the lean input template for each installer option row without instantiating hidden controls.</summary>
public sealed partial class OptionRowTemplateSelector : DataTemplateSelector
{
    public DataTemplate? Choice { get; set; }

    public DataTemplate? Flag { get; set; }

    public DataTemplate? Text { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => SelectFor(item);

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectFor(item);

    private DataTemplate? SelectFor(object item) => item is InstallerOptionRowViewModel row
        ? row.IsChoice ? Choice : row.IsFlag ? Flag : Text
        : Text;
}

/// <summary>Installer detection, silent switches, switch sources and packed options.</summary>
public sealed partial class InstallerPage : UserControl, IStoppableView
{
    private bool _syncingTabs;

    public InstallerPage(InstallerPageViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
        SyncOptionTabs();

        Loaded += (_, _) =>
        {
            Vm.PropertyChanged -= OnViewModelChanged;
            Vm.PropertyChanged += OnViewModelChanged;
            SyncOptionTabs();
        };
        Unloaded += (_, _) => Vm.PropertyChanged -= OnViewModelChanged;
    }

    public InstallerPageViewModel Vm { get; }

    public void StopTracking()
    {
        Vm.PropertyChanged -= OnViewModelChanged;
        Bindings.StopTracking();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(InstallerPageViewModel.OptionTabs) or nameof(InstallerPageViewModel.SelectedOptionScope))
        {
            SyncOptionTabs();
        }
    }

    private void SyncOptionTabs()
    {
        _syncingTabs = true;
        try
        {
            var tabs = Vm.OptionTabs;
            var sameStructure = OptionBar.Items.Count == tabs.Count &&
                OptionBar.Items.Zip(tabs).All(pair => pair.First.Tag is string tag && tag == pair.Second.Scope.ToString());

            if (sameStructure)
            {
                for (var i = 0; i < tabs.Count; i++)
                {
                    if (!string.Equals(OptionBar.Items[i].Text, tabs[i].Text, StringComparison.Ordinal))
                    {
                        OptionBar.Items[i].Text = tabs[i].Text;
                    }
                }
            }
            else
            {
                OptionBar.Items.Clear();
                foreach (var tab in tabs)
                {
                    OptionBar.Items.Add(new SelectorBarItem
                    {
                        Text = tab.Text,
                        Tag = tab.Scope.ToString(),
                    });
                }
            }
        }
        finally
        {
            _syncingTabs = false;
        }

        SelectorBarSync.SelectTag(OptionBar, Vm.SelectedOptionScope.ToString(), ref _syncingTabs);
    }

    private void OnOptionScopeSelected(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_syncingTabs && sender.SelectedItem?.Tag is string tag && Enum.TryParse<OptionScope>(tag, out var scope))
        {
            Vm.SelectedOptionScope = scope;
        }
    }

    private void OnOptionSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (!string.Equals(Vm.OptionSearch, sender.Text, StringComparison.Ordinal))
        {
            Vm.OptionSearch = sender.Text;
        }
    }

    private void OnUseCandidate(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SwitchCandidateViewModel candidate })
        {
            Vm.UseCandidateCommand.Execute(candidate);
        }
    }

    private void OnOptionChoiceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { Tag: InstallerOptionRowViewModel { IsChoice: true } row, SelectedItem: OptionChoiceItem chosen } combo &&
            ReferenceEquals(combo.ItemsSource, row.Items) &&
            !string.Equals(row.Selected?.Value, chosen.Value, StringComparison.OrdinalIgnoreCase))
        {
            row.Selected = chosen;
        }
    }

    private void OnOptionFlagToggled(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleSwitch { Tag: InstallerOptionRowViewModel { IsFlag: true } row } toggle &&
            row.IsOn != toggle.IsOn)
        {
            row.IsOn = toggle.IsOn;
        }
    }

    private void OnOptionTextKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && sender is TextBox { Tag: InstallerOptionRowViewModel { IsText: true } row } box)
        {
            row.Text = box.Text;
            e.Handled = true;
        }
    }

    private void OnResetOption(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: InstallerOptionRowViewModel row })
        {
            Vm.ResetOptionCommand.Execute(row);
        }
    }
}
