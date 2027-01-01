using System;

namespace Almatter.App.Models;

/// <summary>
/// One of the two palettes — light or dark. Everything visual that varies
/// between them lives here: backgrounds, text, accent, semantic (danger,
/// presence) colors, the scrim and shadow used by overlays, and the corner
/// radii. Typography does NOT vary: the whole app is on one font stack.
///
/// The accent is deliberately per-palette rather than shared. #005FB8 is
/// the Windows system blue and is right on a light background, but far too
/// dark to read on #16181C — the dark palette lifts it to #4C9DF5. Those two
/// are the default; Resolve swaps in the user's own choice of accent.
/// </summary>
public sealed record ThemeDefinition
{
    public required string Name { get; init; }

    /// <summary>Drives the Fluent theme variant (scrollbars, flyouts, tooltips, text selection) and the native title bar.</summary>
    public required bool IsDark { get; init; }

    /// <summary>The conversation surface — the largest area on screen, so the least tinted.</summary>
    public required string BgApp { get; init; }

    /// <summary>The sidebar and other secondary panels.</summary>
    public required string BgPanel { get; init; }

    /// <summary>Inset areas inside a panel (the composer well, the search field).</summary>
    public required string BgRail { get; init; }

    /// <summary>Pointer-over feedback on sidebar rows — sits between BgPanel and BgRail.</summary>
    public required string BgHover { get; init; }

    public required string Divider { get; init; }
    public required string DividerStrong { get; init; }
    public required string TextPrimary { get; init; }
    public required string TextSecondary { get; init; }
    public required string TextTertiary { get; init; }

    /// <summary>Raised surfaces: message cards, popovers, the settings panel.</summary>
    public required string CardBg { get; init; }

    public required string AccentHex { get; init; }

    /// <summary>Text and icons drawn ON the accent — white reads on the dark light-mode blue, but is glary on the light dark-mode blue.</summary>
    public required string OnAccentHex { get; init; }

    public required string DangerHex { get; init; }

    /// <summary>Error-banner fill and border.</summary>
    public required string DangerSoftHex { get; init; }
    public required string DangerBorderHex { get; init; }

    /// <summary>Full-window veil behind the loading state — the app background at ~70% opacity.</summary>
    public required string ScrimHex { get; init; }

    /// <summary>Drop shadow under popovers. Dark needs a heavier one: a soft black shadow is invisible against a dark ground.</summary>
    public required string PopoverShadow { get; init; }
    public required string CardShadow { get; init; }

    public required string PresenceOnlineHex { get; init; }
    public required string PresenceAwayHex { get; init; }
    public required string PresenceDndHex { get; init; }
    public required string PresenceOfflineHex { get; init; }

    public required double RowRadius { get; init; }

    /// <summary>
    /// Top and bottom of a gradient behind the whole window, or both null
    /// for the usual solid BgApp. Only some named themes have one.
    /// </summary>
    public string? GroundTopHex { get; init; }
    public string? GroundBottomHex { get; init; }

    public bool HasGradientGround => GroundTopHex is not null && GroundBottomHex is not null;

    /// <summary>
    /// The accent as text and icons on the ground (links, mentions, "3
    /// replies", the pin label), and as the selected row's text. Null for
    /// the usual case where the accent itself reads as text; set when it
    /// doesn't (Salon's blue-violet is 2,8:1 on its dark conversation).
    /// </summary>
    public string? AccentDeepHex { get; init; }

    /// <summary>
    /// The sidebar's own colours, for a theme whose sidebar is on the other
    /// side of light and dark from the conversation (Graphite). Null for the
    /// usual case where the sidebar shares the conversation's text colours
    /// and only its ground (BgPanel) differs.
    /// </summary>
    public SidebarColors? Sidebar { get; init; }

    /// <summary>
    /// What a theme drawn in relief needs on top of its palette (Cadran).
    /// Null for every other theme, which then only changes colours.
    /// </summary>
    public ReliefColors? Relief { get; init; }

    public static readonly ThemeDefinition Light = new()
    {
        Name = "Clair",
        IsDark = false,
        BgApp = "#FCFCFD",
        BgPanel = "#F5F6F8",
        BgRail = "#EDEFF3",
        BgHover = "#ECEEF2",
        Divider = "#E6E8EC",
        DividerStrong = "#D3D7DE",
        TextPrimary = "#14161A",
        TextSecondary = "#5B626D",
        TextTertiary = "#8A929E",
        CardBg = "#FFFFFF",
        AccentHex = "#005FB8",
        OnAccentHex = "#FFFFFF",
        DangerHex = "#C42B1C",
        DangerSoftHex = "#FBEAE8",
        DangerBorderHex = "#F0C4BE",
        ScrimHex = "#B3FCFCFD",
        PopoverShadow = "0 6 20 0 #33000000",
        CardShadow = "0 2 6 0 #1A000000",
        PresenceOnlineHex = "#1F9E4A",
        PresenceAwayHex = "#D9A521",
        PresenceDndHex = "#C42B1C",
        PresenceOfflineHex = "#9AA1AB",
        RowRadius = 6,
    };

    public static readonly ThemeDefinition Dark = new()
    {
        Name = "Sombre",
        IsDark = true,
        BgApp = "#16181C",
        BgPanel = "#1B1E23",
        BgRail = "#202429",
        BgHover = "#23272E",
        Divider = "#282C33",
        DividerStrong = "#383D46",
        TextPrimary = "#E9EBEE",
        TextSecondary = "#9DA5B0",
        TextTertiary = "#6E7681",
        CardBg = "#1E2127",
        AccentHex = "#4C9DF5",
        OnAccentHex = "#0F1114",
        DangerHex = "#F0574A",
        DangerSoftHex = "#2E1B1A",
        DangerBorderHex = "#5A2B27",
        ScrimHex = "#B316181C",
        PopoverShadow = "0 6 20 0 #99000000",
        CardShadow = "0 2 8 0 #80000000",
        PresenceOnlineHex = "#3FB950",
        PresenceAwayHex = "#D9A521",
        PresenceDndHex = "#F0574A",
        PresenceOfflineHex = "#6E7681",
        RowRadius = 6,
    };

    /// <summary>
    /// Salon, dark: slate greys, the sidebar a step darker than the
    /// conversation and the inset fields darker still, with a blue-violet
    /// accent. That accent is only 2,8:1 as text on the conversation, so
    /// text and icons in it (links, mentions, "3 replies") take a lighter
    /// shade, 5,0:1, through AccentDeepHex.
    /// Measured on the conversation: text 11,4:1, secondary 6,5:1,
    /// tertiary 4,5:1 (4,9:1 on the sidebar).
    /// </summary>
    public static readonly ThemeDefinition SalonDark = new()
    {
        Name = "Salon",
        IsDark = true,
        BgApp = "#313338",
        BgPanel = "#2B2D31",
        BgRail = "#1E1F22",
        BgHover = "#35373C",
        Divider = "#1F2023",
        DividerStrong = "#3F4147",
        TextPrimary = "#F2F3F5",
        TextSecondary = "#B5BAC1",
        TextTertiary = "#949BA4",
        CardBg = "#2B2D31",
        AccentHex = "#5865F2",
        OnAccentHex = "#FFFFFF",
        AccentDeepHex = "#949CF7",
        DangerHex = "#F23F43",
        DangerSoftHex = "#483439",
        DangerBorderHex = "#6F373C",
        ScrimHex = "#B3313338",
        PopoverShadow = "0 8 24 0 #B3000000",
        CardShadow = "0 2 8 0 #80000000",
        PresenceOnlineHex = "#23A55A",
        PresenceAwayHex = "#F0B232",
        PresenceDndHex = "#F23F43",
        PresenceOfflineHex = "#80848E",
        RowRadius = 6,
    };

    /// <summary>
    /// Salon, light: white conversation, pale grey sidebar. The accent
    /// itself is 4,6:1 on white but 4,1:1 on the sidebar, so text in it
    /// takes the deeper shade, 6,4:1 (5,8:1 on the sidebar). Secondary
    /// text is 7,2:1 on the sidebar, tertiary 5,8:1.
    /// </summary>
    public static readonly ThemeDefinition SalonLight = new()
    {
        Name = "Salon",
        IsDark = false,
        BgApp = "#FFFFFF",
        BgPanel = "#F2F3F5",
        BgRail = "#E3E5E8",
        BgHover = "#E8E9EC",
        Divider = "#E1E2E5",
        DividerStrong = "#C4C9CE",
        TextPrimary = "#060607",
        TextSecondary = "#4E5058",
        TextTertiary = "#5C5E66",
        CardBg = "#FFFFFF",
        AccentHex = "#5865F2",
        OnAccentHex = "#FFFFFF",
        AccentDeepHex = "#4752C4",
        DangerHex = "#DA373C",
        DangerSoftHex = "#FCEFEF",
        DangerBorderHex = "#F6CFD0",
        ScrimHex = "#B3FFFFFF",
        PopoverShadow = "0 8 24 0 #2E060607",
        CardShadow = "0 2 6 0 #1A060607",
        PresenceOnlineHex = "#23A55A",
        PresenceAwayHex = "#F0B232",
        PresenceDndHex = "#DA373C",
        PresenceOfflineHex = "#80848E",
        RowRadius = 6,
    };

    /// <summary>
    /// Graphite, light: a very light grey conversation beside a near-black
    /// graphite sidebar, with a muted brick red for the accent. The sidebar
    /// has its own text colours (<see cref="Sidebar"/>). Used in light mode
    /// (<see cref="GraphiteDark"/> in dark mode); it follows the contrast
    /// setting, which takes the conversation down to about #EDEDEE.
    ///
    /// Measured (normal / reduced contrast). Conversation: text 15,4 / 8,9:1,
    /// secondary 7,3 / 6,9:1, tertiary 5,3 / 5,0:1 (4,8 / 4,6:1 in the
    /// composer), red text 5,9 / 5,6:1. Sidebar: text 14,0 / 9,5:1,
    /// secondary 7,2 / 6,8:1, tertiary 5,6 / 5,2:1, selected row 6,9 / 6,6:1.
    /// The danger red is a step deeper than the accent so the two stay apart.
    /// </summary>
    public static readonly ThemeDefinition Graphite = new()
    {
        Name = "Graphite",
        IsDark = false,
        BgApp = "#F3F3F4",
        BgPanel = "#EBEBED",
        BgRail = "#E8E8EA",
        BgHover = "#E6E6E9",
        Divider = "#DEDFE2",
        DividerStrong = "#CBCDD1",
        TextPrimary = "#1B1C1F",
        TextSecondary = "#4D5056",
        TextTertiary = "#62656B",
        CardBg = "#FFFFFF",
        AccentHex = "#BC3F3A",
        OnAccentHex = "#FFFFFF",
        AccentDeepHex = "#A53733",
        DangerHex = "#9E2B26",
        DangerSoftHex = "#ECE3E4",
        DangerBorderHex = "#DFC3C3",
        ScrimHex = "#B3F3F3F4",
        PopoverShadow = Light.PopoverShadow,
        CardShadow = Light.CardShadow,
        PresenceOnlineHex = "#2DA44E",
        PresenceAwayHex = "#D9A521",
        PresenceDndHex = "#9E2B26",
        PresenceOfflineHex = "#8A8D94",
        RowRadius = 6,
        Sidebar = new SidebarColors
        {
            Bg = "#1E1F22",
            Rail = "#2A2C30",
            Hover = "#28292D",
            Divider = "#2E3034",
            TextPrimary = "#ECECEE",
            TextSecondary = "#A9ACB2",
            TextTertiary = "#93969C",
            AccentSoft = "#4A2829",
            AccentInk = "#E4B2AF",
        },
    };

    /// <summary>
    /// Graphite, dark ("Fusain" in the mockup): neutral near-black greys,
    /// the sidebar a step lighter than the conversation, the same brick red.
    /// The red stays as it is wherever it is a fill (badges, Send button),
    /// white on it 5,4:1; as text it takes a lighter shade (AccentDeepHex).
    /// The sidebar shares the conversation's text colours; it only goes
    /// through <see cref="Sidebar"/> for the mockup's redder selected row.
    ///
    /// Measured on the conversation: text 14,1:1, secondary 7,5:1, tertiary
    /// 6,2:1, red text 5,4:1, danger 5,2:1. On the sidebar: text 12,8:1,
    /// secondary 6,8:1, tertiary 5,6:1 (4,8:1 on the search field), red text
    /// 4,9:1, selected row 7,1:1.
    /// </summary>
    public static readonly ThemeDefinition GraphiteDark = new()
    {
        Name = "Graphite",
        IsDark = true,
        BgApp = "#18191B",
        BgPanel = "#212225",
        BgRail = "#202124",
        BgHover = "#2A2B2F",
        Divider = "#2A2C30",
        DividerStrong = "#383A3F",
        TextPrimary = "#E6E6E8",
        TextSecondary = "#A6A9AF",
        TextTertiary = "#96999F",
        CardBg = "#202124",
        AccentHex = "#BC3F3A",
        OnAccentHex = "#FFFFFF",
        AccentDeepHex = "#CF7571",
        DangerHex = "#EF5A50",
        DangerSoftHex = Mix("#18191B", "#EF5A50", 0.12),
        DangerBorderHex = Mix("#18191B", "#EF5A50", 0.32),
        ScrimHex = "#B318191B",
        PopoverShadow = Dark.PopoverShadow,
        CardShadow = Dark.CardShadow,
        PresenceOnlineHex = "#3FB950",
        PresenceAwayHex = "#D9A521",
        PresenceDndHex = "#EF5A50",
        PresenceOfflineHex = "#6E7178",
        RowRadius = 6,
        Sidebar = new SidebarColors
        {
            Bg = "#212225",
            Rail = "#2C2D31",
            Hover = "#2A2B2F",
            Divider = "#2A2C30",
            TextPrimary = "#E6E6E8",
            TextSecondary = "#A6A9AF",
            TextTertiary = "#96999F",
            AccentSoft = "#492A2A",
            AccentInk = "#E6B6B4",
            IsDark = true,
        },
    };

    /// <summary>
    /// Sapin, light: a pale green-white conversation beside a dark pine
    /// sidebar, with a copper accent. The sidebar has its own text colours
    /// (<see cref="Sidebar"/>), as in light Graphite. The copper fill is a
    /// middle shade, so it stands off both the sidebar (badges, 3,5:1) and
    /// the conversation (Send button, 3,2:1), with dark pine ink on it
    /// (4,8:1); as text on the conversation it takes a deeper copper.
    /// Used in light mode (<see cref="SapinDark"/> in dark mode); follows
    /// the contrast setting. Readability is checked in NamedThemeTests.
    /// </summary>
    public static readonly ThemeDefinition Sapin = new()
    {
        Name = "Sapin",
        IsDark = false,
        BgApp = "#F2F5F2",
        BgPanel = "#E9EEEA",
        BgRail = "#E8EDE9",
        BgHover = "#E3E9E5",
        Divider = "#D3DCD6",
        DividerStrong = "#C3CEC7",
        TextPrimary = "#1A2420",
        TextSecondary = "#4A5A52",
        TextTertiary = "#57665E",
        CardBg = "#FBFCFB",
        AccentHex = "#C27645",
        OnAccentHex = "#16201C",
        AccentDeepHex = "#9A5226",
        DangerHex = "#B03A2E",
        DangerSoftHex = Mix("#F2F5F2", "#B03A2E", 0.08),
        DangerBorderHex = Mix("#F2F5F2", "#B03A2E", 0.24),
        ScrimHex = "#B3F2F5F2",
        PopoverShadow = Light.PopoverShadow,
        CardShadow = Light.CardShadow,
        PresenceOnlineHex = "#2E9E5B",
        PresenceAwayHex = "#D9A521",
        PresenceDndHex = "#B03A2E",
        PresenceOfflineHex = "#8A958F",
        RowRadius = 6,
        Sidebar = new SidebarColors
        {
            Bg = "#1F3A30",
            Rail = "#27433A",
            Hover = "#284539",
            Divider = "#2C4A3E",
            TextPrimary = "#E4ECE7",
            TextSecondary = "#B6C7BD",
            TextTertiary = "#A1B4A9",
            AccentSoft = "#2C4C40",
            AccentInk = "#F0C09A",
        },
    };

    /// <summary>
    /// Sapin, dark: deep pine greens, the sidebar a step darker than the
    /// conversation, the copper lighter than in light mode so it reads as
    /// text too. Goes through <see cref="Sidebar"/> only for its warm
    /// selected row (copper ink on a brown tint) instead of the derived one.
    /// </summary>
    public static readonly ThemeDefinition SapinDark = new()
    {
        Name = "Sapin",
        IsDark = true,
        BgApp = "#16201C",
        BgPanel = "#111915",
        BgRail = "#1E2A25",
        BgHover = "#1B2520",
        Divider = "#2A3631",
        DividerStrong = "#36443D",
        TextPrimary = "#E2E9E4",
        TextSecondary = "#A8B5AD",
        TextTertiary = "#8B988F",
        CardBg = Mix("#16201C", "#E2E9E4", 0.05),
        AccentHex = "#C98A5B",
        OnAccentHex = "#16201C",
        AccentDeepHex = "#D99A6C",
        DangerHex = "#E07A6A",
        DangerSoftHex = Mix("#16201C", "#E07A6A", 0.12),
        DangerBorderHex = Mix("#16201C", "#E07A6A", 0.32),
        ScrimHex = "#B316201C",
        PopoverShadow = Dark.PopoverShadow,
        CardShadow = Dark.CardShadow,
        PresenceOnlineHex = "#6FBF8A",
        PresenceAwayHex = "#D6B25E",
        PresenceDndHex = "#E07A6A",
        PresenceOfflineHex = "#6E7A73",
        RowRadius = 6,
        Sidebar = new SidebarColors
        {
            Bg = "#111915",
            Rail = "#1A241F",
            Hover = "#1B2520",
            Divider = "#2A3631",
            TextPrimary = "#E2E9E4",
            TextSecondary = "#A8B5AD",
            TextTertiary = "#8B988F",
            AccentSoft = "#33291F",
            AccentInk = "#E0A57A",
            IsDark = true,
        },
    };

    /// <summary>
    /// Cadran, light: an anthracite sidebar that casts its shadow on a light
    /// grey conversation, with Graphite's brick red. The one theme that also
    /// changes shapes (<see cref="Relief"/>): the sidebar's rows are keys, the
    /// composer is a hollow. Used in light mode (<see cref="CadranDark"/> in
    /// dark mode); it follows the contrast setting. Every text colour is at
    /// 4,5:1 or more where it is drawn, with and without reduced contrast
    /// (NamedThemeTests.CadranTextIsReadable).
    /// </summary>
    public static readonly ThemeDefinition Cadran = new()
    {
        Name = "Cadran",
        IsDark = false,
        BgApp = "#E3E4E1",
        BgPanel = "#DBDCD9",
        BgRail = "#D7D8D5",
        BgHover = "#DADBD8",
        Divider = "#CFD0CD",
        DividerStrong = "#B9BBB7",
        TextPrimary = "#1D1F21",
        TextSecondary = "#4F5256",
        TextTertiary = "#54575B",
        CardBg = "#F4F5F2",
        AccentHex = "#BC3F3A",
        OnAccentHex = "#FFFFFF",
        AccentDeepHex = "#9C322E",
        DangerHex = "#9E2B26",
        DangerSoftHex = Mix("#E3E4E1", "#9E2B26", 0.08),
        DangerBorderHex = Mix("#E3E4E1", "#9E2B26", 0.24),
        ScrimHex = "#B3E3E4E1",
        PopoverShadow = Light.PopoverShadow,
        CardShadow = Light.CardShadow,
        PresenceOnlineHex = "#2DA44E",
        PresenceAwayHex = "#D9A521",
        PresenceDndHex = "#9E2B26",
        PresenceOfflineHex = "#8A8D94",
        RowRadius = 3,
        Sidebar = new SidebarColors
        {
            Bg = "#2A2C2F",
            Rail = "#222427",
            Hover = "#383B3F",
            Divider = "#3A3D40",
            TextPrimary = "#F1F2EF",
            TextSecondary = "#BCBFC1",
            TextTertiary = "#A9ACAF",
            AccentSoft = "#E3E4E1",
            AccentInk = "#1D1F21",
        },
        Relief = new ReliefColors
        {
            Header = "#EEEFEC",
            SidebarCast = "#7A101114",
            HeaderCast = "#5C101114",
            Dots = "#38FFFFFF",
            KeyTop = "#17FFFFFF",
            KeySide = "#151618",
            SelectedKeyTop = "#FFFFFF",
            LampDish = "#61000000",
            LampLip = "#F2FFFFFF",
            LampGlow = "#47E03026",
            WellShade = "#3D000000",
            WellLine = "#17000000",
            WellEdge = "#F2FFFFFF",
            Key = "#F4F5F2",
            KeyEdge = "#B4B6B2",
            Latched = "#2F3235",
            LatchedInk = "#F4F5F2",
            SendTop = "#3B3F43",
            SendBottom = "#2B2E31",
            SendSide = "#0F1011",
            SendInk = "#F4F5F2",
            Mention = "#1FBC3F3A",
            Plate = "#E3E4E1",
            SidebarPlate = "#35383C",
            SidebarPlateKey = "#464A4E",
            SidebarDanger = "#F7ABA5",
        },
    };

    /// <summary>
    /// Cadran, dark: the sidebar stays anthracite, a step lighter than the
    /// conversation, so it still stands above it and casts its shadow.
    /// </summary>
    public static readonly ThemeDefinition CadranDark = new()
    {
        Name = "Cadran",
        IsDark = true,
        BgApp = "#232527",
        BgPanel = "#2B2D30",
        BgRail = "#1B1C1E",
        BgHover = "#2B2D2F",
        Divider = "#34373A",
        DividerStrong = "#484C50",
        TextPrimary = "#ECEDED",
        TextSecondary = "#B0B3B6",
        TextTertiary = "#A0A3A7",
        CardBg = "#2D3033",
        AccentHex = "#BC3F3A",
        OnAccentHex = "#FFFFFF",
        AccentDeepHex = "#E58A84",
        DangerHex = "#F2736A",
        DangerSoftHex = Mix("#232527", "#F2736A", 0.12),
        DangerBorderHex = Mix("#232527", "#F2736A", 0.32),
        ScrimHex = "#B3232527",
        PopoverShadow = Dark.PopoverShadow,
        CardShadow = Dark.CardShadow,
        PresenceOnlineHex = "#3FB950",
        PresenceAwayHex = "#D9A521",
        PresenceDndHex = "#F2736A",
        PresenceOfflineHex = "#7C8086",
        RowRadius = 3,
        Sidebar = new SidebarColors
        {
            Bg = "#35383C",
            Rail = "#2A2C2F",
            Hover = "#43474B",
            Divider = "#45494D",
            TextPrimary = "#F2F3F1",
            TextSecondary = "#C3C6C8",
            TextTertiary = "#BEC1C4",
            AccentSoft = "#666B70",
            AccentInk = "#FFFFFF",
        },
        Relief = new ReliefColors
        {
            Header = "#2B2D30",
            SidebarCast = "#99000000",
            HeaderCast = "#75000000",
            Dots = "#2EFFFFFF",
            KeyTop = "#1CFFFFFF",
            KeySide = "#1F2123",
            SelectedKeyTop = "#38FFFFFF",
            LampDish = "#94000000",
            LampLip = "#3DFFFFFF",
            LampGlow = "#40FF5A4D",
            WellShade = "#80000000",
            WellLine = "#40000000",
            WellEdge = "#17FFFFFF",
            Key = "#35383C",
            KeyEdge = "#141516",
            Latched = "#666B70",
            LatchedInk = "#FFFFFF",
            SendTop = "#70757A",
            SendBottom = "#5D6267",
            SendSide = "#101112",
            SendInk = "#FFFFFF",
            Mention = "#24BC3F3A",
            Plate = "#2B2D30",
            SidebarPlate = "#3F4347",
            SidebarPlateKey = "#50555A",
            SidebarDanger = "#FABDB8",
        },
    };

    /// <summary>
    /// Resolves the user's preferences to an actual palette. System defers
    /// to whatever Windows currently reports. The accent is laid over the
    /// palette last: only its hue is the user's choice, the shade comes from
    /// whether the palette is light or dark (see AccentPalette).
    /// </summary>
    public static ThemeDefinition Resolve(
        AppThemeMode mode,
        bool systemPrefersDark,
        bool reducedContrast = false,
        AppAccent accent = AppAccent.Blue,
        AppNamedTheme named = AppNamedTheme.None,
        AutumnAccent autumnAccent = AutumnAccent.Rouille)
    {
        // A named theme decides everything on its own: the mode, the accent
        // and the softening are left out, not lost — they are still saved,
        // and apply again once the choice goes back to None.
        if (NamedThemes.Find(named) is { } palette)
        {
            return FromPalette(NamedThemes.WithAutumnAccent(palette, autumnAccent));
        }

        var dark = mode switch
        {
            AppThemeMode.Light => false,
            AppThemeMode.Dark => true,
            _ => systemPrefersDark,
        };

        // Graphite follows the mode and the softening, with its one red.
        if (named == AppNamedTheme.Graphite)
        {
            var graphite = dark ? GraphiteDark : Graphite;
            return reducedContrast ? graphite.Softened() : graphite;
        }

        // Sapin too, with its copper.
        if (named == AppNamedTheme.Sapin)
        {
            var sapin = dark ? SapinDark : Sapin;
            return reducedContrast ? sapin.Softened() : sapin;
        }

        // Cadran too, with Graphite's red and its relief.
        if (named == AppNamedTheme.Cadran)
        {
            var cadran = dark ? CadranDark : Cadran;
            return reducedContrast ? cadran.Softened() : cadran;
        }

        // Salon follows the mode and the softening like Almatter's own
        // palette, with its one accent instead of the user's choice.
        if (named == AppNamedTheme.Salon)
        {
            var salon = dark ? SalonDark : SalonLight;
            return reducedContrast ? salon.Softened() : salon;
        }

        var theme = dark ? Dark : Light;
        if (reducedContrast)
        {
            theme = theme.Softened();
        }
        return theme with { AccentHex = AccentPalette.Hex(accent, theme.IsDark) };
    }

    /// <summary>
    /// A named theme's palette in Almatter's terms. Most tokens map one to
    /// one; the ones a palette file has no word for are derived from it,
    /// so that every theme gets them without anyone having to pick them:
    ///
    /// - the hover tint sits halfway between the panel and the palette's own
    ///   hover colour, which keeps Almatter's rule that hovering is lighter
    ///   than the inset fields (some palettes push their hover much further);
    /// - cards and popovers lift a little off the window toward the text on a
    ///   dark palette, and toward white on a light one, as Almatter's own do;
    /// - the error banner is the danger colour washed into the window;
    /// - shadows, radii and, unless the palette has a green, the "online"
    ///   dot are Almatter's own for the same lightness.
    /// </summary>
    public static ThemeDefinition FromPalette(NamedPalette p)
    {
        var basis = p.IsDark ? Dark : Light;
        var hover = Mix(p.Panel, p.SurfaceHover, 0.5);
        var card = p.IsDark ? Mix(p.Window, p.Text, 0.05) : Mix(p.Window, "#FFFFFF", 0.6);

        // A palette with its own selected row goes through the sidebar
        // override, with every other sidebar colour left as it would be
        // without it, so only the selection changes.
        SidebarColors? sidebar = p is { SelectedRow: { } row, SelectedInk: { } ink }
            ? new SidebarColors
            {
                Bg = p.Panel,
                Rail = card,
                Hover = hover,
                Divider = p.Outline,
                TextPrimary = p.Text,
                TextSecondary = p.Secondary,
                TextTertiary = p.Dim,
                AccentSoft = row,
                AccentInk = ink,
                IsDark = p.IsDark,
            }
            : null;

        return new ThemeDefinition
        {
            Name = p.Name,
            IsDark = p.IsDark,
            BgApp = p.Window,
            BgPanel = p.Panel,
            BgRail = p.Surface,
            BgHover = hover,
            Divider = p.Outline,
            DividerStrong = p.SurfaceActive,
            TextPrimary = p.Text,
            TextSecondary = p.Secondary,
            TextTertiary = p.Dim,
            CardBg = card,
            AccentHex = p.Accent,
            OnAccentHex = p.OnAccent,
            DangerHex = p.Danger,
            DangerSoftHex = Mix(p.Window, p.Danger, p.IsDark ? 0.12 : 0.08),
            DangerBorderHex = Mix(p.Window, p.Danger, p.IsDark ? 0.32 : 0.24),
            ScrimHex = "#B3" + p.Window[1..],
            PopoverShadow = basis.PopoverShadow,
            CardShadow = basis.CardShadow,
            PresenceOnlineHex = p.Online ?? basis.PresenceOnlineHex,
            PresenceAwayHex = p.Warning,
            PresenceDndHex = p.Danger,
            PresenceOfflineHex = p.Dim,
            RowRadius = basis.RowRadius,
            GroundTopHex = p.GroundTop,
            GroundBottomHex = p.GroundBottom,
            AccentDeepHex = p.AccentText,
            Sidebar = sidebar,
        };
    }

    /// <summary>How far the surfaces move toward mid-grey: the light palette dims, the dark one lifts off pure black.</summary>
    private const double SurfaceSoftening = 0.05;

    /// <summary>How far the main text moves toward its own background.</summary>
    private const double TextSoftening = 0.17;

    /// <summary>
    /// A gentler version of this palette for long reading sessions.
    ///
    /// Only the MAIN text is softened, plus the surfaces under it. Secondary
    /// and tertiary text are deliberately left where they are: they are
    /// already quiet, and dimming everything by the same amount flattens the
    /// hierarchy and pushes secondary text below the 4,5:1 readability
    /// threshold. Softening the peak alone brings the levels closer together,
    /// which is what "less harsh" actually means.
    ///
    /// Measured on the two palettes: main text drops from 17,7:1 to 10,1:1
    /// (light) and 14,9:1 to 10,0:1 (dark) — roughly VS Code's own defaults,
    /// which is the comparison this was asked against — while secondary text
    /// stays at 5,7:1 and 6,8:1.
    ///
    /// The accent is untouched: it has to stay recognisable as the accent.
    /// AccentSoft and AccentInk follow automatically, since ColorTokens
    /// derives them from whatever panel and text colors it is handed.
    ///
    /// The red is muted, though (see <see cref="Muted"/>). Left at full
    /// strength it was the one loud thing in a softened window: the
    /// "Nouveau" rule and "Se déconnecter" stood out more than before.
    /// </summary>
    public ThemeDefinition Softened() => new()
    {
        Name = Name,
        IsDark = IsDark,
        BgApp = TowardMidGrey(BgApp),
        BgPanel = TowardMidGrey(BgPanel),
        BgRail = TowardMidGrey(BgRail),
        BgHover = TowardMidGrey(BgHover),
        Divider = TowardMidGrey(Divider),
        DividerStrong = TowardMidGrey(DividerStrong),
        TextPrimary = Mix(TextPrimary, BgApp, TextSoftening),
        TextSecondary = TextSecondary,
        TextTertiary = TextTertiary,
        CardBg = TowardMidGrey(CardBg),
        AccentHex = AccentHex,
        OnAccentHex = OnAccentHex,
        DangerHex = Muted(DangerHex),
        DangerSoftHex = Muted(DangerSoftHex),
        DangerBorderHex = Muted(DangerBorderHex),
        ScrimHex = ScrimHex,
        PopoverShadow = PopoverShadow,
        CardShadow = CardShadow,
        PresenceOnlineHex = PresenceOnlineHex,
        PresenceAwayHex = PresenceAwayHex,
        PresenceDndHex = PresenceDndHex,
        PresenceOfflineHex = PresenceOfflineHex,
        RowRadius = RowRadius,
        GroundTopHex = GroundTopHex is null ? null : TowardMidGrey(GroundTopHex),
        GroundBottomHex = GroundBottomHex is null ? null : TowardMidGrey(GroundBottomHex),
        AccentDeepHex = AccentDeepHex,
        Relief = Relief,
        Sidebar = Sidebar is { } s ? s with
        {
            Bg = TowardMidGrey(s.Bg),
            Rail = TowardMidGrey(s.Rail),
            Hover = TowardMidGrey(s.Hover),
            Divider = TowardMidGrey(s.Divider),
            TextPrimary = Mix(s.TextPrimary, s.Bg, TextSoftening),
            AccentSoft = TowardMidGrey(s.AccentSoft),
        } : null,
    };

    private static string TowardMidGrey(string hex) => Mix(hex, "#808080", SurfaceSoftening);

    /// <summary>How much of its colour the red gives up under reduced contrast.</summary>
    private const double DangerMuting = 0.4;

    /// <summary>
    /// Takes some of the colour out of "#RRGGBB" without changing how light it
    /// is: blended, in linear light, toward the grey of the same luminance. The
    /// contrast against any background is therefore exactly what it was —
    /// "Se déconnecter" stays as readable, and the "Nouveau" label keeps its
    /// white or dark text — only less saturated: #C42B1C becomes about
    /// #A74A46, #F0574A about #CF706A.
    /// </summary>
    internal static string Muted(string hex)
    {
        static double ToLinear(int channel)
        {
            var c = channel / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        static int ToSrgb(double linear)
        {
            var c = linear <= 0.0031308 ? linear * 12.92 : 1.055 * Math.Pow(linear, 1 / 2.4) - 0.055;
            return (int)Math.Round(Math.Clamp(c, 0, 1) * 255);
        }

        var r = ToLinear(Convert.ToInt32(hex.Substring(1, 2), 16));
        var g = ToLinear(Convert.ToInt32(hex.Substring(3, 2), 16));
        var b = ToLinear(Convert.ToInt32(hex.Substring(5, 2), 16));
        var luminance = 0.2126 * r + 0.7152 * g + 0.0722 * b;
        return $"#{ToSrgb(r + (luminance - r) * DangerMuting):X2}{ToSrgb(g + (luminance - g) * DangerMuting):X2}{ToSrgb(b + (luminance - b) * DangerMuting):X2}";
    }

    /// <summary>Blends two "#RRGGBB" strings. Alpha-prefixed values (the scrim) are never passed through here.</summary>
    internal static string Mix(string from, string to, double amount)
    {
        static int Channel(string hex, int index) => Convert.ToInt32(hex.Substring(1 + index * 2, 2), 16);

        var r = (int)Math.Round(Channel(from, 0) + (Channel(to, 0) - Channel(from, 0)) * amount);
        var g = (int)Math.Round(Channel(from, 1) + (Channel(to, 1) - Channel(from, 1)) * amount);
        var b = (int)Math.Round(Channel(from, 2) + (Channel(to, 2) - Channel(from, 2)) * amount);
        return $"#{r:X2}{g:X2}{b:X2}";
    }
}

/// <summary>
/// A sidebar's own colours, for a theme whose sidebar is dark beside a light
/// conversation (or the reverse). Each one stands in, inside the sidebar
/// only, for the token of the same name in <see cref="ThemeDefinition"/>.
/// </summary>
public sealed record SidebarColors
{
    public required string Bg { get; init; }

    /// <summary>The search field's fill.</summary>
    public required string Rail { get; init; }

    public required string Hover { get; init; }
    public required string Divider { get; init; }
    public required string TextPrimary { get; init; }
    public required string TextSecondary { get; init; }
    public required string TextTertiary { get; init; }

    /// <summary>The selected row's tint and its text.</summary>
    public required string AccentSoft { get; init; }
    public required string AccentInk { get; init; }

    /// <summary>Whether the sidebar is the dark side: drives the Fluent chrome inside it (caret, placeholder, scroll bar).</summary>
    public bool IsDark { get; init; } = true;
}
