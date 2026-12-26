using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Packwright.WinUI.Controls;

public enum NumberKind
{
    /// <summary>A whole number, or nothing.</summary>
    OptionalWhole,

    /// <summary>A number with decimals, or nothing.</summary>
    OptionalDecimal,

    /// <summary>A whole number that can't be left out.</summary>
    Whole,
}

/// <summary>
/// Lets people type a number into a text box. The value follows each key as long as the text is a number, so closing the
/// window or saving right after typing doesn't lose it. Anything else goes back to the last number when the box loses the
/// keyboard. A converter can't do this: x:Bind casts whatever it returns, so text that isn't a number closed the app.
/// </summary>
public static class NumberText
{
    /// <summary>Tells a value that isn't set yet from one that was left out.</summary>
    private const string Unset = "unset";

    public static readonly DependencyProperty KindProperty =
        DependencyProperty.RegisterAttached("Kind", typeof(NumberKind), typeof(NumberText), new PropertyMetadata(NumberKind.OptionalWhole, OnKindChanged));

    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.RegisterAttached("Value", typeof(object), typeof(NumberText), new PropertyMetadata(Unset, OnValueChanged));

    public static NumberKind GetKind(DependencyObject box) => (NumberKind)box.GetValue(KindProperty);

    public static void SetKind(DependencyObject box, NumberKind value) => box.SetValue(KindProperty, value);

    public static object? GetValue(DependencyObject box) => box.GetValue(ValueProperty);

    public static void SetValue(DependencyObject box, object? value) => box.SetValue(ValueProperty, value);

    private static void OnKindChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not TextBox box)
        {
            return;
        }

        var current = GetValue(box);
        if (!Unset.Equals(current) && (!TryRead(box, out var shown) || !Equals(shown, current)))
        {
            box.Text = Format(current);
        }
    }

    private static void OnValueChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not TextBox box)
        {
            return;
        }

        if (Unset.Equals(e.NewValue))
        {
            box.TextChanged -= OnTextChanged;
            box.LostFocus -= OnLostFocus;
            return;
        }

        if (Unset.Equals(e.OldValue))
        {
            box.TextChanged -= OnTextChanged;
            box.LostFocus -= OnLostFocus;
            box.TextChanged += OnTextChanged;
            box.LostFocus += OnLostFocus;
        }

        // While someone types, the text already says it, perhaps in another way.
        if (!TryRead(box, out var shown) || !Equals(shown, e.NewValue))
        {
            box.Text = Format(e.NewValue);
        }
    }

    private static void OnTextChanged(object sender, TextChangedEventArgs e)
    {
        var box = (TextBox)sender;
        var current = GetValue(box);
        if (box.Text != Format(current) && TryRead(box, out var value) && !Equals(value, current))
        {
            SetValue(box, value);
        }
    }

    private static void OnLostFocus(object sender, RoutedEventArgs e)
    {
        var box = (TextBox)sender;
        var text = Format(GetValue(box));
        if (box.Text != text)
        {
            box.Text = text;
        }
    }

    private static bool TryRead(TextBox box, out object? value)
    {
        var text = box.Text.Trim();
        var kind = GetKind(box);
        value = null;
        if (text.Length == 0)
        {
            return kind != NumberKind.Whole;
        }

        if (kind == NumberKind.OptionalDecimal)
        {
            var isDecimal = double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var number) && double.IsFinite(number);
            value = isDecimal ? number : null;
            return isDecimal;
        }

        var isWhole = int.TryParse(text, NumberStyles.Integer, CultureInfo.CurrentCulture, out var whole);
        value = isWhole ? whole : null;
        return isWhole;
    }

    private static string Format(object? value) => value switch
    {
        int whole => whole.ToString(CultureInfo.CurrentCulture),
        double number when double.IsFinite(number) => number.ToString("0.############", CultureInfo.CurrentCulture),
        _ => string.Empty,
    };
}
