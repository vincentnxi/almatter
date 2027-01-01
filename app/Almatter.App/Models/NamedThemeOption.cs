using Avalonia.Media;
using Almatter.App.Localization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Almatter.App.Models;

/// <summary>
/// One row of the settings panel's theme menu: three dots showing the
/// theme's ground, text and accent, its name, and whether it is dark or light.
/// The first row, "Almatter", stands for the app's own palette and shows it
/// as the user's own settings currently make it look.
/// </summary>
public sealed partial class NamedThemeOption : ObservableObject
{
    public required AppNamedTheme Theme { get; init; }

    /// <summary>Null for the "Almatter", "Salon", "Graphite", "Sapin" and "Cadran" rows, which follow the user's settings rather than being one fixed palette.</summary>
    public NamedPalette? Palette { get; init; }

    public string Name => Palette?.Name ?? Theme switch
    {
        AppNamedTheme.Salon => "Salon",
        AppNamedTheme.Graphite => "Graphite",
        AppNamedTheme.Sapin => "Sapin",
        AppNamedTheme.Cadran => "Cadran",
        _ => "Almatter",
    };

    // "Light or dark": Salon, Graphite, Sapin and Cadran follow the mode.
    public string Tag => Palette is not null
        ? Palette.IsDark ? Loc.S.ThemeDark : Loc.S.ThemeLight
        : Theme is AppNamedTheme.Salon or AppNamedTheme.Graphite or AppNamedTheme.Sapin or AppNamedTheme.Cadran ? Loc.S.ThemeFollowsModeTag
        : Loc.S.ThemeAlmatterTag;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [ObservableProperty]
    public partial IBrush GroundDot { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial IBrush TextDot { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial IBrush AccentDot { get; set; } = Brushes.Transparent;

    public IBrush RowBackground => IsSelected ? ColorTokens.AccentSoft : Brushes.Transparent;
    public IBrush TextBrush => IsSelected ? ColorTokens.AccentInk : ColorTokens.TextPrimary;
    public IBrush TagBrush => IsSelected ? ColorTokens.AccentInk : ColorTokens.TextTertiary;

    /// <summary>
    /// Called after the palette changes. <paramref name="almatterPalette"/> is
    /// what the row's palette looks like with the user's mode, accent and
    /// contrast settings, for the "Almatter" and "Salon" rows. dots; the other
    /// rows ignore it.
    /// </summary>
    public void RefreshColors(ThemeDefinition almatterPalette, AutumnAccent autumnAccent = AutumnAccent.Rouille)
    {
        if (Palette is { } palette)
        {
            // Automne's accent dot shows the accent the user picked for it.
            var p = NamedThemes.WithAutumnAccent(palette, autumnAccent);
            // A gradient theme's dot shows its gradient, top to bottom.
            GroundDot = ColorTokens.Ground(ThemeDefinition.FromPalette(p));
            TextDot = ColorTokens.Solid(p.Text);
            AccentDot = ColorTokens.Solid(p.Accent);
        }
        else
        {
            GroundDot = ColorTokens.Solid(almatterPalette.BgApp);
            // Light Graphite's middle dot is its dark sidebar, the half that
            // sets it apart. A sidebar on the same side as the conversation
            // (dark Graphite) would barely show, so the text colour it is.
            TextDot = ColorTokens.Solid(almatterPalette.Sidebar is { } side && side.IsDark != almatterPalette.IsDark
                ? side.Bg
                : almatterPalette.TextPrimary);
            AccentDot = ColorTokens.Solid(almatterPalette.AccentHex);
        }
        OnPropertyChanged(nameof(RowBackground));
        OnPropertyChanged(nameof(TextBrush));
        OnPropertyChanged(nameof(TagBrush));
    }

    public void RefreshLanguage() => OnPropertyChanged(nameof(Tag));

    partial void OnIsSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(RowBackground));
        OnPropertyChanged(nameof(TextBrush));
        OnPropertyChanged(nameof(TagBrush));
    }
}
