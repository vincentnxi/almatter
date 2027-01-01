using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace Almatter.App.Views;

/// <summary>
/// The shadow a panel casts over what lies beside it, for a theme drawn in
/// relief: the sidebar's to its right, a header's below it.
///
/// Drawn as one-pixel solid strips that follow a blurred shadow's own curve,
/// not as a BoxShadow: on the CPU a blur as tall as the window would be
/// worked out again on every scroll (see GroundBackdrop). The strips also
/// run the whole length at the same strength, where a BoxShadow fades
/// towards its two ends.
/// </summary>
public sealed class EdgeShade : Control
{
    public static readonly StyledProperty<Color> ShadeProperty =
        AvaloniaProperty.Register<EdgeShade, Color>(nameof(Shade));

    public static readonly StyledProperty<bool> IsVerticalProperty =
        AvaloniaProperty.Register<EdgeShade, bool>(nameof(IsVertical));

    /// <summary>The shadow's colour, its alpha being the strength right against the panel.</summary>
    public Color Shade
    {
        get => GetValue(ShadeProperty);
        set => SetValue(ShadeProperty, value);
    }

    /// <summary>True along the sidebar (the shadow falls to the right), false under a header.</summary>
    public bool IsVertical
    {
        get => GetValue(IsVerticalProperty);
        set => SetValue(IsVerticalProperty, value);
    }

    private IBrush[]? _strips;

    static EdgeShade()
    {
        AffectsRender<EdgeShade>(ShadeProperty, IsVerticalProperty);
        AffectsMeasure<EdgeShade>(IsVerticalProperty);
        IsHitTestVisibleProperty.OverrideDefaultValue<EdgeShade>(false);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ShadeProperty || change.Property == IsVerticalProperty)
        {
            _strips = null;
        }
    }

    // The sidebar's shadow reaches further than a header's, in the same
    // proportion as it is stronger, so the two read as one light.
    private double Sigma => IsVertical ? 6 : 4.5;

    private int Extent => (int)Math.Ceiling(Sigma * 3);

    protected override Size MeasureOverride(Size availableSize) =>
        IsVertical ? new Size(Extent, 0) : new Size(0, Extent);

    public override void Render(DrawingContext context)
    {
        if (Shade.A == 0)
        {
            return;
        }
        _strips ??= BuildStrips(Shade, Sigma, Extent);
        for (var i = 0; i < _strips.Length; i++)
        {
            context.FillRectangle(_strips[i], IsVertical
                ? new Rect(i, 0, 1, Bounds.Height)
                : new Rect(0, i, Bounds.Width, 1));
        }
    }

    private static IBrush[] BuildStrips(Color shade, double sigma, int extent)
    {
        var strips = new IBrush[extent];
        for (var i = 0; i < extent; i++)
        {
            // A blurred edge is a bell curve summed up; the logistic curve
            // below stays within one percent of it.
            var distance = (i + 0.5) / sigma - 1.0 / 3;
            var strength = 1 / (1 + Math.Exp(1.702 * distance));
            strips[i] = new ImmutableSolidColorBrush(Color.FromArgb((byte)Math.Round(shade.A * strength), shade.R, shade.G, shade.B));
        }
        return strips;
    }
}
