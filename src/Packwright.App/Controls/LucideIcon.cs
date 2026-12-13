using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace Packwright.App.Controls;

/// <summary>Draws a stroke icon defined on a 24 x 24 grid, coloured with the inherited foreground.</summary>
public sealed class LucideIcon : Control
{
    public static readonly StyledProperty<Geometry?> DataProperty =
        AvaloniaProperty.Register<LucideIcon, Geometry?>(nameof(Data));

    public static readonly StyledProperty<string?> NameKeyProperty =
        AvaloniaProperty.Register<LucideIcon, string?>(nameof(NameKey));

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<LucideIcon>();

    public static readonly StyledProperty<double> StrokeWidthProperty =
        AvaloniaProperty.Register<LucideIcon, double>(nameof(StrokeWidth), 2.0);

    static LucideIcon()
    {
        AffectsRender<LucideIcon>(DataProperty, NameKeyProperty, ForegroundProperty, StrokeWidthProperty);
        WidthProperty.OverrideDefaultValue<LucideIcon>(16);
        HeightProperty.OverrideDefaultValue<LucideIcon>(16);
    }

    public Geometry? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    /// <summary>The icon name, looked up as the resource "Icon.{name}".</summary>
    public string? NameKey
    {
        get => GetValue(NameKeyProperty);
        set => SetValue(NameKeyProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public double StrokeWidth
    {
        get => GetValue(StrokeWidthProperty);
        set => SetValue(StrokeWidthProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var geometry = Data;
        if (geometry is null && NameKey is { Length: > 0 } key && this.TryFindResource("Icon." + key, ActualThemeVariant, out var found))
        {
            geometry = found as Geometry;
        }

        if (geometry is null || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            return;
        }

        var scale = Math.Min(Bounds.Width, Bounds.Height) / 24.0;
        var offsetX = (Bounds.Width - (24 * scale)) / 2;
        var offsetY = (Bounds.Height - (24 * scale)) / 2;
        var pen = new Pen(Foreground ?? Brushes.Gray, StrokeWidth, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(offsetX, offsetY)))
        {
            context.DrawGeometry(null, pen, geometry);
        }
    }
}
