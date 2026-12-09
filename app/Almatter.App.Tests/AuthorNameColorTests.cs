using System;
using System.Collections.Generic;
using Almatter.App.Models;
using Almatter.App.ViewModels;
using Avalonia.Media;

namespace Almatter.App.Tests;

/// <summary>
/// Author names are tinted with their avatar colour. Whatever the theme,
/// mode or contrast setting, every tint must stay readable on the
/// conversation's ground, both ends of a gradient ground included.
/// </summary>
public class AuthorNameColorTests
{
    public static IEnumerable<object[]> Themes()
    {
        foreach (var named in Enum.GetValues<AppNamedTheme>())
        {
            foreach (var mode in new[] { AppThemeMode.Light, AppThemeMode.Dark })
            {
                foreach (var reduced in new[] { false, true })
                {
                    yield return [named, mode, reduced];
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(Themes))]
    public void EveryAuthorColourIsReadable(AppNamedTheme named, AppThemeMode mode, bool reducedContrast)
    {
        var theme = ThemeDefinition.Resolve(mode, systemPrefersDark: false, reducedContrast, AppAccent.Blue, named);
        var grounds = new List<string> { theme.BgApp };
        if (theme.GroundTopHex is { } top && theme.GroundBottomHex is { } bottom)
        {
            grounds.Add(top);
            grounds.Add(bottom);
        }

        foreach (var avatar in MainViewModel.AvatarPalette)
        {
            var name = ColorTokens.AuthorNameColor(theme, avatar);
            foreach (var ground in grounds)
            {
                var ratio = ColorTokens.Contrast(name, Color.Parse(ground));
                Assert.True(ratio >= 4.5, $"{avatar} → {name} on {ground}: {ratio:0.00}");
            }
        }
    }

    [Fact]
    public void AuthorsStayApartOnTheDefaultDarkTheme()
    {
        var theme = ThemeDefinition.Resolve(AppThemeMode.Dark, false);
        var seen = new HashSet<Color>();
        foreach (var avatar in MainViewModel.AvatarPalette)
        {
            Assert.True(seen.Add(ColorTokens.AuthorNameColor(theme, avatar)), $"{avatar} merged with another author colour");
        }
    }

    [Fact]
    public void NamesFallBackToTheTextColourWhenTheSettingIsOff()
    {
        try
        {
            ColorTokens.ColoredAuthorNames = false;
            Assert.Same(ColorTokens.TextPrimary, ColorTokens.AuthorName(MainViewModel.AvatarPalette[0]));
        }
        finally
        {
            ColorTokens.ColoredAuthorNames = true;
        }
    }

    [Fact]
    public void ContrastMatchesWcag()
    {
        Assert.Equal(21.0, ColorTokens.Contrast(Colors.Black, Colors.White), 1);
        Assert.Equal(1.0, ColorTokens.Contrast(Colors.White, Colors.White), 3);
    }
}
