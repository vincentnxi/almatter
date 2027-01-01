using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Almatter.App.Models;

namespace Almatter.App.Views;

/// <summary>
/// The small red lamp at the right of the selected channel, on a theme drawn
/// in relief: a dish that slopes down gently, the bulb at the bottom, and a
/// faint glow on the walls. Hidden on every other theme (ReliefStyles.axaml
/// is what shows it).
/// </summary>
public sealed class SelectionLamp : Control
{
    public static readonly StyledProperty<ThemeDefinition?> PaletteProperty =
        AvaloniaProperty.Register<SelectionLamp, ThemeDefinition?>(nameof(Palette));

    /// <summary>Bound to the "GroundTheme" resource that ThemeResources.Apply sets.</summary>
    public ThemeDefinition? Palette
    {
        get => GetValue(PaletteProperty);
        set => SetValue(PaletteProperty, value);
    }

    private const double Side = 20;
    private const double DishRadius = 9;
    private const double BulbRadius = 4.5;
    private static readonly Point Centre = new(Side / 2, Side / 2);

    // Shade falling on the bulb from the dish's upper edge.
    private static readonly BoxShadows BulbShade = BoxShadows.Parse("inset 0 1.5 2 0 #803A0504");
    private static readonly IBrush Bulb = Radial(new Point(Side / 2, Side / 2 + 1.1), 7.2,
        (0, "#FFD2C8"), (0.46, "#E8574D"), (1, "#B2352F"));
    private static readonly IBrush DishMask = Radial(Centre, DishRadius,
        (0, "#FF000000"), (0.68, "#FF000000"), (0.79, "#99000000"), (0.99, "#00000000"));

    static SelectionLamp()
    {
        AffectsRender<SelectionLamp>(PaletteProperty);
        IsHitTestVisibleProperty.OverrideDefaultValue<SelectionLamp>(false);
    }

    protected override Size MeasureOverride(Size availableSize) => new(Side, Side);

    public override void Render(DrawingContext context)
    {
        if (Palette?.Relief is not { } relief)
        {
            return;
        }

        var dish = new Rect(Centre.X - DishRadius, Centre.Y - DishRadius, 2 * DishRadius, 2 * DishRadius);
        using (context.PushOpacityMask(DishMask, dish))
        {
            context.DrawEllipse(new LinearGradientBrush
            {
                StartPoint = RelativePoint.TopLeft,
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse(relief.LampDish), 0),
                    new GradientStop(Colors.Transparent, 0.52),
                    new GradientStop(Color.Parse(relief.LampLip), 1),
                },
            }, null, Centre, DishRadius, DishRadius);
        }

        var bulb = new Rect(Centre.X - BulbRadius, Centre.Y - BulbRadius, 2 * BulbRadius, 2 * BulbRadius);
        context.DrawRectangle(Bulb, null, bulb, BulbRadius, BulbRadius, BulbShade);

        var glow = Color.Parse(relief.LampGlow);
        context.DrawEllipse(Radial(Centre, Side / 2, (0, relief.LampGlow), (0.48, relief.LampGlow),
            (1, $"#00{glow.R:X2}{glow.G:X2}{glow.B:X2}")), null, Centre, Side / 2, Side / 2);
    }

    private static RadialGradientBrush Radial(Point centre, double radius, params (double At, string Colour)[] stops)
    {
        var brush = new RadialGradientBrush
        {
            Center = new RelativePoint(centre, RelativeUnit.Absolute),
            GradientOrigin = new RelativePoint(centre, RelativeUnit.Absolute),
            RadiusX = new RelativeScalar(radius, RelativeUnit.Absolute),
            RadiusY = new RelativeScalar(radius, RelativeUnit.Absolute),
        };
        foreach (var (at, colour) in stops)
        {
            brush.GradientStops.Add(new GradientStop(Color.Parse(colour), at));
        }
        return brush;
    }
}
