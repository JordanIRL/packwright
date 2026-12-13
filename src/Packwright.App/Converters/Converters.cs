using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Packwright.Core.Logs;
using Packwright.Core.Models;
using Packwright.Core.Validation;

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

public sealed class SeverityBrushConverter : IValueConverter
{
    public static readonly SeverityBrushConverter Instance = new();

    public static readonly SeverityBrushConverter Soft = new() { UseSoft = true };

    public bool UseSoft { get; init; }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var key = value switch
        {
            IssueSeverity.Error or LogSeverity.Error => "Error",
            IssueSeverity.Warning or LogSeverity.Warning => "Warning",
            LogSeverity.Success => "Success",
            _ => "Muted",
        };
        if (UseSoft)
        {
            key = key == "Muted" ? "Sunken" : key + "Soft";
        }

        var app = Application.Current;
        return app is not null && app.TryFindResource(key + "Brush", app.ActualThemeVariant, out var brush) ? brush : Brushes.Gray;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class SeverityIconConverter : IValueConverter
{
    public static readonly SeverityIconConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        IssueSeverity.Error or LogSeverity.Error => "circle-x",
        IssueSeverity.Warning or LogSeverity.Warning => "triangle-alert",
        LogSeverity.Success => "circle-check",
        _ => "info",
    };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public static class BoolConverters2
{
    public static readonly IValueConverter Not = new FuncValueConverter<bool, bool>(b => !b);

    public static readonly IValueConverter ToOpacity = new FuncValueConverter<bool, double>(b => b ? 1.0 : 0.45);

    public static readonly IValueConverter IsNotNullOrEmpty = new FuncValueConverter<string?, bool>(s => !string.IsNullOrWhiteSpace(s));

    public static readonly IValueConverter IsPositive = new FuncValueConverter<int, bool>(i => i > 0);
}
