using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Almatter.App.Diagnostics;
using Almatter.App.Interop;
using Almatter.App.Models;
using Avalonia.Threading;

namespace Almatter.App.Services;

/// <summary>
/// The saved servers while the app runs: the list the server menu shows,
/// which one the window has, and a <see cref="BackgroundAccount"/> watching
/// each of the others. Lives as long as the process — windows come and go
/// (switching servers opens a new one) and read it from here.
/// UI thread only.
/// </summary>
internal sealed class AccountHub
{
    public static AccountHub Instance { get; } = new();

    private readonly Dictionary<string, BackgroundAccount> _watchers = [];

    private AccountHub()
    {
        MattermostService.SessionExpired += accountId =>
            Dispatcher.UIThread.Post(() => OnSessionExpired(accountId));
    }

    /// <summary>Every saved server, in the order they were added.</summary>
    public ObservableCollection<ServerEntry> Servers { get; } = [];

    public string ActiveAccountId { get; private set; } = "";

    /// <summary>A server in the background has something to show.</summary>
    public event EventHandler<DesktopNotification>? NotificationReceived;

    /// <summary>A server in the background has new unread counts: the taskbar badge and the menu's pastille follow.</summary>
    public event EventHandler? BackgroundUnreadChanged;

    /// <summary>Mentions and private messages unread on the servers the window is not showing.</summary>
    public int BackgroundMentionCount => _watchers.Values.Sum(w => w.MentionCount);

    /// <summary>Some other message unread on a server the window is not showing.</summary>
    public bool BackgroundHasUnread => _watchers.Values.Any(w => w.HasUnread);

    /// <summary>More than one server saved: the server menu is worth opening.</summary>
    public bool HasSeveralServers => Servers.Count > 1;

    /// <summary>
    /// Makes <paramref name="accountId"/> the server the window shows: its
    /// watcher stops (the window's view model takes over its queues), and
    /// every other saved server gets one. Also brings the list in line with
    /// what <see cref="SessionStore"/> holds, so it is what to call after a
    /// server is added or removed too.
    /// </summary>
    public void Activate(string accountId)
    {
        ActiveAccountId = accountId;
        var saved = SessionStore.LoadAll().Servers;

        foreach (var gone in _watchers.Keys.Where(id => saved.All(s => s.AccountId != id)).ToList())
        {
            StopWatcher(gone);
        }
        for (var i = Servers.Count - 1; i >= 0; i--)
        {
            if (saved.All(s => s.AccountId != Servers[i].AccountId))
            {
                Servers.RemoveAt(i);
            }
        }

        foreach (var session in saved)
        {
            var entry = Servers.FirstOrDefault(e => e.AccountId == session.AccountId);
            if (entry is null)
            {
                entry = new ServerEntry { AccountId = session.AccountId, BaseUrl = session.BaseUrl };
                Servers.Add(entry);
            }
            entry.Name = session.TeamName.Length > 0 ? session.TeamName : entry.Host;
            entry.IsActive = session.AccountId == accountId;

            if (entry.IsActive)
            {
                StopWatcher(session.AccountId);
                entry.MentionCount = 0;
                entry.HasUnread = false;
            }
            else if (!entry.NeedsSignIn && !_watchers.ContainsKey(session.AccountId))
            {
                StartWatcher(session);
            }
        }
        BackgroundUnreadChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The window learned the team's name of the server it shows.</summary>
    public void SetActiveTeamName(string teamName)
    {
        if (Servers.FirstOrDefault(e => e.AccountId == ActiveAccountId) is { } entry && teamName.Length > 0)
        {
            entry.Name = teamName;
        }
        SessionStore.RememberTeamName(ActiveAccountId, teamName);
    }

    /// <summary>A sign-in again on a server whose session had run out.</summary>
    public void ClearNeedsSignIn(string accountId)
    {
        if (Servers.FirstOrDefault(e => e.AccountId == accountId) is { } entry)
        {
            entry.NeedsSignIn = false;
        }
    }

    /// <summary>Stops every watcher — the app is closing.</summary>
    public void StopAll()
    {
        foreach (var id in _watchers.Keys.ToList())
        {
            StopWatcher(id);
        }
    }

    private void StartWatcher(Session session)
    {
        var watcher = new BackgroundAccount(session);
        watcher.Changed += w => Dispatcher.UIThread.Post(() => OnWatcherChanged(w));
        watcher.NotificationReady += n =>
        {
            // Ids, never the text: a log is what gets attached to a bug report.
            CrashLogger.Write("background server", $"notification for {n.PostId}@{n.ChannelId} from account {n.AccountId}");
            Dispatcher.UIThread.Post(() => NotificationReceived?.Invoke(this, n));
        };
        _watchers[session.AccountId] = watcher;
        watcher.Start();
    }

    private void StopWatcher(string accountId)
    {
        if (_watchers.Remove(accountId, out var watcher))
        {
            watcher.Stop();
        }
    }

    private void OnWatcherChanged(BackgroundAccount watcher)
    {
        // A watcher stopped meanwhile (its server now on screen, or removed)
        // must not write over what the window shows.
        if (!_watchers.TryGetValue(watcher.Session.AccountId, out var current) || !ReferenceEquals(current, watcher))
        {
            return;
        }
        if (Servers.FirstOrDefault(e => e.AccountId == watcher.Session.AccountId) is { } entry)
        {
            entry.MentionCount = watcher.MentionCount;
            entry.HasUnread = watcher.HasUnread;
            if (watcher.TeamName.Length > 0 && entry.Name != watcher.TeamName)
            {
                entry.Name = watcher.TeamName;
                SessionStore.RememberTeamName(watcher.Session.AccountId, watcher.TeamName);
            }
        }
        BackgroundUnreadChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// A server in the background refused its session: its watcher stops
    /// (every call would fail the same way) and the menu says to sign in
    /// again. The one on screen is the window's to handle.
    /// </summary>
    private void OnSessionExpired(string? accountId)
    {
        if (accountId is null || accountId == ActiveAccountId)
        {
            return;
        }
        if (_watchers.ContainsKey(accountId))
        {
            CrashLogger.Write("background server", "the server refused the session token; asking to sign in again");
            StopWatcher(accountId);
            _ = StopLiveConnectionAsync(accountId);
        }
        if (Servers.FirstOrDefault(e => e.AccountId == accountId) is { } entry)
        {
            entry.NeedsSignIn = true;
            entry.MentionCount = 0;
            entry.HasUnread = false;
        }
        BackgroundUnreadChanged?.Invoke(this, EventArgs.Empty);
    }

    private static async System.Threading.Tasks.Task StopLiveConnectionAsync(string accountId)
    {
        try
        {
            await new MattermostService(accountId).StopWebSocketAsync();
        }
        catch (MattermostServiceException)
        {
        }
    }
}
