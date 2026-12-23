using System.Globalization;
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

/// <summary>Converts between TextBox strings and nullable whole numbers without wiping invalid text to null.</summary>
public sealed partial class NullableIntConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, string language) =>
        value is int i ? i.ToString(CultureInfo.CurrentCulture) : string.Empty;

    public object? ConvertBack(object? value, Type targetType, object? parameter, string language)
    {
        if (value is not string text)
        {
            return DependencyProperty.UnsetValue;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var i)
            ? i
            : DependencyProperty.UnsetValue;
    }
}

/// <summary>Converts between TextBox strings and nullable decimal numbers without wiping invalid text to null.</summary>
public sealed partial class NullableDoubleConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, string language) =>
        value is double d ? d.ToString("0.##", CultureInfo.CurrentCulture) : string.Empty;

    public object? ConvertBack(object? value, Type targetType, object? parameter, string language)
    {
        if (value is not string text)
        {
            return DependencyProperty.UnsetValue;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out var d) && double.IsFinite(d)
            ? d
            : DependencyProperty.UnsetValue;
    }
}

/// <summary>Converts between TextBox strings and non-nullable whole numbers without silently resetting invalid input to 0.</summary>
public sealed partial class IntConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, string language) =>
        value is int i ? i.ToString(CultureInfo.CurrentCulture) : string.Empty;

    public object ConvertBack(object? value, Type targetType, object? parameter, string language) =>
        value is string text && int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var i)
            ? i
            : DependencyProperty.UnsetValue;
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
