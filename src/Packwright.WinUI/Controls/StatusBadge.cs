using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Packwright.WinUI.Controls;

/// <summary>Pill badge with theme-reactive semantic tones (Default, Accent, Success, Warning, Error).</summary>
public sealed partial class StatusBadge : Control
{
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.Register(nameof(Text), typeof(string), typeof(StatusBadge), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty ToneProperty =
        DependencyProperty.Register(nameof(Tone), typeof(string), typeof(StatusBadge), new PropertyMetadata("Default", OnToneChanged));

    public StatusBadge()
    {
        DefaultStyleKey = typeof(StatusBadge);
        IsTabStop = false;
        VerticalAlignment = VerticalAlignment.Center;
        Loaded += (_, _) => ApplyTone();
    }

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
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
        ((StatusBadge)d).ApplyTone();

    private void ApplyTone() =>
        VisualStateManager.GoToState(this, string.IsNullOrEmpty(Tone) ? "Default" : Tone, false);
}
