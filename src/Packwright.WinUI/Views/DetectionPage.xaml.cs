using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Packwright.App.ViewModels;
using Packwright.Core.Models;

namespace Packwright.WinUI.Views;

/// <summary>How Intune detects whether the app is installed, and device requirements.</summary>
public sealed partial class DetectionPage : UserControl, IStoppableView
{
    private bool _syncingRule;
    private DetectionRuleViewModel? _watchedRule;

    public DetectionPage(DetectionPageViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
        SyncRuleCombos();

        Loaded += (_, _) =>
        {
            Vm.PropertyChanged -= OnViewModelChanged;
            Vm.PropertyChanged += OnViewModelChanged;
            WatchSelectedRule();
            SyncRuleCombos();
        };
        Unloaded += (_, _) =>
        {
            Vm.PropertyChanged -= OnViewModelChanged;
            UnwatchSelectedRule();
        };
    }

    public DetectionPageViewModel Vm { get; }

    public void StopTracking()
    {
        Vm.PropertyChanged -= OnViewModelChanged;
        UnwatchSelectedRule();
        Bindings.StopTracking();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DetectionPageViewModel.SelectedRule))
        {
            WatchSelectedRule();
            SyncRuleCombos();
        }
    }

    private void WatchSelectedRule()
    {
        if (ReferenceEquals(_watchedRule, Vm.SelectedRule))
        {
            return;
        }

        UnwatchSelectedRule();
        _watchedRule = Vm.SelectedRule;
        if (_watchedRule is not null)
        {
            _watchedRule.PropertyChanged += OnRuleViewModelChanged;
        }
    }

    private void UnwatchSelectedRule()
    {
        if (_watchedRule is not null)
        {
            _watchedRule.PropertyChanged -= OnRuleViewModelChanged;
            _watchedRule = null;
        }
    }

    private void OnRuleViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DetectionRuleViewModel.Operators)
            or nameof(DetectionRuleViewModel.SelectedOperator)
            or nameof(DetectionRuleViewModel.SelectedFileType)
            or nameof(DetectionRuleViewModel.SelectedRegistryType))
        {
            SyncRuleCombos();
        }
    }

    private void SyncRuleCombos()
    {
        _syncingRule = true;
        try
        {
            var rule = Vm.SelectedRule;
            SyncCombo(MsiOpCombo, rule?.Operators, rule?.SelectedOperator);
            SyncCombo(UninstallOpCombo, rule?.Operators, rule?.SelectedOperator);
            SyncCombo(FileTypeCombo, rule?.FileTypes, rule?.SelectedFileType);
            SyncCombo(FileOpCombo, rule?.Operators, rule?.SelectedOperator);
            SyncCombo(RegTypeCombo, rule?.RegistryTypes, rule?.SelectedRegistryType);
            SyncCombo(RegOpCombo, rule?.Operators, rule?.SelectedOperator);
        }
        finally
        {
            _syncingRule = false;
        }
    }

    private static void SyncCombo(ComboBox combo, object? itemsSource, object? selectedItem)
    {
        if (!ReferenceEquals(combo.ItemsSource, itemsSource))
        {
            combo.ItemsSource = itemsSource;
        }

        if (!Equals(combo.SelectedItem, selectedItem))
        {
            combo.SelectedItem = selectedItem;
        }
    }

    private void OnUseMsiCandidate(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: MsiCandidateViewModel candidate })
        {
            Vm.UseMsiCandidateCommand.Execute(candidate);
        }
    }

    private void OnOperatorChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingRule &&
            sender is ComboBox { SelectedItem: EnumChoice<ComparisonOperator> chosen } &&
            Vm.SelectedRule is { } rule &&
            rule.SelectedOperator.Value != chosen.Value)
        {
            rule.SelectedOperator = chosen;
        }
    }

    private void OnFileTypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingRule &&
            sender is ComboBox { SelectedItem: EnumChoice<FileDetectionType> chosen } &&
            Vm.SelectedRule is { } rule &&
            rule.SelectedFileType.Value != chosen.Value)
        {
            rule.SelectedFileType = chosen;
        }
    }

    private void OnRegistryTypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingRule &&
            sender is ComboBox { SelectedItem: EnumChoice<RegistryDetectionType> chosen } &&
            Vm.SelectedRule is { } rule &&
            rule.SelectedRegistryType.Value != chosen.Value)
        {
            rule.SelectedRegistryType = chosen;
        }
    }
}
