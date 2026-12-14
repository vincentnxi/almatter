namespace Almatter.App.Models;

/// <summary>
/// The sound a notification makes. Saved as its number in settings.json, so
/// the numbers never change; a retired sound keeps its number unused.
/// </summary>
public enum AppNotificationSound
{
    /// <summary>The system's own notification sound, played by the system with the notification.</summary>
    Default = 0,

    /// <summary>The ones below are Almatter's own (Assets/Sounds, made by tools/generate-notification-sounds.cs).</summary>
    Drop = 1,
    Chime = 2,
    Glass = 3,
    Wood = 4,
    Breath = 5,
    Bubble = 6,
}
