using System;
using System.Globalization;
using Almatter.App.Models;
using Almatter.App.Services;

namespace Almatter.App.Tests;

public class NamedThemeTests
{
    [Fact]
    public void ASavedCremeBecomesMineral()
    {
        var settings = new AppSettings { NamedTheme = (AppNamedTheme)SettingsStore.RetiredCreme };
        SettingsStore.Upgrade(settings);
        Assert.Equal(AppNamedTheme.Mineral, settings.NamedTheme);
    }

    [Theory]
    [InlineData(AppNamedTheme.None)]
    [InlineData(AppNamedTheme.Nord)]
    [InlineData(AppNamedTheme.Graphite)]
    [InlineData(AppNamedTheme.Mineral)]
    public void OtherThemesAreLeftAlone(AppNamedTheme theme)
    {
        var settings = new AppSettings { NamedTheme = theme };
        SettingsStore.Upgrade(settings);
        Assert.Equal(theme, settings.NamedTheme);
    }

    [Fact]
    public void MineralIsOnOfferAndCremeIsNot()
    {
        Assert.NotNull(NamedThemes.Find(AppNamedTheme.Mineral));
        Assert.Null(NamedThemes.Find((AppNamedTheme)SettingsStore.RetiredCreme));
    }

    // Almatter's readability floor: 4,5:1 for text, accent included, on the
    // surfaces where each colour is drawn. Minéral is the one theme whose
    // sidebar is much darker than its conversation, so both are checked.
    [Theory]
    [InlineData("Text", "Window")]
    [InlineData("Secondary", "Window")]
    [InlineData("Dim", "Window")]
    [InlineData("Accent", "Window")]
    [InlineData("Text", "Panel")]
    [InlineData("Secondary", "Panel")]
    [InlineData("OnAccent", "Accent")]
    [InlineData("Danger", "Window")]
    [InlineData("SelectedInk", "SelectedRow")]
    public void MineralTextIsReadable(string fore, string back)
    {
        var p = NamedThemes.Find(AppNamedTheme.Mineral)!;
        Assert.True(Contrast(Pick(p, fore), Pick(p, back)) >= 4.5, $"{fore} on {back}");
    }

    private static string Pick(NamedPalette p, string name) => name switch
    {
        "Text" => p.Text,
        "Secondary" => p.Secondary,
        "Dim" => p.Dim,
        "Accent" => p.Accent,
        "OnAccent" => p.OnAccent,
        "Danger" => p.Danger,
        "Window" => p.Window,
        "Panel" => p.Panel,
        "SelectedRow" => p.SelectedRow!,
        "SelectedInk" => p.SelectedInk!,
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    private static double Contrast(string a, string b)
    {
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double Luminance(string hex)
    {
        double Channel(int i)
        {
            var c = int.Parse(hex.AsSpan(1 + 2 * i, 2), NumberStyles.HexNumber) / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(0) + 0.7152 * Channel(1) + 0.0722 * Channel(2);
    }
}
