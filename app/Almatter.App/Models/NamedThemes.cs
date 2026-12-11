using System.Collections.Generic;
using System.Linq;

namespace Almatter.App.Models;

/// <summary>
/// One named theme's colours, in the vocabulary of the palette files they
/// come from rather than in Almatter's own: ThemeDefinition.FromPalette maps
/// them onto the app's tokens and derives the few the files leave out.
/// </summary>
public sealed record NamedPalette
{
    public required AppNamedTheme Id { get; init; }

    /// <summary>A proper name, the same in every language.</summary>
    public required string Name { get; init; }

    public required bool IsDark { get; init; }
    public required string Window { get; init; }
    public required string Panel { get; init; }
    public required string Surface { get; init; }
    public required string SurfaceHover { get; init; }
    public required string SurfaceActive { get; init; }
    public required string Outline { get; init; }
    public required string Text { get; init; }
    public required string Secondary { get; init; }
    public required string Dim { get; init; }
    public required string Accent { get; init; }
    public required string OnAccent { get; init; }
    public required string Danger { get; init; }
    public required string Warning { get; init; }

    /// <summary>The "online" presence dot. Most palette files have no green; those fall back to Almatter's own.</summary>
    public string? Online { get; init; }

    /// <summary>
    /// Top and bottom of a gradient drawn behind the whole window, or null
    /// for a plain one. When set, Window, Panel and Surface are still needed:
    /// they are the solid colours for the places a gradient can't go (code
    /// blocks, cards, rings around presence dots), so pick them to sit on it.
    /// </summary>
    public string? GroundTop { get; init; }
    public string? GroundBottom { get; init; }

    /// <summary>
    /// The selected sidebar row's tint and its text, for a palette that wants
    /// its own rather than the ones ColorTokens derives from the accent. Both
    /// or neither. Only the sidebar takes them: the accent tint elsewhere
    /// (reactions, file icons) stays derived.
    /// </summary>
    public string? SelectedRow { get; init; }
    public string? SelectedInk { get; init; }

    /// <summary>
    /// The accent as text (links, mentions), for a palette whose accent is
    /// fine as a surface but too dark to read as text on its ground. Null
    /// when the accent reads as it is.
    /// </summary>
    public string? AccentText { get; init; }
}

/// <summary>
/// The named themes on offer, in the order the settings panel lists them.
///
/// Nord comes from the shared palettes of fastframe-theme
/// (https://github.com/crmne/fastframe, MIT), which adapts Nord, MIT as
/// well: see licenses/README.md. The values are copied by hand rather than
/// read from a JSON file at startup, so there is no file to parse and
/// nothing a user's disk can feed in.
///
/// Automne's ground and text come from Miasma by xero
/// (https://github.com/xero/miasma.nvim, CC0: public domain, no conditions);
/// its danger red and the shades that make its accents readable are
/// Almatter's own.
///
/// The others (the gradient pair Aube and Crépuscule, Escale, Cardamome, Papier)
/// were designed for Almatter, from scratch, and are under the app's own
/// licence. Salon, Almatter's own as well, follows the light/dark mode and
/// so lives in ThemeDefinition rather than here; the settings panel lists
/// it after Crépuscule.
///
/// A palette only changes colours: every theme keeps Almatter's layout,
/// shapes and fonts.
/// </summary>
public static class NamedThemes
{
    public static readonly IReadOnlyList<NamedPalette> All =
    [
        // The gradient pair: the ground fades from a cooler top to a dark
        // bottom across the whole window. Window is the bottom; Panel is
        // roughly what the sidebar's veil gives over the gradient's middle.
        new()
        {
            Id = AppNamedTheme.Aube, Name = "Aube", IsDark = true,
            GroundTop = "#463440", GroundBottom = "#1e1b1f",
            Window = "#1e1b1f", Panel = "#261e24", Surface = "#32282f", SurfaceHover = "#3a3037", SurfaceActive = "#4a3e46",
            Outline = "#3b3138", Text = "#f0e7ea", Secondary = "#c0b2b8", Dim = "#978a90",
            Accent = "#f4ad72", OnAccent = "#1e1b1f", Danger = "#ee6e74", Warning = "#e5c15e", Online = "#8cc483",
        },
        new()
        {
            Id = AppNamedTheme.Crepuscule, Name = "Crépuscule", IsDark = true,
            GroundTop = "#3b3650", GroundBottom = "#1f1a1f",
            Window = "#1f1a1f", Panel = "#221e2a", Surface = "#2e2938", SurfaceHover = "#36303f", SurfaceActive = "#453e50",
            Outline = "#38323f", Text = "#efe7e6", Secondary = "#bdb2b4", Dim = "#958a8e",
            Accent = "#f7a382", OnAccent = "#1f1a1f", Danger = "#ef6f6f", Warning = "#e8bb5c", Online = "#8fc77a",
        },
        new()
        {
            Id = AppNamedTheme.Nord, Name = "Nord", IsDark = true,
            Window = "#2e3440", Panel = "#333945", Surface = "#3c424e", SurfaceHover = "#424854", SurfaceActive = "#4d535e",
            Outline = "#505662", Text = "#d8dee9", Secondary = "#a5abb6", Dim = "#838995",
            Accent = "#81a1c1", OnAccent = "#2e3440", Danger = "#bf616a", Warning = "#ebcb8b",
        },

        // Almatter's own. Text 13,5:1, secondary 7,4:1, dim 4,3:1, accent 8,6:1.
        new()
        {
            Id = AppNamedTheme.Cardamome, Name = "Cardamome", IsDark = true,
            Window = "#1b1d19", Panel = "#20231e", Surface = "#282b25", SurfaceHover = "#2f332c", SurfaceActive = "#393e35",
            Outline = "#363a32", Text = "#e4e6dc", Secondary = "#a9ad9f", Dim = "#7d8174",
            Accent = "#a3c27f", OnAccent = "#1b1d19", Danger = "#e5735f", Warning = "#d9b55a", Online = "#7fc29b",
        },
        // Sailor Blue #0F445C for the sidebar, a deeper navy for the
        // conversation, tangerine #FF8449 for the accent. The tangerine is
        // only 4,3:1 on Sailor Blue itself, which is why the conversation is
        // darker: 5,8:1 there, 5,0:1 on cards and in the composer. White on
        // the tangerine is 2,4:1, so badges and the send button carry the
        // navy instead (5,8:1).
        // On the conversation: text 12,1:1, secondary 8,4:1, dim 6,4:1.
        // On the sidebar: text 9,0:1, secondary 6,3:1, dim 4,8:1. The
        // selected row sinks to a dark navy with light tangerine text, 6,4:1;
        // the derived tint would have been a greyish blue, lighter than the
        // sidebar.
        new()
        {
            Id = AppNamedTheme.Escale, Name = "Escale", IsDark = true,
            Window = "#0a2f40", Panel = "#0f445c", Surface = "#0d3a4f", SurfaceHover = "#195c7a", SurfaceActive = "#1f5a75",
            Outline = "#17485f", Text = "#e8eff2", Secondary = "#bacbd3", Dim = "#9ab3be",
            Accent = "#ff8449", OnAccent = "#0a2f40", Danger = "#ff7a85", Warning = "#e3b341", Online = "#5fc48a",
            SelectedRow = "#0a3347", SelectedInk = "#ff9a66",
        },
        // A paper grey #F3F1EC for the conversation beside a darker stone
        // #DAD6CD for the sidebar, both barely warm, with a muted terracotta
        // accent. Replaced Crème, which was the same idea but more orange.
        // On the conversation: text 13,8:1, secondary 6,9:1, dim 4,7:1,
        // accent 5,1:1. On the sidebar: text 10,7:1, secondary 5,4:1, dim
        // 3,6:1 (Crème's was 3,3:1 there). Paper on the accent (badges,
        // send button) 5,5:1. The selected row lifts to the conversation's
        // paper with the name kept in ink, 13,8:1: no terracotta there, the
        // user preferred it plain (links, badges and counts keep the accent).
        new()
        {
            Id = AppNamedTheme.Papier, Name = "Papier", IsDark = false,
            Window = "#f3f1ec", Panel = "#dad6cd", Surface = "#ece9e3", SurfaceHover = "#cdc8be", SurfaceActive = "#c1bdb5",
            Outline = "#cfcac1", Text = "#252420", Secondary = "#54524e", Dim = "#6d6c67",
            Accent = "#9e4f33", OnAccent = "#faf9f6", Danger = "#a8382b", Warning = "#a86a00", Online = "#3d7a4c",
            SelectedRow = "#f3f1ec", SelectedInk = "#252420",
        },
        // Miasma's fog: ground #222222 and text #C2C2B0 as they are, a
        // darker sidebar, warm greys in between. The accent here is Rouille,
        // the default; WithAutumnAccent swaps in the user's choice.
        // On the conversation: text 8,8:1, secondary 6,5:1, dim 5,2:1
        // (4,7:1 in the composer). Miasma has no true red (its "red" is a
        // brown), so the danger red is a fallen-leaf one of ours. The
        // selected row follows the accent (see AutumnAccents); Rouille's
        // is the default here.
        new()
        {
            Id = AppNamedTheme.Automne, Name = "Automne", IsDark = true,
            Window = "#222222", Panel = "#1a1a19", Surface = "#2a2a28", SurfaceHover = "#32322f", SurfaceActive = "#3d3d38",
            Outline = "#33332f", Text = "#c2c2b0", Secondary = "#a6a696", Dim = "#949485",
            Accent = "#BB7744", OnAccent = "#1A1A19", AccentText = "#D08A5A",
            Danger = "#d67a5e", Warning = "#c9a554", Online = "#7fa67f",
            SelectedRow = "#3a2d22", SelectedInk = "#d9a17b",
        },
    ];

    /// <summary>The palette for a saved choice, or null for None and for any number this version does not know.</summary>
    public static NamedPalette? Find(AppNamedTheme id) =>
        id == AppNamedTheme.None ? null : All.FirstOrDefault(p => p.Id == id);

    /// <summary>Automne with the user's accent; any other palette as it is.</summary>
    public static NamedPalette WithAutumnAccent(NamedPalette palette, AutumnAccent accent)
    {
        if (palette.Id != AppNamedTheme.Automne)
        {
            return palette;
        }
        var (fill, onFill, text, row, rowInk) = AutumnAccents.Colors(AutumnAccents.Known(accent));
        return palette with { Accent = fill, OnAccent = onFill, AccentText = text, SelectedRow = row, SelectedInk = rowInk };
    }
}
