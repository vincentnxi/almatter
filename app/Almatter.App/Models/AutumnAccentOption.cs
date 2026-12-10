using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Almatter.App.Models;

/// <summary>One swatch of the Automne theme's accent picker in the settings panel.</summary>
public sealed partial class AutumnAccentOption : ObservableObject
{
    public required AutumnAccent Accent { get; init; }

    public string Name => AutumnAccents.Name(Accent);

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    public IBrush SwatchBrush => ColorTokens.Solid(AutumnAccents.Colors(Accent).Fill);

    /// <summary>A ring in the swatch's own colour around the one in use.</summary>
    public IBrush RingBrush => IsSelected ? SwatchBrush : Brushes.Transparent;

    public void RefreshLanguage() => OnPropertyChanged(nameof(Name));

    partial void OnIsSelectedChanged(bool value) => OnPropertyChanged(nameof(RingBrush));
}
