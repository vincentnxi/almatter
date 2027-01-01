using System;
using System.Globalization;
using Almatter.App.Models;
using Almatter.App.Services;

namespace Almatter.App.Tests;

public class NamedThemeTests
{
    [Fact]
    public void ASavedCremeBecomesPapier()
    {
        var settings = new AppSettings { NamedTheme = (AppNamedTheme)SettingsStore.RetiredCreme };
        SettingsStore.Upgrade(settings);
        Assert.Equal(AppNamedTheme.Papier, settings.NamedTheme);
    }

    [Theory]
    [InlineData(AppNamedTheme.None)]
    [InlineData(AppNamedTheme.Nord)]
    [InlineData(AppNamedTheme.Graphite)]
    [InlineData(AppNamedTheme.Papier)]
    public void OtherThemesAreLeftAlone(AppNamedTheme theme)
    {
        var settings = new AppSettings { NamedTheme = theme };
        SettingsStore.Upgrade(settings);
        Assert.Equal(theme, settings.NamedTheme);
    }

    [Fact]
    public void PapierIsOnOfferAndCremeIsNot()
    {
        Assert.NotNull(NamedThemes.Find(AppNamedTheme.Papier));
        Assert.Null(NamedThemes.Find((AppNamedTheme)SettingsStore.RetiredCreme));
    }

    // Almatter's readability floor: 4,5:1 for text, accent included, on the
    // surfaces where each colour is drawn. Papier is the one theme whose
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
    public void PapierTextIsReadable(string fore, string back)
    {
        var p = NamedThemes.Find(AppNamedTheme.Papier)!;
        Assert.True(Contrast(Pick(p, fore), Pick(p, back)) >= 4.5, $"{fore} on {back}");
    }

    [Theory]
    [InlineData(AppThemeMode.Light, false)]
    [InlineData(AppThemeMode.Dark, true)]
    public void GraphiteFollowsTheMode(AppThemeMode mode, bool expectDark)
    {
        var theme = ThemeDefinition.Resolve(mode, systemPrefersDark: !expectDark, named: AppNamedTheme.Graphite);
        Assert.Equal(expectDark, theme.IsDark);
        Assert.Equal("#BC3F3A", theme.AccentHex);
    }

    // Dark Graphite, with and without reduced contrast: every text colour on
    // every ground it is drawn on, the sidebar's included.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DarkGraphiteTextIsReadable(bool reducedContrast)
    {
        var t = ThemeDefinition.Resolve(AppThemeMode.Dark, true, reducedContrast, named: AppNamedTheme.Graphite);
        var s = t.Sidebar!;
        (string Fore, string Back, string What)[] pairs =
        [
            (t.TextPrimary, t.BgApp, "text"),
            (t.TextSecondary, t.BgApp, "secondary"),
            (t.TextTertiary, t.BgApp, "tertiary"),
            (t.TextTertiary, t.BgRail, "tertiary in the composer"),
            (t.AccentDeepHex!, t.BgApp, "red text"),
            (t.AccentDeepHex!, t.CardBg, "red text on a card"),
            (t.DangerHex, t.BgApp, "danger"),
            (t.OnAccentHex, t.AccentHex, "on the red"),
            (s.TextPrimary, s.Bg, "sidebar text"),
            (s.TextSecondary, s.Bg, "sidebar secondary"),
            (s.TextTertiary, s.Bg, "sidebar tertiary"),
            (s.TextTertiary, s.Rail, "search placeholder"),
            (s.TextTertiary, s.Hover, "tertiary on a hovered row"),
            (t.AccentDeepHex!, s.Bg, "red text on the sidebar"),
            (s.AccentInk, s.AccentSoft, "selected row"),
        ];
        foreach (var (fore, back, what) in pairs)
        {
            Assert.True(Contrast(fore, back) >= 4.5, $"{what}: {Contrast(fore, back):0.00}:1");
        }
    }

    [Theory]
    [InlineData(AppThemeMode.Light, false, "#C27645")]
    [InlineData(AppThemeMode.Dark, true, "#C98A5B")]
    public void SapinFollowsTheMode(AppThemeMode mode, bool expectDark, string copper)
    {
        var theme = ThemeDefinition.Resolve(mode, systemPrefersDark: !expectDark, named: AppNamedTheme.Sapin);
        Assert.Equal(expectDark, theme.IsDark);
        Assert.Equal(copper, theme.AccentHex);
        // Not a fixed palette: the settings panel keeps the mode and contrast rows.
        Assert.Null(NamedThemes.Find(AppNamedTheme.Sapin));
    }

    // Sapin in both modes, with and without reduced contrast: every text
    // colour on every ground it is drawn on, the sidebar's included. The
    // copper fill is no text, but badges and the Send button must still
    // stand off the ground they sit on (3:1) and carry readable ink.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SapinTextIsReadable(bool dark, bool reducedContrast)
    {
        var t = ThemeDefinition.Resolve(dark ? AppThemeMode.Dark : AppThemeMode.Light, dark, reducedContrast, named: AppNamedTheme.Sapin);
        var s = t.Sidebar!;
        (string Fore, string Back, string What, double Floor)[] pairs =
        [
            (t.TextPrimary, t.BgApp, "text", 4.5),
            (t.TextSecondary, t.BgApp, "secondary", 4.5),
            (t.TextTertiary, t.BgApp, "tertiary", 4.5),
            (t.TextTertiary, t.BgRail, "tertiary in the composer", 4.5),
            (t.TextTertiary, t.CardBg, "tertiary on a card", 4.5),
            (t.AccentDeepHex!, t.BgApp, "copper text", 4.5),
            (t.AccentDeepHex!, t.BgRail, "copper text in the composer", 4.5),
            (t.AccentDeepHex!, t.CardBg, "copper text on a card", 4.5),
            (t.DangerHex, t.BgApp, "danger", 4.5),
            (t.OnAccentHex, t.AccentHex, "ink on the copper", 4.5),
            (s.TextPrimary, s.Bg, "sidebar text", 4.5),
            (s.TextSecondary, s.Bg, "sidebar secondary", 4.5),
            (s.TextTertiary, s.Bg, "sidebar tertiary", 4.5),
            (s.TextTertiary, s.Rail, "search placeholder", 4.5),
            (s.TextTertiary, s.Hover, "tertiary on a hovered row", 4.5),
            (s.AccentInk, s.AccentSoft, "selected row", 4.5),
            (t.AccentHex, s.Bg, "badge on the sidebar", 3),
            (t.AccentHex, t.BgApp, "Send button on the conversation", 3),
        ];
        foreach (var (fore, back, what, floor) in pairs)
        {
            Assert.True(Contrast(fore, back) >= floor, $"{what}: {Contrast(fore, back):0.00}:1");
        }
    }

    [Theory]
    [InlineData(AppThemeMode.Light, false)]
    [InlineData(AppThemeMode.Dark, true)]
    public void CadranFollowsTheMode(AppThemeMode mode, bool expectDark)
    {
        var theme = ThemeDefinition.Resolve(mode, systemPrefersDark: !expectDark, named: AppNamedTheme.Cadran);
        Assert.Equal(expectDark, theme.IsDark);
        Assert.Equal("#BC3F3A", theme.AccentHex);
        Assert.Null(NamedThemes.Find(AppNamedTheme.Cadran));
    }

    // Cadran is the only theme that changes shapes, and reduced contrast
    // must not lose them on the way.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyCadranIsInRelief(bool reducedContrast)
    {
        foreach (var named in Enum.GetValues<AppNamedTheme>())
        {
            var theme = ThemeDefinition.Resolve(AppThemeMode.Dark, true, reducedContrast, named: named);
            Assert.Equal(named == AppNamedTheme.Cadran, theme.Relief is not null);
        }
    }

    // Cadran in both modes, with and without reduced contrast: every text
    // colour on every ground it is drawn on, the keys included.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void CadranTextIsReadable(bool dark, bool reducedContrast)
    {
        var t = ThemeDefinition.Resolve(dark ? AppThemeMode.Dark : AppThemeMode.Light, dark, reducedContrast, named: AppNamedTheme.Cadran);
        var s = t.Sidebar!;
        var r = t.Relief!;
        var mention = Over(r.Mention, t.BgApp);
        (string Fore, string Back, string What, double Floor)[] pairs =
        [
            (t.TextPrimary, t.BgApp, "text", 4.5),
            (t.TextPrimary, t.BgRail, "text in the composer", 4.5),
            (t.TextPrimary, mention, "text of a mention", 4.5),
            (t.TextPrimary, r.Header, "channel name", 4.5),
            (t.TextSecondary, t.BgApp, "secondary", 4.5),
            (t.TextSecondary, t.BgRail, "tools", 4.5),
            (t.TextSecondary, r.Header, "secondary in the header", 4.5),
            (t.TextSecondary, r.Key, "reaction count", 4.5),
            (r.LatchedInk, r.Latched, "own reaction count", 4.5),
            (t.TextTertiary, t.BgApp, "tertiary", 4.5),
            (t.TextTertiary, t.BgRail, "tertiary in the composer", 4.5),
            (t.TextTertiary, t.CardBg, "tertiary on a card", 4.5),
            (t.TextTertiary, mention, "time of a mention", 4.5),
            (t.TextTertiary, r.Header, "tertiary in the header", 4.5),
            (t.AccentDeepHex!, t.BgApp, "red text", 4.5),
            (t.AccentDeepHex!, t.BgRail, "red text in the composer", 4.5),
            (t.AccentDeepHex!, t.CardBg, "red text on a card", 4.5),
            (t.AccentDeepHex!, mention, "red text on a mention", 4.5),
            (t.DangerHex, t.BgApp, "danger", 4.5),
            (t.OnAccentHex, t.AccentHex, "on the red", 4.5),
            (s.TextPrimary, s.Bg, "sidebar text", 4.5),
            (s.TextSecondary, s.Bg, "sidebar secondary", 4.5),
            (s.TextSecondary, s.Hover, "secondary on a key", 4.5),
            (s.TextTertiary, s.Bg, "sidebar tertiary", 4.5),
            (s.TextTertiary, s.Rail, "search placeholder", 4.5),
            (s.TextTertiary, s.Hover, "tertiary on a key", 4.5),
            (s.AccentInk, s.AccentSoft, "selected row", 4.5),
            (t.TextPrimary, r.Plate, "menu row", 4.5),
            (t.TextTertiary, r.Plate, "tertiary in a menu", 4.5),
            (t.DangerHex, r.Plate, "danger in a menu", 4.5),
            (t.TextPrimary, r.Key, "key label", 4.5),
            (t.AccentDeepHex!, r.Key, "chosen key", 4.5),
            (s.TextTertiary, r.SidebarPlate, "sidebar menu title", 4.5),
            (s.TextPrimary, r.SidebarPlateKey, "sidebar menu row", 4.5),
            (r.SidebarDanger, r.SidebarPlate, "danger in the sidebar's menu", 4.5),
            (r.SidebarDanger, r.SidebarPlateKey, "danger under the pointer", 4.5),
            (r.SendInk, r.SendTop, "Send arrow", 3),
            (r.SendInk, r.SendBottom, "Send arrow", 3),
        ];
        foreach (var (fore, back, what, floor) in pairs)
        {
            Assert.True(Contrast(fore, back) >= floor, $"{what}: {Contrast(fore, back):0.00}:1");
        }
    }

    // Automne with each of its three accents: every text colour on every
    // ground it is drawn on, as ThemeDefinition and its sidebar resolve them.
    [Theory]
    [InlineData(AutumnAccent.Rouille)]
    [InlineData(AutumnAccent.Or)]
    [InlineData(AutumnAccent.Mousse)]
    public void AutomneTextIsReadable(AutumnAccent accent)
    {
        var t = ThemeDefinition.Resolve(AppThemeMode.Light, false, named: AppNamedTheme.Automne, autumnAccent: accent);
        var s = t.Sidebar!;
        var link = t.AccentDeepHex ?? t.AccentHex;
        (string Fore, string Back, string What)[] pairs =
        [
            (t.TextPrimary, t.BgApp, "text"),
            (t.TextSecondary, t.BgApp, "secondary"),
            (t.TextTertiary, t.BgApp, "tertiary"),
            (t.TextTertiary, t.BgRail, "tertiary in the composer"),
            (t.TextTertiary, t.CardBg, "tertiary on a card"),
            (link, t.BgApp, "links"),
            (link, t.BgRail, "links in the composer"),
            (link, t.CardBg, "links on a card"),
            (t.OnAccentHex, t.AccentHex, "on the accent"),
            (t.DangerHex, t.BgApp, "danger"),
            (s.TextPrimary, s.Bg, "sidebar text"),
            (s.TextSecondary, s.Bg, "sidebar secondary"),
            (s.TextTertiary, s.Bg, "sidebar tertiary"),
            (s.TextTertiary, s.Hover, "tertiary on a hovered row"),
            (s.AccentInk, s.AccentSoft, "selected row"),
        ];
        foreach (var (fore, back, what) in pairs)
        {
            Assert.True(Contrast(fore, back) >= 4.5, $"{accent}, {what}: {Contrast(fore, back):0.00}:1");
        }
        Assert.True(t.IsDark);
    }

    [Fact]
    public void AutomneTakesTheChosenAccentAndOnlyAutomneDoes()
    {
        var gold = ThemeDefinition.Resolve(AppThemeMode.Dark, true, named: AppNamedTheme.Automne, autumnAccent: AutumnAccent.Or);
        Assert.Equal("#C9A554", gold.AccentHex);
        var rust = ThemeDefinition.Resolve(AppThemeMode.Dark, true, named: AppNamedTheme.Automne);
        Assert.Equal("#BB7744", rust.AccentHex);
        var nord = ThemeDefinition.Resolve(AppThemeMode.Dark, true, named: AppNamedTheme.Nord, autumnAccent: AutumnAccent.Mousse);
        Assert.Equal("#81a1c1", nord.AccentHex);
    }

    [Fact]
    public void AnUnknownAutumnAccentFallsBackToRust()
    {
        var settings = new AppSettings { AutumnAccent = (AutumnAccent)99 };
        SettingsStore.Upgrade(settings);
        Assert.Equal(AutumnAccent.Rouille, settings.AutumnAccent);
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

    /// <summary>A "#AARRGGBB" tint laid over an opaque ground.</summary>
    private static string Over(string tint, string ground)
    {
        int Byte(string hex, int at) => int.Parse(hex.AsSpan(at, 2), NumberStyles.HexNumber);
        var alpha = Byte(tint, 1) / 255.0;
        int Channel(int i) => (int)Math.Round(Byte(tint, 3 + 2 * i) * alpha + Byte(ground, 1 + 2 * i) * (1 - alpha));
        return $"#{Channel(0):X2}{Channel(1):X2}{Channel(2):X2}";
    }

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
