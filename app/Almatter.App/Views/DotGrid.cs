using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Almatter.App.Views;

/// <summary>
/// The fine grid of dots behind the sidebar of a theme drawn in relief: it
/// starts at the sidebar's right edge and fades out towards the left.
///
/// Some two thousand dots, so they are worked out once into a picture and
/// only copied from then on. The picture is a little taller than needed and
/// grows by steps, so resizing the window doesn't rebuild it every frame.
/// </summary>
public sealed class DotGrid : Control
{
    public static readonly StyledProperty<Color> DotsProperty =
        AvaloniaProperty.Register<DotGrid, Color>(nameof(Dots));

    /// <summary>The dots' colour where they are strongest.</summary>
    public Color Dots
    {
        get => GetValue(DotsProperty);
        set => SetValue(DotsProperty, value);
    }

    private const double Pitch = 8;
    private const double Radius = 1.1;
    private const double Gap = 12;
    private const double WidestGrid = 176;
    private const double HeightStep = 256;

    private WriteableBitmap? _picture;
    private (Color Dots, double Scale, double Width, double Height) _drawnFor;

    static DotGrid()
    {
        AffectsRender<DotGrid>(DotsProperty);
        IsHitTestVisibleProperty.OverrideDefaultValue<DotGrid>(false);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _picture = null;
    }

    public override void Render(DrawingContext context)
    {
        // Whole rows and columns only: a dot is never cut in half.
        var width = Math.Floor(Math.Min(WidestGrid, Bounds.Width - 2 * Gap) / Pitch) * Pitch;
        var height = Math.Floor((Bounds.Height - 2 * Gap) / Pitch) * Pitch;
        if (Dots.A == 0 || width <= 0 || height <= 0)
        {
            return;
        }

        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var needed = (Dots, scale, width, Math.Ceiling(height / HeightStep) * HeightStep);
        if (_picture is null || _drawnFor != needed)
        {
            _picture = Draw(Dots, scale, width, needed.Item4);
            _drawnFor = needed;
        }
        context.DrawImage(_picture, new Rect(0, 0, width, height),
            new Rect(Bounds.Width - Gap - width, Gap, width, height));
    }

    private static WriteableBitmap Draw(Color dots, double scale, double width, double height)
    {
        var size = new PixelSize((int)Math.Round(width * scale), (int)Math.Round(height * scale));
        var picture = new WriteableBitmap(size, new Vector(96 * scale, 96 * scale), PixelFormat.Bgra8888, AlphaFormat.Premul);
        var row = new byte[size.Width * 4];
        using var target = picture.Lock();
        for (var y = 0; y < size.Height; y++)
        {
            var dy = (y + 0.5) / scale % Pitch - Pitch / 2;
            for (var x = 0; x < size.Width; x++)
            {
                var dipX = (x + 0.5) / scale;
                var dx = dipX % Pitch - Pitch / 2;
                // One pixel of softness around the dot, so it stays round.
                var cover = Math.Clamp((Radius - Math.Sqrt(dx * dx + dy * dy)) * scale + 0.5, 0, 1);
                var alpha = cover * Fade(1 - dipX / width) * dots.A / 255;
                row[x * 4] = (byte)Math.Round(dots.B * alpha);
                row[x * 4 + 1] = (byte)Math.Round(dots.G * alpha);
                row[x * 4 + 2] = (byte)Math.Round(dots.R * alpha);
                row[x * 4 + 3] = (byte)Math.Round(255 * alpha);
            }
            System.Runtime.InteropServices.Marshal.Copy(row, 0, target.Address + y * target.RowBytes, row.Length);
        }
        return picture;
    }

    /// <summary>1 at the right edge, 0.4 at 45 % of the way, 0 at the left.</summary>
    private static double Fade(double fromRight) =>
        fromRight < 0.45 ? 1 - fromRight / 0.45 * 0.6 : 0.4 * (1 - (fromRight - 0.45) / 0.55);
}
