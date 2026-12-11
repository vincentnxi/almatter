using Almatter.App.Services;
using SkiaSharp;
using Xunit;

namespace Almatter.App.Tests;

public class NotificationPayloadTests
{
    [Theory]
    [InlineData("plain text", "plain text")]
    [InlineData("<b>bold</b>", "&lt;b&gt;bold&lt;/b&gt;")]
    [InlineData("<a href=\"https://evil.example\">click</a>", "&lt;a href=\"https://evil.example\"&gt;click&lt;/a&gt;")]
    [InlineData("Tom & Jerry", "Tom &amp; Jerry")]
    [InlineData("&lt; already", "&amp;lt; already")]
    [InlineData("", "")]
    public void Markup_characters_show_as_typed(string text, string expected) =>
        Assert.Equal(expected, NotificationPayload.EscapeMarkup(text));

    [Fact]
    public void Pixels_come_out_as_rgba_rows()
    {
        // Two pixels: opaque pure red, then half-transparent pure blue.
        using var bitmap = new SKBitmap(new SKImageInfo(2, 1, SKColorType.Bgra8888, SKAlphaType.Premul));
        bitmap.SetPixel(0, 0, new SKColor(255, 0, 0, 255));
        bitmap.SetPixel(1, 0, new SKColor(0, 0, 255, 128));
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);

        var pixels = NotificationPayload.ToRgba(png.ToArray());

        Assert.NotNull(pixels);
        Assert.Equal(2, pixels.Value.Width);
        Assert.Equal(1, pixels.Value.Height);
        Assert.Equal(8, pixels.Value.Rgba.Length);
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, pixels.Value.Rgba[0..4]);
        // Not premultiplied: the blue stays full strength under alpha 128.
        Assert.Equal(0, pixels.Value.Rgba[4]);
        Assert.Equal(0, pixels.Value.Rgba[5]);
        Assert.InRange(pixels.Value.Rgba[6], 253, 255);
        Assert.Equal(128, pixels.Value.Rgba[7]);
    }

    [Fact]
    public void Bytes_that_are_no_picture_give_none() =>
        Assert.Null(NotificationPayload.ToRgba([1, 2, 3, 4]));
}
