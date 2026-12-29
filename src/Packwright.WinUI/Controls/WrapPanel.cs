using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Packwright.WinUI.Controls;

/// <summary>Arranges children horizontally and wraps to new lines when horizontal space runs out.</summary>
public sealed partial class WrapPanel : Panel
{
    public static readonly DependencyProperty HorizontalSpacingProperty =
        DependencyProperty.Register(nameof(HorizontalSpacing), typeof(double), typeof(WrapPanel), new PropertyMetadata(0.0, OnLayoutPropertyChanged));

    public static readonly DependencyProperty VerticalSpacingProperty =
        DependencyProperty.Register(nameof(VerticalSpacing), typeof(double), typeof(WrapPanel), new PropertyMetadata(0.0, OnLayoutPropertyChanged));

    public double HorizontalSpacing
    {
        get => (double)GetValue(HorizontalSpacingProperty);
        set => SetValue(HorizontalSpacingProperty, value);
    }

    public double VerticalSpacing
    {
        get => (double)GetValue(VerticalSpacingProperty);
        set => SetValue(VerticalSpacingProperty, value);
    }

    private static void OnLayoutPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is WrapPanel panel)
        {
            panel.InvalidateMeasure();
        }
    }

    private static double SafeSpacing(double spacing) => double.IsFinite(spacing) && spacing > 0 ? spacing : 0;

    protected override Size MeasureOverride(Size availableSize)
    {
        var maxWidth = Math.Max(0, availableSize.Width);
        var maxHeight = Math.Max(0, availableSize.Height);
        var hSpacing = SafeSpacing(HorizontalSpacing);
        var vSpacing = SafeSpacing(VerticalSpacing);

        double lineWidth = 0;
        double lineHeight = 0;
        double totalWidth = 0;
        double totalHeight = 0;

        foreach (var child in Children)
        {
            child.Measure(new Size(maxWidth, maxHeight));
            if (child.Visibility == Visibility.Collapsed)
            {
                continue;
            }

            var desired = child.DesiredSize;
            if (desired.Width <= 0 && desired.Height <= 0)
            {
                continue;
            }

            var step = lineWidth > 0 ? hSpacing + desired.Width : desired.Width;
            if (lineWidth > 0 && !double.IsInfinity(maxWidth) && lineWidth + step > maxWidth)
            {
                totalWidth = Math.Max(totalWidth, lineWidth);
                totalHeight += lineHeight + vSpacing;
                lineWidth = desired.Width;
                lineHeight = desired.Height;
            }
            else
            {
                lineWidth += step;
                lineHeight = Math.Max(lineHeight, desired.Height);
            }
        }

        totalWidth = Math.Max(totalWidth, lineWidth);
        totalHeight += lineHeight;
        return new Size(Math.Max(0, totalWidth), Math.Max(0, totalHeight));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var maxWidth = Math.Max(0, finalSize.Width);
        var hSpacing = SafeSpacing(HorizontalSpacing);
        var vSpacing = SafeSpacing(VerticalSpacing);

        double y = 0;
        var lineStart = 0;
        while (lineStart < Children.Count)
        {
            double lineWidth = 0;
            double lineHeight = 0;
            var lineEnd = lineStart;
            while (lineEnd < Children.Count)
            {
                var child = Children[lineEnd];
                if (child.Visibility == Visibility.Collapsed)
                {
                    lineEnd++;
                    continue;
                }

                var desired = child.DesiredSize;
                if (desired.Width <= 0 && desired.Height <= 0)
                {
                    lineEnd++;
                    continue;
                }

                var step = lineWidth > 0 ? hSpacing + desired.Width : desired.Width;
                if (lineWidth > 0 && lineWidth + step > maxWidth)
                {
                    break;
                }

                lineWidth += step;
                lineHeight = Math.Max(lineHeight, desired.Height);
                lineEnd++;
            }

            double x = 0;
            for (var i = lineStart; i < lineEnd; i++)
            {
                var child = Children[i];
                if (child.Visibility == Visibility.Collapsed)
                {
                    continue;
                }

                var desired = child.DesiredSize;
                if (desired.Width <= 0 && desired.Height <= 0)
                {
                    child.Arrange(new Rect(x, y, 0, Math.Max(0, lineHeight)));
                    continue;
                }

                if (x > 0)
                {
                    x += hSpacing;
                }

                var width = x == 0 && !double.IsInfinity(maxWidth) ? Math.Min(desired.Width, maxWidth) : desired.Width;
                child.Arrange(new Rect(x, y, Math.Max(0, width), Math.Max(0, lineHeight)));
                x += width;
            }

            if (lineHeight > 0)
            {
                y += lineHeight + vSpacing;
            }

            lineStart = lineEnd;
        }

        return finalSize;
    }
}
