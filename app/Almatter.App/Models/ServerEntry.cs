using System;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Almatter.App.Models;

/// <summary>One saved server, as the server menu shows it.</summary>
public sealed partial class ServerEntry : ObservableObject
{
    public required string AccountId { get; init; }

    /// <summary>The server's address, shown under its name.</summary>
    public required string BaseUrl { get; init; }

    /// <summary>The address without its scheme: "chat.example.com".</summary>
    public string Host => Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) ? uri.Authority : BaseUrl;

    /// <summary>The team's name when known, the address until then.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Initial))]
    public partial string Name { get; set; } = "";

    /// <summary>The letter in the server's round mark.</summary>
    public string Initial => Name.Length > 0 ? char.ToUpperInvariant(Name[0]).ToString() : "?";

    /// <summary>The one the window shows.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NameWeight))]
    public partial bool IsActive { get; set; }

    /// <summary>The name in bold for the server on screen.</summary>
    public Avalonia.Media.FontWeight NameWeight => IsActive ? Avalonia.Media.FontWeight.Bold : Avalonia.Media.FontWeight.Normal;

    /// <summary>Mentions and private messages not read yet, outside muted channels.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMentionCount), nameof(ShowUnreadDot))]
    public partial int MentionCount { get; set; }

    /// <summary>Some other message not read yet, outside muted channels.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUnreadDot))]
    public partial bool HasUnread { get; set; }

    /// <summary>The server refused the saved session: signing in again is the only way back.</summary>
    [ObservableProperty]
    public partial bool NeedsSignIn { get; set; }

    public bool ShowMentionCount => MentionCount > 0;

    public bool ShowUnreadDot => MentionCount == 0 && HasUnread;
}
