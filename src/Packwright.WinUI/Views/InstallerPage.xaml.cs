using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Packwright.App.ViewModels;
using Windows.System;

namespace Packwright.WinUI.Views;

/// <summary>Installer detection, silent switches, switch sources and packed options.</summary>
public sealed partial class InstallerPage : UserControl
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
                OptionBar.Items.Zip(tabs).All(pair => pair.First.Tag is OptionScope scope && scope == pair.Second.Scope);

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
                        Tag = tab.Scope,
                        IsSelected = tab.Scope == Vm.SelectedOptionScope,
                    });
                }
            }

            var target = OptionBar.Items.FirstOrDefault(i => i.Tag is OptionScope scope && scope == Vm.SelectedOptionScope);
            if (target is not null && !ReferenceEquals(OptionBar.SelectedItem, target))
            {
                OptionBar.SelectedItem = target;
            }
        }
        finally
        {
            _syncingTabs = false;
        }
    }

    private void OnOptionScopeSelected(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_syncingTabs && sender.SelectedItem?.Tag is OptionScope scope)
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
        if (sender is ComboBox { DataContext: InstallerOptionRowViewModel { IsChoice: true } row, SelectedItem: OptionChoiceItem chosen } combo &&
            ReferenceEquals(combo.ItemsSource, row.Items) &&
            !string.Equals(row.Selected?.Value, chosen.Value, StringComparison.OrdinalIgnoreCase))
        {
            row.Selected = chosen;
        }
    }

    private void OnOptionFlagToggled(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleSwitch { DataContext: InstallerOptionRowViewModel { IsFlag: true } row } toggle &&
            row.IsOn != toggle.IsOn)
        {
            row.IsOn = toggle.IsOn;
        }
    }

    private void OnOptionTextKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && sender is TextBox { DataContext: InstallerOptionRowViewModel { IsText: true } row } box)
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
