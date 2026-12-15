//! JSON request/response dispatcher. This is the entire surface the FFI
//! layer needs to expose: one function in, one function out. Adding a new
//! Mattermost call means adding a `Request` variant here — safe Rust, fully
//! unit-testable with plain strings — rather than a new `extern "C"`
//! function in `almatter-ffi`.
//!
//! Each request names the account (saved server) it is for, and runs against
//! that account's cache and live connection — see `crate::account`.
//! `dispatch_for` takes the account directly, so tests use a throwaway
//! in-memory one.

use serde::Deserialize;
use serde_json::{json, Value};

use crate::api::{fetch_external_bytes, upload_progress, ApiError, MattermostClient};
use crate::account::Account;
use crate::db::Database;
use crate::sync::SyncEngine;

#[derive(Deserialize)]
#[serde(tag = "command", rename_all = "snake_case")]
enum Request {
    Login {
        base_url: String,
        login_id: String,
        password: String,
    },
    /// Ends the session on the server — see `MattermostClient::logout`.
    Logout {
        base_url: String,
        token: String,
    },
    GetTeams {
        base_url: String,
        token: String,
    },
    GetChannels {
        base_url: String,
        token: String,
        team_id: String,
    },
    GetPosts {
        base_url: String,
        token: String,
        channel_id: String,
    },
    /// The page of messages just before the oldest one the channel shows:
    /// scrolling up past the top. See `fetch_older_posts`.
    GetOlderPosts {
        base_url: String,
        token: String,
        channel_id: String,
    },
    /// Whether the channel shows its very first message.
    GetHistoryComplete {
        channel_id: String,
    },
    GetUsers {
        base_url: String,
        token: String,
        user_ids: Vec<String>,
    },
    /// Reads straight from the local cache — no network — for instant
    /// display and offline reading.
    GetCachedTeams,
    GetCachedChannels {
        team_id: String,
    },
    GetCachedPosts {
        channel_id: String,
    },
    GetCachedUsers {
        user_ids: Vec<String>,
    },
    GetThread {
        base_url: String,
        token: String,
        root_id: String,
    },
    GetCachedThread {
        root_id: String,
    },
    GetStatuses {
        base_url: String,
        token: String,
        user_ids: Vec<String>,
    },
    /// Sets the logged-in user's own presence — one of Mattermost's own
    /// status strings: "online", "away", "dnd", "offline".
    SetStatus {
        base_url: String,
        token: String,
        user_id: String,
        status: String,
    },
    /// The logged-in user's names, and which ones the server manages.
    GetMyProfile {
        base_url: String,
        token: String,
    },
    /// Changes the logged-in user's names. A field left out (null) is not
    /// touched: the app sends only the ones that changed.
    UpdateMyProfile {
        base_url: String,
        token: String,
        user_id: String,
        #[serde(default)]
        first_name: Option<String>,
        #[serde(default)]
        last_name: Option<String>,
        #[serde(default)]
        nickname: Option<String>,
    },
    /// Starts (once) the background WebSocket connection that keeps the
    /// cache warm with new messages in real time. `user_id` is who to watch
    /// for in each post's mentions, to queue desktop notifications.
    StartWebSocket {
        base_url: String,
        token: String,
        user_id: String,
    },
    /// Ends the live connection (if any) — called on logout so the old
    /// session's socket doesn't keep running under a now-stale token, and
    /// so a following StartWebSocket for whoever logs in next isn't a
    /// silent no-op.
    StopWebSocket,
    AddReaction {
        base_url: String,
        token: String,
        user_id: String,
        post_id: String,
        emoji_name: String,
    },
    RemoveReaction {
        base_url: String,
        token: String,
        user_id: String,
        post_id: String,
        emoji_name: String,
    },
    GetCustomEmoji {
        base_url: String,
        token: String,
    },
    /// The channel's pinned posts, straight from the server — also reconciles
    /// the cache's pinned flags against the answer.
    GetPinnedPosts {
        base_url: String,
        token: String,
        channel_id: String,
    },
    GetCachedPinnedPosts {
        channel_id: String,
    },
    /// The channel's bookmarks, straight from the server — and into the
    /// cache, in place of whatever list it held.
    GetChannelBookmarks {
        base_url: String,
        token: String,
        channel_id: String,
    },
    GetCachedChannelBookmarks {
        channel_id: String,
    },
    /// One page of the files posted in a channel, from the server — not
    /// cached as a list; the cached view comes from the messages' own
    /// attachments (GetCachedChannelFiles).
    SearchChannelFiles {
        base_url: String,
        token: String,
        team_id: String,
        channel_id: String,
        page: u32,
    },
    GetCachedChannelFiles {
        channel_id: String,
    },
    /// One message by id — what following a link to a message needs, to
    /// learn which channel it lives in. Answered from the cache when it's
    /// there, fetched (and cached) otherwise.
    GetPost {
        base_url: String,
        token: String,
        post_id: String,
    },
    PinPost {
        base_url: String,
        token: String,
        post_id: String,
    },
    UnpinPost {
        base_url: String,
        token: String,
        post_id: String,
    },
    GetCachedCustomEmoji,
    /// Downloads (once — cached to disk after that) one custom emoji's
    /// image and returns the local file path for the UI to load directly.
    GetEmojiImage {
        base_url: String,
        token: String,
        emoji_id: String,
    },
    /// Downloads (once — cached to disk after that) one user's profile
    /// picture and returns the local file path — same shape as
    /// GetEmojiImage, just a different endpoint.
    GetUserAvatar {
        base_url: String,
        token: String,
        user_id: String,
    },
    /// Downloads (once — cached to disk after that) a link preview's
    /// og:image and returns the local file path. Unlike GetEmojiImage/
    /// GetUserAvatar this doesn't need base_url/token: the image lives on
    /// whatever external site the link points to, not this Mattermost
    /// server, so the request must never carry its auth token.
    GetLinkPreviewImage {
        url: String,
    },
    /// Whether a newer Almatter has been published on GitHub — see
    /// `crate::updates`. Answers `{"newer": null}` or
    /// `{"newer": {"version": "0.15.0", "url": "https://github.com/…"}}`.
    CheckForUpdate {
        current_version: String,
    },
    /// Downloads the installer of a newer version and checks its signature
    /// (see `crate::updates::download_update`). Answers
    /// `{"version": "0.18.0", "path": "C:\\…\\Almatter-Setup-0.18.0.exe"}`.
    DownloadUpdate {
        version: String,
    },
    /// Downloads (once — cached to disk after that) one message attachment
    /// and returns the local file path, so the UI can open it with the OS's
    /// own default handler for that file type.
    GetFile {
        base_url: String,
        token: String,
        file_id: String,
        file_name: String,
    },
    /// Downloads (once — cached to disk after that) the server's preview of
    /// an attached picture and returns the local file path — what the
    /// thumbnail in the conversation is decoded from. The attachment itself
    /// is still only fetched by `GetFile`, on a click.
    GetFilePreview {
        base_url: String,
        token: String,
        file_id: String,
    },
    GetFavorites {
        base_url: String,
        token: String,
        user_id: String,
    },
    GetCachedFavorites,
    SetFavorite {
        base_url: String,
        token: String,
        user_id: String,
        channel_id: String,
        is_favorite: bool,
    },
    /// The names this user gave channels for themselves — see
    /// `MattermostClient::get_channel_aliases`.
    GetChannelAliases {
        base_url: String,
        token: String,
        user_id: String,
    },
    GetCachedChannelAliases,
    /// An empty `alias` gives the channel its own name back.
    SetChannelAlias {
        base_url: String,
        token: String,
        user_id: String,
        channel_id: String,
        alias: String,
    },
    /// Opens (or resolves the existing) 1:1 direct-message channel with
    /// `other_user_id` — driven from a message's avatar popover ("Envoyer
    /// un message") rather than the DM sidebar. Warms the cache with the
    /// channel so it's immediately selectable.
    OpenDirectMessage {
        base_url: String,
        token: String,
        user_id: String,
        other_user_id: String,
    },
    /// Mutes/unmutes a channel — server-side, so it's reflected in the
    /// official clients too, not just this one.
    SetChannelMuted {
        base_url: String,
        token: String,
        user_id: String,
        channel_id: String,
        muted: bool,
    },
    /// Called whenever the user opens a channel — clears its unread badge
    /// server-side (and locally in the cache) rather than just hiding it in
    /// the UI, so it doesn't reappear on the next fetch.
    MarkChannelViewed {
        base_url: String,
        token: String,
        channel_id: String,
    },
    /// When this user last had a channel open, from the server — asked just
    /// before MarkChannelViewed moves it to now, so the app can mark where
    /// the messages it hasn't seen begin. Not cached: only this moment's
    /// value is useful.
    GetLastViewedAt {
        base_url: String,
        token: String,
        channel_id: String,
    },
    /// Sends a message — a reply if `root_id` is set. `local_id` is the
    /// caller's own id for this attempt: it names the queued entry if the
    /// message has to go in the outbox, and is tagged onto the post itself
    /// so the outbox can tell whether a failed send landed anyway. A message
    /// with `file_ids` (already-uploaded attachments, see `UploadFile`
    /// below) never goes into the offline outbox on failure — there's no
    /// way to replay the attachment later, so it's a hard error instead.
    SendMessage {
        base_url: String,
        token: String,
        channel_id: String,
        root_id: Option<String>,
        local_id: String,
        message: String,
        #[serde(default)]
        file_ids: Vec<String>,
    },
    /// Uploads one file to attach to a message that hasn't been sent yet —
    /// requires an active connection (see `SendMessage`'s doc comment).
    /// `file_path` is a local path already on disk (the UI's own file
    /// picker result), read here rather than the caller sending raw bytes
    /// through JSON.
    ///
    /// `upload_id`, when given, is the caller's own name for this upload:
    /// `UploadProgress` with the same id tells how far it has got while this
    /// call is still running.
    UploadFile {
        base_url: String,
        token: String,
        channel_id: String,
        file_path: String,
        #[serde(default)]
        upload_id: Option<String>,
    },
    /// Bytes sent so far and the total for a running `UploadFile`, asked from
    /// another thread while that call blocks. `sent` and `total` are null
    /// before the file has been read and once the upload is over. Touches
    /// neither the network nor the cache, so it answers at once.
    UploadProgress { upload_id: String },
    /// Edits an already-sent message. Server-enforced permission (only the
    /// author, normally) — this doesn't check that itself.
    EditMessage {
        base_url: String,
        token: String,
        post_id: String,
        message: String,
    },
    /// Deletes an already-sent message. Same permission note as EditMessage.
    DeleteMessage {
        base_url: String,
        token: String,
        post_id: String,
    },
    /// Every message currently queued (any channel) — what the UI merges
    /// into the message list as pending bubbles.
    GetCachedOutbox,
    /// Tries to replay every queued message in order, stopping at the
    /// first connectivity failure (no point burning through the rest of
    /// the queue if the network is the problem) — called on a timer by the
    /// UI's existing poll loop rather than from a background task here.
    FlushOutbox {
        base_url: String,
        token: String,
    },
    /// Local full-text search over whatever's already cached — instant and
    /// works offline, but only covers channels this session has actually
    /// loaded. SearchMessages below is the real, complete search.
    SearchCachedMessages {
        query: String,
    },
    /// Searches the whole team on the server (full history, every channel
    /// this user can see) and warms the cache with whatever comes back.
    SearchMessages {
        base_url: String,
        token: String,
        team_id: String,
        query: String,
    },
    /// "Jump to this message" — a window of posts around one specific post,
    /// for when it's a search hit far outside the channel's normal
    /// most-recent-messages view.
    GetPostsAroundMessage {
        base_url: String,
        token: String,
        channel_id: String,
        post_id: String,
    },
    /// Every mention the WebSocket has queued (any channel) since the last
    /// time this was called — a drain, not a peek. Polled by the UI to
    /// raise desktop notifications.
    GetAndClearMentionEvents,
    /// Who's currently typing in a channel, per the WebSocket's `typing`
    /// events — cache-only, polled periodically by the UI. See
    /// `Database::typing_users_for_channel` for the expiry/TTL behavior.
    GetTypingUsers {
        channel_id: String,
    },
    /// Tells the server this user is typing — the send-side counterpart to
    /// GetTypingUsers. `parent_id` is the thread root when this is a reply,
    /// empty otherwise. No base_url/token: it just pushes onto the
    /// already-open WebSocket connection, not a fresh HTTP call.
    SendTyping {
        channel_id: String,
        #[serde(default)]
        parent_id: String,
    },
    /// Tells the server whether this user is at the keyboard, so it doesn't
    /// mark them away while they are plainly using the computer. Pushed
    /// onto the open WebSocket, like SendTyping.
    SendActiveStatus {
        is_active: bool,
    },
    /// A group DM's participant list — resolves and caches it, since unlike
    /// a 1:1 DM, a GM channel's `name` isn't parseable into user ids.
    GetChannelMembers {
        base_url: String,
        token: String,
        channel_id: String,
    },
    GetCachedChannelMembers {
        channel_id: String,
    },
    /// Drives the composer's @mention autocomplete popup — users matching
    /// `term` who are members of `channel_id`. Also warms the user cache
    /// with whatever comes back, same as GetUsers.
    SearchUsers {
        base_url: String,
        token: String,
        channel_id: String,
        term: String,
    },
    /// Every public channel on the team — the "browse channels" panel.
    /// Network-only: this is a discovery list, not part of the sidebar's
    /// cache-first path, and a stale copy would offer channels that no
    /// longer exist.
    GetPublicChannels {
        base_url: String,
        token: String,
        team_id: String,
    },
    JoinChannel {
        base_url: String,
        token: String,
        channel_id: String,
        user_id: String,
    },
    /// Cheap "has this channel changed?" probe for the UI's polling loop —
    /// a fingerprint, not the content. See Database::channel_revision.
    GetChannelRevision {
        channel_id: String,
    },
    GetThreadRevision {
        root_id: String,
    },
    /// Users anywhere on the team — the "start a conversation" panel. An
    /// empty `term` lists the team instead of searching. Warms the user
    /// cache with whatever comes back, same as SearchUsers.
    SearchTeamUsers {
        base_url: String,
        token: String,
        team_id: String,
        term: String,
    },
}

/// How many posts a channel keeps locally. The cache is a "make the app
/// feel instant and work offline" store, not an archive: the server remains
/// the history. Left unbounded, every cached read, poll tick and channel
/// switch grew a little more expensive forever.
const CHANNEL_HISTORY_LIMIT: i64 = 1_000;

/// How far before a queued message's timestamp the outbox looks for it on
/// the server. The timestamp is taken after the failed attempt, which may
/// itself have waited out a timeout, and the server's clock is not this
/// machine's: ten minutes covers both with room to spare.
const OUTBOX_LOOKBACK_MS: i64 = 10 * 60 * 1000;

/// Runs one request from the app. Every request names the account (the
/// saved server) it is for in an `account` field, next to its `command`;
/// one that names none — the update check, before anyone has signed in —
/// runs against a scratch account with an empty in-memory cache.
pub async fn dispatch(request_json: &str) -> String {
    #[derive(Deserialize)]
    struct Envelope {
        #[serde(default)]
        account: Option<String>,
        #[serde(default)]
        command: String,
    }
    let account = match serde_json::from_str::<Envelope>(request_json) {
        // Handled here rather than as a `Request`: every other command opens
        // its account first, and this one must not bring a removed account
        // back to life just to delete it.
        Ok(Envelope { account: Some(id), command }) if command == "remove_account" => {
            let removed = crate::account::remove(&id);
            return match removed {
                Ok(()) => json!({ "ok": true, "data": {} }).to_string(),
                Err(e) => json!({ "ok": false, "error": e }).to_string(),
            };
        }
        Ok(Envelope { account: Some(id), .. }) => crate::account::get(&id),
        Ok(Envelope { account: None, .. }) => crate::account::scratch(),
        Err(e) => Err(format!("invalid request: {e}")),
    };
    match account {
        Ok(account) => dispatch_for(request_json, account).await,
        Err(e) => json!({ "ok": false, "error": e }).to_string(),
    }
}

/// `dispatch`, for an account already found.
pub async fn dispatch_for(request_json: &str, account: &'static Account) -> String {
    let response = handle(request_json, account).await;
    serde_json::to_string(&response)
        .unwrap_or_else(|_| r#"{"ok":false,"error":"internal serialization error"}"#.to_string())
}

async fn handle(request_json: &str, account: &'static Account) -> Value {
    let db = &account.db;
    let request: Request = match serde_json::from_str(request_json) {
        Ok(r) => r,
        Err(e) => return json!({ "ok": false, "error": format!("invalid request: {e}") }),
    };

    let result: Result<Value, String> = match request {
        Request::Login { base_url, login_id, password } => match MattermostClient::login(&base_url, &login_id, &password).await {
            Ok((token, user)) => {
                claim_cache_for(account, &base_url, &user.id).await;
                cache_write(account, |cache| cache.upsert_user(&user));
                Ok(json!({ "token": token, "user": user }))
            }
            Err(e) => Err(e.to_string()),
        },
        Request::Logout { base_url, token } => MattermostClient::new(base_url)
            .with_token(token)
            .logout()
            .await
            .map(|()| json!({}))
            .map_err(|e| error_text(account, e)),
        Request::GetTeams { base_url, token } => MattermostClient::new(base_url)
            .with_token(token)
            .get_teams()
            .await
            .map(|teams| {
                cache_write(account, |cache| {
                    for team in &teams {
                        cache.upsert_team(team)?;
                    }
                    Ok(())
                });
                json!({ "teams": teams })
            })
            .map_err(|e| error_text(account, e)),
        Request::GetChannels { base_url, token, team_id } => {
            let client = MattermostClient::new(base_url).with_token(token);
            refresh_team_channels(&client, account, &team_id)
                .await
                .map(|channels| json!({ "channels": channels }))
                .map_err(|e| error_text(account, e))
        }
        Request::GetPosts { base_url, token, channel_id } => {
            let client = MattermostClient::new(base_url).with_token(token);
            fetch_channel_posts(&client, account, &channel_id)
                .await
                .map(|posts| json!({ "posts": posts }))
                .map_err(|e| error_text(account, e))
        }
        Request::GetOlderPosts { base_url, token, channel_id } => {
            let client = MattermostClient::new(base_url).with_token(token);
            fetch_older_posts(&client, account, &channel_id)
                .await
                .map(|(posts, at_start)| json!({ "posts": posts, "at_start": at_start }))
                .map_err(|e| error_text(account, e))
        }
        Request::GetHistoryComplete { channel_id } => crate::db::lock(db)
            .history_from(&channel_id)
            .map(|from| json!({ "complete": from == Some(0) }))
            .map_err(|e| error_text(account, e)),
        Request::GetUsers { base_url, token, user_ids } => MattermostClient::new(base_url)
            .with_token(token)
            .get_users_by_ids(&user_ids)
            .await
            .map(|users| {
                cache_write(account, |cache| {
                    for user in &users {
                        cache.upsert_user(user)?;
                    }
                    Ok(())
                });
                json!({ "users": users })
            })
            .map_err(|e| error_text(account, e)),
        Request::GetCachedTeams => crate::db::lock(db)
            .cached_teams()
            .map(|teams| json!({ "teams": teams }))
            .map_err(|e| error_text(account, e)),
        Request::GetCachedChannels { team_id } => crate::db::lock(db)
            .cached_channels_for_team(&team_id)
            .map(|channels| json!({ "channels": channels }))
            .map_err(|e| error_text(account, e)),
        Request::GetCachedPosts { channel_id } => crate::db::lock(db)
            .cached_posts_for_channel(&channel_id)
            .map(|posts| json!({ "posts": posts }))
            .map_err(|e| error_text(account, e)),
        Request::GetCachedUsers { user_ids } => crate::db::lock(db)
            .cached_users(&user_ids)
            .map(|users| json!({ "users": users }))
            .map_err(|e| error_text(account, e)),
        Request::StartWebSocket { base_url, token, user_id } => {
            crate::ws::start(base_url, token, user_id, account);
            Ok(json!({}))
        }
        Request::StopWebSocket => {
            crate::ws::stop(account);
            Ok(json!({}))
        }
        Request::GetThread { base_url, token, root_id } => MattermostClient::new(base_url)
            .with_token(token)
            .get_thread(&root_id)
            .await
            .map(|posts| {
                cache_write(account, |cache| {
                    for post in &posts {
                        cache.upsert_island_post(post)?;
                    }
                    Ok(())
                });
                json!({ "posts": posts })
            })
            .map_err(|e| error_text(account, e)),
        Request::GetCachedThread { root_id } => crate::db::lock(db)
            .cached_thread_posts(&root_id)
            .map(|posts| json!({ "posts": posts }))
            .map_err(|e| error_text(account, e)),
        Request::GetStatuses { base_url, token, user_ids } => MattermostClient::new(base_url)
            .with_token(token)
            .get_statuses_by_ids(&user_ids)
            .await
            .map(|statuses| json!({ "statuses": statuses }))
            .map_err(|e| error_text(account, e)),
        Request::SetStatus { base_url, token, user_id, status } => MattermostClient::new(base_url)
            .with_token(token)
            .set_status(&user_id, &status)
            .await
            .map(|()| json!({}))
            .map_err(|e| error_text(account, e)),
        Request::GetMyProfile { base_url, token } => MattermostClient::new(base_url)
            .with_token(token)
            .get_my_profile()
            .await
            .map(|profile| {
                cache_write(account, |cache| cache.upsert_user(&profile.user));
                json!({ "profile": profile })
            })
            .map_err(|e| error_text(account, e)),
        Request::UpdateMyProfile { base_url, token, user_id, first_name, last_name, nickname } => {
            let check = |field: &str, value: Option<String>| -> Result<Option<String>, String> {
                value.map(|v| crate::api::checked_profile_name(field, &v)).transpose()
            };
            match (check("first name", first_name), check("last name", last_name), check("nickname", nickname)) {
                (Ok(first_name), Ok(last_name), Ok(nickname)) => MattermostClient::new(base_url)
                    .with_token(token)
                    .patch_my_names(&user_id, first_name.as_deref(), last_name.as_deref(), nickname.as_deref())
                    .await
                    .map(|user| {
                        cache_write(account, |cache| cache.upsert_user(&user));
                        json!({ "user": user })
                    })
                    .map_err(|e| error_text(account, e)),
                (Err(e), _, _) | (_, Err(e), _) | (_, _, Err(e)) => Err(e),
            }
        }
        Request::AddReaction { base_url, token, user_id, post_id, emoji_name } => {
            let client = MattermostClient::new(base_url).with_token(token);
            match client.add_reaction(&user_id, &post_id, &emoji_name).await {
                Ok(()) => refetch_post_into_cache(&client, account, &post_id).await,
                Err(e) => Err(e.to_string()),
            }
        }
        Request::RemoveReaction { base_url, token, user_id, post_id, emoji_name } => {
            let client = MattermostClient::new(base_url).with_token(token);
            match client.remove_reaction(&user_id, &post_id, &emoji_name).await {
                Ok(()) => refetch_post_into_cache(&client, account, &post_id).await,
                Err(e) => Err(e.to_string()),
            }
        }
        Request::GetPinnedPosts { base_url, token, channel_id } => MattermostClient::new(base_url)
            .with_token(token)
            .get_pinned_posts(&channel_id)
            .await
            .map(|posts| {
                cache_write(account, |cache| {
                    // Clear before writing, inside the one transaction: the
                    // answer says what is pinned, so anything no longer in it
                    // has to lose its flag by omission.
                    cache.clear_pinned_for_channel(&channel_id)?;
                    for post in &posts {
                        cache.upsert_island_post(post)?;
                    }
                    Ok(())
                });
                json!({ "posts": posts })
            })
            .map_err(|e| error_text(account, e)),
        Request::GetCachedPinnedPosts { channel_id } => crate::db::lock(db)
            .cached_pinned_posts(&channel_id)
            .map(|posts| json!({ "posts": posts }))
            .map_err(|e| error_text(account, e)),
        Request::GetChannelBookmarks { base_url, token, channel_id } => {
            refresh_channel_bookmarks(&MattermostClient::new(base_url).with_token(token), account, &channel_id)
                .await
                .map(|bookmarks| json!({ "bookmarks": bookmarks }))
                .map_err(|e| error_text(account, e))
        }
        Request::GetCachedChannelBookmarks { channel_id } => crate::db::lock(db)
            .cached_channel_bookmarks(&channel_id)
            .map(|bookmarks| json!({ "bookmarks": bookmarks }))
            .map_err(|e| error_text(account, e)),
        Request::SearchChannelFiles { base_url, token, team_id, channel_id, page } => MattermostClient::new(base_url)
            .with_token(token)
            .search_channel_files(&team_id, &channel_id, page, CHANNEL_FILES_PAGE)
            .await
            .map(|(files, has_more)| json!({ "files": files, "has_more": has_more }))
            .map_err(|e| error_text(account, e)),
        Request::GetCachedChannelFiles { channel_id } => crate::db::lock(db)
            .cached_channel_files(&channel_id)
            .map(|files| json!({ "files": files, "has_more": false }))
            .map_err(|e| error_text(account, e)),
        Request::GetPost { base_url, token, post_id } => {
            let cached = crate::db::lock(db).cached_post(&post_id).ok().flatten();
            match cached {
                Some(post) => Ok(json!({ "post": post })),
                None => refetch_post_into_cache(&MattermostClient::new(base_url).with_token(token), account, &post_id).await,
            }
        }
        Request::PinPost { base_url, token, post_id } => {
            let client = MattermostClient::new(base_url).with_token(token);
            match client.pin_post(&post_id).await {
                Ok(()) => refetch_post_into_cache(&client, account, &post_id).await,
                Err(e) => Err(e.to_string()),
            }
        }
        Request::UnpinPost { base_url, token, post_id } => {
            let client = MattermostClient::new(base_url).with_token(token);
            match client.unpin_post(&post_id).await {
                Ok(()) => refetch_post_into_cache(&client, account, &post_id).await,
                Err(e) => Err(e.to_string()),
            }
        }
        Request::GetCustomEmoji { base_url, token } => MattermostClient::new(base_url)
            .with_token(token)
            .get_custom_emoji_list()
            .await
            .map(|emoji| {
                cache_write(account, |cache| {
                    for e in &emoji {
                        cache.upsert_custom_emoji(e)?;
                    }
                    Ok(())
                });
                json!({ "emoji": emoji })
            })
            .map_err(|e| error_text(account, e)),
        Request::GetCachedCustomEmoji => crate::db::lock(db)
            .cached_custom_emoji()
            .map(|emoji| json!({ "emoji": emoji }))
            .map_err(|e| error_text(account, e)),
        Request::MarkChannelViewed { base_url, token, channel_id } => {
            let client = MattermostClient::new(base_url).with_token(token);
            match client.mark_channel_viewed(&channel_id).await {
                Ok(()) => {
                    cache_write(account, |cache| cache.mark_channel_read(&channel_id));
                    Ok(json!({}))
                }
                Err(e) => Err(e.to_string()),
            }
        }
        Request::GetLastViewedAt { base_url, token, channel_id } => MattermostClient::new(base_url)
            .with_token(token)
            .get_my_channel_member(&channel_id)
            .await
            .map(|member| json!({ "last_viewed_at": member.last_viewed_at }))
            .map_err(|e| error_text(account, e)),
        Request::SendMessage { base_url, token, channel_id, root_id, local_id, message, file_ids } => {
            let client = MattermostClient::new(base_url).with_token(token);
            match client.create_post(&channel_id, &message, root_id.as_deref(), &file_ids, &local_id).await {
                Ok(post) => {
                    cache_write(account, |cache| cache.upsert_post(&post));
                    Ok(json!({ "queued": false, "post": post }))
                }
                // The server is reachable but rejected the message outright
                // (permissions, validation, ...) — retrying later won't
                // help, so this surfaces as a real error instead of queuing.
                // Same for a success response the app couldn't read: the
                // message went through, and replaying it would post it twice.
                Err(e @ (ApiError::Server { .. } | ApiError::UnexpectedResponse { .. })) => Err(e.to_string()),
                // A message with attachments can't be queued for later replay
                // (see the SendMessage doc comment) — any failure is final.
                Err(e) if !file_ids.is_empty() => Err(e.to_string()),
                // Anything else (timeout, DNS failure, connection refused —
                // "we're offline or the server is unreachable") queues the
                // message for FlushOutbox to retry once connectivity returns.
                Err(_) => {
                    let created_at = chrono::Utc::now().timestamp_millis();
                    let cache = crate::db::lock(db);
                    match SyncEngine::new(&cache).enqueue_outbox_message(
                        &local_id,
                        &channel_id,
                        root_id.as_deref(),
                        &message,
                        created_at,
                    ) {
                        Ok(()) => Ok(json!({ "queued": true, "local_id": local_id })),
                        Err(e) => Err(e.to_string()),
                    }
                }
            }
        }
        Request::UploadFile { base_url, token, channel_id, file_path, upload_id } => {
            let client = MattermostClient::new(base_url).with_token(token);
            match read_file_bytes(file_path.clone()).await {
                Ok(bytes) => {
                    let file_name = std::path::Path::new(&file_path)
                        .file_name()
                        .map(|n| n.to_string_lossy().to_string())
                        .unwrap_or(file_path);
                    // Held until the upload is over: dropping it removes the entry.
                    let tracker = upload_id.map(|id| upload_progress::Tracker::start(id, bytes.len() as u64));
                    client
                        .upload_file(&channel_id, &file_name, bytes, tracker.as_ref().map(|t| t.counter()))
                        .await
                        .map(|info| json!({ "file": info }))
                        .map_err(|e| error_text(account, e))
                }
                Err(e) => Err(e),
            }
        }
        Request::UploadProgress { upload_id } => Ok(match upload_progress::progress(&upload_id) {
            Some((sent, total)) => json!({ "sent": sent, "total": total }),
            None => json!({ "sent": null, "total": null }),
        }),
        Request::EditMessage { base_url, token, post_id, message } => {
            let client = MattermostClient::new(base_url).with_token(token);
            client
                .update_post(&post_id, &message)
                .await
                .map(|post| {
                    // Not `upsert_post`: the server's answer to an edit comes
                    // back without the post's reactions, and upserting it
                    // wiped them from the cache until the next refetch put
                    // them back — a few seconds of reactions vanishing from
                    // the message just edited. Same rule as the live
                    // `post_edited` event in ws.rs.
                    cache_write(account, |cache| cache.update_post_text(&post.id, &post.message, post.edit_at, post.is_pinned));
                    json!({ "post": post })
                })
                .map_err(|e| error_text(account, e))
        }
        Request::DeleteMessage { base_url, token, post_id } => {
            let client = MattermostClient::new(base_url).with_token(token);
            match client.delete_post(&post_id).await {
                Ok(()) => {
                    cache_write(account, |cache| cache.delete_post(&post_id));
                    Ok(json!({}))
                }
                Err(e) => Err(e.to_string()),
            }
        }
        Request::GetCachedOutbox => {
            let cache = crate::db::lock(db);
            SyncEngine::new(&cache)
                .pending_messages()
                .map(|items| json!({ "items": items }))
                .map_err(|e| error_text(account, e))
        }
        Request::FlushOutbox { base_url, token } => {
            let pending = {
                let cache = crate::db::lock(db);
                SyncEngine::new(&cache).pending_messages()
            };
            match pending {
                Ok(pending) => {
                    let client = MattermostClient::new(base_url).with_token(token);
                    let mut flushed = 0;
                    // Set when the queue stopped because the server refused the
                    // session token. Everything stays queued for after the next
                    // sign-in; it is reported below only so the app can hear of
                    // it now — otherwise a message typed after the session died
                    // would sit in the queue until the next presence check.
                    let mut session_expired = false;
                    for item in pending {
                        // A send that timed out, or lost the connection
                        // before its answer arrived, may well have reached
                        // the server — sending it again posted it twice. So
                        // look for it first.
                        let since = item.created_at - OUTBOX_LOOKBACK_MS;
                        match client.find_sent_post(&item.channel_id, since, &item.local_id).await {
                            Ok(Some(raw)) => {
                                if let Ok(post) = serde_json::from_value::<crate::models::Post>(raw) {
                                    cache_write(account, |cache| cache.upsert_post(&post));
                                }
                                cache_write(account, |cache| SyncEngine::new(cache).remove_outbox_message(&item.local_id));
                                flushed += 1;
                                continue;
                            }
                            Ok(None) => {}
                            // The channel itself is gone or off-limits: the
                            // send below gets the same answer and drops it.
                            Err(e) if e.is_permanent_rejection() => {}
                            // Still offline — whether it landed can't be
                            // known yet, so it must not be sent blind.
                            Err(e) => {
                                session_expired = matches!(e, ApiError::SessionExpired);
                                break;
                            }
                        }
                        match client.create_post(&item.channel_id, &item.message, item.root_id.as_deref(), &[], &item.local_id).await {
                            Ok(post) => {
                                cache_write(account, |cache| cache.upsert_post(&post));
                                cache_write(account, |cache| SyncEngine::new(cache).remove_outbox_message(&item.local_id));
                                flushed += 1;
                            }
                            // The server permanently rejected this specific message
                            // (bad content, no permission, channel/thread gone) —
                            // drop it rather than retrying forever, but keep going:
                            // one bad message shouldn't block the rest of the queue.
                            Err(e) if e.is_permanent_rejection() => {
                                cache_write(account, |cache| SyncEngine::new(cache).remove_outbox_message(&item.local_id));
                            }
                            // Anything else (offline, an expired session, a rate
                            // limit, a transient server error) isn't this message's
                            // fault — stop here and give the whole queue another
                            // chance next tick instead of silently discarding
                            // messages the user actually typed.
                            Err(e) => {
                                session_expired = matches!(e, ApiError::SessionExpired);
                                break;
                            }
                        }
                    }
                    if session_expired {
                        Err(ApiError::SessionExpired.to_string())
                    } else {
                        Ok(json!({ "flushed": flushed }))
                    }
                }
                Err(e) => Err(e.to_string()),
            }
        }
        Request::SearchCachedMessages { query } => crate::db::lock(db)
            .search_posts(&query, 50)
            .map(|posts| json!({ "posts": posts }))
            .map_err(|e| error_text(account, e)),
        Request::SearchMessages { base_url, token, team_id, query } => MattermostClient::new(base_url)
            .with_token(token)
            .search_posts(&team_id, &query)
            .await
            .map(|posts| {
                cache_write(account, |cache| {
                    for post in &posts {
                        cache.upsert_island_post(post)?;
                    }
                    Ok(())
                });
                json!({ "posts": posts })
            })
            .map_err(|e| error_text(account, e)),
        Request::GetPostsAroundMessage { base_url, token, channel_id, post_id } => MattermostClient::new(base_url)
            .with_token(token)
            .get_posts_around(&channel_id, &post_id)
            .await
            .map(|posts| {
                cache_write(account, |cache| {
                    for post in &posts {
                        cache.upsert_island_post(post)?;
                    }
                    Ok(())
                });
                json!({ "posts": posts })
            })
            .map_err(|e| error_text(account, e)),
        // Both queues in one answer: the UI drains them on the same tick, and
        // a second round trip per poll would buy nothing.
        Request::GetAndClearMentionEvents => {
            let cache = crate::db::lock(db);
            cache
                .drain_mention_events()
                .and_then(|events| Ok((events, cache.drain_reaction_events()?)))
                // Rides along on this tick's call rather than costing one of
                // its own: see `ws::resync_count`.
                .map(|(events, reactions)| {
                    json!({
                        "events": events,
                        "reactions": reactions,
                        "resyncs": crate::ws::resync_count(account),
                        "statuses": crate::ws::take_status_changes(account),
                        "teams": crate::ws::take_team_updates(account),
                        "cache_resets": account.cache_resets(),
                    })
                })
                .map_err(|e| error_text(account, e))
        }
        Request::SendTyping { channel_id, parent_id } => {
            crate::ws::send_typing(account, &channel_id, &parent_id);
            Ok(json!({}))
        }
        Request::SendActiveStatus { is_active } => {
            crate::ws::send_active_status(account, is_active);
            Ok(json!({}))
        }
        Request::GetTypingUsers { channel_id } => {
            // Matches how often Mattermost's own clients re-send a typing
            // event while you keep typing — long enough to bridge the gap
            // between two of them, short enough that the indicator doesn't
            // linger well after someone's actually stopped.
            const TYPING_TTL_MILLIS: i64 = 6000;
            let now = chrono::Utc::now().timestamp_millis();
            crate::db::lock(db)
                .typing_users_for_channel(&channel_id, now, TYPING_TTL_MILLIS)
                .map(|user_ids| json!({ "user_ids": user_ids }))
                .map_err(|e| error_text(account, e))
        }
        Request::GetEmojiImage { base_url, token, emoji_id } => {
            let client = MattermostClient::new(base_url).with_token(token);
            ensure_emoji_image_cached(account, &client, &emoji_id)
                .await
                .map(|path| json!({ "path": path }))
        }
        Request::GetUserAvatar { base_url, token, user_id } => {
            let client = MattermostClient::new(base_url).with_token(token);
            ensure_avatar_cached(account, &client, &user_id)
                .await
                .map(|path| json!({ "path": path }))
        }
        Request::GetLinkPreviewImage { url } => ensure_link_preview_image_cached(account, &url)
            .await
            .map(|path| json!({ "path": path })),
        Request::CheckForUpdate { current_version } => crate::updates::check_for_update(&current_version)
            .await
            .map(|newer| {
                if newer.is_none() {
                    crate::updates::forget_downloaded_updates();
                }
                json!({ "newer": newer })
            }),
        Request::DownloadUpdate { version } => crate::updates::download_update(&version)
            .await
            .map(|downloaded| json!(downloaded)),
        Request::GetFile { base_url, token, file_id, file_name } => {
            let client = MattermostClient::new(base_url).with_token(token);
            ensure_file_cached(account, &client, &file_id, &file_name)
                .await
                .map(|path| json!({ "path": path }))
        }
        Request::GetFilePreview { base_url, token, file_id } => {
            let client = MattermostClient::new(base_url).with_token(token);
            ensure_file_preview_cached(account, &client, &file_id)
                .await
                .map(|path| json!({ "path": path }))
        }
        Request::GetFavorites { base_url, token, user_id } => MattermostClient::new(base_url)
            .with_token(token)
            .get_favorite_channel_ids(&user_id)
            .await
            .map(|ids| {
                cache_write(account, |cache| cache.replace_favorite_channels(&ids));
                json!({ "channel_ids": ids })
            })
            .map_err(|e| error_text(account, e)),
        Request::GetCachedFavorites => crate::db::lock(db)
            .cached_favorite_channel_ids()
            .map(|ids| json!({ "channel_ids": ids }))
            .map_err(|e| error_text(account, e)),
        Request::SetFavorite { base_url, token, user_id, channel_id, is_favorite } => {
            let client = MattermostClient::new(base_url).with_token(token);
            match client.set_favorite_channel(&user_id, &channel_id, is_favorite).await {
                Ok(()) => {
                    cache_write(account, |cache| cache.set_favorite_channel(&channel_id, is_favorite));
                    Ok(json!({}))
                }
                Err(e) => Err(e.to_string()),
            }
        }
        Request::GetChannelAliases { base_url, token, user_id } => MattermostClient::new(base_url)
            .with_token(token)
            .get_channel_aliases(&user_id)
            .await
            .map(|aliases| {
                cache_write(account, |cache| cache.replace_channel_aliases(&aliases));
                json!({ "aliases": aliases_to_json(aliases) })
            })
            .map_err(|e| error_text(account, e)),
        Request::GetCachedChannelAliases => crate::db::lock(db)
            .cached_channel_aliases()
            .map(|aliases| json!({ "aliases": aliases_to_json(aliases) }))
            .map_err(|e| error_text(account, e)),
        Request::SetChannelAlias { base_url, token, user_id, channel_id, alias } => {
            let alias = alias.trim().to_string();
            let client = MattermostClient::new(base_url).with_token(token);
            match client.set_channel_alias(&user_id, &channel_id, &alias).await {
                Ok(()) => {
                    cache_write(account, |cache| cache.set_channel_alias(&channel_id, &alias));
                    Ok(json!({}))
                }
                Err(e) => Err(e.to_string()),
            }
        }
        Request::OpenDirectMessage { base_url, token, user_id, other_user_id } => {
            let client = MattermostClient::new(base_url).with_token(token);
            match client.create_direct_channel(&user_id, &other_user_id).await {
                Ok(channel) => {
                    cache_write(account, |cache| cache.upsert_channel(&channel));
                    Ok(json!({ "channel": channel }))
                }
                Err(e) => Err(e.to_string()),
            }
        }
        Request::SetChannelMuted { base_url, token, user_id, channel_id, muted } => {
            let client = MattermostClient::new(base_url).with_token(token);
            match client.set_channel_muted(&user_id, &channel_id, muted).await {
                Ok(()) => {
                    cache_write(account, |cache| cache.set_channel_muted(&channel_id, muted));
                    Ok(json!({}))
                }
                Err(e) => Err(e.to_string()),
            }
        }
        Request::GetChannelMembers { base_url, token, channel_id } => {
            let client = MattermostClient::new(base_url).with_token(token);
            match client.get_channel_members(&channel_id).await {
                Ok(members) => {
                    let user_ids: Vec<String> = members.into_iter().map(|m| m.user_id).collect();
                    cache_write(account, |cache| cache.replace_channel_participants(&channel_id, &user_ids));
                    Ok(json!({ "user_ids": user_ids }))
                }
                Err(e) => Err(e.to_string()),
            }
        }
        Request::GetCachedChannelMembers { channel_id } => crate::db::lock(db)
            .cached_channel_participants(&channel_id)
            .map(|user_ids| json!({ "user_ids": user_ids }))
            .map_err(|e| error_text(account, e)),
        Request::SearchUsers { base_url, token, channel_id, term } => MattermostClient::new(base_url)
            .with_token(token)
            .search_users(&channel_id, &term)
            .await
            .map(|users| {
                cache_write(account, |cache| {
                    for user in &users {
                        cache.upsert_user(user)?;
                    }
                    Ok(())
                });
                json!({ "users": users })
            })
            .map_err(|e| error_text(account, e)),
        Request::GetPublicChannels { base_url, token, team_id } => MattermostClient::new(base_url)
            .with_token(token)
            .get_public_channels_for_team(&team_id)
            .await
            .map(|channels| json!({ "channels": channels }))
            .map_err(|e| error_text(account, e)),
        Request::JoinChannel { base_url, token, channel_id, user_id } => MattermostClient::new(base_url)
            .with_token(token)
            .join_channel(&channel_id, &user_id)
            .await
            .map(|()| json!({ "joined": true }))
            .map_err(|e| error_text(account, e)),
        Request::GetChannelRevision { channel_id } => crate::db::lock(db)
            .channel_revision(&channel_id)
            .map(|r| revision_json(&r))
            .map_err(|e| error_text(account, e)),
        Request::GetThreadRevision { root_id } => crate::db::lock(db)
            .thread_revision(&root_id)
            .map(|r| revision_json(&r))
            .map_err(|e| error_text(account, e)),
        Request::SearchTeamUsers { base_url, token, team_id, term } => MattermostClient::new(base_url)
            .with_token(token)
            .search_team_users(&team_id, &term)
            .await
            .map(|users| {
                cache_write(account, |cache| {
                    for user in &users {
                        cache.upsert_user(user)?;
                    }
                    Ok(())
                });
                json!({ "users": users })
            })
            .map_err(|e| error_text(account, e)),
    };

    // Here, after the request, with no lock held: a damaged cache found by
    // this request (or any other since the last one) is replaced at once, and
    // the UI's next poll sees `cache_resets` move and fetches everything anew.
    account.recover_if_damaged();

    match result {
        Ok(data) => json!({ "ok": true, "data": data }),
        Err(e) => json!({ "ok": false, "error": e }),
    }
}

/// An error as the app is sent it. A cache error saying the file itself is
/// damaged is noted on the way (see `db::recover_if_damaged`); the requests
/// mix cache and network errors, hence the check by type.
fn error_text<E: std::fmt::Display + 'static>(account: &Account, error: E) -> String {
    if let Some(error) = (&error as &dyn std::any::Any).downcast_ref::<rusqlite::Error>() {
        account.note_error(error);
    }
    error.to_string()
}

/// A channel's (or thread's) fingerprint as the app reads it. Every field of
/// `ChannelRevision` has to be in here: the app compares them all, and one
/// left out is a kind of change the poll can never see. `pinned` was — it was
/// computed, tested and then never sent, so a colleague pinning or unpinning a
/// message stayed invisible until the channel was reopened.
fn revision_json(r: &crate::db::ChannelRevision) -> Value {
    json!({
        "count": r.posts,
        "last_create_at": r.last_create_at,
        "last_edit_at": r.last_edit_at,
        "reactions": r.reactions,
        "last_reaction_seq": r.last_reaction_seq,
        "pinned": r.pinned,
        "bookmarks": r.bookmarks,
    })
}

/// Files per page in the channel files panel. The official client asks for
/// 20; a few more fill the panel's height in one go.
const CHANNEL_FILES_PAGE: u32 = 30;

/// Fetches a channel's bookmarks and lays them down in the cache — what both
/// opening a channel and a live "bookmark changed" event do. The event's own
/// payload is not applied: its shape differs between server versions and
/// kinds of change, and one small GET is simpler to trust.
pub(crate) async fn refresh_channel_bookmarks(
    client: &MattermostClient,
    account: &Account,
    channel_id: &str,
) -> Result<Vec<crate::models::ChannelBookmark>, ApiError> {
    let bookmarks = client.get_channel_bookmarks(channel_id).await?;
    cache_write(account, |cache| cache.replace_channel_bookmarks(channel_id, &bookmarks).map(|_| ()));
    Ok(bookmarks)
}

/// Hands the cache to the account that just signed in — emptying it, and the
/// folders of files fetched with it, when it held another account's. See
/// `Database::claim_for_account`. On the blocking pool: emptying rebuilds the
/// database file and deletes folders, more than an async worker should sit on.
async fn claim_cache_for(account: &'static Account, base_url: &str, user_id: &str) {
    let owner = format!("{}|{user_id}", base_url.trim_end_matches('/').to_ascii_lowercase());
    let emptied = tokio::task::spawn_blocking(move || {
        let emptied = crate::db::lock(&account.db).claim_for_account(&owner);
        if let Ok(true) = emptied {
            // Unit tests share the real app's data folder (see db::log):
            // they must never empty the user's actual caches.
            if !cfg!(test) {
                for dir in account.file_dirs() {
                    let _ = std::fs::remove_dir_all(dir);
                }
            }
        }
        emptied
    })
    .await;
    match emptied {
        Ok(Ok(true)) => crate::db::log("cache", "another account signed in: emptied the previous one's cache"),
        Ok(Ok(false)) => {}
        Ok(Err(e)) => crate::db::log("cache", &format!("could not hand the cache to the account signing in: {e}")),
        Err(e) => crate::db::log("cache", &format!("could not hand the cache to the account signing in: {e}")),
    }
}

/// Older posts asked for at a time while filling a hole: the server's maximum.
const HOLE_PAGE: u32 = 200;

/// How far this machine's clock and the server's may disagree, for
/// comparing a post's time with when the live connection came up.
const CLOCK_MARGIN_MS: i64 = 5 * 60 * 1000;

/// A channel's newest messages, fetched and laid down in the cache — what
/// opening a channel does.
///
/// The cache shows a channel's whole cached history, not just that page.
/// Whatever was posted while no live event could bring it — the app closed,
/// the laptop asleep, the network gone — is only fetched here, a page at a
/// time: after more than a page of it, the cache held the old messages, then
/// the newest page, and nothing in between, shown one after the other as if
/// nobody had spoken in the meantime.
///
/// So the first time a channel is opened after each new live connection
/// (and only then: while it is up, every message comes live), a full page
/// is followed by older ones until they reach what the cache already held.
/// Past `CHANNEL_HISTORY_LIMIT` messages, the older cached ones are
/// forgotten instead: a shorter history beats one with a hole in it. If a
/// page fails, what was fetched is kept and the next opening tries again.
pub(crate) async fn fetch_channel_posts(
    client: &MattermostClient,
    account: &Account,
    channel_id: &str,
) -> Result<Vec<crate::models::Post>, ApiError> {
    let db = &account.db;
    let connection = crate::ws::connection_count(account);
    let live_since = crate::ws::live_since_ms(account);
    let mut posts = client.get_posts(channel_id).await?;
    let checked = account.checked_channels().get(channel_id) == Some(&connection);

    // The usual case costs no request: a message in this page that the
    // cache held from before messages started coming live means the page
    // reaches back to what was cached then, so no hole can lie below it.
    // The margin covers this machine's clock against the server's.
    let reaches_cache = || {
        let ids: Vec<&str> = posts.iter().map(|p| p.id.as_str()).collect();
        let held = { crate::db::lock(db).holds_any_post_before(channel_id, &ids, live_since.saturating_sub(CLOCK_MARGIN_MS)) };
        held.inspect_err(|e| account.note_error(e)).unwrap_or(false)
    };

    let mut hole = Hole::NotNeeded;
    if posts.len() < crate::api::POSTS_PAGE as usize {
        hole = Hole::WholeChannel;
    } else if !checked && !reaches_cache() {
        hole = match fill_hole(client, account, channel_id, &mut posts).await {
            Ok(hole) => hole,
            Err(e) => {
                crate::db::log("cache", &format!("could not fetch the older messages of channel {channel_id}: {e}"));
                Hole::NotChecked
            }
        };
    }

    cache_write(account, |cache| {
        for post in &posts {
            cache.upsert_post(post)?;
        }
        // A message deleted while nothing was listening is still in the
        // cache; the pages just fetched are the proof that it is gone. See
        // remove_posts_missing_from for how far that proof reaches.
        let deleted = cache.remove_posts_missing_from(channel_id, &posts)?;
        if deleted > 0 {
            crate::db::log("cache", &format!("dropped {deleted} message(s) deleted from channel {channel_id} in the meantime"));
        }
        let oldest_fetched = posts.iter().map(|p| p.create_at).min();
        match hole {
            Hole::NotNeeded | Hole::Joined(_) => {
                if let Hole::Joined(count @ 1..) = hole {
                    crate::db::log("cache", &format!("filled a gap of {count} message(s) in channel {channel_id}"));
                }
                // A cache filled before channel_history existed was shown
                // whole: it is taken as one history (see oldest_history_post).
                if cache.history_from(channel_id)?.is_none() {
                    if let Some(from) = cache.oldest_history_post(channel_id)? {
                        cache.set_history_from(channel_id, from)?;
                    }
                }
            }
            Hole::WholeChannel => cache.set_history_from(channel_id, 0)?,
            Hole::ReachedStart(count) => {
                crate::db::log("cache", &format!("filled a gap of {count} message(s) in channel {channel_id}, back to its start"));
                cache.set_history_from(channel_id, 0)?;
            }
            Hole::NothingOlder => {
                if let Some(oldest) = oldest_fetched {
                    cache.set_history_from(channel_id, oldest)?;
                }
            }
            Hole::TooLong => {
                if let Some(oldest) = oldest_fetched {
                    let forgotten = cache.forget_posts_before(channel_id, oldest)?;
                    crate::db::log(
                        "cache",
                        &format!("gap too long in channel {channel_id}: forgot its {forgotten} older cached message(s)"),
                    );
                }
            }
            Hole::NotChecked => {}
        }
        // Opportunistic, and here rather than on every single insert:
        // opening a channel is already the moment the user waits for its
        // contents, and it is the only point where an unbounded backlog
        // actually matters.
        cache.prune_channel_posts(channel_id, CHANNEL_HISTORY_LIMIT)?;
        Ok(())
    });

    if !matches!(hole, Hole::NotChecked) {
        account.checked_channels().insert(channel_id.to_string(), connection);
    }
    Ok(posts)
}

/// Messages asked for each time the reader scrolls past the top.
const OLDER_PAGE: u32 = 60;

/// The page of messages just before the oldest one the channel shows, laid
/// down in the cache with the channel's history now starting there; and
/// whether that reached the channel's first message. The cache only ever
/// grew forward: scrolling up stopped at whatever it happened to hold, while
/// the server had everything. Nothing is asked once the start is reached.
/// The cache's limit (`CHANNEL_HISTORY_LIMIT`) still applies the next time
/// the channel is opened, which trims back what was read this way.
pub(crate) async fn fetch_older_posts(
    client: &MattermostClient,
    account: &Account,
    channel_id: &str,
) -> Result<(Vec<crate::models::Post>, bool), String> {
    let db = &account.db;
    let (from, oldest_id) = {
        let cache = crate::db::lock(db);
        let from = cache.history_from(channel_id).map_err(|e| error_text(account, e))?;
        let oldest_id = cache.oldest_shown_post_id(channel_id).map_err(|e| error_text(account, e))?;
        (from, oldest_id)
    };
    if from == Some(0) {
        return Ok((Vec::new(), true));
    }
    // Nothing shown yet: the newest page comes first, through get_posts.
    let Some(oldest_id) = oldest_id else {
        return Ok((Vec::new(), false));
    };

    let (older, more) = client.get_posts_before(channel_id, &oldest_id, OLDER_PAGE).await.map_err(|e| error_text(account, e))?;
    let at_start = !more || older.is_empty();
    if !lay_down_older_page(account, channel_id, from, &oldest_id, &older, at_start) {
        // The history moved while the page was out: nothing to add above it.
        return Ok((Vec::new(), false));
    }
    Ok((older, at_start))
}

/// Writes a page fetched by `fetch_older_posts` into the cache, as the start
/// of the channel's history if that history still starts where it did when
/// the page was asked for (`from`, `oldest_id`). True if it did.
///
/// It may not: while the page was out, opening the channel can find a hole
/// too long to fill and forget everything before it. The page then lies
/// above that hole, and taken as history it brought the forgotten stretch
/// back with nothing to show the gap. It is kept as an island instead.
fn lay_down_older_page(
    account: &Account,
    channel_id: &str,
    from: Option<i64>,
    oldest_id: &str,
    older: &[crate::models::Post],
    at_start: bool,
) -> bool {
    let mut laid_as_history = false;
    cache_write(account, |cache| {
        let unchanged = cache.history_from(channel_id)? == from
            && cache.oldest_shown_post_id(channel_id)?.as_deref() == Some(oldest_id);
        for post in older {
            if unchanged {
                cache.upsert_post(post)?;
            } else {
                cache.upsert_island_post(post)?;
            }
        }
        if !unchanged {
            crate::db::log("cache", &format!("channel {channel_id}'s history moved while older messages were fetched; kept them aside"));
            return Ok(());
        }
        let start = if at_start { Some(0) } else { older.iter().map(|p| p.create_at).min() };
        if let Some(start) = start {
            if cache.history_from(channel_id)?.is_none_or(|current| start < current) {
                cache.set_history_from(channel_id, start)?;
            }
        }
        laid_as_history = true;
        Ok(())
    });
    laid_as_history
}

/// How the messages just fetched meet the channel's cached history — what
/// decides where that history starts now (`channel_history`).
#[derive(Clone, Copy)]
enum Hole {
    /// Nothing to check: already checked since the connection came up, or
    /// the page holds a message of the cached history. The history goes on
    /// from where it started.
    NotNeeded,
    /// The page is the channel's whole history (it was not full).
    WholeChannel,
    /// Older pages reached the cached history; this many messages filled
    /// the hole between (0: there was none).
    Joined(usize),
    /// Older pages reached the channel's first message without meeting the
    /// cached history.
    ReachedStart(usize),
    /// The cache held no history older than the page: it starts with the
    /// messages fetched.
    NothingOlder,
    /// Longer than `CHANNEL_HISTORY_LIMIT`: the older cached messages go.
    TooLong,
    /// Not checked (a page failed): left as it was, for the next opening.
    NotChecked,
}

/// Adds to `posts` (newest first, a full page) the older posts between them
/// and the newest message the cache holds from before them.
async fn fill_hole(
    client: &MattermostClient,
    account: &Account,
    channel_id: &str,
    posts: &mut Vec<crate::models::Post>,
) -> Result<Hole, ApiError> {
    let db = &account.db;
    let mut fetched = 0usize;
    loop {
        let Some(oldest) = posts.iter().min_by_key(|p| p.create_at) else {
            return Ok(Hole::NothingOlder);
        };
        let (oldest_id, oldest_at) = (oldest.id.clone(), oldest.create_at);
        let cached = { crate::db::lock(db).newest_root_post_before(channel_id, oldest_at) };
        let anchor = match cached {
            Ok(Some(anchor)) => anchor,
            // Nothing older cached: nothing for a hole to separate.
            Ok(None) => return Ok(Hole::NothingOlder),
            Err(e) => {
                account.note_error(&e);
                return Ok(Hole::NotChecked);
            }
        };
        if fetched >= CHANNEL_HISTORY_LIMIT as usize {
            return Ok(Hole::TooLong);
        }
        let (older, more) = client.get_posts_before(channel_id, &oldest_id, HOLE_PAGE).await?;
        let reached = older.iter().any(|p| p.create_at <= anchor);
        let new = older.iter().filter(|p| p.create_at > anchor).count();
        let empty = older.is_empty();
        fetched += new;
        posts.extend(older);
        if reached {
            return Ok(Hole::Joined(fetched));
        }
        // The channel's very first message, without meeting the cached one
        // (which is then gone from the server).
        if !more || empty {
            return Ok(Hole::ReachedStart(fetched));
        }
    }
}

/// Best-effort cache write: a failure here (disk full, odd permissions)
/// should never take down a successful network response.
fn cache_write(account: &Account, f: impl FnOnce(&Database) -> rusqlite::Result<()>) {
    let cache = crate::db::lock(&account.db);
    // One transaction for the whole write instead of one implicit,
    // separately-committed transaction per statement `f` issues (e.g. one
    // per post when caching a channel's worth of messages) — see
    // Database::in_transaction.
    if let Err(e) = cache.in_transaction(|| f(&cache)) {
        account.note_error(&e);
        // Into core.log rather than stderr: a WinExe has no console, so a
        // failed cache write printed there was seen by no one.
        crate::db::log("cache", &format!("failed to update local cache: {e}"));
    }
}

/// Channel id → name, which is how the UI looks them up.
fn aliases_to_json(aliases: Vec<(String, String)>) -> serde_json::Map<String, serde_json::Value> {
    aliases.into_iter().map(|(id, alias)| (id, serde_json::Value::String(alias))).collect()
}

/// Fetches a team's channels together with this user's read state for each
/// one, and caches the result. Shared by `get_channels` and by the
/// WebSocket's reconnect, which uses it to catch up on channels that were
/// read on another device while the connection was down.
pub(crate) async fn refresh_team_channels(
    client: &MattermostClient,
    account: &Account,
    team_id: &str,
) -> Result<Vec<crate::models::Channel>, ApiError> {
    let db = &account.db;
    let mut channels = client.get_channels_for_team(team_id).await?;

    // Per-user read state comes from a separate endpoint — a failure here
    // must NOT fall through to caching these channels with their
    // freshly-fetched (and therefore defaulted 0/0/false)
    // msg_count/mention_count/is_muted: that would clobber whatever was
    // genuinely cached for them already, silently unmuting channels and
    // resetting unread/mention counts on a transient network hiccup.
    // Falling back to the previous cache is a safe-ish default for a channel
    // that's never been cached before too (0/0/false, "looks unread") — no
    // worse than not having the feature at all.
    let merged = if let Ok(members) = client.get_channel_members_for_team(team_id).await {
        let by_channel: std::collections::HashMap<String, (i64, i64, bool)> = members
            .into_iter()
            .map(|m| {
                let muted = m.is_muted();
                (m.channel_id, (m.msg_count, m.mention_count, muted))
            })
            .collect();
        for channel in &mut channels {
            if let Some(&(msg_count, mention_count, is_muted)) = by_channel.get(&channel.id) {
                channel.msg_count = msg_count;
                channel.mention_count = mention_count;
                channel.is_muted = is_muted;
            }
        }
        true
    } else {
        false
    };

    if !merged {
        let previously_cached: std::collections::HashMap<String, crate::models::Channel> = crate::db::lock(db)
            .cached_channels_for_team(team_id)
            .unwrap_or_default()
            .into_iter()
            .map(|c| (c.id.clone(), c))
            .collect();
        for channel in &mut channels {
            if let Some(prev) = previously_cached.get(&channel.id) {
                channel.msg_count = prev.msg_count;
                channel.mention_count = prev.mention_count;
                channel.is_muted = prev.is_muted;
            }
        }
    }

    cache_write(account, |cache| {
        for channel in &channels {
            cache.upsert_channel(channel)?;
        }
        // The list is the server's whole answer, so a channel missing from it
        // is one this user is no longer in. An empty answer is not trusted to
        // mean that: it is far likelier a hiccup than a user with no channels.
        if !channels.is_empty() {
            let listed: Vec<String> = channels.iter().map(|c| c.id.clone()).collect();
            let removed = cache.remove_channels_not_in(team_id, &listed)?;
            if removed > 0 {
                crate::db::log("cache", &format!("dropped {removed} channel(s) the server no longer lists for team {team_id}"));
            }
        }
        Ok(())
    });
    Ok(channels)
}

/// After a reaction is added/removed, re-fetching the single post is simpler
/// than teaching the cache to patch just its reactions list in place — and
/// reuses `upsert_post`'s existing replace-in-full behavior for reactions.
async fn refetch_post_into_cache(
    client: &MattermostClient,
    account: &Account,
    post_id: &str,
) -> Result<Value, String> {
    let post = client.get_post(post_id).await.map_err(|e| e.to_string())?;
    cache_write(account, |cache| cache.upsert_island_post(&post));
    Ok(json!({ "post": post }))
}

/// Downloads one custom emoji's image only if it isn't already cached to
/// disk, returning the local file path either way.
///
/// A reaction resolves its emoji's image by calling this once per unique
/// emoji, and a channel full of history can resolve dozens of them within
/// milliseconds of each other (see MainViewModel.BuildReactions on the C#
/// side) — the filesystem checks below used to run as plain blocking calls
/// right inside this `async fn`, which quietly stalls whichever Tokio
/// worker thread picked up the task for as long as the disk I/O takes.
/// With only as many worker threads as CPU cores, a burst of those was
/// enough to starve the runtime and delay unrelated concurrent requests
/// (like the channel's own post fetch) by hundreds of milliseconds.
/// `spawn_blocking` moves this onto Tokio's separate, much larger blocking
/// thread pool instead, so it can't stall the async workers.
async fn ensure_emoji_image_cached(account: &Account, client: &MattermostClient, emoji_id: &str) -> Result<String, String> {
    require_plain_id(emoji_id)?;
    let dir = account.emoji_image_dir();
    let path = dir.join(emoji_id);
    let already_cached = check_cached(dir.clone(), path.clone()).await?;
    if !already_cached {
        let bytes = client.get_emoji_image(emoji_id).await.map_err(|e| e.to_string())?;
        write_atomically(path.clone(), bytes).await?;
        prune_cache_dir_occasionally(dir, EMOJI_CACHE_BUDGET).await;
    }
    Ok(path.to_string_lossy().to_string())
}

/// Same shape as `ensure_emoji_image_cached`, for a user's profile picture.
async fn ensure_avatar_cached(account: &Account, client: &MattermostClient, user_id: &str) -> Result<String, String> {
    require_plain_id(user_id)?;
    let dir = account.avatar_image_dir();
    let path = dir.join(user_id);
    let already_cached = check_cached(dir.clone(), path.clone()).await?;
    if !already_cached {
        let bytes = client.get_user_avatar(user_id).await.map_err(|e| e.to_string())?;
        write_atomically(path.clone(), bytes).await?;
        prune_cache_dir_occasionally(dir, AVATAR_CACHE_BUDGET).await;
    }
    Ok(path.to_string_lossy().to_string())
}

/// Same shape as `ensure_avatar_cached`, for a link preview's og:image —
/// fetched with `fetch_external_bytes` (no auth token, see its own doc
/// comment) since the target is some external site, not this Mattermost
/// server. `url` is hashed to a filesystem-safe filename since it's an
/// arbitrary external URL rather than a Mattermost id.
async fn ensure_link_preview_image_cached(account: &Account, url: &str) -> Result<String, String> {
    let dir = account.link_preview_image_dir();
    let path = dir.join(hash_url(url));
    let already_cached = check_cached(dir.clone(), path.clone()).await?;
    if !already_cached {
        let bytes = fetch_external_bytes(url).await.map_err(|e| e.to_string())?;
        write_atomically(path.clone(), bytes).await?;
        prune_cache_dir_occasionally(dir, LINK_PREVIEW_CACHE_BUDGET).await;
    }
    Ok(path.to_string_lossy().to_string())
}

/// Same shape as `ensure_avatar_cached`, for the server's preview of an
/// attached picture.
async fn ensure_file_preview_cached(account: &Account, client: &MattermostClient, file_id: &str) -> Result<String, String> {
    require_plain_id(file_id)?;
    let dir = account.file_preview_image_dir();
    let path = dir.join(file_id);
    let already_cached = check_cached(dir.clone(), path.clone()).await?;
    if !already_cached {
        let bytes = client.get_file_preview(file_id).await.map_err(|e| e.to_string())?;
        write_atomically(path.clone(), bytes).await?;
        prune_cache_dir_occasionally(dir, FILE_PREVIEW_CACHE_BUDGET).await;
    }
    Ok(path.to_string_lossy().to_string())
}

/// How much disk each derived-image cache may hold. Nothing ever deleted
/// from these: after a few months of ordinary use the link-preview folder
/// alone was 32 MB of pictures from articles nobody is going to scroll back
/// to. Every file in them is re-fetchable on demand, so the only cost of
/// throwing the oldest away is fetching one again if it does come back.
///
/// Attachments (`files`) are deliberately NOT swept. They are the one cache
/// whose files the user is handed directly — the app passes the path to
/// whatever program opens that file type — and deleting one out from under
/// an open document is a real failure, not a slow re-download.
const LINK_PREVIEW_CACHE_BUDGET: u64 = 24 * 1024 * 1024;
const EMOJI_CACHE_BUDGET: u64 = 16 * 1024 * 1024;
const AVATAR_CACHE_BUDGET: u64 = 8 * 1024 * 1024;
/// Larger than the others: one preview is up to 1920 pixels wide, a few
/// hundred KB, so this is a couple of hundred pictures.
const FILE_PREVIEW_CACHE_BUDGET: u64 = 64 * 1024 * 1024;

/// Sweeps only every so often rather than after each write: the sweep lists
/// and stats the whole folder, which is far more work than the single write
/// that triggered it, and a cache a few files over its budget is not a
/// problem worth that.
const SWEEP_EVERY_N_WRITES: u64 = 25;

/// Deletes the oldest files in `dir` until what's left fits `budget_bytes`.
///
/// Oldest by modification time, which for these folders is when the file was
/// fetched — none of them are ever rewritten in place. Least-recently-*used*
/// would be the better rule, but it needs access times, and Windows does not
/// update those by default. Anything that can't be read or removed is passed
/// over: this is housekeeping, and it must never turn into a failed fetch.
fn prune_cache_dir(dir: &std::path::Path, budget_bytes: u64) {
    let Ok(entries) = std::fs::read_dir(dir) else {
        return;
    };
    let mut files: Vec<(std::time::SystemTime, u64, std::path::PathBuf)> = entries
        .flatten()
        .filter_map(|entry| {
            let meta = entry.metadata().ok()?;
            if !meta.is_file() {
                return None;
            }
            Some((meta.modified().ok()?, meta.len(), entry.path()))
        })
        .collect();

    let mut total: u64 = files.iter().map(|(_, size, _)| size).sum();
    if total <= budget_bytes {
        return;
    }

    files.sort_by_key(|(modified, _, _)| *modified);
    for (_, size, path) in files {
        if total <= budget_bytes {
            break;
        }
        if std::fs::remove_file(&path).is_ok() {
            total = total.saturating_sub(size);
        }
    }
}

/// Runs `prune_cache_dir` on Tokio's blocking pool, one time in
/// `SWEEP_EVERY_N_WRITES`. Called after a cache write, never before one: a
/// fetch must not wait on housekeeping.
async fn prune_cache_dir_occasionally(dir: std::path::PathBuf, budget_bytes: u64) {
    static COUNTER: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
    let n = COUNTER.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    if n % SWEEP_EVERY_N_WRITES != 0 {
        return;
    }
    let _ = tokio::task::spawn_blocking(move || prune_cache_dir(&dir, budget_bytes)).await;
}

/// Refuses an id that is about to become a file or folder name on disk
/// unless it is a plain Mattermost id: letters and digits, nothing else.
///
/// Emoji, user and file ids all come from the server, and joining one onto
/// a cache folder trusted it with the path. An id like
/// `..\..\..\Microsoft\Windows\Start Menu\Programs\Startup\x.bat` walked out
/// of the folder (and an absolute or `\\host\share` one replaced it
/// outright), so a hostile or compromised server could write whatever it
/// answered anywhere in the user's profile — and since the app deletes and
/// refetches a picture it can't decode, delete or overwrite files there too.
pub(crate) fn require_plain_id(id: &str) -> Result<(), String> {
    if !id.is_empty() && id.chars().all(|c| c.is_ascii_alphanumeric()) {
        Ok(())
    } else {
        Err(format!("not a Mattermost id: {id:?}"))
    }
}

fn hash_url(url: &str) -> String {
    use std::hash::{Hash, Hasher};
    let mut hasher = std::collections::hash_map::DefaultHasher::new();
    url.hash(&mut hasher);
    format!("{:x}", hasher.finish())
}

/// The blocking half of `ensure_*_cached`: makes sure `dir` exists and
/// reports whether `path` is already there — run on Tokio's blocking pool,
/// see `ensure_emoji_image_cached` for why.
async fn check_cached(dir: std::path::PathBuf, path: std::path::PathBuf) -> Result<bool, String> {
    tokio::task::spawn_blocking(move || -> Result<bool, String> {
        std::fs::create_dir_all(&dir).map_err(|e| e.to_string())?;
        Ok(path.exists())
    })
    .await
    .map_err(|e| e.to_string())?
}

/// Reads a local file the UI's own file picker chose, for `UploadFile` —
/// on Tokio's blocking pool rather than directly in an async fn, same
/// reasoning as `check_cached`/`write_atomically`.
async fn read_file_bytes(path: String) -> Result<Vec<u8>, String> {
    tokio::task::spawn_blocking(move || std::fs::read(path).map_err(|e| e.to_string()))
        .await
        .map_err(|e| e.to_string())?
}

/// Writes via a per-call temp file plus a rename into place, rather than a
/// direct write — the same emoji/attachment can legitimately be requested
/// twice at once (e.g. the same custom emoji reacted on several messages
/// resolves concurrently), and a plain `fs::write` racing with itself can
/// leave a truncated file at the final path that then fails to decode
/// forever, since a later call sees the (corrupt) file already "exists".
/// A rename is atomic, so whichever writer finishes last still leaves a
/// complete, valid file behind. Run on Tokio's blocking pool — see
/// `ensure_emoji_image_cached` for why.
async fn write_atomically(path: std::path::PathBuf, bytes: Vec<u8>) -> Result<(), String> {
    tokio::task::spawn_blocking(move || -> Result<(), String> {
        static COUNTER: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
        // Process id alone isn't enough — the concurrent calls this guards
        // against are two async tasks in the *same* process.
        let n = COUNTER.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
        let tmp_path = path.with_extension(format!("tmp-{}-{n}", std::process::id()));
        std::fs::write(&tmp_path, &bytes).map_err(|e| e.to_string())?;
        match std::fs::rename(&tmp_path, &path) {
            Ok(()) => Ok(()),
            Err(e) => {
                // Nothing may be left behind either way.
                let _ = std::fs::remove_file(&tmp_path);
                // Windows refuses to rename over a file another handle has
                // open — and the file at `path` is being decoded, by the app
                // itself, the moment the first of two concurrent downloads of
                // the same picture lands ("Accès refusé (os error 5)", seen
                // in the log on a link preview). A complete file already
                // being there is exactly what this call was after, so the
                // loser of that race has nothing to report.
                if path.exists() {
                    Ok(())
                } else {
                    Err(e.to_string())
                }
            }
        }
    })
    .await
    .map_err(|e| e.to_string())?
}

/// Downloads one attachment only if it isn't already cached to disk,
/// returning the local file path either way — kept under a per-file-id
/// subfolder so the original filename (extension included) is preserved,
/// which is what lets the OS pick the right app to open it with.
/// `file_name` is server-supplied (a Mattermost `FileInfo.name`, set by
/// whoever uploaded the file — any user on the server) and must never be
/// trusted as a literal path segment: a crafted name like "../../evil.exe"
/// would otherwise let a download land outside the intended per-file-id
/// folder, and the app hands this same path to the OS's default handler
/// once downloaded. `Path::file_name()` keeps only the last component, so
/// that traversal collapses to "evil.exe" instead of escaping. Falls back
/// to `fallback` (the file id, at the call site) for a name that's empty
/// or made entirely of "." / ".." segments (`file_name()` returns `None`
/// for those).
///
/// A name that is safe as a path segment can still be one Windows won't create
/// a file under: another platform's users attach files called "Bilan: T3?.pdf"
/// or "notes." freely, and then opening one here failed outright — "the
/// filename, directory name, or volume label syntax is incorrect" — after the
/// download had already succeeded. So the characters Windows refuses become
/// underscores, trailing dots and spaces (which it silently strips) go, and
/// the names it reserves for devices ("con", "nul.txt", "COM1") get an
/// underscore in front. The message keeps showing the original name; only the
/// file on disk is renamed.
///
/// The invisible characters that reverse the direction of text are dropped
/// (see `is_direction_control`): "facture\u{202E}fdp.exe" would otherwise sit
/// in the downloads folder showing as "factureexe.pdf" in the file manager.
fn sanitize_file_name(file_name: &str, fallback: &str) -> String {
    let Some(base) = std::path::Path::new(file_name)
        .file_name()
        .map(|n| n.to_string_lossy().to_string())
        .filter(|n| !n.is_empty())
    else {
        return fallback.to_string();
    };

    let cleaned: String = base
        .chars()
        .filter(|&c| !is_direction_control(c))
        .map(|c| if c.is_control() || "<>:\"/\\|?*".contains(c) { '_' } else { c })
        .collect();
    let cleaned = cleaned.trim_end_matches(['.', ' ']);
    if cleaned.is_empty() {
        return fallback.to_string();
    }

    let stem = cleaned.split('.').next().unwrap_or(cleaned).to_ascii_uppercase();
    let is_device_name = matches!(stem.as_str(), "CON" | "PRN" | "AUX" | "NUL")
        || (stem.len() == 4
            && (stem.starts_with("COM") || stem.starts_with("LPT"))
            && stem.ends_with(|c: char| ('1'..='9').contains(&c)));
    if is_device_name {
        format!("_{cleaned}")
    } else {
        cleaned.to_string()
    }
}

/// The Unicode marks, embeddings, overrides and isolates that change the
/// direction of the text around them. `char::is_control` leaves them alone:
/// they are "format" characters, not control ones. Kept in step with
/// `AttachmentItem.WithoutDirectionControls` in the app.
fn is_direction_control(c: char) -> bool {
    matches!(c, '\u{061C}' | '\u{200E}' | '\u{200F}' | '\u{202A}'..='\u{202E}' | '\u{2066}'..='\u{2069}')
}

async fn ensure_file_cached(
    account: &Account,
    client: &MattermostClient,
    file_id: &str,
    file_name: &str,
) -> Result<String, String> {
    require_plain_id(file_id)?;
    let dir = account.downloads_dir().join(file_id);
    let path = dir.join(sanitize_file_name(file_name, file_id));
    let already_cached = check_cached(dir, path.clone()).await?;
    if !already_cached {
        let bytes = client.get_file_bytes(file_id).await.map_err(|e| e.to_string())?;
        write_atomically(path.clone(), bytes).await?;
    }
    Ok(path.to_string_lossy().to_string())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::Mutex;
    use crate::db::Database;

    #[test]
    fn sanitize_file_name_strips_path_traversal() {
        // "/" is recognized as a separator by Rust's Path on every target
        // this app builds for (Windows accepts it as an alt separator too),
        // so this holds regardless of platform.
        assert_eq!(sanitize_file_name("../../evil.exe", "f1"), "evil.exe");
        assert_eq!(sanitize_file_name("a/b/../../evil.exe", "f1"), "evil.exe");
        assert_eq!(sanitize_file_name("diagram.png", "f1"), "diagram.png");
        assert_eq!(sanitize_file_name("", "f1"), "f1");
        assert_eq!(sanitize_file_name("..", "f1"), "f1");
        assert_eq!(sanitize_file_name("../..", "f1"), "f1");
    }

    /// Through the real commands: what u1 left queued is never sent once u2
    /// has signed in, while u1 signing back in keeps it; and sign-out reaches
    /// the server.
    #[tokio::test]
    async fn signing_in_as_someone_else_leaves_nothing_of_the_previous_account() {
        use wiremock::matchers::{body_partial_json, method, path};
        use wiremock::{Mock, MockServer, ResponseTemplate};

        let server = MockServer::start().await;
        for (login, id) in [("u1", "u1"), ("u2", "u2")] {
            Mock::given(method("POST"))
                .and(path("/api/v4/users/login"))
                .and(body_partial_json(json!({ "login_id": login })))
                .respond_with(
                    ResponseTemplate::new(200)
                        .insert_header("Token", format!("token-{id}"))
                        .set_body_json(json!({ "id": id, "username": login })),
                )
                .mount(&server)
                .await;
        }
        Mock::given(method("POST"))
            .and(path("/api/v4/users/logout"))
            .respond_with(ResponseTemplate::new(200).set_body_json(json!({ "status": "OK" })))
            .expect(1)
            .mount(&server)
            .await;

        let account = test_db();
        let db = &account.db;
        let login = |who: &str| format!(r#"{{"command":"login","base_url":"{}","login_id":"{who}","password":"x"}}"#, server.uri());
        let queued = || SyncEngine::new(&crate::db::lock(db)).pending_count().unwrap();

        assert!(dispatch_for(&login("u1"), account).await.contains(r#""ok":true"#));
        SyncEngine::new(&crate::db::lock(db)).enqueue_outbox_message("l1", "c1", None, "de u1", 1000).unwrap();

        assert!(dispatch_for(&login("u1"), account).await.contains(r#""ok":true"#));
        assert_eq!(queued(), 1, "u1 signing back in keeps what u1 queued");

        assert!(dispatch_for(&login("u2"), account).await.contains(r#""ok":true"#));
        assert_eq!(queued(), 0, "u2 must never send what u1 wrote");

        let logout = format!(r#"{{"command":"logout","base_url":"{}","token":"token-u2"}}"#, server.uri());
        assert!(dispatch_for(&logout, account).await.contains(r#""ok":true"#));
    }

    #[test]
    fn require_plain_id_accepts_only_letters_and_digits() {
        assert!(require_plain_id("8xq3z1ywkjbd5r7mzc9n4a6tfe").is_ok());
        assert!(require_plain_id("u1").is_ok());
        for bad in ["", "..", "../x", "..\\..\\Startup\\x.bat", "C:\\Users\\x", "\\\\host\\share\\x", "a b", "id.png"] {
            assert!(require_plain_id(bad).is_err(), "{bad:?} should be refused");
        }
    }

    /// Every command that turns a server-supplied id into a path refuses one
    /// that would leave its cache folder — before anything touches the disk
    /// or the network (the base URL points nowhere: an attempt to reach it
    /// would come back as a connection error, not this one).
    #[tokio::test]
    async fn ids_that_would_escape_the_cache_folders_are_refused() {
        let account = test_db();
        let traversal = r"..\\..\\..\\..\\Microsoft\\Windows\\Start Menu\\Programs\\Startup\\x.bat";
        for (command, field) in [
            ("get_emoji_image", "emoji_id"),
            ("get_user_avatar", "user_id"),
            ("get_file_preview", "file_id"),
            ("get_file", "file_id"),
        ] {
            let request = format!(
                r#"{{"command":"{command}","base_url":"http://127.0.0.1:1","token":"x","{field}":"{traversal}","file_name":"x.bat"}}"#
            );
            let response = dispatch_for(&request, account).await;
            assert!(response.contains(r#""ok":false"#), "{command}: {response}");
            assert!(response.contains("not a Mattermost id"), "{command} was not refused up front: {response}");
        }
    }

    /// Leaked on purpose: `dispatch` requires `'static` (real production
    /// callers always pass the one process-wide database), and tests are
    /// short-lived processes where leaking a small in-memory db is fine.
    fn test_db() -> &'static Account {
        crate::account::test_account()
    }

    #[tokio::test]
    async fn rejects_malformed_request() {
        let account = test_db();
        let response = dispatch_for("not json", account).await;
        assert!(response.contains(r#""ok":false"#));
    }

    #[tokio::test]
    async fn rejects_unreachable_server_with_an_ok_false_response_not_a_panic() {
        let account = test_db();
        let response = dispatch_for(
            r#"{"command":"get_teams","base_url":"http://127.0.0.1:1","token":"x"}"#, account)
        .await;
        assert!(response.contains(r#""ok":false"#));
    }

    /// The two browse-and-join commands reach a handler at all — i.e. their
    /// serde tag really is the snake_case spelling the C# side sends. A
    /// wrong tag would surface as "unknown variant", which is
    /// indistinguishable from a network failure once it's an ok:false.
    #[tokio::test]
    async fn browse_and_join_commands_are_routed_not_rejected_as_unknown_variants() {
        let account = test_db();
        for payload in [
            r#"{"command":"get_public_channels","base_url":"http://127.0.0.1:1","token":"x","team_id":"t1"}"#,
            r#"{"command":"join_channel","base_url":"http://127.0.0.1:1","token":"x","channel_id":"c1","user_id":"u1"}"#,
            r#"{"command":"search_team_users","base_url":"http://127.0.0.1:1","token":"x","team_id":"t1","term":""}"#,
        ] {
            let response = dispatch_for(payload, account).await;
            assert!(response.contains(r#""ok":false"#), "expected a failed call, got {response}");
            assert!(
                !response.contains("unknown variant"),
                "command was not routed to a handler: {response}"
            );
        }
    }

    /// A message sent while unreachable queues instead of erroring, and
    /// shows up in the cached outbox — the whole point of the feature.
    #[tokio::test]
    async fn sending_a_message_while_offline_queues_it_instead_of_failing() {
        let account = test_db();
        let response = dispatch_for(
            r#"{"command":"send_message","base_url":"http://127.0.0.1:1","token":"x",
                "channel_id":"c1","root_id":null,"local_id":"local-1","message":"hello"}"#, account)
        .await;
        assert!(response.contains(r#""ok":true"#));
        assert!(response.contains(r#""queued":true"#));

        let outbox = dispatch_for(r#"{"command":"get_cached_outbox"}"#, account).await;
        assert!(outbox.contains("local-1"));
        assert!(outbox.contains("hello"));
    }

    #[tokio::test]
    async fn flush_outbox_drops_a_permanently_rejected_message() {
        use wiremock::matchers::{method, path};
        use wiremock::{Mock, MockServer, ResponseTemplate};

        let account = test_db();
        dispatch_for(
            r#"{"command":"send_message","base_url":"http://127.0.0.1:1","token":"x",
                "channel_id":"c1","root_id":null,"local_id":"local-1","message":"hello"}"#, account)
        .await;

        let server = MockServer::start().await;
        Mock::given(method("POST"))
            .and(path("/api/v4/posts"))
            .respond_with(ResponseTemplate::new(400).set_body_json(serde_json::json!({ "message": "invalid" })))
            .mount(&server)
            .await;

        let response = dispatch_for(
            &format!(r#"{{"command":"flush_outbox","base_url":"{}","token":"x"}}"#, server.uri()), account)
        .await;
        assert!(response.contains(r#""ok":true"#));

        let outbox = dispatch_for(r#"{"command":"get_cached_outbox"}"#, account).await;
        assert!(!outbox.contains("local-1"), "a permanently-rejected message should be dropped: {outbox}");
    }

    #[tokio::test]
    async fn flush_outbox_keeps_a_message_queued_after_a_transient_server_error() {
        use wiremock::matchers::{method, path};
        use wiremock::{Mock, MockServer, ResponseTemplate};

        let account = test_db();
        dispatch_for(
            r#"{"command":"send_message","base_url":"http://127.0.0.1:1","token":"x",
                "channel_id":"c1","root_id":null,"local_id":"local-1","message":"hello"}"#, account)
        .await;

        let server = MockServer::start().await;
        Mock::given(method("POST"))
            .and(path("/api/v4/posts"))
            .respond_with(ResponseTemplate::new(503).set_body_json(serde_json::json!({ "message": "unavailable" })))
            .mount(&server)
            .await;

        let response = dispatch_for(
            &format!(r#"{{"command":"flush_outbox","base_url":"{}","token":"x"}}"#, server.uri()), account)
        .await;
        assert!(response.contains(r#""ok":true"#));

        let outbox = dispatch_for(r#"{"command":"get_cached_outbox"}"#, account).await;
        assert!(outbox.contains("local-1"), "a transient failure must not drop the queued message: {outbox}");
    }

    /// A send whose answer never arrived may have reached the server all
    /// the same. When the tagged post is already there, the outbox adopts it
    /// instead of posting the message a second time.
    #[tokio::test]
    async fn flush_outbox_adopts_a_message_that_already_reached_the_server() {
        use wiremock::matchers::{method, path};
        use wiremock::{Mock, MockServer, ResponseTemplate};

        let account = test_db();
        dispatch_for(
            r#"{"command":"send_message","base_url":"http://127.0.0.1:1","token":"x",
                "channel_id":"c1","root_id":null,"local_id":"local-1","message":"hello"}"#, account)
        .await;

        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/channels/c1/posts"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!({
                "order": ["p1"],
                "posts": { "p1": {
                    "id": "p1", "channel_id": "c1", "user_id": "u1", "message": "hello", "create_at": 1000,
                    "props": { "almatter_local_id": "local-1" }
                } }
            })))
            .mount(&server)
            .await;
        Mock::given(method("POST"))
            .and(path("/api/v4/posts"))
            .respond_with(ResponseTemplate::new(201))
            .expect(0)
            .mount(&server)
            .await;

        let response = dispatch_for(
            &format!(r#"{{"command":"flush_outbox","base_url":"{}","token":"x"}}"#, server.uri()), account)
        .await;
        assert!(response.contains(r#""flushed":1"#), "{response}");

        let outbox = dispatch_for(r#"{"command":"get_cached_outbox"}"#, account).await;
        assert!(!outbox.contains("local-1"), "an adopted message should leave the outbox: {outbox}");
        let cached = dispatch_for(r#"{"command":"get_cached_posts","channel_id":"c1"}"#, account).await;
        assert!(cached.contains(r#""id":"p1""#), "the adopted post should be cached: {cached}");
    }

    /// Only someone else's identical text, or none at all: not proof that
    /// this message landed, so it is sent.
    #[tokio::test]
    async fn flush_outbox_sends_a_message_the_server_does_not_have() {
        use wiremock::matchers::{method, path};
        use wiremock::{Mock, MockServer, ResponseTemplate};

        let account = test_db();
        dispatch_for(
            r#"{"command":"send_message","base_url":"http://127.0.0.1:1","token":"x",
                "channel_id":"c1","root_id":null,"local_id":"local-1","message":"hello"}"#, account)
        .await;

        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/channels/c1/posts"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!({
                "order": ["p0"],
                "posts": { "p0": {
                    "id": "p0", "channel_id": "c1", "user_id": "u2", "message": "hello", "create_at": 900
                } }
            })))
            .mount(&server)
            .await;
        Mock::given(method("POST"))
            .and(path("/api/v4/posts"))
            .respond_with(ResponseTemplate::new(201).set_body_json(serde_json::json!({
                "id": "p1", "channel_id": "c1", "user_id": "u1", "message": "hello", "create_at": 1000
            })))
            .expect(1)
            .mount(&server)
            .await;

        let response = dispatch_for(
            &format!(r#"{{"command":"flush_outbox","base_url":"{}","token":"x"}}"#, server.uri()), account)
        .await;
        assert!(response.contains(r#""flushed":1"#), "{response}");
    }

    /// If whether it landed can't be checked, it must not be sent blind.
    #[tokio::test]
    async fn flush_outbox_waits_when_it_cannot_check_what_the_server_has() {
        use wiremock::matchers::{method, path};
        use wiremock::{Mock, MockServer, ResponseTemplate};

        let account = test_db();
        dispatch_for(
            r#"{"command":"send_message","base_url":"http://127.0.0.1:1","token":"x",
                "channel_id":"c1","root_id":null,"local_id":"local-1","message":"hello"}"#, account)
        .await;

        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/channels/c1/posts"))
            .respond_with(ResponseTemplate::new(503))
            .mount(&server)
            .await;
        Mock::given(method("POST"))
            .and(path("/api/v4/posts"))
            .respond_with(ResponseTemplate::new(201))
            .expect(0)
            .mount(&server)
            .await;

        dispatch_for(
            &format!(r#"{{"command":"flush_outbox","base_url":"{}","token":"x"}}"#, server.uri()), account)
        .await;

        let outbox = dispatch_for(r#"{"command":"get_cached_outbox"}"#, account).await;
        assert!(outbox.contains("local-1"), "an unchecked message must stay queued: {outbox}");
    }

    /// Unlike a plain text message, one with attachments has nothing to
    /// replay later if the server is unreachable — the file was only ever
    /// uploaded, never stored locally — so this must fail outright instead
    /// of silently landing in the offline outbox.
    #[tokio::test]
    async fn sending_a_message_with_attachments_while_offline_fails_instead_of_queuing() {
        let account = test_db();
        let response = dispatch_for(
            r#"{"command":"send_message","base_url":"http://127.0.0.1:1","token":"x",
                "channel_id":"c1","root_id":null,"local_id":"local-1","message":"hello",
                "file_ids":["f1"]}"#, account)
        .await;
        assert!(response.contains(r#""ok":false"#));

        let outbox = dispatch_for(r#"{"command":"get_cached_outbox"}"#, account).await;
        assert!(!outbox.contains("local-1"));
    }

    #[tokio::test]
    async fn search_cached_messages_finds_a_word_already_in_the_cache() {
        use crate::models::Post;

        let account = test_db();
        let db = &account.db;
        db.lock().unwrap().upsert_post(&Post {
            id: "p1".into(),
            channel_id: "c1".into(),
            root_id: "".into(),
            user_id: "u1".into(),
            message: "let's grab coffee tomorrow".into(),
            create_at: 1000,
            reply_count: 0,
            edit_at: 0,
            is_pinned: false,
            metadata: Default::default(),
        }).unwrap();

        let response = dispatch_for(r#"{"command":"search_cached_messages","query":"coffee"}"#, account).await;
        assert!(response.contains(r#""ok":true"#));
        assert!(response.contains("p1"));
    }

    #[tokio::test]
    async fn cached_reads_start_out_empty_but_dont_error() {
        let account = test_db();
        let response = dispatch_for(r#"{"command":"get_cached_teams"}"#, account).await;
        assert!(response.contains(r#""ok":true"#));
        assert!(response.contains(r#""teams":[]"#));
    }

    /// The whole point of the cache: a network fetch persists what it saw,
    /// and a later *offline* read (no server involved at all) sees it too.
    #[tokio::test]
    async fn a_network_fetch_warms_the_cache_for_a_later_offline_read() {
        use wiremock::matchers::{method, path};
        use wiremock::{Mock, MockServer, ResponseTemplate};

        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/users/me/teams"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!([
                { "id": "t1", "name": "acme", "display_name": "Acme Corp", "type": "O" }
            ])))
            .mount(&server)
            .await;

        let account = test_db();

        let network_response = dispatch_for(
            &format!(r#"{{"command":"get_teams","base_url":"{}","token":"tok"}}"#, server.uri()), account)
        .await;
        assert!(network_response.contains(r#""ok":true"#));
        assert!(network_response.contains("Acme Corp"));

        drop(server); // the offline read below must not need the network at all

        let cached_response = dispatch_for(r#"{"command":"get_cached_teams"}"#, account).await;
        assert!(cached_response.contains(r#""ok":true"#));
        assert!(cached_response.contains("Acme Corp"));
    }

    /// A channel's msg_count/mention_count/is_muted come from a *second*
    /// endpoint (get_channel_members_for_team), merged onto the channel
    /// list fetched from the first. If that second call fails, the
    /// channels must keep whatever was already cached for them rather than
    /// being overwritten with the freshly-fetched (and therefore defaulted
    /// 0/0/false) values.
    #[tokio::test]
    async fn get_channels_preserves_cached_mute_and_mention_state_when_the_member_fetch_fails() {
        use wiremock::matchers::{method, path};
        use wiremock::{Mock, MockServer, ResponseTemplate};

        let account = test_db();
        let channel_body = serde_json::json!([
            { "id": "c1", "team_id": "t1", "name": "general", "display_name": "General", "type": "O" }
        ]);

        // First fetch: both endpoints succeed, establishing a cached muted
        // channel with a real mention count.
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/users/me/teams/t1/channels"))
            .respond_with(ResponseTemplate::new(200).set_body_json(&channel_body))
            .mount(&server)
            .await;
        Mock::given(method("GET"))
            .and(path("/api/v4/users/me/teams/t1/channels/members"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!([
                { "channel_id": "c1", "user_id": "u1", "msg_count": 5, "mention_count": 2,
                  "notify_props": { "mark_unread": "mention" } }
            ])))
            .mount(&server)
            .await;

        let response = dispatch_for(
            &format!(r#"{{"command":"get_channels","base_url":"{}","token":"tok","team_id":"t1"}}"#, server.uri()), account)
        .await;
        assert!(response.contains(r#""is_muted":true"#), "expected muted after first fetch: {response}");
        assert!(response.contains(r#""mention_count":2"#));

        // Second fetch: the channel list succeeds again, but the member
        // (read-state) endpoint now fails — the channel must stay muted
        // with its mention count intact, not reset to 0/false.
        let server2 = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/users/me/teams/t1/channels"))
            .respond_with(ResponseTemplate::new(200).set_body_json(&channel_body))
            .mount(&server2)
            .await;
        Mock::given(method("GET"))
            .and(path("/api/v4/users/me/teams/t1/channels/members"))
            .respond_with(ResponseTemplate::new(500))
            .mount(&server2)
            .await;

        let response2 = dispatch_for(
            &format!(r#"{{"command":"get_channels","base_url":"{}","token":"tok","team_id":"t1"}}"#, server2.uri()), account)
        .await;
        assert!(response2.contains(r#""ok":true"#));
        assert!(response2.contains(r#""is_muted":true"#), "mute state must survive a failed member fetch: {response2}");
        assert!(response2.contains(r#""mention_count":2"#), "mention count must survive a failed member fetch: {response2}");
    }

    /// Adding a reaction re-fetches the post so the response (and the
    /// cache) immediately reflect the new reaction — not just a bare "ok".
    #[tokio::test]
    async fn adding_a_reaction_refetches_the_post_and_warms_the_cache() {
        use wiremock::matchers::{method, path};
        use wiremock::{Mock, MockServer, ResponseTemplate};

        let server = MockServer::start().await;
        Mock::given(method("POST"))
            .and(path("/api/v4/reactions"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!({
                "user_id": "u1", "post_id": "p1", "emoji_name": "+1"
            })))
            .mount(&server)
            .await;
        Mock::given(method("GET"))
            .and(path("/api/v4/posts/p1"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!({
                "id": "p1", "channel_id": "c1", "user_id": "u2", "message": "hi", "create_at": 1000,
                "metadata": { "reactions": [{ "user_id": "u1", "emoji_name": "+1" }] }
            })))
            .mount(&server)
            .await;

        let account = test_db();
        let db = &account.db;
        let response = dispatch_for(
            &format!(
                r#"{{"command":"add_reaction","base_url":"{}","token":"tok","user_id":"u1","post_id":"p1","emoji_name":"+1"}}"#,
                server.uri()
            ), account)
        .await;

        assert!(response.contains(r#""ok":true"#));
        assert!(response.contains("+1"));

        // Read on its own: a message refetched alone is an island until a
        // channel page brings it in (see upsert_island_post).
        let cached = db.lock().unwrap().cached_thread_posts("p1").unwrap().remove(0);
        assert_eq!(cached.metadata.reactions.len(), 1);
    }

    #[tokio::test]
    async fn send_typing_is_ok_even_with_no_active_websocket() {
        let account = test_db();
        let response = dispatch_for(r#"{"command":"send_typing","channel_id":"c1"}"#, account).await;
        assert!(response.contains(r#""ok":true"#));
    }

    #[tokio::test]
    async fn send_active_status_is_ok_even_with_no_active_websocket() {
        let account = test_db();
        let response = dispatch_for(r#"{"command":"send_active_status","is_active":true}"#, account).await;
        assert!(response.contains(r#""ok":true"#));
    }

    #[tokio::test]
    async fn open_direct_message_creates_and_caches_the_channel() {
        use wiremock::matchers::{method, path};
        use wiremock::{Mock, MockServer, ResponseTemplate};

        let server = MockServer::start().await;
        Mock::given(method("POST"))
            .and(path("/api/v4/channels/direct"))
            .respond_with(ResponseTemplate::new(201).set_body_json(serde_json::json!({
                "id": "dm1", "team_id": "", "name": "u1__u2", "display_name": "", "type": "D"
            })))
            .mount(&server)
            .await;

        let account = test_db();
        let response = dispatch_for(
            &format!(
                r#"{{"command":"open_direct_message","base_url":"{}","token":"tok","user_id":"u1","other_user_id":"u2"}}"#,
                server.uri()
            ), account)
        .await;
        assert!(response.contains(r#""ok":true"#));
        assert!(response.contains("dm1"));

        // Warmed the cache, findable via GetCachedChannels for its team ("" for a DM).
        let cached = dispatch_for(r#"{"command":"get_cached_channels","team_id":""}"#, account).await;
        assert!(cached.contains("dm1"));
    }

    #[tokio::test]
    async fn stop_websocket_is_ok_even_with_no_active_connection() {
        let _globals = crate::ws::TEST_GLOBALS.lock().await;
        let account = test_db();
        let response = dispatch_for(r#"{"command":"stop_web_socket"}"#, account).await;
        assert!(response.contains(r#""ok":true"#), "unexpected response: {response}");
    }

    #[tokio::test]
    async fn get_typing_users_returns_whats_currently_recorded() {
        let account = test_db();
        let db = &account.db;
        db.lock().unwrap().record_typing("c1", "u1", chrono::Utc::now().timestamp_millis()).unwrap();

        let response = dispatch_for(r#"{"command":"get_typing_users","channel_id":"c1"}"#, account).await;
        assert!(response.contains(r#""ok":true"#));
        assert!(response.contains("u1"));

        let response = dispatch_for(r#"{"command":"get_typing_users","channel_id":"c2"}"#, account).await;
        assert!(response.contains(r#""user_ids":[]"#));
    }

    #[tokio::test]
    async fn set_status_dispatches_to_the_expected_route() {
        use wiremock::matchers::{method, path};
        use wiremock::{Mock, MockServer, ResponseTemplate};

        let server = MockServer::start().await;
        Mock::given(method("PUT"))
            .and(path("/api/v4/users/u1/status"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!(
                { "user_id": "u1", "status": "dnd" }
            )))
            .mount(&server)
            .await;

        let account = test_db();
        let response = dispatch_for(
            &format!(
                r#"{{"command":"set_status","base_url":"{}","token":"tok","user_id":"u1","status":"dnd"}}"#,
                server.uri()
            ), account)
        .await;

        assert!(response.contains(r#""ok":true"#));
    }

    #[tokio::test]
    async fn update_my_profile_caches_the_new_names() {
        use wiremock::matchers::{body_json, method, path};
        use wiremock::{Mock, MockServer, ResponseTemplate};

        let server = MockServer::start().await;
        Mock::given(method("PUT"))
            .and(path("/api/v4/users/u1/patch"))
            .and(body_json(serde_json::json!({ "first_name": "Vincent", "last_name": "Hermann" })))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!(
                { "id": "u1", "username": "vh", "nickname": "", "first_name": "Vincent", "last_name": "Hermann" }
            )))
            .expect(1)
            .mount(&server)
            .await;

        let account = test_db();
        let response = dispatch_for(
            &format!(
                r#"{{"command":"update_my_profile","base_url":"{}","token":"tok","user_id":"u1","first_name":" Vincent ","last_name":"Hermann","nickname":null}}"#,
                server.uri()
            ), account)
        .await;
        assert!(response.contains(r#""ok":true"#), "{response}");

        let cached = dispatch_for(r#"{"command":"get_cached_users","user_ids":["u1"]}"#, account).await;
        assert!(cached.contains(r#""first_name":"Vincent""#), "{cached}");
    }

    #[tokio::test]
    async fn update_my_profile_refuses_a_hidden_character_without_asking_the_server() {
        let account = test_db();
        // No server at this address: a request would fail differently.
        let response = dispatch_for(
            "{\"command\":\"update_my_profile\",\"base_url\":\"http://127.0.0.1:9\",\"token\":\"tok\",\"user_id\":\"u1\",\"nickname\":\"ab\\u202Ecd\"}", account)
        .await;
        assert!(response.contains(r#""ok":false"#), "{response}");
        assert!(response.contains("invisible or control character"), "{response}");
    }

    #[tokio::test]
    async fn set_channel_muted_dispatches_to_the_expected_route() {
        use wiremock::matchers::{method, path};
        use wiremock::{Mock, MockServer, ResponseTemplate};

        let server = MockServer::start().await;
        Mock::given(method("PUT"))
            .and(path("/api/v4/channels/c1/members/u1/notify_props"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!({ "mark_unread": "mention" })))
            .mount(&server)
            .await;

        let account = test_db();
        let response = dispatch_for(
            &format!(
                r#"{{"command":"set_channel_muted","base_url":"{}","token":"tok","user_id":"u1","channel_id":"c1","muted":true}}"#,
                server.uri()
            ), account)
        .await;

        assert!(response.contains(r#""ok":true"#));
    }

    #[tokio::test]
    async fn get_last_viewed_at_returns_the_servers_value() {
        use wiremock::matchers::{method, path};
        use wiremock::{Mock, MockServer, ResponseTemplate};

        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/channels/c1/members/me"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!({
                "channel_id": "c1", "user_id": "u1", "msg_count": 3, "mention_count": 0,
                "last_viewed_at": 1_700_000_000_123_i64
            })))
            .mount(&server)
            .await;

        let account = test_db();
        let response = dispatch_for(
            &format!(
                r#"{{"command":"get_last_viewed_at","base_url":"{}","token":"tok","channel_id":"c1"}}"#,
                server.uri()
            ), account)
        .await;

        assert!(response.contains(r#""ok":true"#), "{response}");
        assert!(response.contains(r#""last_viewed_at":1700000000123"#), "{response}");
    }

    #[tokio::test]
    async fn get_channel_members_fetches_caches_and_serves_from_cache() {
        use wiremock::matchers::{method, path};
        use wiremock::{Mock, MockServer, ResponseTemplate};

        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/channels/gm1/members"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!([
                { "channel_id": "gm1", "user_id": "u1" },
                { "channel_id": "gm1", "user_id": "u2" }
            ])))
            .mount(&server)
            .await;

        let account = test_db();
        let response = dispatch_for(
            &format!(
                r#"{{"command":"get_channel_members","base_url":"{}","token":"tok","channel_id":"gm1"}}"#,
                server.uri()
            ), account)
        .await;
        assert!(response.contains(r#""ok":true"#));
        assert!(response.contains("u1"));
        assert!(response.contains("u2"));

        // Now served from the cache without hitting the network again.
        let response = dispatch_for(r#"{"command":"get_cached_channel_members","channel_id":"gm1"}"#, account).await;
        assert!(response.contains(r#""ok":true"#));
        assert!(response.contains("u1"));
        assert!(response.contains("u2"));
    }

    #[tokio::test]
    async fn search_users_fetches_and_warms_the_user_cache() {
        use wiremock::matchers::{method, path};
        use wiremock::{Mock, MockServer, ResponseTemplate};

        let server = MockServer::start().await;
        Mock::given(method("POST"))
            .and(path("/api/v4/users/search"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!([
                { "id": "u1", "username": "jdupont", "nickname": "", "first_name": "Jean", "last_name": "Dupont" }
            ])))
            .mount(&server)
            .await;

        let account = test_db();
        let db = &account.db;
        let response = dispatch_for(
            &format!(
                r#"{{"command":"search_users","base_url":"{}","token":"tok","channel_id":"c1","term":"vin"}}"#,
                server.uri()
            ), account)
        .await;
        assert!(response.contains(r#""ok":true"#));
        assert!(response.contains("jdupont"));

        // Warmed the user cache, same as GetUsers.
        let cached = db.lock().unwrap().cached_users(&["u1".to_string()]).unwrap();
        assert_eq!(cached.len(), 1);
        assert_eq!(cached[0].username, "jdupont");
    }

    #[tokio::test]
    async fn edit_message_updates_the_cache_with_the_new_text() {
        use crate::models::{Post, PostMetadata, Reaction};
        use wiremock::matchers::{method, path};
        use wiremock::{Mock, MockServer, ResponseTemplate};

        // The server's answer carries no reactions — which is exactly what
        // used to wipe them from the cache.
        let server = MockServer::start().await;
        Mock::given(method("PUT"))
            .and(path("/api/v4/posts/p1"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!({
                "id": "p1", "channel_id": "c1", "user_id": "u1", "message": "edited", "create_at": 1000, "edit_at": 2000
            })))
            .mount(&server)
            .await;

        let account = test_db();
        let db = &account.db;
        db.lock().unwrap().upsert_post(&Post {
            id: "p1".into(),
            channel_id: "c1".into(),
            root_id: "".into(),
            user_id: "u1".into(),
            message: "original".into(),
            create_at: 1000,
            reply_count: 0,
            edit_at: 0,
            is_pinned: false,
            metadata: PostMetadata {
                reactions: vec![Reaction { user_id: "u2".into(), emoji_name: "thumbsup".into() }],
                ..Default::default()
            },
        }).unwrap();
        let response = dispatch_for(
            &format!(
                r#"{{"command":"edit_message","base_url":"{}","token":"tok","post_id":"p1","message":"edited"}}"#,
                server.uri()
            ), account)
        .await;
        assert!(response.contains(r#""ok":true"#));

        let cached = db.lock().unwrap().cached_posts_for_channel("c1").unwrap();
        assert_eq!(cached[0].message, "edited");
        assert_eq!(cached[0].edit_at, 2000);
        assert_eq!(cached[0].metadata.reactions.len(), 1, "the edit must keep the post's reactions");
    }

    #[tokio::test]
    async fn delete_message_removes_it_from_the_cache() {
        use crate::models::Post;
        use wiremock::matchers::{method, path};
        use wiremock::{Mock, MockServer, ResponseTemplate};

        let server = MockServer::start().await;
        Mock::given(method("DELETE"))
            .and(path("/api/v4/posts/p1"))
            .respond_with(ResponseTemplate::new(200))
            .mount(&server)
            .await;

        let account = test_db();
        let db = &account.db;
        db.lock().unwrap().upsert_post(&Post {
            id: "p1".into(),
            channel_id: "c1".into(),
            root_id: "".into(),
            user_id: "u1".into(),
            message: "hello".into(),
            create_at: 1000,
            reply_count: 0,
            edit_at: 0,
            is_pinned: false,
            metadata: Default::default(),
        }).unwrap();

        let response = dispatch_for(
            &format!(
                r#"{{"command":"delete_message","base_url":"{}","token":"tok","post_id":"p1"}}"#,
                server.uri()
            ), account)
        .await;
        assert!(response.contains(r#""ok":true"#));

        assert!(db.lock().unwrap().cached_posts_for_channel("c1").unwrap().is_empty());
    }

    /// The fingerprint the poll compares has to carry the pin count — it was
    /// computed and tested, then left out of the answer, so a colleague's pin
    /// went unseen until the channel was reopened.
    #[tokio::test]
    async fn the_channel_and_thread_revisions_carry_the_pin_count() {
        use crate::models::Post;

        let account = test_db();
        let db = &account.db;
        for (id, root_id, is_pinned) in [("p1", "", true), ("p2", "p1", false), ("p3", "", true)] {
            db.lock().unwrap().upsert_post(&Post {
                id: id.into(),
                channel_id: "c1".into(),
                root_id: root_id.into(),
                user_id: "u1".into(),
                message: "hello".into(),
                create_at: 1000,
                reply_count: 0,
                edit_at: 0,
                is_pinned,
                metadata: Default::default(),
            })
            .unwrap();
        }

        let channel = dispatch_for(r#"{"command":"get_channel_revision","channel_id":"c1"}"#, account).await;
        assert!(channel.contains(r#""pinned":2"#), "{channel}");

        let thread = dispatch_for(r#"{"command":"get_thread_revision","root_id":"p1"}"#, account).await;
        assert!(thread.contains(r#""pinned":1"#), "{thread}");
    }

    /// Opening a channel is the one moment the app learns what was deleted
    /// while it wasn't listening: the message must leave the cache, or the
    /// next poll paints it straight back.
    #[tokio::test]
    async fn get_posts_forgets_a_message_deleted_in_the_meantime() {
        use wiremock::matchers::{method, path};
        use wiremock::{Mock, MockServer, ResponseTemplate};

        let account = test_db();
        let db = &account.db;
        let post = |id: &str, at: i64| serde_json::json!({
            "id": id, "channel_id": "c1", "user_id": "u1", "message": id, "create_at": at
        });

        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/channels/c1/posts"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!({
                "order": ["p3", "p2", "p1"],
                "posts": { "p1": post("p1", 1_000), "p2": post("p2", 2_000), "p3": post("p3", 100_000) }
            })))
            .mount(&server)
            .await;
        let get_posts = format!(r#"{{"command":"get_posts","base_url":"{}","token":"tok","channel_id":"c1"}}"#, server.uri());

        // The cache still holds a message someone deleted meanwhile.
        db.lock()
            .unwrap()
            .upsert_post(&crate::models::Post {
                id: "ghost".into(),
                channel_id: "c1".into(),
                root_id: "".into(),
                user_id: "u1".into(),
                message: "deleted on the server".into(),
                create_at: 1_500,
                reply_count: 0,
                edit_at: 0,
                is_pinned: false,
                metadata: Default::default(),
            })
            .unwrap();

        let response = dispatch_for(&get_posts, account).await;
        assert!(response.contains(r#""ok":true"#), "{response}");

        let cached: Vec<String> = db.lock().unwrap().cached_posts_for_channel("c1").unwrap().into_iter().map(|p| p.id).collect();
        assert_eq!(cached, vec!["p1", "p2", "p3"], "the deleted message must be gone from the cache");
    }

    /// A channel's history on a mock server: `count` posts `p0`…, one a
    /// second, served newest first in pages like Mattermost's, with or
    /// without `before=`. Counts the `before=` requests.
    struct ChannelHistory {
        channel: &'static str,
        count: usize,
        before_requests: std::sync::Arc<std::sync::atomic::AtomicUsize>,
    }

    impl wiremock::Respond for ChannelHistory {
        fn respond(&self, request: &wiremock::Request) -> wiremock::ResponseTemplate {
            let query: std::collections::HashMap<String, String> = request.url.query_pairs().into_owned().collect();
            let per_page: usize = query.get("per_page").and_then(|v| v.parse().ok()).unwrap_or(60);
            let end = match query.get("before") {
                Some(id) => {
                    self.before_requests.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
                    id.trim_start_matches('p').parse::<usize>().unwrap()
                }
                None => self.count,
            };
            let ids: Vec<usize> = (end.saturating_sub(per_page)..end).rev().collect();
            let posts: serde_json::Map<String, serde_json::Value> = ids
                .iter()
                .map(|i| {
                    (format!("p{i}"), serde_json::json!({
                        "id": format!("p{i}"), "channel_id": self.channel, "user_id": "u1",
                        "message": format!("message {i}"), "create_at": history_time(*i)
                    }))
                })
                .collect();
            let order: Vec<String> = ids.iter().map(|i| format!("p{i}")).collect();
            wiremock::ResponseTemplate::new(200).set_body_json(serde_json::json!({ "order": order, "posts": posts }))
        }
    }

    fn history_time(i: usize) -> i64 {
        1_000_000 + i as i64 * 1_000
    }

    /// A test database holding posts `p{from}`…`p{to - 1}` of `channel`, as
    /// a cache filled on an earlier day would.
    fn db_with_history(channel: &str, from: usize, to: usize) -> &'static Account {
        let account = test_db();
        let db = &account.db;
        for i in from..to {
            db.lock()
                .unwrap()
                .upsert_post(&crate::models::Post {
                    id: format!("p{i}"),
                    channel_id: channel.into(),
                    root_id: "".into(),
                    user_id: "u1".into(),
                    message: format!("message {i}"),
                    create_at: history_time(i),
                    reply_count: 0,
                    edit_at: 0,
                    is_pinned: false,
                    metadata: Default::default(),
                })
                .unwrap();
        }
        account
    }

    async fn serve_history(channel: &'static str, count: usize) -> (wiremock::MockServer, std::sync::Arc<std::sync::atomic::AtomicUsize>) {
        let server = wiremock::MockServer::start().await;
        let before_requests = std::sync::Arc::new(std::sync::atomic::AtomicUsize::new(0));
        wiremock::Mock::given(wiremock::matchers::method("GET"))
            .and(wiremock::matchers::path(format!("/api/v4/channels/{channel}/posts")))
            .respond_with(ChannelHistory { channel, count, before_requests: before_requests.clone() })
            .mount(&server)
            .await;
        (server, before_requests)
    }

    fn cached_indexes(db: &Mutex<Database>, channel: &str) -> Vec<usize> {
        db.lock()
            .unwrap()
            .cached_posts_for_channel(channel)
            .unwrap()
            .into_iter()
            .map(|p| p.id.trim_start_matches('p').parse().unwrap())
            .collect()
    }

    /// 300 messages posted while the app could not hear them: the channel
    /// must not show its old messages right next to the newest page.
    #[tokio::test]
    async fn get_posts_fills_the_hole_left_by_messages_missed_meanwhile() {
        let account = db_with_history("gap-filled", 0, 100);
        let db = &account.db;
        let (server, before_requests) = serve_history("gap-filled", 400).await;
        let get_posts = format!(r#"{{"command":"get_posts","base_url":"{}","token":"tok","channel_id":"gap-filled"}}"#, server.uri());

        let response = dispatch_for(&get_posts, account).await;
        assert!(response.contains(r#""ok":true"#), "{response}");
        assert_eq!(cached_indexes(db, "gap-filled"), (0..400).collect::<Vec<_>>(), "every message, with no hole");
        assert_eq!(before_requests.load(std::sync::atomic::Ordering::SeqCst), 2, "200 at a time, from the newest page back to the cache");
    }

    /// The everyday case — a few new messages since the cache was filled —
    /// must cost no request beyond the newest page.
    #[tokio::test]
    async fn get_posts_asks_nothing_more_when_the_page_reaches_the_cache() {
        let account = db_with_history("gap-none", 0, 100);
        let db = &account.db;
        let (server, before_requests) = serve_history("gap-none", 130).await;
        let get_posts = format!(r#"{{"command":"get_posts","base_url":"{}","token":"tok","channel_id":"gap-none"}}"#, server.uri());

        let response = dispatch_for(&get_posts, account).await;
        assert!(response.contains(r#""ok":true"#), "{response}");
        assert_eq!(cached_indexes(db, "gap-none"), (0..130).collect::<Vec<_>>());
        assert_eq!(before_requests.load(std::sync::atomic::Ordering::SeqCst), 0);
    }

    /// Too many missed messages to fetch: the old cached ones go, rather than
    /// sit right before the newest as if nothing had been said in between.
    #[tokio::test]
    async fn get_posts_forgets_the_old_messages_beyond_a_hole_too_long_to_fill() {
        let account = db_with_history("gap-long", 0, 100);
        let db = &account.db;
        let (server, _) = serve_history("gap-long", 3_000).await;
        let get_posts = format!(r#"{{"command":"get_posts","base_url":"{}","token":"tok","channel_id":"gap-long"}}"#, server.uri());

        let response = dispatch_for(&get_posts, account).await;
        assert!(response.contains(r#""ok":true"#), "{response}");
        let cached = cached_indexes(db, "gap-long");
        assert!(cached.iter().all(|&i| i >= 100), "the messages from before the hole are gone");
        assert_eq!(cached.last(), Some(&2_999));
        assert!(cached.windows(2).all(|w| w[1] == w[0] + 1), "what is left has no hole");
    }

    /// Messages cached on their own — a search result's surroundings, a
    /// thread opened from a notification — posted while the app could not
    /// hear the channel, as a search, a jump or a thread would cache them.
    fn cache_island(db: &Mutex<Database>, channel: &str, indexes: std::ops::Range<usize>) {
        for i in indexes {
            db.lock()
                .unwrap()
                .upsert_island_post(&crate::models::Post {
                    id: format!("p{i}"),
                    channel_id: channel.into(),
                    root_id: "".into(),
                    user_id: "u1".into(),
                    message: format!("message {i}"),
                    create_at: history_time(i),
                    reply_count: 0,
                    edit_at: 0,
                    is_pinned: false,
                    metadata: Default::default(),
                })
                .unwrap();
        }
    }

    /// An island in the middle of the missed stretch is no history: filling
    /// back to it left a hole between it and what the cache held before.
    #[tokio::test]
    async fn get_posts_fills_past_messages_cached_on_their_own_in_the_hole() {
        let account = db_with_history("gap-island", 0, 100);
        let db = &account.db;
        cache_island(db, "gap-island", 250..260);
        let (server, _) = serve_history("gap-island", 400).await;
        let get_posts = format!(r#"{{"command":"get_posts","base_url":"{}","token":"tok","channel_id":"gap-island"}}"#, server.uri());

        let response = dispatch_for(&get_posts, account).await;
        assert!(response.contains(r#""ok":true"#), "{response}");
        assert_eq!(cached_indexes(db, "gap-island"), (0..400).collect::<Vec<_>>(), "every message, with no hole");
    }

    /// An island overlapping the newest page made the page look as if it
    /// reached the cache, so nothing older was fetched at all.
    #[tokio::test]
    async fn get_posts_does_not_take_an_island_in_the_newest_page_for_the_cache() {
        let account = db_with_history("gap-overlap", 0, 100);
        let db = &account.db;
        cache_island(db, "gap-overlap", 330..350);
        let (server, _) = serve_history("gap-overlap", 400).await;
        let get_posts = format!(r#"{{"command":"get_posts","base_url":"{}","token":"tok","channel_id":"gap-overlap"}}"#, server.uri());

        let response = dispatch_for(&get_posts, account).await;
        assert!(response.contains(r#""ok":true"#), "{response}");
        assert_eq!(cached_indexes(db, "gap-overlap"), (0..400).collect::<Vec<_>>(), "every message, with no hole");
    }

    /// Until the hole is filled, an island is not shown in the channel: it
    /// sat between messages from long before and long after it.
    #[test]
    fn an_island_newer_than_the_history_is_not_shown_in_the_channel() {
        let account = db_with_history("island-view", 0, 100);
        let db = &account.db;
        cache_island(db, "island-view", 250..260);
        assert_eq!(cached_indexes(db, "island-view"), (0..100).collect::<Vec<_>>());
        assert!(db.lock().unwrap().cached_post("p255").unwrap().is_some(), "still cached for its own panel");
    }

    /// A channel's newest page fetched while an older page was on its way
    /// found the hole too long and forgot what lay before it. The older page,
    /// landing afterwards, must not bring that history back above the hole.
    #[tokio::test]
    async fn an_older_page_landing_after_the_history_was_cut_stays_an_island() {
        let account = db_with_history("older-race", 0, 100);
        let db = &account.db;
        let (server, _) = serve_history("older-race", 400).await;
        let client = MattermostClient::new(server.uri()).with_token("tok");
        db.lock().unwrap().set_history_from("older-race", history_time(50)).unwrap();

        // What fetch_older_posts reads before going to the network…
        let (from, oldest_id) = {
            let cache = db.lock().unwrap();
            (cache.history_from("older-race").unwrap(), cache.oldest_shown_post_id("older-race").unwrap().unwrap())
        };
        // …then, meanwhile, the history is cut by a hole too long to fill.
        db.lock().unwrap().forget_posts_before("older-race", history_time(300)).unwrap();

        let (older, more) = client.get_posts_before("older-race", &oldest_id, OLDER_PAGE).await.unwrap();
        lay_down_older_page(account, "older-race", from, &oldest_id, &older, !more);

        let shown = cached_indexes(db, "older-race");
        assert!(shown.iter().all(|&i| i >= 300), "nothing from before the cut is shown: {shown:?}");
    }

    /// The pinned panel caches pinned messages however old: one alone in the
    /// cache is no history for a hole to separate, and must not send the
    /// fetch a thousand messages back to meet it.
    #[tokio::test]
    async fn get_posts_does_not_fill_back_to_an_old_pinned_message() {
        let account = test_db();
        let db = &account.db;
        db.lock()
            .unwrap()
            .upsert_post(&crate::models::Post {
                id: "p5".into(),
                channel_id: "gap-pinned".into(),
                root_id: "".into(),
                user_id: "u1".into(),
                message: "message 5".into(),
                create_at: history_time(5),
                reply_count: 0,
                edit_at: 0,
                is_pinned: true,
                metadata: Default::default(),
            })
            .unwrap();
        let (server, before_requests) = serve_history("gap-pinned", 2_000).await;
        let get_posts = format!(r#"{{"command":"get_posts","base_url":"{}","token":"tok","channel_id":"gap-pinned"}}"#, server.uri());

        let response = dispatch_for(&get_posts, account).await;
        assert!(response.contains(r#""ok":true"#), "{response}");
        assert_eq!(before_requests.load(std::sync::atomic::Ordering::SeqCst), 0);
    }

    /// Scrolling up past the top fetches the page before, again and again,
    /// until the channel's first message — then asks nothing more.
    #[tokio::test]
    async fn older_messages_are_fetched_page_by_page_back_to_the_start() {
        let account = test_db();
        let db = &account.db;
        let (server, before_requests) = serve_history("older", 400).await;
        let request = |command: &str| {
            format!(r#"{{"command":"{command}","base_url":"{}","token":"tok","channel_id":"older"}}"#, server.uri())
        };

        assert!(dispatch_for(&request("get_posts"), account).await.contains(r#""ok":true"#));
        assert_eq!(cached_indexes(db, "older"), (340..400).collect::<Vec<_>>(), "the newest page only");

        let response = dispatch_for(&request("get_older_posts"), account).await;
        assert!(response.contains(r#""at_start":false"#), "{response}");
        assert_eq!(cached_indexes(db, "older"), (280..400).collect::<Vec<_>>(), "one page more, right above");

        for _ in 0..5 {
            dispatch_for(&request("get_older_posts"), account).await;
        }
        assert_eq!(cached_indexes(db, "older"), (0..400).collect::<Vec<_>>());
        let complete = dispatch_for(r#"{"command":"get_history_complete","channel_id":"older"}"#, account).await;
        assert!(complete.contains(r#""complete":true"#), "{complete}");

        let asked = before_requests.load(std::sync::atomic::Ordering::SeqCst);
        let response = dispatch_for(&request("get_older_posts"), account).await;
        assert!(response.contains(r#""at_start":true"#), "{response}");
        assert_eq!(before_requests.load(std::sync::atomic::Ordering::SeqCst), asked, "nothing asked past the start");
    }

    /// An old message cached for the pinned panel or a search result is not
    /// part of the channel's history, and must not be shown right above it.
    #[tokio::test]
    async fn an_old_message_cached_on_its_own_is_not_shown_in_the_channel() {
        let account = test_db();
        let db = &account.db;
        let (server, _) = serve_history("islands", 400).await;
        let get_posts = format!(r#"{{"command":"get_posts","base_url":"{}","token":"tok","channel_id":"islands"}}"#, server.uri());
        assert!(dispatch_for(&get_posts, account).await.contains(r#""ok":true"#));

        for (id, at, is_pinned) in [("p10", history_time(10), true), ("p20", history_time(20), false)] {
            db.lock()
                .unwrap()
                .upsert_post(&crate::models::Post {
                    id: id.into(),
                    channel_id: "islands".into(),
                    root_id: "".into(),
                    user_id: "u1".into(),
                    message: id.into(),
                    create_at: at,
                    reply_count: 0,
                    edit_at: 0,
                    is_pinned,
                    metadata: Default::default(),
                })
                .unwrap();
        }
        assert_eq!(cached_indexes(db, "islands"), (340..400).collect::<Vec<_>>(), "the pinned one and the search one stay out");
        assert!(db.lock().unwrap().cached_post("p10").unwrap().is_some(), "both are still cached");
    }

    /// The sidebar repaints from the cache, so a channel the server stopped
    /// listing has to leave the cache too, or it comes straight back.
    #[tokio::test]
    async fn get_channels_forgets_a_channel_the_user_has_left() {
        use wiremock::matchers::{method, path};
        use wiremock::{Mock, MockServer, ResponseTemplate};

        let account = test_db();
        let both = serde_json::json!([
            { "id": "c1", "team_id": "t1", "name": "general", "display_name": "General", "type": "O" },
            { "id": "c2", "team_id": "t1", "name": "old-news", "display_name": "Old news", "type": "O" },
            { "id": "dm1", "team_id": "", "name": "u1__u2", "display_name": "", "type": "D" }
        ]);
        let only_general_and_dm = serde_json::json!([
            { "id": "c1", "team_id": "t1", "name": "general", "display_name": "General", "type": "O" },
            { "id": "dm1", "team_id": "", "name": "u1__u2", "display_name": "", "type": "D" }
        ]);

        for (listing, expect_old_news) in [(both, true), (only_general_and_dm, false)] {
            let server = MockServer::start().await;
            Mock::given(method("GET"))
                .and(path("/api/v4/users/me/teams/t1/channels"))
                .respond_with(ResponseTemplate::new(200).set_body_json(&listing))
                .mount(&server)
                .await;
            Mock::given(method("GET"))
                .and(path("/api/v4/users/me/teams/t1/channels/members"))
                .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!([])))
                .mount(&server)
                .await;

            let response = dispatch_for(
                &format!(r#"{{"command":"get_channels","base_url":"{}","token":"tok","team_id":"t1"}}"#, server.uri()), account)
            .await;
            assert!(response.contains(r#""ok":true"#), "{response}");

            let cached = dispatch_for(r#"{"command":"get_cached_channels","team_id":"t1"}"#, account).await;
            assert_eq!(cached.contains("old-news"), expect_old_news, "{cached}");
            assert!(cached.contains("general") && cached.contains("dm1"), "{cached}");
        }
    }

    /// An empty list from the server is far likelier a hiccup than a user who
    /// belongs to nothing: it must not empty the cache.
    #[tokio::test]
    async fn an_empty_channel_list_does_not_empty_the_cache() {
        use wiremock::matchers::{method, path};
        use wiremock::{Mock, MockServer, ResponseTemplate};

        let account = test_db();
        let db = &account.db;
        db.lock()
            .unwrap()
            .upsert_channel(&crate::models::Channel {
                id: "c1".into(),
                team_id: "t1".into(),
                name: "general".into(),
                display_name: "General".into(),
                channel_type: crate::models::ChannelType::Public,
                total_msg_count: 0,
                last_post_at: 0,
                msg_count: 0,
                mention_count: 0,
                is_muted: false,
                header: String::new(),
            })
            .unwrap();

        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/users/me/teams/t1/channels"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!([])))
            .mount(&server)
            .await;
        Mock::given(method("GET"))
            .and(path("/api/v4/users/me/teams/t1/channels/members"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!([])))
            .mount(&server)
            .await;

        dispatch_for(
            &format!(r#"{{"command":"get_channels","base_url":"{}","token":"tok","team_id":"t1"}}"#, server.uri()), account)
        .await;

        assert_eq!(db.lock().unwrap().cached_channels_for_team("t1").unwrap().len(), 1);
    }

    /// A dead session token stops the outbox — everything stays queued for
    /// after the next sign-in — and the answer says so, so the app hears of it
    /// at once instead of at the next presence check.
    #[tokio::test]
    async fn flush_outbox_keeps_everything_queued_and_reports_a_refused_session() {
        use wiremock::matchers::{method, path};
        use wiremock::{Mock, MockServer, ResponseTemplate};

        let account = test_db();
        dispatch_for(
            r#"{"command":"send_message","base_url":"http://127.0.0.1:1","token":"x",
                "channel_id":"c1","root_id":null,"local_id":"local-1","message":"hello"}"#, account)
        .await;

        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/channels/c1/posts"))
            .respond_with(ResponseTemplate::new(401).set_body_json(serde_json::json!({ "message": "Invalid or expired session" })))
            .mount(&server)
            .await;

        let response = dispatch_for(
            &format!(r#"{{"command":"flush_outbox","base_url":"{}","token":"stale"}}"#, server.uri()), account)
        .await;
        assert!(response.contains(r#""ok":false"#), "{response}");
        assert!(response.contains("Your session has expired"), "{response}");

        let outbox = dispatch_for(r#"{"command":"get_cached_outbox"}"#, account).await;
        assert!(outbox.contains("local-1"), "a refused session must not drop what the user typed: {outbox}");
    }

    /// Names other platforms allow and Windows refuses: opening such an
    /// attachment failed after it had downloaded.
    #[test]
    fn sanitize_file_name_makes_names_windows_will_create() {
        assert_eq!(sanitize_file_name("Bilan: T3?.pdf", "f1"), "Bilan_ T3_.pdf");
        assert_eq!(sanitize_file_name("a<b>c|d\"e*f.txt", "f1"), "a_b_c_d_e_f.txt");
        assert_eq!(sanitize_file_name("notes.", "f1"), "notes");
        assert_eq!(sanitize_file_name("rapport   ", "f1"), "rapport");
        assert_eq!(sanitize_file_name("tab\there.txt", "f1"), "tab_here.txt");
        assert_eq!(sanitize_file_name("...", "f1"), "f1", "nothing usable left: fall back to the id");
        assert_eq!(sanitize_file_name("???", "f1"), "___", "question marks are only replaced");
        // Names Windows keeps for devices, with or without an extension.
        assert_eq!(sanitize_file_name("con", "f1"), "_con");
        assert_eq!(sanitize_file_name("NUL.txt", "f1"), "_NUL.txt");
        assert_eq!(sanitize_file_name("com1.log", "f1"), "_com1.log");
        assert_eq!(sanitize_file_name("LPT9", "f1"), "_LPT9");
        // …but only those: near misses are ordinary names.
        assert_eq!(sanitize_file_name("console.log", "f1"), "console.log");
        assert_eq!(sanitize_file_name("com10.txt", "f1"), "com10.txt");
        assert_eq!(sanitize_file_name("com0.txt", "f1"), "com0.txt");
        // Accents, spaces and dots inside a name are untouched.
        assert_eq!(sanitize_file_name("Réunion été 2026.v2.pptx", "f1"), "Réunion été 2026.v2.pptx");
        // A backslash is a separator on Windows and a plain character elsewhere:
        // either way, no separator may survive into the name.
        let name = sanitize_file_name("a\\b.txt", "f1");
        assert!(!name.contains('\\') && !name.contains('/'), "{name}");
    }

    /// A right-to-left override makes "facture" + U+202E + "fdp.exe" read as
    /// "factureexe.pdf": the file on disk keeps its real extension in view.
    #[test]
    fn sanitize_file_name_drops_text_direction_controls() {
        assert_eq!(sanitize_file_name("facture\u{202E}fdp.exe", "f1"), "facturefdp.exe");
        assert_eq!(sanitize_file_name("\u{2067}photo\u{2069}.scr", "f1"), "photo.scr");
        assert_eq!(sanitize_file_name("a\u{200F}\u{200E}\u{061C}b.txt", "f1"), "ab.txt");
        assert_eq!(sanitize_file_name("\u{202E}", "f1"), "f1", "nothing left: fall back to the id");
        // Arabic and Hebrew letters themselves are kept.
        assert_eq!(sanitize_file_name("تقرير.pdf", "f1"), "تقرير.pdf");
    }

    /// Two downloads of the same picture at once: the loser must not fail
    /// because the winner's file is already there — and, on Windows, already
    /// open, which is what made the rename over it fail with "access denied".
    #[cfg(windows)]
    #[tokio::test]
    async fn writing_over_a_file_that_is_open_elsewhere_is_not_an_error() {
        use std::os::windows::fs::OpenOptionsExt;

        let dir = std::env::temp_dir().join(format!("almatter-write-test-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let target = dir.join("picture");
        std::fs::write(&target, b"first").unwrap();

        // Open the way .NET's File.OpenRead does: others may read, none may delete or rename.
        let holder = std::fs::OpenOptions::new().read(true).share_mode(1 /* FILE_SHARE_READ */).open(&target).unwrap();

        write_atomically(target.clone(), b"second".to_vec())
            .await
            .expect("a complete file already being there is not a failure");
        drop(holder);

        let leftovers: Vec<_> = std::fs::read_dir(&dir)
            .unwrap()
            .flatten()
            .filter(|e| e.file_name().to_string_lossy().contains("tmp-"))
            .collect();
        assert!(leftovers.is_empty(), "no temporary file may be left behind: {leftovers:?}");
        let _ = std::fs::remove_dir_all(&dir);
    }
}
