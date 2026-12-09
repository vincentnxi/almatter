using System.IO;
using Almatter.App.Models;
using Almatter.App.Services;
using Almatter.App.ViewModels;
using SkiaSharp;
using Xunit;

namespace Almatter.App.Tests;

public class NotificationPictureTests
{
    private const int Size = 96;

    [Theory]
    [InlineData(false, "O", NotificationBadge.None)]
    [InlineData(false, "P", NotificationBadge.None)]
    [InlineData(false, null, NotificationBadge.None)]
    [InlineData(true, "O", NotificationBadge.Mention)]
    [InlineData(true, null, NotificationBadge.Mention)]
    [InlineData(false, "D", NotificationBadge.Private)]
    [InlineData(false, "G", NotificationBadge.Private)]
    [InlineData(true, "D", NotificationBadge.Private)]
    public void Private_conversations_get_the_bubble_flagged_messages_the_at(bool isMention, string? channelType, NotificationBadge expected) =>
        Assert.Equal(expected, MainViewModel.NotificationBadgeFor(isMention, channelType));

    [Fact]
    public void Without_a_photo_the_initials_circle_takes_its_colour()
    {
        using var bitmap = Draw(path: null, NotificationBadge.None);
        // Left of centre, clear of the letters.
        AssertColour(new SKColor(0x3E, 0x6D, 0xB0), bitmap.GetPixel(12, Size / 2));
        Assert.Equal(0, bitmap.GetPixel(1, 1).Alpha);
    }

    [Theory]
    [InlineData(NotificationBadge.Mention)]
    [InlineData(NotificationBadge.Private)]
    public void A_personal_one_carries_the_green_pastille_parted_by_a_clear_ring(NotificationBadge badge)
    {
        using var bitmap = Draw(path: null, badge);
        var radius = Size * 0.2f;
        var centre = Size - radius;

        // Inside the pastille, off the white symbol: green.
        AssertColour(RoundAvatar.BadgeGreen, bitmap.GetPixel((int)(centre - radius * 0.8f), (int)centre));
        // The ring between pastille and photo: see-through.
        Assert.Equal(0, bitmap.GetPixel((int)(centre - radius - Size * 0.02f), (int)centre).Alpha);
    }

    [Fact]
    public void An_ordinary_one_has_no_pastille()
    {
        using var bitmap = Draw(path: null, NotificationBadge.None);
        var radius = Size * 0.2f;
        var centre = Size - radius;
        Assert.NotEqual(RoundAvatar.BadgeGreen, bitmap.GetPixel((int)(centre - radius * 0.8f), (int)centre));
    }

    [Fact]
    public void An_unreadable_photo_falls_back_to_initials()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "not a picture");
            using var bitmap = Draw(path, NotificationBadge.None);
            AssertColour(new SKColor(0x3E, 0x6D, 0xB0), bitmap.GetPixel(12, Size / 2));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static SKBitmap Draw(string? path, NotificationBadge badge)
    {
        var png = RoundAvatar.NotificationPicture(path, "CD", "#3E6DB0", badge, Size);
        Assert.NotNull(png);
        var bitmap = SKBitmap.Decode(png);
        Assert.Equal(Size, bitmap.Width);
        return bitmap;
    }

    private static void AssertColour(SKColor expected, SKColor actual)
    {
        Assert.Equal(255, actual.Alpha);
        Assert.InRange(actual.Red, expected.Red - 2, expected.Red + 2);
        Assert.InRange(actual.Green, expected.Green - 2, expected.Green + 2);
        Assert.InRange(actual.Blue, expected.Blue - 2, expected.Blue + 2);
    }
}
