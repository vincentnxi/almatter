using Almatter.App.Localization;

namespace Almatter.App.Models;

/// <summary>
/// The accent of the Automne theme, picked in the settings panel while that
/// theme is in force. Kept apart from <see cref="AppAccent"/>, which belongs
/// to Almatter's own palette and stays as the user left it.
///
/// The numbers are what settings.json stores, so they never change meaning.
/// </summary>
public enum AutumnAccent
{
    Rouille = 0,
    Or = 1,
    Mousse = 2,
}

/// <summary>
/// The colours behind each <see cref="AutumnAccent"/>, all on Automne's
/// #222222 ground. Fill is the accent as a surface (badges, send button,
/// unread dots); OnFill is drawn on it; Text is the accent as text (links,
/// mentions), set apart from Fill only where the fill itself is too dark to
/// read as text.
///
/// - Rouille: Miasma's #BB7744 is 4,4:1 as text, so links take #D08A5A (5,7:1).
/// - Or: Miasma's #C9A554 reads as it is (6,8:1).
/// - Mousse: Miasma's #5F875F carries neither dark nor light text at 4,5:1,
///   so the fill is lifted a touch to #6A926A (dark text 4,9:1) and links
///   take #7FA67F (5,8:1).
///
/// Row and RowInk tint the selected channel row: the fill mixed one part in
/// five into the #1a1a19 sidebar (as far from it as the old neutral row),
/// with the accent lightened by a fifth as its ink, 5,9:1 to 6,2:1.
/// </summary>
public static class AutumnAccents
{
    public static readonly AutumnAccent[] All = [AutumnAccent.Rouille, AutumnAccent.Or, AutumnAccent.Mousse];

    public static (string Fill, string OnFill, string? Text, string Row, string RowInk) Colors(AutumnAccent accent) => accent switch
    {
        AutumnAccent.Or => ("#C9A554", "#1A1A19", null, "#3d3625", "#d4b776"),
        AutumnAccent.Mousse => ("#6A926A", "#1A1A19", "#7FA67F", "#2a3229", "#99b899"),
        _ => ("#BB7744", "#1A1A19", "#D08A5A", "#3a2d22", "#d9a17b"),
    };

    /// <summary>A saved value this version knows, or Rouille.</summary>
    public static AutumnAccent Known(AutumnAccent accent) =>
        System.Array.IndexOf(All, accent) >= 0 ? accent : AutumnAccent.Rouille;

    public static string Name(AutumnAccent accent) => accent switch
    {
        AutumnAccent.Or => Loc.S.AutumnAccentGold,
        AutumnAccent.Mousse => Loc.S.AutumnAccentMoss,
        _ => Loc.S.AutumnAccentRust,
    };
}
