using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;

namespace Packwright.App.Converters;

/// <summary>True when the bound enum value matches the parameter; used for radio buttons and visibility.</summary>
public sealed class EnumEqualsConverter : IValueConverter
{
    public static readonly EnumEqualsConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not null && parameter is not null && string.Equals(value.ToString(), parameter.ToString(), StringComparison.OrdinalIgnoreCase);

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is true && parameter is not null)
        {
            var type = Nullable.GetUnderlyingType(targetType) ?? targetType;
            return type.IsEnum ? Enum.Parse(type, parameter.ToString()!, true) : parameter;
        }

        return BindingOperations.DoNothing;
    }
}

/// <summary>Converts between text boxes and nullable whole numbers.</summary>
public sealed class NullableIntConverter : IValueConverter
{
    public static readonly NullableIntConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int i ? i.ToString(CultureInfo.CurrentCulture) : string.Empty;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var text = value as string;
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var i) ? i : new BindingNotification(new FormatException("Enter a whole number."), BindingErrorType.DataValidationError);
    }
}

/// <summary>Converts between text boxes and nullable decimal numbers.</summary>
public sealed class NullableDoubleConverter : IValueConverter
{
    public static readonly NullableDoubleConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is double d ? d.ToString("0.##", CultureInfo.CurrentCulture) : string.Empty;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var text = value as string;
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out var d) ? d : new BindingNotification(new FormatException("Enter a number."), BindingErrorType.DataValidationError);
    }
}

/// <summary>Turns a #RRGGBB colour from a view model into a brush.</summary>
public sealed class HexToBrushConverter : IValueConverter
{
    public static readonly HexToBrushConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string text && Avalonia.Media.Color.TryParse(text, out var color) ? new Avalonia.Media.SolidColorBrush(color) : null;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => BindingOperations.DoNothing;
}
