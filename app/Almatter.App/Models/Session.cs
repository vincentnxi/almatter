using System.Collections.Generic;
using Almatter.App.Interop;

namespace Almatter.App.Models;

/// <summary>An authenticated connection to one Mattermost server.</summary>
public sealed record Session(string BaseUrl, string Token, UserDto User)
{
    /// <summary>
    /// The saved server this session belongs to, as the core knows it: its
    /// cache, fetched files and live connection are kept under this id. Empty
    /// only in a session saved before several servers could be, until
    /// <see cref="Services.SessionStore"/> gives it one.
    /// </summary>
    public string AccountId { get; init; } = "";

    /// <summary>
    /// The team's name the last time it was seen, so the server list can name
    /// every saved server without opening each one's cache. Empty until the
    /// first channel list has loaded.
    /// </summary>
    public string TeamName { get; init; } = "";
}

/// <summary>Every saved server, and which one the window shows.</summary>
public sealed class SavedSessions
{
    public List<Session> Servers { get; set; } = [];

    public string ActiveAccountId { get; set; } = "";
}
