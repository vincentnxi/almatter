using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Almatter.App.Diagnostics;
using Almatter.App.Interop;
using Almatter.App.Localization;
using Almatter.App.Models;
using Almatter.App.ViewModels;

namespace Almatter.App.Services;

/// <summary>
/// A saved server the window is not showing. Its live connection stays up in
/// the core, so its cache keeps filling; this watches it on the UI's behalf:
/// desktop notifications for its mentions and messages, its unread counts for
/// the server menu and the taskbar, its queued messages sent, and the user
/// kept "online" there while they are at the keyboard.
///
/// Far lighter than the window's own view model: no lists of messages, no
/// pictures, a cache read every few seconds. Started when the server goes to
/// the background, stopped when the window shows it again — the view model
/// then drains the same queues itself.
/// </summary>
internal sealed class BackgroundAccount
{
    /// <summary>How often the queues are drained. A notification a few seconds late is fine for a server not on screen.</summary>
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan OutboxFlushInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ActivityReportInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StatusRefreshInterval = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan IdleThreshold = TimeSpan.FromMinutes(5);

    private readonly MattermostService _service;
    private CancellationTokenSource? _cts;
    private string _myStatus = "online";

    public BackgroundAccount(Session session)
    {
        Session = session;
        _service = new MattermostService(session.AccountId);
    }

    public Session Session { get; }

    public int MentionCount { get; private set; }

    public bool HasUnread { get; private set; }

    /// <summary>The team's name, once a channel list or a rename has said it.</summary>
    public string TeamName { get; private set; } = "";

    /// <summary>Raised on the UI thread's behalf (callers marshal) when the unread counts or the team's name changed.</summary>
    public event Action<BackgroundAccount>? Changed;

    /// <summary>A notification ready to show — the server's account id is in it, so a click can switch to it.</summary>
    public event Action<DesktopNotification>? NotificationReady;

    public bool IsRunning => _cts is not null;

    public void Start()
    {
        if (_cts is not null)
        {
            return;
        }
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _ = Task.Run(() => RunAsync(token));
    }

    /// <summary>Stops watching. The live connection is left alone: the window takes this server over, or removing it stops that.</summary>
    public void Stop()
    {
        _cts?.Cancel();
        _cts = null;
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await CatchUpAsync();
            try
            {
                // A no-op when the connection is already up (the window had it).
                await _service.StartWebSocketAsync(Session.BaseUrl, Session.Token, Session.User.Id);
            }
            catch (MattermostServiceException ex)
            {
                CrashLogger.Write("background server", $"live connection not started: {ex.Message}");
            }
            await RefreshStatusAsync();

            long? seenResyncs = null;
            long? seenCacheResets = null;
            var lastFlushAt = DateTime.MinValue;
            var lastActivityAt = DateTime.MinValue;
            var lastStatusAt = DateTime.UtcNow;

            while (!cancellationToken.IsCancellationRequested)
            {
                await RefreshUnreadAsync();
                try
                {
                    await Task.Delay(Interval, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                try
                {
                    var (mentions, reactions, resyncs, cacheResets, statuses, teams) = await _service.GetAndClearNotificationEventsAsync();
                    if (statuses.FirstOrDefault(s => s.UserId == Session.User.Id) is { } mine)
                    {
                        _myStatus = mine.Status;
                    }
                    if (teams.FirstOrDefault() is { } renamed && renamed.DisplayName.Length > 0 && renamed.DisplayName != TeamName)
                    {
                        TeamName = renamed.DisplayName;
                        Changed?.Invoke(this);
                    }
                    // A reconnection, or a cache replaced: the channel list
                    // and its read state are fetched anew, as the window does.
                    if ((seenResyncs is { } r && r != resyncs) || (seenCacheResets is { } c && c != cacheResets))
                    {
                        await CatchUpAsync();
                    }
                    seenResyncs = resyncs;
                    seenCacheResets = cacheResets;

                    if (mentions.Count + reactions.Count > 0)
                    {
                        await NotifyAsync(mentions, reactions);
                    }
                }
                catch (Exception ex)
                {
                    CrashLogger.Write("background server: a poll failed", ex);
                }

                var now = DateTime.UtcNow;
                if (now - lastFlushAt >= OutboxFlushInterval)
                {
                    lastFlushAt = now;
                    await FlushOutboxAsync();
                }
                if (now - lastActivityAt >= ActivityReportInterval)
                {
                    lastActivityAt = now;
                    await ReportActivityAsync();
                }
                if (now - lastStatusAt >= StatusRefreshInterval)
                {
                    lastStatusAt = now;
                    await RefreshStatusAsync();
                }
            }
        }
        catch (Exception ex)
        {
            // Nothing escapes a background task unseen.
            CrashLogger.Write("background server: the watch ended", ex);
        }
    }

    /// <summary>
    /// Fetches the teams and their channels with this user's read state —
    /// what happened while the app was closed, or the connection down. Best
    /// effort: offline, the cache's counts are used as they are.
    /// </summary>
    private async Task CatchUpAsync()
    {
        try
        {
            var teams = await _service.GetTeamsAsync(Session.BaseUrl, Session.Token);
            foreach (var team in teams)
            {
                await _service.GetChannelsAsync(Session.BaseUrl, Session.Token, team.Id);
            }
            if (teams.FirstOrDefault() is { } first && first.DisplayName != TeamName)
            {
                TeamName = first.DisplayName;
                Changed?.Invoke(this);
            }
        }
        catch (MattermostServiceException ex)
        {
            CrashLogger.Write("background server", $"catch-up failed, keeping the cached counts: {ex.Message}");
        }
    }

    private async Task<List<ChannelDto>> CachedChannelsAsync()
    {
        var channels = new List<ChannelDto>();
        foreach (var team in await _service.GetCachedTeamsAsync())
        {
            channels.AddRange(await _service.GetCachedChannelsAsync(team.Id));
        }
        // Direct and group messages belong to no team; the core files them
        // under every team's list, so the same one can come back twice.
        return channels.DistinctBy(c => c.Id).ToList();
    }

    private async Task RefreshUnreadAsync()
    {
        try
        {
            var unmuted = (await CachedChannelsAsync()).Where(c => !c.IsMuted).ToList();
            var mentions = (int)unmuted.Sum(c => c.MentionCount);
            var hasUnread = unmuted.Any(c => c.TotalMsgCount > c.MsgCount);
            if (mentions != MentionCount || hasUnread != HasUnread)
            {
                MentionCount = mentions;
                HasUnread = hasUnread;
                Changed?.Invoke(this);
            }
        }
        catch
        {
            // A cache read hiccup — the next tick tries again.
        }
    }

    private async Task NotifyAsync(List<MentionEventDto> mentions, List<ReactionEventDto> reactions)
    {
        var status = _myStatus switch
        {
            "dnd" => PresenceStatus.DoNotDisturb,
            "away" => PresenceStatus.Away,
            "offline" => PresenceStatus.Offline,
            _ => PresenceStatus.Online,
        };
        var channels = (await CachedChannelsAsync()).ToDictionary(c => c.Id);
        var settings = SettingsStore.Load();

        foreach (var mention in mentions)
        {
            channels.TryGetValue(mention.ChannelId, out var channel);
            if (!MainViewModel.ShouldNotify(isAlreadyReading: false, channel?.IsMuted ?? false, status))
            {
                continue;
            }
            var (name, initials) = await AuthorAsync(mention.AuthorId);
            var plain = MessageTextParser.ToPlainText(mention.Message);
            var badge = MainViewModel.NotificationBadgeFor(mention.IsMention, channel?.Type);
            NotificationReady?.Invoke(new DesktopNotification
            {
                Title = Title(name, channel),
                Text = plain.Length > 140 ? TextTruncation.Head(plain, 140) + "…" : plain,
                ChannelId = mention.ChannelId,
                PostId = mention.PostId,
                AccountId = Session.AccountId,
                Badge = badge,
                PlaysSound = badge != NotificationBadge.None || settings.SoundForAllMessages,
                Sound = settings.NotificationSound,
                AvatarPath = await AvatarPathAsync(mention.AuthorId),
                Initials = initials,
                AvatarHex = MainViewModel.AvatarColorFor(mention.AuthorId),
            });
        }

        foreach (var reaction in reactions)
        {
            channels.TryGetValue(reaction.ChannelId, out var channel);
            if (!MainViewModel.ShouldNotify(isAlreadyReading: false, channel?.IsMuted ?? false, status))
            {
                continue;
            }
            var (name, initials) = await AuthorAsync(reaction.UserId);
            var glyph = EmojiShortcodes.ToGlyph(reaction.EmojiName);
            var plain = MessageTextParser.ToPlainText(reaction.Message);
            var excerpt = plain.Length > 100 ? TextTruncation.Head(plain, 100) + "…" : plain;
            NotificationReady?.Invoke(new DesktopNotification
            {
                Title = Title(name, channel),
                Text = excerpt.Length == 0 ? Loc.S.ReactedToYourMessage(glyph) : Loc.S.ReactedToQuote(glyph, excerpt),
                ChannelId = reaction.ChannelId,
                PostId = reaction.PostId,
                AccountId = Session.AccountId,
                Badge = MainViewModel.NotificationBadgeFor(isMention: true, channel?.Type),
                PlaysSound = true,
                Sound = settings.NotificationSound,
                AvatarPath = await AvatarPathAsync(reaction.UserId),
                Initials = initials,
                AvatarHex = MainViewModel.AvatarColorFor(reaction.UserId),
            });
        }
    }

    /// <summary>
    /// "Person · channel — team", or "Person — team" for a direct message:
    /// the team names the server, which the window is not showing.
    /// </summary>
    private string Title(string personName, ChannelDto? channel)
    {
        var where = channel is null || channel.Type == "D" || channel.DisplayName.Length == 0
            ? personName
            : $"{personName} · {channel.DisplayName}";
        var server = TeamName.Length > 0 ? TeamName : new ServerEntry { AccountId = "", BaseUrl = Session.BaseUrl }.Host;
        return $"{where} — {server}";
    }

    private async Task<(string Name, string Initials)> AuthorAsync(string userId)
    {
        try
        {
            if ((await _service.GetCachedUsersAsync([userId])).FirstOrDefault() is { } user)
            {
                return (user.DisplayName, user.Initials);
            }
        }
        catch
        {
        }
        return (Loc.S.Someone, "?");
    }

    private async Task<string?> AvatarPathAsync(string userId)
    {
        try
        {
            return await _service.GetUserAvatarPathAsync(Session.BaseUrl, Session.Token, userId).WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
            return null;
        }
    }

    private async Task FlushOutboxAsync()
    {
        try
        {
            if ((await _service.GetCachedOutboxAsync()).Count > 0)
            {
                await _service.FlushOutboxAsync(Session.BaseUrl, Session.Token);
            }
        }
        catch
        {
            // Still offline — the next flush tries again.
        }
    }

    /// <summary>At the keyboard: the server is told, or it would show this user away there after five minutes.</summary>
    private async Task ReportActivityAsync()
    {
        if (SystemIdle.IdleTime() is { } idle && idle >= IdleThreshold)
        {
            return;
        }
        try
        {
            await _service.SendActiveStatusAsync(true);
        }
        catch
        {
        }
    }

    private async Task RefreshStatusAsync()
    {
        try
        {
            if ((await _service.GetStatusesAsync(Session.BaseUrl, Session.Token, [Session.User.Id])).FirstOrDefault() is { } mine)
            {
                _myStatus = mine.Status;
            }
        }
        catch
        {
        }
    }
}
