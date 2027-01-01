using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Almatter.App.Views;

/// <summary>
/// A composer's caret that fades in and out in the theme's accent, instead
/// of Avalonia's on-and-off blink in the text colour. Only for a theme drawn
/// in relief, and never in performance mode: switched off, the box gets its
/// ordinary caret back.
///
/// The caret stays solid while typing or moving it, and fades once it rests.
/// Avalonia's own blinking is stopped and its caret brush's opacity moved
/// instead, by a timer that sleeps through the two still parts of the cycle.
/// </summary>
internal sealed class SoftCaret
{
    // One cycle, in milliseconds: solid, fading out, gone, fading in.
    private const double SolidUntil = 460, GoneFrom = 700, BackFrom = 950, Cycle = 1200;
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(40);

    private readonly TextBox _box;
    private readonly DispatcherTimer _timer = new();
    private SolidColorBrush? _brush;
    private long _since;

    public SoftCaret(TextBox box)
    {
        _box = box;
        _timer.Tick += (_, _) => Advance();
        box.GotFocus += (_, _) => Restart();
        box.LostFocus += (_, _) => _timer.Stop();
        box.DetachedFromVisualTree += (_, _) => _timer.Stop();
        box.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.CaretIndexProperty || e.Property == TextBox.TextProperty)
            {
                Restart();
            }
        };
    }

    /// <summary>Takes over the caret in this colour, or hands it back with null.</summary>
    public void Use(Color? colour)
    {
        _timer.Stop();
        if (colour is not { } c)
        {
            if (_brush is not null)
            {
                _brush = null;
                _box.ClearValue(TextBox.CaretBrushProperty);
                _box.ClearValue(TextBox.CaretBlinkIntervalProperty);
            }
            return;
        }
        _brush = new SolidColorBrush(c);
        _box.CaretBlinkInterval = TimeSpan.Zero;
        _box.CaretBrush = _brush;
        Restart();
    }

    private void Restart()
    {
        if (_brush is null || !_box.IsFocused)
        {
            return;
        }
        _since = Environment.TickCount64;
        _timer.Stop();
        Advance();
        _timer.Start();
    }

    private void Advance()
    {
        if (_brush is null)
        {
            _timer.Stop();
            return;
        }
        var at = (Environment.TickCount64 - _since) % Cycle;
        _brush.Opacity = OpacityAt(at);
        _timer.Interval = at < SolidUntil ? TimeSpan.FromMilliseconds(SolidUntil - at + 1)
            : at >= GoneFrom && at < BackFrom ? TimeSpan.FromMilliseconds(BackFrom - at + 1)
            : Step;
    }

    /// <summary>The caret's opacity at a point of the cycle, slow at both ends of each fade.</summary>
    internal static double OpacityAt(double at)
    {
        static double Smooth(double t) => t * t * (3 - 2 * t);
        return at < SolidUntil ? 1
            : at < GoneFrom ? 1 - Smooth((at - SolidUntil) / (GoneFrom - SolidUntil))
            : at < BackFrom ? 0
            : Smooth((at - BackFrom) / (Cycle - BackFrom));
    }
}
