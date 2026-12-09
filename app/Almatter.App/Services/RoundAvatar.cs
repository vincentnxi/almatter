using System;
using Almatter.App.Models;
using SkiaSharp;

namespace Almatter.App.Services;

/// <summary>
/// A profile picture cut into a circle, as a PNG, for places outside the
/// window that can only take a finished image — a desktop notification.
/// Inside the window the circle is a clip on the brush instead.
///
/// Plain Skia, nothing OS-specific: whichever notifier a platform gets can
/// hand these bytes to its own notification system.
/// </summary>
internal static class RoundAvatar
{
    /// <summary>
    /// The badge's green. White on it is 4.6:1, and it reads as green on both
    /// the light and the dark notification background.
    /// </summary>
    internal static readonly SKColor BadgeGreen = new(0x23, 0x86, 0x4A);

    /// <summary>
    /// The picture a desktop notification shows: the person's photo when
    /// <paramref name="path"/> can be read, else their initials on a circle of
    /// <paramref name="colorHex"/>, as in the app. A <paramref name="badge"/>
    /// adds a green pastille in the bottom-right corner — "@" for a mention,
    /// a speech bubble for a private message — so a message aimed at the
    /// user stands out: no notification system lets an app colour the
    /// notification itself. Null only if Skia can't encode the PNG.
    /// </summary>
    public static byte[]? NotificationPicture(string? path, string initials, string colorHex, NotificationBadge badge, int size)
    {
        using var source = path is null ? null : Decode(path);
        return Render(size, canvas =>
        {
            if (source is not null)
            {
                DrawPicture(canvas, source, size);
            }
            else
            {
                DrawInitials(canvas, initials, colorHex, size);
            }
            if (badge != NotificationBadge.None)
            {
                DrawBadge(canvas, badge, size);
            }
        });
    }

    private static SKImage? Decode(string path)
    {
        // The picture is decoded whole below, and its dimensions are whatever
        // the file declares — the same limit as every other picture the app
        // decodes (see CardImageDecoder).
        using (var codec = SKCodec.Create(path))
        {
            if (codec is null || (long)codec.Info.Width * codec.Info.Height > ViewModels.CardImageDecoder.MaxDecodedPixels)
            {
                return null;
            }
        }
        return SKImage.FromEncodedData(path);
    }

    private static byte[]? Render(int size, Action<SKCanvas> draw)
    {
        using var surface = SKSurface.Create(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        draw(canvas);

        using var snapshot = surface.Snapshot();
        using var png = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        return png?.ToArray();
    }

    private static void DrawPicture(SKCanvas canvas, SKImage source, int size)
    {
        canvas.Save();
        using var circle = new SKPath();
        circle.AddCircle(size / 2f, size / 2f, size / 2f);
        canvas.ClipPath(circle, antialias: true);

        // Square pictures are the norm, but crop the middle of anything else
        // rather than squash it.
        var side = Math.Min(source.Width, source.Height);
        var from = SKRect.Create((source.Width - side) / 2f, (source.Height - side) / 2f, side, side);
        canvas.DrawImage(source, from, SKRect.Create(size, size), new SKSamplingOptions(SKCubicResampler.Mitchell));
        canvas.Restore();
    }

    private static void DrawInitials(SKCanvas canvas, string initials, string colorHex, int size)
    {
        if (!SKColor.TryParse(colorHex, out var color))
        {
            color = new SKColor(0x4A, 0x6F, 0xA5);
        }
        using var fill = new SKPaint { Color = color, IsAntialias = true };
        canvas.DrawCircle(size / 2f, size / 2f, size / 2f, fill);

        // Initials are two letters; a name from the server is not trusted to
        // keep them short.
        var label = initials.Trim();
        if (label.Length > 2)
        {
            label = Models.TextTruncation.Head(label, 2);
        }
        if (label.Length == 0)
        {
            return;
        }
        DrawCentredText(canvas, label, size / 2f, size / 2f, size * 0.36f, SKColors.White);
    }

    private static void DrawBadge(SKCanvas canvas, NotificationBadge badge, int size)
    {
        var radius = size * 0.2f;
        var gap = size * 0.04f;
        var cx = size - radius;
        var cy = size - radius;

        // A transparent ring around the pastille parts it from the photo with
        // whatever the notification's own background is, light or dark.
        using (var clear = new SKPaint { BlendMode = SKBlendMode.Clear, IsAntialias = true })
        {
            canvas.DrawCircle(cx, cy, radius + gap, clear);
        }
        using (var green = new SKPaint { Color = BadgeGreen, IsAntialias = true })
        {
            canvas.DrawCircle(cx, cy, radius, green);
        }

        if (badge == NotificationBadge.Mention)
        {
            DrawCentredText(canvas, "@", cx, cy, radius * 1.3f, SKColors.White);
            return;
        }

        // A speech bubble: a rounded body with a tail at its bottom left.
        var w = radius * 1.1f;
        var h = radius * 0.8f;
        var left = cx - w / 2f;
        var top = cy - h / 2f - radius * 0.08f;
        using var bubble = new SKPath();
        bubble.AddRoundRect(SKRect.Create(left, top, w, h), h * 0.3f, h * 0.3f);
        bubble.MoveTo(left + w * 0.22f, top + h - 1);
        bubble.LineTo(left + w * 0.22f, top + h + radius * 0.32f);
        bubble.LineTo(left + w * 0.5f, top + h - 1);
        bubble.Close();
        using var white = new SKPaint { Color = SKColors.White, IsAntialias = true };
        canvas.DrawPath(bubble, white);
    }

    private static void DrawCentredText(SKCanvas canvas, string text, float cx, float cy, float textSize, SKColor color)
    {
        using var typeface = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold) ?? SKTypeface.Default;
        using var font = new SKFont(typeface, textSize) { Edging = SKFontEdging.Antialias };
        using var paint = new SKPaint { Color = color, IsAntialias = true };
        // Centre on the glyphs' own box, not the font's line height, so "@"
        // and capitals both sit in the middle.
        font.MeasureText(text, out var bounds, paint);
        canvas.DrawText(text, cx, cy - bounds.MidY, SKTextAlign.Center, font, paint);
    }
}
