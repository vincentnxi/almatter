using System;
using Almatter.App.Models;
using Almatter.App.Views;
using Avalonia.Media;

namespace Almatter.App.Tests;

public class SelectedRowEdgeTests
{
    private const string LightCatch = "inset 0 1 0 0 #CCFFFFFF";
    private const string FaintCatch = "inset 0 1 0 0 #14FFFFFF";
    private const string LightShade = "inset 0 1 0 0 #14101114";
    private const string DarkShade = "inset 0 1 0 0 #40000000";

    [Theory]
    // Sunk rows (darker than the sidebar) are shaded along the top...
    [InlineData(AppThemeMode.Light, AppNamedTheme.None, LightShade)]
    [InlineData(AppThemeMode.Light, AppNamedTheme.Salon, LightShade)]
    [InlineData(AppThemeMode.Dark, AppNamedTheme.Escale, DarkShade)]
    // ...raised ones catch light, and a dark sidebar in a light theme
    // (Graphite) gets the dark sidebar's faint catch, not the bright one.
    [InlineData(AppThemeMode.Light, AppNamedTheme.Papier, LightCatch)]
    [InlineData(AppThemeMode.Light, AppNamedTheme.Graphite, FaintCatch)]
    [InlineData(AppThemeMode.Dark, AppNamedTheme.Graphite, FaintCatch)]
    [InlineData(AppThemeMode.Light, AppNamedTheme.Sapin, FaintCatch)]
    [InlineData(AppThemeMode.Dark, AppNamedTheme.Sapin, FaintCatch)]
    [InlineData(AppThemeMode.Dark, AppNamedTheme.None, FaintCatch)]
    [InlineData(AppThemeMode.Dark, AppNamedTheme.Aube, FaintCatch)]
    [InlineData(AppThemeMode.Dark, AppNamedTheme.Automne, FaintCatch)]
    public void TopEdgeFollowsTheLight(AppThemeMode mode, AppNamedTheme named, string expectedTop)
    {
        var theme = ThemeDefinition.Resolve(mode, mode == AppThemeMode.Dark, named: named);
        var row = SidebarRow(theme);

        var edge = ThemeResources.SelectedRowEdge(theme, row);

        Assert.EndsWith(expectedTop, edge);
        Assert.Equal(2, BoxShadows.Parse(edge).Count);
    }

    // The row tint ColorTokens would give, worked out the same way without
    // touching its shared static state (other tests may run in parallel).
    private static Color SidebarRow(ThemeDefinition theme)
    {
        if (theme.Sidebar is { } sidebar)
        {
            return Color.Parse(sidebar.AccentSoft);
        }

        var accent = Color.Parse(theme.AccentHex);
        if (theme.HasGradientGround)
        {
            return Color.FromArgb(ColorTokens.GradientAccentSoftAlpha, accent.R, accent.G, accent.B);
        }

        var panel = Color.Parse(theme.BgPanel);
        return Color.FromRgb(Mix(accent.R, panel.R), Mix(accent.G, panel.G), Mix(accent.B, panel.B));

        static byte Mix(byte a, byte b) => (byte)Math.Round(a + (b - a) * 0.88);
    }
}
