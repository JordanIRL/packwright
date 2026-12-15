using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Packwright.App.ViewModels;
using Packwright.Core.Models;

namespace Packwright.WinUI.Views;

/// <summary>Which slice of the Intune settings to display when hosted inside the Intune &amp; detection hub.</summary>
public enum IntuneSection
{
    All,
    CompanyPortal,
    Remediation,
}

/// <summary>Company Portal metadata, install experience, removal remediation and return codes.</summary>
public sealed partial class IntunePage : UserControl, IStoppableView
{
    public IntunePage(IntunePageViewModel vm) : this(vm, IntuneSection.All)
    {
    }

    public IntunePage(IntunePageViewModel vm, IntuneSection section)
    {
        Vm = vm;
        Section = section;
        InitializeComponent();
    }

    public IntunePageViewModel Vm { get; }

    public IntuneSection Section { get; }

    public bool ShowCompanyPortal => Section is IntuneSection.All or IntuneSection.CompanyPortal;

    public bool ShowRemediation => Section is IntuneSection.All or IntuneSection.Remediation;

    public void StopTracking() => Bindings.StopTracking();

    private void OnRemoveReturnCode(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ReturnCodeEntry entry } && Vm.RemoveReturnCodeCommand.CanExecute(entry))
        {
            Vm.RemoveReturnCodeCommand.Execute(entry);
        }
    }
}

/// <summary>Formats raw Intune return code types (e.g. softReboot) into plain English labels.</summary>
public sealed partial class ReturnCodeTypeConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, string language) =>
        IntunePageViewModel.ReturnCodeTypeLabel(value as string);

    public object ConvertBack(object? value, Type targetType, object? parameter, string language) =>
        DependencyProperty.UnsetValue;
}
