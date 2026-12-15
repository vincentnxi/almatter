namespace Almatter.App.Models;

/// <summary>The green pastille on a notification's picture: what kind of message aimed at this user it is, if any.</summary>
public enum NotificationBadge
{
    None,
    /// <summary>"@": a mention, a reply in their thread, a link to or a reaction on one of their messages.</summary>
    Mention,
    /// <summary>A speech bubble: anything in a private conversation, group ones included.</summary>
    Private,
}

/// <summary>A resolved, ready-to-show desktop notification — a message, or a reaction to one of this user's own — carrying enough to also jump to the message on click.</summary>
public sealed class DesktopNotification
{
    public required string Title { get; init; }
    public required string Text { get; init; }
    public required string ChannelId { get; init; }
    public required string PostId { get; init; }

    /// <summary>The saved server it comes from; empty for the one the window shows. A click on another one switches to it first.</summary>
    public string AccountId { get; init; } = "";

    /// <summary>
    /// Aimed at this user — a mention, a private message, a reply in a
    /// thread they started, a link to one of their messages, or a reaction to
    /// one — rather than just any message in a channel they're in. Shown so
    /// it stands out from the rest.
    /// </summary>
    public bool IsPersonal => Badge != NotificationBadge.None;

    /// <summary>Which pastille the picture carries; <see cref="NotificationBadge.None"/> for an ordinary message.</summary>
    public NotificationBadge Badge { get; init; }

    /// <summary>Always for a personal one; for the rest, only when the user asked for a sound on every message.</summary>
    public bool PlaysSound { get; init; }

    /// <summary>Which sound, when <see cref="PlaysSound"/>: the one chosen on the Son page.</summary>
    public AppNotificationSound Sound { get; init; }

    /// <summary>The cached profile picture of whoever wrote or reacted; null when it couldn't be had in time.</summary>
    public string? AvatarPath { get; init; }

    /// <summary>Their initials and avatar colour, drawn instead when there is no picture — as in the app.</summary>
    public string Initials { get; init; } = "";
    public string AvatarHex { get; init; } = "";
}
