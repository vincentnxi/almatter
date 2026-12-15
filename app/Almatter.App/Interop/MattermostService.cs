using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Tasks;

namespace Almatter.App.Interop;

/// <summary>
/// The only door the rest of the app uses to reach a Mattermost server —
/// wraps the raw JSON-in/JSON-out <see cref="NativeCore.Call"/> bridge with
/// typed requests/responses and runs the (blocking) native call off the UI
/// thread.
/// </summary>
public sealed class MattermostService(string? accountId = null)
{
    /// <summary>
    /// The saved server every call of this service is for: the core keeps a
    /// cache, a folder of fetched files and a live connection per account.
    /// Null only for the calls that need none — the update check, which can
    /// run before anyone has signed in.
    /// </summary>
    public string? AccountId { get; } = accountId;

    /// <summary>
    /// Deletes everything the core keeps for a server being removed: its
    /// live connection is stopped, its cache database and fetched files
    /// deleted. The token must already have been given up.
    /// </summary>
    public static async Task RemoveAccountDataAsync(string accountId)
    {
        await new MattermostService(accountId).CallAsync<JsonObject>(new JsonObject { ["command"] = "remove_account" });
    }
    public async Task<(string Token, UserDto User)> LoginAsync(string baseUrl, string loginId, string password)
    {
        var request = new JsonObject
        {
            ["command"] = "login",
            ["base_url"] = baseUrl,
            ["login_id"] = loginId,
            ["password"] = password,
        };
        var data = await CallAsync<LoginData>(request);
        return (data.Token, data.User);
    }

    /// <summary>Ends the session on the server, so its token stops working anywhere. A token the server already refuses counts as ended, not as an expired session.</summary>
    public async Task LogoutAsync(string baseUrl, string token)
    {
        var request = new JsonObject
        {
            ["command"] = "logout",
            ["base_url"] = baseUrl,
            ["token"] = token,
        };
        await CallAsync<JsonObject>(request);
    }

    public async Task<List<TeamDto>> GetTeamsAsync(string baseUrl, string token)
    {
        var request = new JsonObject
        {
            ["command"] = "get_teams",
            ["base_url"] = baseUrl,
            ["token"] = token,
        };
        var data = await CallAsync<TeamsData>(request);
        return data.Teams;
    }

    public async Task<List<ChannelDto>> GetChannelsAsync(string baseUrl, string token, string teamId)
    {
        var request = new JsonObject
        {
            ["command"] = "get_channels",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["team_id"] = teamId,
        };
        var data = await CallAsync<ChannelsData>(request);
        return data.Channels;
    }

    public async Task<List<PostDto>> GetPostsAsync(string baseUrl, string token, string channelId)
    {
        var request = new JsonObject
        {
            ["command"] = "get_posts",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["channel_id"] = channelId,
        };
        var data = await CallAsync<PostsData>(request);
        return data.Posts;
    }

    /// <summary>
    /// The page of messages just before the oldest one the channel shows,
    /// now cached as part of its history; and whether that reached the
    /// channel's first message (nothing is asked once it has).
    /// </summary>
    public async Task<(List<PostDto> Posts, bool AtStart)> GetOlderPostsAsync(string baseUrl, string token, string channelId)
    {
        var request = new JsonObject
        {
            ["command"] = "get_older_posts",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["channel_id"] = channelId,
        };
        var data = await CallAsync<OlderPostsData>(request);
        return (data.Posts, data.AtStart);
    }

    /// <summary>Whether the channel's very first message is in what it shows. Cache only.</summary>
    public async Task<bool> IsHistoryCompleteAsync(string channelId)
    {
        var data = await CallAsync<HistoryCompleteData>(new JsonObject { ["command"] = "get_history_complete", ["channel_id"] = channelId });
        return data.Complete;
    }

    public async Task<List<UserDto>> GetUsersAsync(string baseUrl, string token, IEnumerable<string> userIds)
    {
        var request = new JsonObject
        {
            ["command"] = "get_users",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["user_ids"] = new JsonArray(userIds.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()),
        };
        var data = await CallAsync<UsersData>(request);
        return data.Users;
    }

    /// <summary>Drives the composer's @mention autocomplete popup — users matching <paramref name="term"/> who are members of <paramref name="channelId"/>.</summary>
    public async Task<List<UserDto>> SearchUsersAsync(string baseUrl, string token, string channelId, string term)
    {
        var request = new JsonObject
        {
            ["command"] = "search_users",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["channel_id"] = channelId,
            ["term"] = term,
        };
        var data = await CallAsync<UsersData>(request);
        return data.Users;
    }

    /// <summary>Reads straight from the local SQLite cache — no network — for instant display and offline reading.</summary>
    public async Task<List<TeamDto>> GetCachedTeamsAsync()
    {
        var data = await CallAsync<TeamsData>(new JsonObject { ["command"] = "get_cached_teams" });
        return data.Teams;
    }

    public async Task<List<ChannelDto>> GetCachedChannelsAsync(string teamId)
    {
        var request = new JsonObject { ["command"] = "get_cached_channels", ["team_id"] = teamId };
        var data = await CallAsync<ChannelsData>(request);
        return data.Channels;
    }

    public async Task<List<PostDto>> GetCachedPostsAsync(string channelId)
    {
        var request = new JsonObject { ["command"] = "get_cached_posts", ["channel_id"] = channelId };
        var data = await CallAsync<PostsData>(request);
        return data.Posts;
    }

    public async Task<List<PostDto>> GetThreadAsync(string baseUrl, string token, string rootId)
    {
        var request = new JsonObject
        {
            ["command"] = "get_thread",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["root_id"] = rootId,
        };
        var data = await CallAsync<PostsData>(request);
        return data.Posts;
    }

    public async Task<List<PostDto>> GetCachedThreadAsync(string rootId)
    {
        var request = new JsonObject { ["command"] = "get_cached_thread", ["root_id"] = rootId };
        var data = await CallAsync<PostsData>(request);
        return data.Posts;
    }

    /// <summary>Presence isn't cached — it's asked for fresh every time, since it's meaningless once stale.</summary>
    public async Task<List<UserStatusDto>> GetStatusesAsync(string baseUrl, string token, IEnumerable<string> userIds)
    {
        var request = new JsonObject
        {
            ["command"] = "get_statuses",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["user_ids"] = new JsonArray(userIds.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()),
        };
        var data = await CallAsync<StatusesData>(request);
        return data.Statuses;
    }

    /// <summary>Sets this user's own presence — <paramref name="status"/> is one of Mattermost's own status strings ("online", "away", "dnd", "offline").</summary>
    public async Task SetStatusAsync(string baseUrl, string token, string userId, string status)
    {
        var request = new JsonObject
        {
            ["command"] = "set_status",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["user_id"] = userId,
            ["status"] = status,
        };
        await CallAsync<JsonObject>(request);
    }

    /// <summary>The logged-in user's names as the server has them now, with the ones it manages itself marked.</summary>
    public async Task<MyProfileDto> GetMyProfileAsync(string baseUrl, string token)
    {
        var request = new JsonObject
        {
            ["command"] = "get_my_profile",
            ["base_url"] = baseUrl,
            ["token"] = token,
        };
        var data = await CallAsync<MyProfileData>(request);
        return data.Profile;
    }

    /// <summary>
    /// Changes the logged-in user's names. A null field is left as it is on
    /// the server: pass only the ones that changed, since a server refuses
    /// any change to a field its directory manages, even a no-op one.
    /// Returns the user as the server now has it.
    /// </summary>
    public async Task<UserDto> UpdateMyProfileAsync(string baseUrl, string token, string userId, string? firstName, string? lastName, string? nickname)
    {
        var request = new JsonObject
        {
            ["command"] = "update_my_profile",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["user_id"] = userId,
            ["first_name"] = firstName,
            ["last_name"] = lastName,
            ["nickname"] = nickname,
        };
        var data = await CallAsync<UserData>(request);
        return data.User;
    }

    /// <summary>Starts (once per process) the background WebSocket connection that keeps the cache warm in real time, and watches for mentions of the given user.</summary>
    public async Task StartWebSocketAsync(string baseUrl, string token, string userId)
    {
        var request = new JsonObject
        {
            ["command"] = "start_web_socket",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["user_id"] = userId,
        };
        await CallAsync<JsonObject>(request);
    }

    /// <summary>Ends the live connection (if any) — call on logout so the old session's socket doesn't keep running under a now-stale token.</summary>
    public async Task StopWebSocketAsync()
    {
        await CallAsync<JsonObject>(new JsonObject { ["command"] = "stop_web_socket" });
    }

    /// <summary>
    /// Everything the WebSocket has seen worth notifying about since the
    /// last call — messages, and reactions to this user's own messages — as
    /// a drain, not a peek. Both come back together because the poll loop
    /// wants them on the same tick.
    /// </summary>
    /// <summary>
    /// Drains both notification queues. <c>Resyncs</c> rides along: it moves
    /// each time the live connection came back and caught up, which is the
    /// caller's cue to fetch the open channel again. <c>CacheResets</c> moves
    /// each time the core replaced a damaged cache: the cache is empty, and
    /// the caller fetches everything on screen again. <c>Teams</c> are this
    /// user's teams renamed live since the last call.
    /// </summary>
    public async Task<(List<MentionEventDto> Mentions, List<ReactionEventDto> Reactions, long Resyncs, long CacheResets, List<UserStatusDto> Statuses, List<TeamDto> Teams)> GetAndClearNotificationEventsAsync()
    {
        var data = await CallAsync<MentionEventsData>(new JsonObject { ["command"] = "get_and_clear_mention_events" });
        return (data.Events, data.Reactions, data.Resyncs, data.CacheResets, data.Statuses, data.Teams);
    }

    public async Task<List<UserDto>> GetCachedUsersAsync(IEnumerable<string> userIds)
    {
        var request = new JsonObject
        {
            ["command"] = "get_cached_users",
            ["user_ids"] = new JsonArray(userIds.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()),
        };
        var data = await CallAsync<UsersData>(request);
        return data.Users;
    }

    /// <summary>The channel's pinned posts, from the server — this also reconciles the cache, since a post missing from the answer is one that was unpinned.</summary>
    public async Task<List<PostDto>> GetPinnedPostsAsync(string baseUrl, string token, string channelId)
    {
        var request = new JsonObject
        {
            ["command"] = "get_pinned_posts",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["channel_id"] = channelId,
        };
        return (await CallAsync<PostsData>(request)).Posts;
    }

    public async Task<List<PostDto>> GetCachedPinnedPostsAsync(string channelId)
    {
        var request = new JsonObject
        {
            ["command"] = "get_cached_pinned_posts",
            ["channel_id"] = channelId,
        };
        return (await CallAsync<PostsData>(request)).Posts;
    }

    /// <summary>Pins or unpins a post, returning the re-read post so the caller can update what it shows from the server's own answer rather than assuming.</summary>
    public async Task<PostDto> SetPostPinnedAsync(string baseUrl, string token, string postId, bool pinned)
    {
        var request = new JsonObject
        {
            ["command"] = pinned ? "pin_post" : "unpin_post",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["post_id"] = postId,
        };
        var data = await CallAsync<PostData>(request);
        return data.Post;
    }

    /// <summary>One message by id — from the cache when it's there, from the server otherwise. Following a link to a message uses it to learn which channel to open.</summary>
    public async Task<PostDto> GetPostAsync(string baseUrl, string token, string postId)
    {
        var request = new JsonObject
        {
            ["command"] = "get_post",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["post_id"] = postId,
        };
        var data = await CallAsync<PostData>(request);
        return data.Post;
    }

    public async Task<PostDto> AddReactionAsync(string baseUrl, string token, string userId, string postId, string emojiName)
    {
        var request = new JsonObject
        {
            ["command"] = "add_reaction",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["user_id"] = userId,
            ["post_id"] = postId,
            ["emoji_name"] = emojiName,
        };
        var data = await CallAsync<PostData>(request);
        return data.Post;
    }

    public async Task<PostDto> RemoveReactionAsync(string baseUrl, string token, string userId, string postId, string emojiName)
    {
        var request = new JsonObject
        {
            ["command"] = "remove_reaction",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["user_id"] = userId,
            ["post_id"] = postId,
            ["emoji_name"] = emojiName,
        };
        var data = await CallAsync<PostData>(request);
        return data.Post;
    }

    public async Task<List<CustomEmojiDto>> GetCustomEmojiAsync(string baseUrl, string token)
    {
        var request = new JsonObject { ["command"] = "get_custom_emoji", ["base_url"] = baseUrl, ["token"] = token };
        var data = await CallAsync<CustomEmojiData>(request);
        return data.Emoji;
    }

    public async Task<List<CustomEmojiDto>> GetCachedCustomEmojiAsync()
    {
        var data = await CallAsync<CustomEmojiData>(new JsonObject { ["command"] = "get_cached_custom_emoji" });
        return data.Emoji;
    }

    /// <summary>Downloads (once — cached to disk after that) one custom emoji's image and returns its local file path.</summary>
    public async Task<string> GetEmojiImagePathAsync(string baseUrl, string token, string emojiId)
    {
        var request = new JsonObject
        {
            ["command"] = "get_emoji_image",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["emoji_id"] = emojiId,
        };
        var data = await CallAsync<EmojiImageData>(request);
        return data.Path;
    }

    /// <summary>Downloads (once — cached to disk after that) one user's profile picture and returns its local file path. Mattermost always returns something here, even for a user with no custom avatar (a generated default).</summary>
    public async Task<string> GetUserAvatarPathAsync(string baseUrl, string token, string userId)
    {
        var request = new JsonObject
        {
            ["command"] = "get_user_avatar",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["user_id"] = userId,
        };
        var data = await CallAsync<AvatarImageData>(request);
        return data.Path;
    }

    /// <summary>Downloads (once — cached to disk after that) a link preview's og:image and returns the local file path. No base_url/token: the image is on whatever external site the link points to, not this Mattermost server.</summary>
    public async Task<string> GetLinkPreviewImagePathAsync(string url)
    {
        var request = new JsonObject { ["command"] = "get_link_preview_image", ["url"] = url };
        var data = await CallAsync<LinkPreviewImageData>(request);
        return data.Path;
    }

    /// <summary>The newest release published on GitHub if it is newer than <paramref name="currentVersion"/>, else null. Asks GitHub, not the Mattermost server, with no token.</summary>
    public async Task<NewerReleaseDto?> CheckForUpdateAsync(string currentVersion)
    {
        var request = new JsonObject { ["command"] = "check_for_update", ["current_version"] = currentVersion };
        var data = await CallAsync<UpdateCheckData>(request);
        return data.Newer;
    }

    /// <summary>
    /// Downloads the installer of <paramref name="version"/> and checks its
    /// signature against the key the core holds (almatter-core's updates.rs);
    /// a copy downloaded earlier is checked again rather than trusted. Returns
    /// the path of an installer that passed just now. Throws otherwise.
    /// </summary>
    public async Task<string> DownloadUpdateAsync(string version)
    {
        var request = new JsonObject { ["command"] = "download_update", ["version"] = version };
        var data = await CallAsync<DownloadedUpdateData>(request);
        return data.Path;
    }

    /// <summary>Downloads (once — cached to disk after that) one message attachment and returns its local file path.</summary>
    public async Task<string> GetFilePathAsync(string baseUrl, string token, string fileId, string fileName)
    {
        var request = new JsonObject
        {
            ["command"] = "get_file",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["file_id"] = fileId,
            ["file_name"] = fileName,
        };
        var data = await CallAsync<FileData>(request);
        return data.Path;
    }

    /// <summary>Downloads (once — cached to disk after that) the server's preview of an attached picture and returns its local file path — what a thumbnail is decoded from, not the attachment itself.</summary>
    public async Task<string> GetFilePreviewPathAsync(string baseUrl, string token, string fileId)
    {
        var request = new JsonObject
        {
            ["command"] = "get_file_preview",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["file_id"] = fileId,
        };
        var data = await CallAsync<FileData>(request);
        return data.Path;
    }

    public async Task<List<string>> GetFavoritesAsync(string baseUrl, string token, string userId)
    {
        var request = new JsonObject
        {
            ["command"] = "get_favorites",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["user_id"] = userId,
        };
        var data = await CallAsync<FavoritesData>(request);
        return data.ChannelIds;
    }

    public async Task<List<string>> GetCachedFavoritesAsync()
    {
        var data = await CallAsync<FavoritesData>(new JsonObject { ["command"] = "get_cached_favorites" });
        return data.ChannelIds;
    }

    /// <summary>Favorites live in the server's own preferences store (same one the official clients use), so this stays in sync across devices.</summary>
    public async Task SetFavoriteAsync(string baseUrl, string token, string userId, string channelId, bool isFavorite)
    {
        var request = new JsonObject
        {
            ["command"] = "set_favorite",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["user_id"] = userId,
            ["channel_id"] = channelId,
            ["is_favorite"] = isFavorite,
        };
        await CallAsync<JsonObject>(request);
    }

    /// <summary>The names this user gave channels for themselves, keyed by channel id. Stored in the server's preferences under a category of Almatter's own, so they follow the account to any device running Almatter.</summary>
    public async Task<Dictionary<string, string>> GetChannelAliasesAsync(string baseUrl, string token, string userId)
    {
        var request = new JsonObject
        {
            ["command"] = "get_channel_aliases",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["user_id"] = userId,
        };
        var data = await CallAsync<ChannelAliasesData>(request);
        return data.Aliases;
    }

    public async Task<Dictionary<string, string>> GetCachedChannelAliasesAsync()
    {
        var data = await CallAsync<ChannelAliasesData>(new JsonObject { ["command"] = "get_cached_channel_aliases" });
        return data.Aliases;
    }

    /// <summary>An empty <paramref name="alias"/> gives the channel its own name back.</summary>
    public async Task SetChannelAliasAsync(string baseUrl, string token, string userId, string channelId, string alias)
    {
        var request = new JsonObject
        {
            ["command"] = "set_channel_alias",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["user_id"] = userId,
            ["channel_id"] = channelId,
            ["alias"] = alias,
        };
        await CallAsync<JsonObject>(request);
    }

    /// <summary>Opens (or resolves the existing) 1:1 direct-message channel with <paramref name="otherUserId"/> — e.g. from a message's avatar popover.</summary>
    public async Task<ChannelDto> OpenDirectMessageAsync(string baseUrl, string token, string userId, string otherUserId)
    {
        var request = new JsonObject
        {
            ["command"] = "open_direct_message",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["user_id"] = userId,
            ["other_user_id"] = otherUserId,
        };
        var data = await CallAsync<ChannelData>(request);
        return data.Channel;
    }

    /// <summary>Mutes/unmutes a channel server-side (notify_props.mark_unread) — same preference the official clients use.</summary>
    public async Task SetChannelMutedAsync(string baseUrl, string token, string userId, string channelId, bool muted)
    {
        var request = new JsonObject
        {
            ["command"] = "set_channel_muted",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["user_id"] = userId,
            ["channel_id"] = channelId,
            ["muted"] = muted,
        };
        await CallAsync<JsonObject>(request);
    }

    /// <summary>Every public channel on the team, joined or not. Network-only: a discovery list, deliberately not served from the cache.</summary>
    public async Task<List<PublicChannelDto>> GetPublicChannelsAsync(string baseUrl, string token, string teamId)
    {
        var request = new JsonObject
        {
            ["command"] = "get_public_channels",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["team_id"] = teamId,
        };
        var data = await CallAsync<PublicChannelsData>(request);
        return data.Channels;
    }

    /// <summary>
    /// A cheap "has anything changed?" probe, so the polling loop doesn't
    /// re-read (and re-marshal, and re-deserialize) an entire channel every
    /// couple of seconds just to discover that nothing moved. Measured on a
    /// 455-message channel: ~0.06 ms and a handful of bytes here, against
    /// ~2.3 ms and 150 KB for the full read.
    /// </summary>
    public async Task<((long, long, long, long, long, long) Messages, long Bookmarks)> GetChannelRevisionAsync(string channelId)
    {
        var request = new JsonObject
        {
            ["command"] = "get_channel_revision",
            ["channel_id"] = channelId,
        };
        var revision = await CallAsync<RevisionData>(request);
        return (revision.AsKey(), revision.Bookmarks);
    }

    /// <summary>The channel's bookmarks from the server, which also replaces the cached list.</summary>
    public async Task<List<ChannelBookmarkDto>> GetChannelBookmarksAsync(string baseUrl, string token, string channelId)
    {
        var request = new JsonObject
        {
            ["command"] = "get_channel_bookmarks",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["channel_id"] = channelId,
        };
        return (await CallAsync<BookmarksData>(request)).Bookmarks;
    }

    /// <summary>One page of the files posted in a channel, newest first, and whether another page may follow.</summary>
    public async Task<(List<ChannelFileDto> Files, bool HasMore)> SearchChannelFilesAsync(
        string baseUrl, string token, string teamId, string channelId, int page)
    {
        var request = new JsonObject
        {
            ["command"] = "search_channel_files",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["team_id"] = teamId,
            ["channel_id"] = channelId,
            ["page"] = page,
        };
        var data = await CallAsync<ChannelFilesData>(request);
        return (data.Files, data.HasMore);
    }

    /// <summary>The files attached to the channel's cached messages — the panel's first paint, and all of it offline.</summary>
    public async Task<List<ChannelFileDto>> GetCachedChannelFilesAsync(string channelId)
    {
        var request = new JsonObject
        {
            ["command"] = "get_cached_channel_files",
            ["channel_id"] = channelId,
        };
        return (await CallAsync<ChannelFilesData>(request)).Files;
    }

    public async Task<List<ChannelBookmarkDto>> GetCachedChannelBookmarksAsync(string channelId)
    {
        var request = new JsonObject
        {
            ["command"] = "get_cached_channel_bookmarks",
            ["channel_id"] = channelId,
        };
        return (await CallAsync<BookmarksData>(request)).Bookmarks;
    }

    /// <summary>Same probe for the open thread panel.</summary>
    public async Task<(long, long, long, long, long, long)> GetThreadRevisionAsync(string rootId)
    {
        var request = new JsonObject
        {
            ["command"] = "get_thread_revision",
            ["root_id"] = rootId,
        };
        return (await CallAsync<RevisionData>(request)).AsKey();
    }

    /// <summary>Users anywhere on the team — "start a conversation with anyone". An empty <paramref name="term"/> lists the team instead of searching.</summary>
    public async Task<List<UserDto>> SearchTeamUsersAsync(string baseUrl, string token, string teamId, string term)
    {
        var request = new JsonObject
        {
            ["command"] = "search_team_users",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["team_id"] = teamId,
            ["term"] = term,
        };
        var data = await CallAsync<UsersData>(request);
        return data.Users;
    }

    /// <summary>Joins a public channel. Safe to call for a channel already joined — the server just returns the existing membership.</summary>
    public async Task JoinChannelAsync(string baseUrl, string token, string channelId, string userId)
    {
        var request = new JsonObject
        {
            ["command"] = "join_channel",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["channel_id"] = channelId,
            ["user_id"] = userId,
        };
        await CallAsync<JsonObject>(request);
    }

    /// <summary>Clears a channel's unread badge server-side (and in the local cache) — call whenever the user opens it.</summary>
    public async Task MarkChannelViewedAsync(string baseUrl, string token, string channelId)
    {
        var request = new JsonObject
        {
            ["command"] = "mark_channel_viewed",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["channel_id"] = channelId,
        };
        await CallAsync<JsonObject>(request);
    }

    /// <summary>When this user last had the channel open (ms since the epoch), straight from the server — ask it before MarkChannelViewedAsync, which moves it to now.</summary>
    public async Task<long> GetLastViewedAtAsync(string baseUrl, string token, string channelId)
    {
        var request = new JsonObject
        {
            ["command"] = "get_last_viewed_at",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["channel_id"] = channelId,
        };
        var result = await CallAsync<JsonObject>(request);
        return result["last_viewed_at"]?.GetValue<long>() ?? 0;
    }

    /// <summary>
    /// Tries to send immediately; if that fails for connectivity reasons
    /// the core queues it and this still returns normally (Queued=true,
    /// Post=null) rather than throwing — a genuine server-side rejection
    /// (permissions, validation) still throws MattermostServiceException.
    /// </summary>
    public async Task<(bool Queued, PostDto? Post)> SendMessageAsync(
        string baseUrl, string token, string channelId, string? rootId, string localId, string message,
        IEnumerable<string>? fileIds = null)
    {
        var request = new JsonObject
        {
            ["command"] = "send_message",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["channel_id"] = channelId,
            ["root_id"] = rootId,
            ["local_id"] = localId,
            ["message"] = message,
        };
        if (fileIds is not null)
        {
            request["file_ids"] = new JsonArray(fileIds.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
        }
        var data = await CallAsync<SendMessageData>(request);
        return (data.Queued, data.Post);
    }

    /// <summary>
    /// Uploads a local file to attach to a message that hasn't been sent
    /// yet — call this once per picked file, then pass the returned id(s)
    /// as <c>fileIds</c> to <see cref="SendMessageAsync"/>. Unlike sending
    /// a plain text message, this has no offline fallback: it either
    /// succeeds or throws.
    /// </summary>
    /// <param name="uploadId">The caller's own name for this upload, to ask <see cref="GetUploadProgressAsync"/> how far it has got; null when nobody will ask.</param>
    public async Task<FileDto> UploadFileAsync(string baseUrl, string token, string channelId, string filePath, string? uploadId = null)
    {
        var request = new JsonObject
        {
            ["command"] = "upload_file",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["channel_id"] = channelId,
            ["file_path"] = filePath,
        };
        if (uploadId is not null)
        {
            request["upload_id"] = uploadId;
        }
        var data = await CallAsync<UploadFileData>(request);
        return data.File;
    }

    /// <summary>
    /// Bytes sent so far and the total for an <see cref="UploadFileAsync"/>
    /// still running under <paramref name="uploadId"/>; null before the file
    /// has been read and once the upload is over. Answers at once: the core
    /// neither goes to the network nor touches the cache for it.
    /// </summary>
    public async Task<(long Sent, long Total)?> GetUploadProgressAsync(string uploadId)
    {
        var request = new JsonObject
        {
            ["command"] = "upload_progress",
            ["upload_id"] = uploadId,
        };
        var data = await CallAsync<UploadProgressData>(request);
        return data is { Sent: { } sent, Total: { } total } ? (sent, total) : null;
    }

    /// <summary>Edits an already-sent message's text — the server enforces who's actually allowed to.</summary>
    public async Task<PostDto> EditMessageAsync(string baseUrl, string token, string postId, string message)
    {
        var request = new JsonObject
        {
            ["command"] = "edit_message",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["post_id"] = postId,
            ["message"] = message,
        };
        var data = await CallAsync<PostData>(request);
        return data.Post;
    }

    /// <summary>Deletes an already-sent message — same permission note as <see cref="EditMessageAsync"/>.</summary>
    public async Task DeleteMessageAsync(string baseUrl, string token, string postId)
    {
        var request = new JsonObject
        {
            ["command"] = "delete_message",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["post_id"] = postId,
        };
        await CallAsync<JsonObject>(request);
    }

    /// <summary>Every message currently queued (any channel) — merged into the message list as pending bubbles.</summary>
    public async Task<List<OutboxItemDto>> GetCachedOutboxAsync()
    {
        var data = await CallAsync<OutboxData>(new JsonObject { ["command"] = "get_cached_outbox" });
        return data.Items;
    }

    /// <summary>Who's currently typing in a channel, per the WebSocket's own typing events — cache-only, meant to be polled every couple of seconds.</summary>
    public async Task<List<string>> GetTypingUsersAsync(string channelId)
    {
        var request = new JsonObject { ["command"] = "get_typing_users", ["channel_id"] = channelId };
        var data = await CallAsync<UserIdsData>(request);
        return data.UserIds;
    }

    /// <summary>The send-side counterpart to GetTypingUsersAsync — tells the server this user is typing. <paramref name="parentId"/> is the thread root when replying, empty for a plain channel message.</summary>
    public async Task SendTypingAsync(string channelId, string parentId = "")
    {
        var request = new JsonObject { ["command"] = "send_typing", ["channel_id"] = channelId, ["parent_id"] = parentId };
        await CallAsync<JsonObject>(request);
    }

    /// <summary>Tells the server whether this user is at the keyboard — without it the server marks them away after five minutes, however much they use the app.</summary>
    public async Task SendActiveStatusAsync(bool isActive)
    {
        var request = new JsonObject { ["command"] = "send_active_status", ["is_active"] = isActive };
        await CallAsync<JsonObject>(request);
    }

    /// <summary>A group DM's participant list — resolves and caches it, since (unlike a 1:1 DM) a GM channel's name isn't parseable into user ids.</summary>
    public async Task<List<string>> GetChannelMembersAsync(string baseUrl, string token, string channelId)
    {
        var request = new JsonObject
        {
            ["command"] = "get_channel_members",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["channel_id"] = channelId,
        };
        var data = await CallAsync<UserIdsData>(request);
        return data.UserIds;
    }

    public async Task<List<string>> GetCachedChannelMembersAsync(string channelId)
    {
        var request = new JsonObject { ["command"] = "get_cached_channel_members", ["channel_id"] = channelId };
        var data = await CallAsync<UserIdsData>(request);
        return data.UserIds;
    }

    /// <summary>Tries to replay every queued message; returns how many actually went through.</summary>
    public async Task<int> FlushOutboxAsync(string baseUrl, string token)
    {
        var request = new JsonObject { ["command"] = "flush_outbox", ["base_url"] = baseUrl, ["token"] = token };
        var data = await CallAsync<FlushOutboxData>(request);
        return data.Flushed;
    }

    /// <summary>Instant, local-only search — only finds what's already in the cache (recently viewed channels' recent history).</summary>
    public async Task<List<PostDto>> SearchCachedMessagesAsync(string query)
    {
        var request = new JsonObject { ["command"] = "search_cached_messages", ["query"] = query };
        var data = await CallAsync<SearchData>(request);
        return data.Posts;
    }

    /// <summary>The real search — the whole team, full history — warming the cache with whatever it finds.</summary>
    public async Task<List<PostDto>> SearchMessagesAsync(string baseUrl, string token, string teamId, string query)
    {
        var request = new JsonObject
        {
            ["command"] = "search_messages",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["team_id"] = teamId,
            ["query"] = query,
        };
        var data = await CallAsync<SearchData>(request);
        return data.Posts;
    }

    /// <summary>"Jump to this message" — the posts immediately around one specific post, for when it's far outside the channel's normal recent view (e.g. a search hit).</summary>
    public async Task<List<PostDto>> GetPostsAroundMessageAsync(string baseUrl, string token, string channelId, string postId)
    {
        var request = new JsonObject
        {
            ["command"] = "get_posts_around_message",
            ["base_url"] = baseUrl,
            ["token"] = token,
            ["channel_id"] = channelId,
            ["post_id"] = postId,
        };
        var data = await CallAsync<SearchData>(request);
        return data.Posts;
    }

    /// <summary>
    /// Raised — on whichever thread the call was made — when the server
    /// refuses the session token: it expired, was revoked, or the password
    /// changed. Nothing but signing in again helps, and until then every call
    /// fails while the app shows what it had cached, which looks like a
    /// working app that has stopped receiving anything. Static because every
    /// call in the app goes through a service of its own; the one open window
    /// listens for all of them. Carries the account the refused token was
    /// for: with several servers saved, only that one has to sign in again.
    /// </summary>
    public static event Action<string?>? SessionExpired;

    private async Task<TData> CallAsync<TData>(JsonObject request)
    {
        if (AccountId is not null)
        {
            request["account"] = AccountId;
        }
        var requestJson = request.ToJsonString();
        var responseJson = await Task.Run(() => NativeCore.Call(requestJson));

        var typeInfo = CoreJsonContext.Default.GetTypeInfo(typeof(Envelope<TData>)) as JsonTypeInfo<Envelope<TData>>
            ?? throw new InvalidOperationException($"Envelope<{typeof(TData).Name}> is missing from CoreJsonContext.");
        var envelope = JsonSerializer.Deserialize(responseJson, typeInfo)
            ?? throw new MattermostServiceException("Empty response from the core.");

        if (!envelope.Ok || envelope.Data is null)
        {
            var error = envelope.Error ?? "Unknown error from the core.";
            if (CoreErrors.IsSessionExpired(error))
            {
                SessionExpired?.Invoke(AccountId);
            }
            throw new MattermostServiceException(CoreErrors.Translate(error));
        }

        return envelope.Data;
    }
}
