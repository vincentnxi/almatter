using System.Collections.Generic;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Almatter.App.Models;

public sealed partial class ReactionItem : ObservableObject
{
    public required string PostId { get; init; }
    /// <summary>The raw emoji_name (e.g. "+1") sent to the reactions API — Emoji below is only the rendered glyph.</summary>
    public required string EmojiName { get; init; }
    /// <summary>The rendered glyph, or a ":name:" fallback for a custom emoji until Image below has finished loading.</summary>
    public required string Emoji { get; init; }
    public required int Count { get; init; }
    public bool ReactedByMe { get; init; }
    /// <summary>Who reacted, in the server's order. Only turned into names once the pointer first rests on the pill, so building a channel's reactions never costs a user lookup.</summary>
    public IReadOnlyList<string> UserIds { get; init; } = [];

    /// <summary>The hover tooltip ("Alice et Bob ont réagi avec :+1:") — a placeholder until the names have been resolved.</summary>
    [ObservableProperty]
    public partial string ReactorsText { get; set; } = "…";

    /// <summary>Set once a name lookup has started, so moving the pointer in and out doesn't repeat it.</summary>
    public bool ReactorsRequested { get; set; }

    /// <summary>Drops the resolved names after a language change — "Vous" has to become "You" — so the next hover words them afresh.</summary>
    public void ForgetReactors()
    {
        ReactorsRequested = false;
        ReactorsText = "…";
    }

    /// <summary>Set asynchronously for a server custom emoji once its image has downloaded — null (and Emoji's ":name:" fallback shown instead) until then, or permanently if it fails to resolve.</summary>
    [ObservableProperty]
    public partial Bitmap? Image { get; set; }

    // On a theme drawn in relief the pill is a key, held down when it is the
    // reader's own, with no outline: the border takes the key's own colour.
    public IBrush BorderBrush => ColorTokens.Relief is not null ? Background
        : ReactedByMe ? ColorTokens.Accent : ColorTokens.Divider;
    public IBrush TextBrush => !ReactedByMe ? ColorTokens.TextSecondary
        : ColorTokens.Relief is { } relief ? ColorTokens.Solid(relief.LatchedInk) : ColorTokens.AccentInk;
    /// <summary>A filled pill: the accent tint (like a selected channel) for the reader's own reaction, a card for the others.</summary>
    public IBrush Background => ColorTokens.Relief is { } relief
        ? ColorTokens.Solid(ReactedByMe ? relief.Latched : relief.Key)
        : ReactedByMe ? ColorTokens.AccentSoft : ColorTokens.CardBg;

    /// <summary>Called after the accent color or theme changes so an already-built reaction pill repaints in place.</summary>
    public void RefreshColors()
    {
        OnPropertyChanged(nameof(Background));
        OnPropertyChanged(nameof(BorderBrush));
        OnPropertyChanged(nameof(TextBrush));
    }
}
