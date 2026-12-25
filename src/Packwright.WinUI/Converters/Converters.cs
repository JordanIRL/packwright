using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Packwright.App.Services;
using Windows.UI;

namespace Packwright.WinUI.Converters;

/// <summary>Converts between bool ViewModel properties and nullable bool? control properties such as CheckBox.IsChecked.</summary>
public sealed partial class NullableBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, string language) =>
        value is bool b && b;

    public object ConvertBack(object? value, Type targetType, object? parameter, string language) =>
        value is bool b && b;
}

/// <summary>Shows an element when a reference value is not null.</summary>
public sealed partial class NotNullToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, string language) =>
        value is not null ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, string language) =>
        DependencyProperty.UnsetValue;
}

/// <summary>Turns a #RRGGBB colour string from a view model into a SolidColorBrush.</summary>
public sealed partial class HexToBrushConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, string language) =>
        value is string text && ColorText.TryParse(text, out var a, out var r, out var g, out var b)
            ? new SolidColorBrush(Color.FromArgb(a, r, g, b))
            : null;

    public object ConvertBack(object? value, Type targetType, object? parameter, string language) =>
        DependencyProperty.UnsetValue;
}
