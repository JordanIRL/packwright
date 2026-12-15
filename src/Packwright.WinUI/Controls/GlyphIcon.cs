using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Packwright.WinUI.Services;

namespace Packwright.WinUI.Controls;

/// <summary>FontIcon that maps a semantic icon key and uses theme-aware VisualState foreground tones.</summary>
public sealed partial class GlyphIcon : Control
{
    public static readonly DependencyProperty IconKeyProperty =
        DependencyProperty.Register(nameof(IconKey), typeof(string), typeof(GlyphIcon), new PropertyMetadata(string.Empty, OnIconKeyChanged));

    public static readonly DependencyProperty GlyphSizeProperty =
        DependencyProperty.Register(nameof(GlyphSize), typeof(double), typeof(GlyphIcon), new PropertyMetadata(16.0));

    public static readonly DependencyProperty ToneProperty =
        DependencyProperty.Register(nameof(Tone), typeof(string), typeof(GlyphIcon), new PropertyMetadata("Default", OnToneChanged));

    public static readonly DependencyProperty GlyphProperty =
        DependencyProperty.Register(nameof(Glyph), typeof(string), typeof(GlyphIcon), new PropertyMetadata(Icons.Glyph(string.Empty)));

    public GlyphIcon()
    {
        DefaultStyleKey = typeof(GlyphIcon);
        IsTabStop = false;
        Loaded += (_, _) => ApplyVisualStates();
        IsEnabledChanged += (_, _) => ApplyEnabledState();
    }

    public string IconKey
    {
        get => (string)GetValue(IconKeyProperty);
        set => SetValue(IconKeyProperty, value);
    }

    public double GlyphSize
    {
        get => (double)GetValue(GlyphSizeProperty);
        set => SetValue(GlyphSizeProperty, value);
    }

    public string Tone
    {
        get => (string)GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }

    public string Glyph
    {
        get => (string)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        ApplyVisualStates();
    }

    private static void OnIconKeyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var icon = (GlyphIcon)d;
        icon.Glyph = Icons.Glyph(icon.IconKey);
    }

    private static void OnToneChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((GlyphIcon)d).ApplyTone();

    private void ApplyVisualStates()
    {
        ApplyTone();
        ApplyEnabledState();
    }

    private void ApplyTone() =>
        VisualStateManager.GoToState(this, string.IsNullOrEmpty(Tone) ? "Default" : Tone, false);

    private void ApplyEnabledState() =>
        VisualStateManager.GoToState(this, IsEnabled ? "Normal" : "Disabled", false);
}
