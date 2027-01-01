using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Almatter.App.Models;

namespace Almatter.App.Views;

/// <summary>
/// Pushes the active palette into a window's resource dictionary, where
/// DynamicResource references pick it up live. Shared by every window so
/// the login screen, the settings and the main window can never drift apart.
///
/// Only colours vary from one theme to the next: every theme keeps
/// Almatter's own layout, shapes and fonts, which are written into the
/// windows' XAML. Cadran alone is also drawn in relief, in the main and the
/// settings windows (ApplyRelief and ReliefStyles.axaml).
/// </summary>
internal static class ThemeResources
{
    /// <summary>The channel header's height: the drag band, with the window's buttons centred on it, when there is no title bar.</summary>
    public const double HeaderTitleBarHeight = 52;

    /// <summary>
    /// Fluent's scroll bars sit thin and grow, animated, under the pointer.
    /// In performance mode they stay at full size instead, so nothing moves.
    /// The ":is(ScrollViewer)" style in App.axaml reads this resource:
    /// false pins the bars; UnsetValue makes the style set nothing, leaving
    /// Fluent's own behaviour exactly as if the style were absent. Changing
    /// a resource updates the bound value only; adding or removing a style
    /// restyled every control and shifted the window's buttons.
    /// </summary>
    private static void ApplyScrollBarMotion(bool performanceMode)
    {
        if (Application.Current?.Resources is not { } resources)
        {
            return;
        }
        resources["ScrollBarAutoHide"] = performanceMode ? false : AvaloniaProperty.UnsetValue;
    }

    /// <summary>
    /// Also sets Application.RequestedThemeVariant, which is what makes
    /// Avalonia's own Fluent chrome — scrollbars, flyout and menu
    /// backgrounds, tooltips, text selection, the caret, TextBox borders —
    /// follow the app instead of staying stubbornly light. Default hands
    /// the decision back to the OS, which is what AppThemeMode.System
    /// wants; ColorTokens has already resolved the same thing for our own
    /// palette, so the two stay in step.
    /// </summary>
    /// <param name="isMainWindow">True for the main window, the only one drawn without a title bar (on Windows).</param>
    public static void Apply(Window window, AppSettings settings, bool isMainWindow = false)
    {
        if (Application.Current is { } app)
        {
            // A named theme is light or dark by nature, whatever the mode
            // setting says. That also gives context menus the right one of
            // their two looks: they stay system-styled on purpose (App.axaml).
            app.RequestedThemeVariant = NamedThemes.Find(settings.NamedTheme) is { } named
                ? (named.IsDark ? ThemeVariant.Dark : ThemeVariant.Light)
                : settings.ThemeMode switch
                {
                    AppThemeMode.Light => ThemeVariant.Light,
                    AppThemeMode.Dark => ThemeVariant.Dark,
                    _ => ThemeVariant.Default,
                };
        }

        ApplyScrollBarMotion(settings.PerformanceMode);

        var theme = ColorTokens.Theme;
        var resources = window.Resources;

        resources["BgAppBrush"] = ColorTokens.Solid(theme.BgApp);
        resources["BgPanelBrush"] = ColorTokens.Solid(theme.BgPanel);
        resources["BgRailBrush"] = ColorTokens.Solid(theme.BgRail);
        var gradient = theme.HasGradientGround;
        resources["BgHoverBrush"] = ColorTokens.Solid(gradient ? ColorTokens.GradientHoverHex : theme.BgHover);
        resources["DividerBrush"] = ColorTokens.Divider;

        // The three big areas. On a gradient theme GroundBackdrop paints the
        // gradient once behind everything; the sidebar lays a dark veil over
        // it and the thread panel lets it through, so it runs across the
        // whole window.
        resources["GroundTheme"] = theme;
        resources["SidebarGroundBrush"] = gradient ? ColorTokens.Solid(ColorTokens.GradientSidebarVeilHex)
            : ColorTokens.Solid(theme.Sidebar?.Bg ?? theme.BgPanel);
        ApplySidebarColors(window, theme);
        resources["ThreadGroundBrush"] = gradient ? Brushes.Transparent : ColorTokens.Solid(theme.BgApp);
        resources["DividerStrongBrush"] = ColorTokens.Solid(theme.DividerStrong);
        resources["TextPrimaryBrush"] = ColorTokens.TextPrimary;
        resources["TextSecondaryBrush"] = ColorTokens.TextSecondary;
        resources["TextTertiaryBrush"] = ColorTokens.Solid(theme.TextTertiary);
        resources["CardBgBrush"] = ColorTokens.CardBg;
        resources["AccentBrush"] = ColorTokens.Accent;
        resources["AccentSoftBrush"] = ColorTokens.AccentSoft;
        resources["AccentInkBrush"] = ColorTokens.AccentInk;
        resources["AccentTextBrush"] = ColorTokens.AccentText;
        resources["TextSelectionBrush"] = ColorTokens.TextSelection;
        resources["OnAccentBrush"] = ColorTokens.Solid(theme.OnAccentHex);
        resources["DangerBrush"] = ColorTokens.Solid(theme.DangerHex);
        resources["DangerSoftBrush"] = ColorTokens.Solid(theme.DangerSoftHex);
        resources["DangerBorderBrush"] = ColorTokens.Solid(theme.DangerBorderHex);
        resources["ScrimBrush"] = ColorTokens.Solid(theme.ScrimHex);
        resources["PresenceOnlineBrush"] = ColorTokens.Solid(theme.PresenceOnlineHex);
        resources["PresenceAwayBrush"] = ColorTokens.Solid(theme.PresenceAwayHex);
        resources["PresenceOfflineBrush"] = ColorTokens.Solid(theme.PresenceOfflineHex);
        // Performance mode drops every shadow: empty BoxShadows draw nothing.
        var shadows = !settings.PerformanceMode;
        resources["PopoverShadow"] = shadows ? BoxShadows.Parse(theme.PopoverShadow) : default(BoxShadows);
        resources["CardShadow"] = shadows ? BoxShadows.Parse(theme.CardShadow) : default(BoxShadows);
        // A touch of depth: the composers sit on the conversation like a
        // sheet of paper (a tight contact shadow plus a soft one below), and
        // small labels such as the date card lift barely off their rule.
        // Small or still areas, so cheap to draw on the CPU.
        resources["ComposerShadow"] = !shadows ? default
            : BoxShadows.Parse(theme.IsDark ? "0 0 2 0 #59000000, 0 0 18 0 #8C000000" : "0 0 2 0 #14101114, 0 0 16 0 #2E101114");
        resources["SelectedRowShadow"] = !shadows ? default
            : BoxShadows.Parse(SelectedRowEdge(theme, ((ISolidColorBrush)ColorTokens.SidebarAccentSoft).Color));
        resources["RaisedShadow"] = !shadows ? default
            : BoxShadows.Parse(theme.IsDark ? "0 1 3 0 #66000000" : "0 1 3 0 #1F101114");
        resources["RowRadiusValue"] = new CornerRadius(theme.RowRadius);
        // The same rounding for what sits inside a row-rounded card: the
        // accent edge down a quoted message's left side, and a link
        // preview's picture at the bottom, inside its 1 px border.
        resources["RowLeftRadiusValue"] = new CornerRadius(theme.RowRadius, 0, 0, theme.RowRadius);
        var inner = System.Math.Max(0, theme.RowRadius - 1);
        resources["RowInnerBottomRadiusValue"] = new CornerRadius(0, 0, inner, inner);

        // On Windows the main window has no title bar at all: the sidebar
        // runs up to the top edge and the system's three buttons sit at the
        // right of the channel header, centred on it. The header (and the
        // sidebar's team name) drag the window; its own buttons are marked
        // as ordinary input in MainWindow.axaml. Elsewhere the system's own
        // title bar stays (see docs/PLATFORM_PORTABILITY.md).
        var headerTitle = isMainWindow && System.OperatingSystem.IsWindows();
        if (isMainWindow)
        {
            window.ExtendClientAreaTitleBarHeightHint = headerTitle ? HeaderTitleBarHeight : -1;
            window.ExtendClientAreaToDecorationsHint = headerTitle;
        }
        // Room kept free at the right of whichever header sits under the
        // three buttons (46 px each, MainWindow.axaml): the channel's, or the
        // thread's while one is open.
        resources["CaptionReserveWidth"] = headerTitle ? 3 * 46.0 + 8 : 0.0;
        resources["HeaderTitleOn"] = headerTitle;

        // The header's shadow over the messages, in place of its bottom line.
        // A thin strip, so cheap to redraw as the messages scroll under it.
        // Without shadows (performance mode) the plain line comes back. Not
        // tied to the title bar being dropped: under the system's own title
        // bar (Linux, macOS) the header casts it over the messages the same way.
        var headerShadow = isMainWindow && shadows;
        resources["HeaderShadow"] = !headerShadow ? default
            : BoxShadows.Parse(theme.IsDark ? "0 10 18 -8 #BF000000, 0 2 4 -1 #59000000" : "0 8 16 -8 #47101114, 0 1 3 0 #14101114");
        resources["HeaderBorderThickness"] = new Thickness(0, 0, 0, headerShadow ? 0 : 1);

        ApplyRelief(window, theme, shadows);

        // The red "Nouveau" rule (its label white, or near black on a red too
        // light for white text), and a message naming the reader tinted with
        // the palette's warm "away" colour.
        resources["NewMarkerBrush"] = ColorTokens.Solid(theme.DangerHex);
        resources["OnNewMarkerBrush"] = ColorTokens.Solid(ContrastWithWhite(theme.DangerHex) >= 4.5 ? "#FFFFFF" : "#14161A");
        // White on the red buttons, as ever; Cadran's dark red is too light for it.
        resources["OnDangerBrush"] = theme.Relief is null ? Brushes.White : resources["OnNewMarkerBrush"];
        resources["MentionRowBrush"] = theme.Relief is { } tinted ? ColorTokens.Solid(tinted.Mention)
            : ColorTokens.Solid((theme.IsDark ? "#1A" : "#24") + theme.PresenceAwayHex[1..]);
        resources["MentionBarBrush"] = theme.Relief is not null ? ColorTokens.Accent : ColorTokens.Solid(theme.PresenceAwayHex);

        // Not a palette token, but it travels the same path: one resource
        // the whole window inherits from, swapped live when the choice changes.
        resources["AppFontFamily"] = AppFonts.Resolve(settings.FontChoice, settings.EmojiStyle);

        // The window's own chrome-level colors aren't reachable through
        // DynamicResource on the Window element itself in XAML (they'd be
        // resolved against the dictionary being replaced), so set them here.
        // A gradient theme's gradient is drawn on top of this by the window's
        // GroundBackdrop (much cheaper than a gradient brush on the CPU);
        // the solid colour is what shows for every other theme.
        window.Background = ColorTokens.Solid(theme.BgApp);
        window.Foreground = ColorTokens.TextPrimary;
    }

    /// <summary>
    /// What a theme drawn in relief (ThemeDefinition.Relief) changes beyond
    /// its palette. <paramref name="inRelief"/> is false in performance mode:
    /// the theme then keeps its colours and corners, and every shape is flat.
    /// The styles that use these resources are in ReliefStyles.axaml, and
    /// only apply while the window's own grid has the "relief" class.
    /// </summary>
    private static void ApplyRelief(Window window, ThemeDefinition theme, bool inRelief)
    {
        var resources = window.Resources;
        var relief = theme.Relief;

        resources["AvatarRadiusValue"] = new CornerRadius(relief is null ? 20 : theme.RowRadius);
        resources["BadgeRadiusValue"] = new CornerRadius(relief is null ? 9 : 2);
        resources["HeaderGroundBrush"] = relief is null ? Brushes.Transparent : ColorTokens.Solid(relief.Header);
        resources["ComposerGroundBrush"] = relief is null ? ColorTokens.CardBg : ColorTokens.Solid(theme.BgRail);
        resources["ToolHoverBrush"] = relief is null ? resources["BgHoverBrush"] : ColorTokens.Solid(relief.Key);

        ApplyMenuColors(resources, relief is null ? null : new MenuColors(relief.Plate, relief.KeyEdge, theme.TextPrimary, theme.TextTertiary, relief.Key));

        inRelief &= relief is not null;
        (window.FindControl<Grid>("AppGrid") ?? window.FindControl<Grid>("LayoutGrid"))?.Classes.Set("relief", inRelief);
        if (!inRelief || relief is null)
        {
            return;
        }

        // The headers' shadow is an EdgeShade here, like the sidebar's.
        resources["HeaderShadow"] = default(BoxShadows);
        resources["SidebarCastColor"] = Color.Parse(relief.SidebarCast);
        resources["HeaderCastColor"] = Color.Parse(relief.HeaderCast);
        resources["DotGridColor"] = Color.Parse(relief.Dots);

        // A key: light along its top, and its side, seen from above, below it.
        resources["KeyShadow"] = BoxShadows.Parse($"inset 0 1 0 0 {relief.KeyTop}, 0 2 0 0 {relief.KeySide}");
        resources["KeyPressedShadow"] = BoxShadows.Parse("inset 0 1 2 0 #66000000");
        resources["SelectedRowShadow"] = BoxShadows.Parse(
            $"inset 0 1 0 0 {relief.SelectedKeyTop}, 0 2 0 0 {relief.KeySide}, 0 3 4 0 #55000000");
        resources["SmallKeyShadow"] = BoxShadows.Parse($"inset 0 1 0 0 #1FFFFFFF, 0 2 0 0 {relief.KeyEdge}");
        resources["SmallKeyPressedShadow"] = BoxShadows.Parse($"inset 0 1 2 0 {relief.WellShade}");
        // A plate: a menu or a panel over the window. Its thickness is drawn
        // inside its own bounds, for the menus whose window is cut at them.
        var plateTop = theme.IsDark ? relief.SelectedKeyTop : relief.WellEdge;
        resources["PlateBrush"] = ColorTokens.Solid(relief.Plate);
        resources["PlateShadow"] = BoxShadows.Parse(
            $"inset 0 1 0 0 {plateTop}, inset 0 -2 0 0 {relief.KeyEdge}, inset 0 0 0 1 {relief.WellLine}, 0 8 22 0 {relief.HeaderCast}");
        // A small key that does something at once: the Send key, thinner.
        resources["AccentKeyShadow"] = BoxShadows.Parse($"inset 0 1 0 0 #3DFFFFFF, 0 2 0 0 {ThemeDefinition.Mix(theme.AccentHex, "#000000", 0.45)}");
        resources["DangerKeyShadow"] = BoxShadows.Parse($"inset 0 1 0 0 #3DFFFFFF, 0 2 0 0 {ThemeDefinition.Mix(theme.DangerHex, "#000000", 0.45)}");
        resources["PrimaryKeyShadow"] = BoxShadows.Parse($"inset 0 1 0 0 #3DFFFFFF, 0 2 0 0 {relief.SendSide}");

        resources["ToolDownBrush"] = ColorTokens.Solid(relief.WellLine);

        // A hollow: shade under its top edge, light on its bottom one.
        string Well(int drop, int blur) =>
            $"inset 0 {drop} {blur} 0 {relief.WellShade}, inset 0 0 0 1 {relief.WellLine}, 0 1 0 0 {relief.WellEdge}";
        resources["WellShadow"] = BoxShadows.Parse(Well(2, 4));
        resources["WellFocusShadow"] = BoxShadows.Parse(Well(3, 6));
        resources["SidebarWellShadow"] = BoxShadows.Parse($"inset 0 2 4 0 #66000000, 0 1 0 0 {relief.KeyTop}");

        resources["SendFaceBrush"] = new LinearGradientBrush
        {
            StartPoint = RelativePoint.TopLeft,
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.Parse(relief.SendTop), 0),
                new GradientStop(Color.Parse(relief.SendBottom), 1),
            },
        };
        resources["SendInkBrush"] = ColorTokens.Solid(relief.SendInk);
        resources["SendShadow"] = BoxShadows.Parse($"inset 0 1 0 0 #3DFFFFFF, 0 3 0 0 {relief.SendSide}, 0 4 4 0 #66000000");
        resources["SendPressedShadow"] = BoxShadows.Parse("inset 0 1 0 0 #1FFFFFFF, 0 0 1 0 #88000000");

        // The sidebar's own menus are plates of the sidebar's material.
        if (window.FindControl<ThemeVariantScope>("SidebarScope") is { } scope)
        {
            scope.Resources["PlateBrush"] = ColorTokens.Solid(relief.SidebarPlate);
            scope.Resources["PlateShadow"] = BoxShadows.Parse(
                $"inset 0 1 0 0 #38FFFFFF, inset 0 -2 0 0 {relief.KeySide}, inset 0 0 0 1 #40000000, 0 8 22 0 #66000000");
            scope.Resources["SmallKeyShadow"] = resources["KeyShadow"];
        }
    }

    private readonly record struct MenuColors(string Ground, string Edge, string Text, string Disabled, string Hover);

    private static readonly string[] MenuResourceKeys =
    [
        "MenuFlyoutPresenterBackground", "MenuFlyoutPresenterBorderBrush",
        "MenuFlyoutItemForeground", "MenuFlyoutItemForegroundPointerOver", "MenuFlyoutItemForegroundPressed",
        "MenuFlyoutItemForegroundDisabled", "MenuFlyoutItemBackgroundPointerOver", "MenuFlyoutItemBackgroundPressed",
        "FlyoutPresenterBackground", "FlyoutBorderThemeBrush",
    ];

    /// <summary>
    /// Right-click menus look like the system's own on every theme
    /// (App.axaml), except one drawn in relief, whose plates and keys they
    /// share. Null gives them back the system's look.
    /// </summary>
    private static void ApplyMenuColors(IResourceDictionary resources, MenuColors? menu)
    {
        if (menu is not { } m)
        {
            foreach (var key in MenuResourceKeys)
            {
                resources.Remove(key);
            }
            return;
        }
        resources["MenuFlyoutPresenterBackground"] = resources["FlyoutPresenterBackground"] = ColorTokens.Solid(m.Ground);
        resources["MenuFlyoutPresenterBorderBrush"] = resources["FlyoutBorderThemeBrush"] = ColorTokens.Solid(m.Edge);
        resources["MenuFlyoutItemForeground"] = resources["MenuFlyoutItemForegroundPointerOver"]
            = resources["MenuFlyoutItemForegroundPressed"] = ColorTokens.Solid(m.Text);
        resources["MenuFlyoutItemForegroundDisabled"] = ColorTokens.Solid(m.Disabled);
        resources["MenuFlyoutItemBackgroundPointerOver"] = resources["MenuFlyoutItemBackgroundPressed"] = ColorTokens.Solid(m.Hover);
    }

    /// <summary>The resources a theme with its own sidebar colours overrides inside the sidebar.</summary>
    /// <summary>
    /// The selected sidebar row's edge: a one-pixel outline and a one-pixel
    /// line along the top, like the thickness of a card. No blur on purpose:
    /// a blurred halo spilled onto the neighbouring rows, was cut by the
    /// hover fill of the row below and read as a smudge.
    ///
    /// The top line follows where the light comes from. A row lighter than
    /// the sidebar stands out of it and catches light on its top edge (Papier,
    /// Graphite, the dark palettes); a row darker than the sidebar is sunk into
    /// it and its top edge is in shade (Almatter and Salon in light mode,
    /// Escale), where a light catch drew a bright band inside the row. The
    /// outline follows the sidebar's own shade, not the theme's: Graphite is
    /// a light theme with a dark sidebar.
    /// </summary>
    internal static string SelectedRowEdge(ThemeDefinition theme, Color row)
    {
        var sidebarIsDark = theme.Sidebar?.IsDark ?? theme.IsDark;
        // Over a gradient the sidebar is a veil, roughly BgPanel; a
        // see-through row is judged by what it shows over that.
        var ground = Color.Parse(theme.Sidebar?.Bg ?? theme.BgPanel);
        var alpha = row.A / 255.0;
        var seen = Luminance(row) * alpha + Luminance(ground) * (1 - alpha);
        var raised = seen > Luminance(ground);

        var outline = sidebarIsDark ? "0 0 0 1 #4D000000" : raised ? "0 0 0 1 #1A101114" : "0 0 0 1 #14101114";
        var top = (raised, sidebarIsDark) switch
        {
            (true, true) => "inset 0 1 0 0 #14FFFFFF",
            (true, false) => "inset 0 1 0 0 #CCFFFFFF",
            (false, true) => "inset 0 1 0 0 #40000000",
            (false, false) => "inset 0 1 0 0 #14101114",
        };
        return outline + ", " + top;
    }

    private static double Luminance(Color c) => 0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B;

    private static readonly string[] SidebarResourceKeys =
    [
        "TextPrimaryBrush", "TextSecondaryBrush", "TextTertiaryBrush", "CardBgBrush",
        "DividerBrush", "BgHoverBrush", "BgPanelBrush", "TextSelectionBrush",
    ];

    /// <summary>What a theme drawn in relief also swaps in the sidebar, for the menus that open from it.</summary>
    private static readonly string[] SidebarReliefKeys =
        ["ToolHoverBrush", "DangerBrush", "AccentSoftBrush", "AccentInkBrush", "PlateBrush", "PlateShadow", "SmallKeyShadow"];

    /// <summary>
    /// Inside the main window's sidebar (the "SidebarScope" element), a theme
    /// such as Graphite swaps the text, divider, hover and search-field
    /// colours for its sidebar's own, and the Fluent chrome (caret,
    /// placeholder, scroll bar) for the matching light or dark look. Every
    /// other theme leaves the scope empty, so the sidebar resolves the
    /// window's resources exactly as before. Windows without a sidebar skip this.
    /// </summary>
    private static void ApplySidebarColors(Window window, ThemeDefinition theme)
    {
        if (window.FindControl<ThemeVariantScope>("SidebarScope") is not { } scope)
        {
            return;
        }

        ApplyMenuColors(scope.Resources, null);
        foreach (var key in SidebarReliefKeys)
        {
            scope.Resources.Remove(key);
        }

        // The settings' navigation only takes the sidebar's colours on a
        // theme drawn in relief; elsewhere it stays the panel it has always been.
        if (theme.Sidebar is not { } sidebar || (window is SettingsWindow && theme.Relief is null))
        {
            foreach (var key in SidebarResourceKeys)
            {
                scope.Resources.Remove(key);
            }
            scope.RequestedThemeVariant = ThemeVariant.Default;
            return;
        }

        scope.RequestedThemeVariant = sidebar.IsDark ? ThemeVariant.Dark : ThemeVariant.Light;
        scope.Resources["TextPrimaryBrush"] = ColorTokens.Solid(sidebar.TextPrimary);
        scope.Resources["TextSecondaryBrush"] = ColorTokens.Solid(sidebar.TextSecondary);
        scope.Resources["TextTertiaryBrush"] = ColorTokens.Solid(sidebar.TextTertiary);
        scope.Resources["CardBgBrush"] = ColorTokens.Solid(sidebar.Rail);
        scope.Resources["DividerBrush"] = ColorTokens.Solid(sidebar.Divider);
        scope.Resources["BgHoverBrush"] = ColorTokens.Solid(sidebar.Hover);
        // The ring around a presence dot is cut from the sidebar's ground.
        scope.Resources["BgPanelBrush"] = ColorTokens.Solid(sidebar.Bg);
        scope.Resources["TextSelectionBrush"] = ColorTokens.Solid(ThemeDefinition.Mix(theme.AccentHex, sidebar.Bg, 0.55));

        if (theme.Relief is { } relief)
        {
            ApplyMenuColors(scope.Resources, new MenuColors(relief.SidebarPlate, relief.KeySide, sidebar.TextPrimary, sidebar.TextTertiary, relief.SidebarPlateKey));
            scope.Resources["ToolHoverBrush"] = ColorTokens.Solid(relief.SidebarPlateKey);
            scope.Resources["DangerBrush"] = ColorTokens.Solid(relief.SidebarDanger);
            scope.Resources["AccentSoftBrush"] = ColorTokens.Solid(sidebar.AccentSoft);
            scope.Resources["AccentInkBrush"] = ColorTokens.Solid(sidebar.AccentInk);
        }
    }

    /// <summary>WCAG contrast of white text on a "#RRGGBB" colour.</summary>
    private static double ContrastWithWhite(string hex)
    {
        static double Channel(string h, int i)
        {
            var v = System.Convert.ToInt32(h.Substring(1 + i * 2, 2), 16) / 255.0;
            return v <= 0.03928 ? v / 12.92 : System.Math.Pow((v + 0.055) / 1.055, 2.4);
        }
        var luminance = 0.2126 * Channel(hex, 0) + 0.7152 * Channel(hex, 1) + 0.0722 * Channel(hex, 2);
        return 1.05 / (luminance + 0.05);
    }
}
