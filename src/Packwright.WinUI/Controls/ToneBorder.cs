using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Packwright.WinUI.Controls;

/// <summary>Border container whose background, border and optional left accent bar adapt to theme-reactive visual states.</summary>
public sealed partial class ToneBorder : ContentControl
{
    public static readonly DependencyProperty ToneProperty =
        DependencyProperty.Register(nameof(Tone), typeof(string), typeof(ToneBorder), new PropertyMetadata("Default", OnToneChanged));

    public ToneBorder()
    {
        DefaultStyleKey = typeof(ToneBorder);
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        IsTabStop = false;
        Loaded += (_, _) => ApplyTone();
    }

    public string Tone
    {
        get => (string)GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        ApplyTone();
    }

    private static void OnToneChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((ToneBorder)d).ApplyTone();

    private void ApplyTone() =>
        VisualStateManager.GoToState(this, string.IsNullOrEmpty(Tone) ? "Default" : Tone, false);
}
