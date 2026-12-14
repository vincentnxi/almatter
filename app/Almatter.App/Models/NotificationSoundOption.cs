using Avalonia.Media;
using Almatter.App.Localization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Almatter.App.Models;

/// <summary>One row of the Son page's sound menu.</summary>
public sealed partial class NotificationSoundOption : ObservableObject
{
    public required AppNotificationSound Sound { get; init; }

    public string Name => Sound switch
    {
        AppNotificationSound.Drop => Loc.S.SoundDrop,
        AppNotificationSound.Chime => Loc.S.SoundChime,
        AppNotificationSound.Glass => Loc.S.SoundGlass,
        AppNotificationSound.Wood => Loc.S.SoundWood,
        AppNotificationSound.Breath => Loc.S.SoundBreath,
        AppNotificationSound.Bubble => Loc.S.SoundBubble,
        _ => Loc.S.SoundDefault,
    };

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    public IBrush RowBackground => IsSelected ? ColorTokens.AccentSoft : Brushes.Transparent;
    public IBrush TextBrush => IsSelected ? ColorTokens.AccentInk : ColorTokens.TextPrimary;

    public void RefreshColors()
    {
        OnPropertyChanged(nameof(RowBackground));
        OnPropertyChanged(nameof(TextBrush));
    }

    public void RefreshLanguage() => OnPropertyChanged(nameof(Name));

    partial void OnIsSelectedChanged(bool value) => RefreshColors();
}
