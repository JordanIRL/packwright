using Microsoft.UI.Xaml;

namespace Packwright.WinUI;

/// <summary>Small functions for x:Bind, in place of value converters.</summary>
public static class Bind
{
    public static bool Not(bool value) => !value;

    public static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility Collapsed(bool value) => value ? Visibility.Collapsed : Visibility.Visible;
}
