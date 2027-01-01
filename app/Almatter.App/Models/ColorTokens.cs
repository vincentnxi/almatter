using System;
using System.Collections.Generic;
using Avalonia.Media;

namespace Almatter.App.Models;

/// <summary>
/// Small helper so items can carry a ready-to-bind color without XAML
/// converters. Every token here is mutable and app-wide — ApplyTheme
/// updates them on a theme change (including Windows flipping light/dark
/// underneath a "System" preference), and already-built items are told to
/// repaint (see each model's RefreshColors).
/// </summary>
public static class ColorTokens
{
    public static IBrush Solid(string hex) => new SolidColorBrush(Color.Parse(hex));

    /// <summary>The palette currently in force — the single source of truth every other token here is derived from.</summary>
    public static ThemeDefinition Theme { get; private set; } = ThemeDefinition.Light;

    public static IBrush Accent { get; private set; } = Solid(ThemeDefinition.Light.AccentHex);
    public static IBrush AccentSoft { get; private set; } = Solid("#D7E3F0");
    public static IBrush AccentInk { get; private set; } = Solid("#074581");

    /// <summary>
    /// The accent where it is text or an icon straight on the ground: links,
    /// mentions, "3 replies", the pin label. The accent itself, except on a
    /// palette whose accent is too pale for that (ThemeDefinition.AccentDeepHex).
    /// </summary>
    public static IBrush AccentText { get; private set; } = Solid(ThemeDefinition.Light.AccentHex);

    /// <summary>Behind selected text. AccentSoft itself on a light palette; a brighter blue on a dark one.</summary>
    public static IBrush TextSelection { get; private set; } = Solid("#D7E3F0");

    public static IBrush TextPrimary { get; private set; } = Solid(ThemeDefinition.Light.TextPrimary);
    public static IBrush TextSecondary { get; private set; } = Solid(ThemeDefinition.Light.TextSecondary);
    public static IBrush TextTertiary { get; private set; } = Solid(ThemeDefinition.Light.TextTertiary);
    public static IBrush CardBg { get; private set; } = Solid(ThemeDefinition.Light.CardBg);
    public static IBrush Divider { get; private set; } = Solid(ThemeDefinition.Light.Divider);

    /// <summary>The current theme's relief colours, or null on a theme that only changes colours.</summary>
    public static ReliefColors? Relief => Theme.Relief;

    /// <summary>The ground of the chosen row of a menu or a picker: the accent's tint, or a key's own colour on a theme drawn in relief.</summary>
    public static IBrush Picked => Theme.Relief is { } relief ? Solid(relief.Key) : AccentSoft;

    // The sidebar rows' colours: the ones above, except on a theme whose
    // sidebar has its own (ThemeDefinition.Sidebar, Graphite).
    public static IBrush SidebarAccentSoft { get; private set; } = AccentSoft;
    public static IBrush SidebarAccentInk { get; private set; } = AccentInk;
    public static IBrush SidebarTextPrimary { get; private set; } = TextPrimary;
    public static IBrush SidebarTextSecondary { get; private set; } = TextSecondary;

    /// <summary>
    /// Full palette swap. AccentSoft/AccentInk are lerped toward the
    /// palette's OWN panel/text colors rather than universal white/black:
    /// on the light palette that lands almost exactly where a white/black
    /// lerp would anyway, but on the dark one it's the difference between a
    /// readable, subtly-tinted selection (soft toward the dark panel, ink
    /// toward the light text) and a washed-out pale highlight with
    /// too-dark, illegible selected text.
    /// </summary>
    public static void ApplyTheme(ThemeDefinition theme)
    {
        Theme = theme;
        lock (AuthorNameCache)
        {
            AuthorNameCache.Clear();
        }

        var accentColor = Color.Parse(theme.AccentHex);
        Accent = new SolidColorBrush(accentColor);
        AccentSoft = new SolidColorBrush(Lerp(accentColor, Color.Parse(theme.BgPanel), 0.88));

        // An accent too faint to read as text on its own ground comes with
        // a deeper shade for that (Salon); every other
        // palette's accent reads as text as it is.
        AccentInk = theme.AccentDeepHex is { } deep
            ? Solid(deep)
            : new SolidColorBrush(Lerp(accentColor, Color.Parse(theme.TextPrimary), 0.35));
        AccentText = theme.AccentDeepHex is { } deepText ? Solid(deepText) : Accent;

        // AccentSoft is nearly the dark background itself, fine for a whole
        // row but too faint to show which words are selected. Stopping the
        // lerp about halfway keeps the blue visible and light text readable.
        TextSelection = theme.IsDark
            ? new SolidColorBrush(Lerp(accentColor, Color.Parse(theme.BgPanel), 0.55))
            : AccentSoft;

        TextPrimary = Solid(theme.TextPrimary);
        TextSecondary = Solid(theme.TextSecondary);
        TextTertiary = Solid(theme.TextTertiary);
        CardBg = Solid(theme.CardBg);
        Divider = Solid(theme.Divider);

        // Over a gradient, a solid selection or divider would be right at one
        // height of the window and a visible patch at another. See-through
        // ones pick up whatever is under them.
        if (theme.HasGradientGround)
        {
            AccentSoft = new SolidColorBrush(Color.FromArgb(GradientAccentSoftAlpha, accentColor.R, accentColor.G, accentColor.B));
            Divider = Solid(GradientDividerHex);
        }

        if (theme.Sidebar is { } sidebar)
        {
            SidebarAccentSoft = Solid(sidebar.AccentSoft);
            SidebarAccentInk = Solid(sidebar.AccentInk);
            SidebarTextPrimary = Solid(sidebar.TextPrimary);
            SidebarTextSecondary = Solid(sidebar.TextSecondary);
        }
        else
        {
            SidebarAccentSoft = AccentSoft;
            SidebarAccentInk = AccentInk;
            SidebarTextPrimary = TextPrimary;
            SidebarTextSecondary = TextSecondary;
        }
    }

    /// <summary>About 20 % of the accent: the selected-row tint on a gradient ground.</summary>
    public const byte GradientAccentSoftAlpha = 0x33;

    /// <summary>Lines and hover on a gradient ground: a thin white veil.</summary>
    public const string GradientDividerHex = "#17FFFFFF";
    public const string GradientHoverHex = "#14FFFFFF";

    /// <summary>The sidebar's darker veil over the gradient.</summary>
    public const string GradientSidebarVeilHex = "#2E000000";

    /// <summary>
    /// A theme's ground as a brush, for small swatches such as the theme
    /// menu's dots: the gradient when the theme has one (with a stop at 40 %,
    /// as GroundBackdrop draws it), otherwise plain BgApp. Not for the window
    /// itself: on the CPU a gradient brush that size is slow, see GroundBackdrop.
    /// </summary>
    public static IBrush Ground(ThemeDefinition theme)
    {
        if (theme.GroundTopHex is not { } top || theme.GroundBottomHex is not { } bottom)
        {
            return Solid(theme.BgApp);
        }
        return new LinearGradientBrush
        {
            StartPoint = new Avalonia.RelativePoint(0, 0, Avalonia.RelativeUnit.Relative),
            EndPoint = new Avalonia.RelativePoint(0, 1, Avalonia.RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.Parse(top), 0),
                new GradientStop(Color.Parse(ThemeDefinition.Mix(top, bottom, 0.6)), 0.4),
                new GradientStop(Color.Parse(bottom), 1),
            },
        };
    }

    /// <summary>Author-name brushes already worked out for the current theme, by avatar colour (there are only a handful).</summary>
    private static readonly Dictionary<string, IBrush> AuthorNameCache = [];

    /// <summary>The "Pseudos en couleur" setting: off, every name is in the text colour.</summary>
    public static bool ColoredAuthorNames { get; set; } = true;

    /// <summary>The least contrast an author's name keeps against the conversation's ground.</summary>
    public const double AuthorNameMinContrast = 5.0;

    /// <summary>
    /// An author's name, tinted with their avatar colour so each person reads
    /// apart at a glance. The avatar colour is moved toward the theme's text
    /// colour until it reads clearly on the conversation's ground (both ends
    /// of a gradient ground included): on a dark theme it starts as a soft
    /// tint (a quarter of the way to the text colour), on a light one
    /// it starts as the avatar colour itself.
    /// </summary>
    public static IBrush AuthorName(string avatarHex)
    {
        if (!ColoredAuthorNames)
        {
            return TextPrimary;
        }
        lock (AuthorNameCache)
        {
            if (!AuthorNameCache.TryGetValue(avatarHex, out var brush))
            {
                brush = new SolidColorBrush(AuthorNameColor(Theme, avatarHex));
                AuthorNameCache[avatarHex] = brush;
            }
            return brush;
        }
    }

    /// <summary>The colour behind <see cref="AuthorName"/>, for a given theme. Public for the tests.</summary>
    public static Color AuthorNameColor(ThemeDefinition theme, string avatarHex)
    {
        if (!Color.TryParse(avatarHex, out var avatar))
        {
            return Color.Parse(theme.TextPrimary);
        }
        var text = Color.Parse(theme.TextPrimary);
        var grounds = new List<Color> { Color.Parse(theme.BgApp) };
        if (theme.GroundTopHex is { } top && theme.GroundBottomHex is { } bottom)
        {
            grounds.Add(Color.Parse(top));
            grounds.Add(Color.Parse(bottom));
        }

        for (var amount = theme.IsDark ? 0.25 : 0.0; amount < 1.0; amount += 0.05)
        {
            var candidate = Lerp(avatar, text, amount);
            if (grounds.TrueForAll(ground => Contrast(candidate, ground) >= AuthorNameMinContrast))
            {
                return candidate;
            }
        }
        return text;
    }

    /// <summary>WCAG contrast ratio between two opaque colours (1 to 21).</summary>
    public static double Contrast(Color a, Color b)
    {
        static double Channel(byte value)
        {
            var v = value / 255.0;
            return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }
        static double Luminance(Color c) => 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        var la = Luminance(a);
        var lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static Color Lerp(Color from, Color to, double amount)
    {
        byte Mix(byte a, byte b) => (byte)(a + (b - a) * amount);
        return Color.FromRgb(Mix(from.R, to.R), Mix(from.G, to.G), Mix(from.B, to.B));
    }

    public static IBrush Presence(PresenceStatus status) => status switch
    {
        PresenceStatus.Online => Solid(Theme.PresenceOnlineHex),
        PresenceStatus.Away => Solid(Theme.PresenceAwayHex),
        PresenceStatus.DoNotDisturb => Solid(Theme.PresenceDndHex),
        _ => Solid(Theme.PresenceOfflineHex),
    };
}
