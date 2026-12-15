use std::net::{IpAddr, Ipv4Addr, SocketAddr};
use std::sync::{Arc, OnceLock};
use std::time::Duration;

use thiserror::Error;

use crate::models::{AuthenticatedUser, Channel, ChannelBookmark, ChannelFile, ChannelMember, ChannelParticipant, CustomEmoji, FileInfo, MyProfile, PostList, Post, Preference, PublicChannel, Team, UserStatus};

/// A `MattermostClient` is built fresh for every dispatched request (see
/// dispatch.rs), but `reqwest::Client` is cheap to clone (it's an `Arc`
/// around a connection pool) and expensive to construct fresh — building a
/// new one each time meant every request paid a brand-new TCP+TLS handshake
/// instead of reusing a keep-alive connection to the server. One shared,
/// lazily-built client fixes that: still one `reqwest::Client` built ever,
/// just cloned (cheaply) into each `MattermostClient`.
static HTTP_CLIENT: OnceLock<reqwest::Client> = OnceLock::new();

/// Uploads get a client of their own: see `upload_http_client`.
static UPLOAD_HTTP_CLIENT: OnceLock<reqwest::Client> = OnceLock::new();

/// How long a server gets to accept the connection at all. Past this it is
/// down or unreachable, and the caller should hear so rather than wait.
const CONNECT_TIMEOUT: Duration = Duration::from_secs(10);

/// How long the server may go silent — before its answer starts, or between
/// two pieces of a download. reqwest's default is to wait forever, and one
/// request stuck like that held up the whole background loop behind it:
/// no badges, no notifications, no queued message sent, with nothing on
/// screen to say so. Silence resets with every piece received, so a large
/// file that keeps arriving is never cut off, however long it takes.
const READ_TIMEOUT: Duration = Duration::from_secs(30);

/// Who this app says it is. reqwest sends no User-Agent at all by default,
/// and a good many servers answer a request without one with a flat 403 — the
/// link-preview pictures of Wikimedia and Politico, among others, never once
/// loaded for that reason. Wikimedia's rules ask for exactly this: a name and
/// a version, and where to find whoever is behind it.
const USER_AGENT: &str = concat!(
    "Almatter/",
    env!("CARGO_PKG_VERSION"),
    " (+https://github.com/vincentnxi/almatter)"
);

/// What both shared clients start from. Under test it keeps no idle
/// connection: every test runs its own mock server, a server gone at the end
/// of one test leaves its connection in the pool, and when a later test's
/// server is handed the same port the pool handed that dead connection back.
/// The request failed, and with it a test that had nothing wrong — now and
/// then, depending on which ports came round again.
fn base_builder() -> reqwest::ClientBuilder {
    let builder = reqwest::Client::builder();
    #[cfg(test)]
    let builder = builder.pool_max_idle_per_host(0);
    builder
}

fn shared_http_client() -> reqwest::Client {
    HTTP_CLIENT
        .get_or_init(|| {
            base_builder()
                .user_agent(USER_AGENT)
                .connect_timeout(CONNECT_TIMEOUT)
                .read_timeout(READ_TIMEOUT)
                .build()
                .unwrap_or_else(|_| reqwest::Client::new())
        })
        .clone()
}

/// reqwest starts the read timeout when the request starts, not once it has
/// finished sending — so a large attachment still going up a slow line
/// would be cut off at 30 seconds by the shared client. Uploads keep the
/// connect timeout and nothing else.
fn upload_http_client() -> reqwest::Client {
    UPLOAD_HTTP_CLIENT
        .get_or_init(|| {
            base_builder()
                .user_agent(USER_AGENT)
                .connect_timeout(CONNECT_TIMEOUT)
                .build()
                .unwrap_or_else(|_| reqwest::Client::new())
        })
        .clone()
}

/// Size of the pieces an upload with progress is sent in: small enough for
/// the bar to move smoothly on a slow link, large enough not to cost
/// anything on a fast one.
const UPLOAD_CHUNK: usize = 64 * 1024;

/// Posts in the page `get_posts` asks for: the server's own default.
pub const POSTS_PAGE: u32 = 60;

/// The post prop carrying the id this app gave a message before sending it.
const LOCAL_ID_PROP: &str = "almatter_local_id";

/// The preference category holding the names a user gave channels for
/// themselves. Mattermost caps a category at 32 characters.
const CHANNEL_ALIAS_CATEGORY: &str = "almatter_channel_alias";

#[derive(Debug, Error)]
pub enum ApiError {
    #[error("request failed: {0}")]
    Request(#[from] reqwest::Error),
    /// The server answered, but the connection dropped before the whole
    /// response arrived. reqwest reports this with the same "error decoding
    /// response body" wording as unreadable JSON, which made the two
    /// impossible to tell apart on screen.
    ///
    /// This wording and UnexpectedResponse's are matched word for word by
    /// the app (CoreErrors.cs), which shows its own translation of them in
    /// the interface language. Change one, change the other.
    #[error("The connection to the server dropped while the response was arriving.")]
    Interrupted(reqwest::Error),
    /// The server answered in full, but not in a shape this app can read —
    /// a field it expected is missing or of another type. The parser's own
    /// message goes to core.log rather than on screen.
    #[error("The server sent a response this app cannot read ({path}).")]
    UnexpectedResponse { path: String },
    /// An API route built from an id holding something other than letters,
    /// digits and the few signs ids and emoji names use: refused before
    /// sending, so the session token never goes to a route nobody wrote.
    #[error("refused to call an unexpected server address ({0:?})")]
    UnsafeRoute(String),
    /// The server refused the session token: it expired, was revoked, or the
    /// password changed since. Nothing short of signing in again helps, and
    /// until then every call fails the same way while the app carries on
    /// showing what it had cached — which looks exactly like a working app
    /// that has stopped receiving anything.
    ///
    /// The wording is matched word for word by the app (CoreErrors.cs), like
    /// the two above: it answers this one by going back to the sign-in
    /// screen. Change one, change the other.
    #[error("Your session has expired. Please sign in again.")]
    SessionExpired,
    /// A download that would have been bigger than this app is willing to
    /// hold in memory — only ever raised for pictures fetched from other
    /// people's websites, whose size nobody vouches for.
    #[error("The file is larger than this app will download ({limit_mb} MB).")]
    TooLarge { limit_mb: usize },
    /// A picture from another website whose address leads to this computer
    /// or its local network — see `fetch_external_bytes`.
    #[error("The picture's address is on this computer or its local network; it was not downloaded.")]
    PrivateAddress,
    #[error("{message}")]
    Server { status: u16, message: String },
    #[error("login response did not include a session token")]
    MissingToken,
}

impl ApiError {
    /// Mattermost error responses are `{"message": "...", ...}` — surface
    /// that human-readable text rather than the raw JSON blob when present.
    fn from_response(status: u16, body: String) -> Self {
        let message = serde_json::from_str::<serde_json::Value>(&body)
            .ok()
            .and_then(|v| v.get("message").and_then(|m| m.as_str()).map(str::to_string))
            .unwrap_or_else(|| format!("The server responded with an unexpected error (HTTP {status})."));
        ApiError::Server { status, message }
    }

    /// The same for a call made with the session token: a 401 there is the
    /// server saying the token is no good, not a failed sign-in. `login` and
    /// downloads from other websites keep `from_response` — a wrong password
    /// is also a 401, and it has to keep the server's own explanation.
    fn from_authenticated_response(status: u16, body: String) -> Self {
        if status == 401 {
            ApiError::SessionExpired
        } else {
            Self::from_response(status, body)
        }
    }

    /// True for a status where retrying the exact same request will never
    /// succeed on its own (bad content, no permission, resource gone) — this
    /// specific attempt is worth giving up on. False for anything that might
    /// succeed on a later attempt (network error, an expired session, a rate
    /// limit, a transient server hiccup): those need to be retried, not
    /// treated as "this particular message was bad" and silently discarded.
    /// Used by the outbox flush to decide what to drop vs. keep queued.
    pub fn is_permanent_rejection(&self) -> bool {
        matches!(self, ApiError::Server { status, .. } if matches!(status, 400 | 403 | 404 | 410 | 413 | 422))
    }
}

/// Thin REST client for a single Mattermost server. Every call here is what
/// keeps the local SQLite cache warm; the UI never calls the network directly.
#[derive(Clone)]
pub struct MattermostClient {
    base_url: String,
    token: Option<String>,
    http: reqwest::Client,
}

impl MattermostClient {
    pub fn new(base_url: impl Into<String>) -> Self {
        Self {
            base_url: base_url.into(),
            token: None,
            http: shared_http_client(),
        }
    }

    pub fn with_token(mut self, token: impl Into<String>) -> Self {
        self.token = Some(token.into());
        self
    }

    /// The full address of an API route. Every route carries the session
    /// token, and most are built from ids the server sent (a post's, a
    /// user's, an emoji's name): an id holding "../" or "%2F" would make the
    /// same request — a DELETE, say — reach another route than the one
    /// written here. The server checks the ids it hands out, so none does
    /// today; this refuses one anyway, before anything is sent. A route is
    /// only letters, digits, "/", "_", "-" and "+" (emoji names such as
    /// "+1" or "e-mail"); the query after "?" is not checked, being built
    /// from numbers and this app's own words.
    fn url(&self, path: &str) -> Result<String, ApiError> {
        let route = path.split('?').next().unwrap_or(path);
        if !route.chars().all(|c| c.is_ascii_alphanumeric() || "/_-+".contains(c)) {
            return Err(ApiError::UnsafeRoute(route.to_string()));
        }
        Ok(format!("{}/api/v4{}", self.base_url.trim_end_matches('/'), path))
    }

    /// Verifies the server is reachable — used before login and as the
    /// reconnect probe once the app is back online.
    pub async fn ping(&self) -> Result<bool, ApiError> {
        let resp = self.http.get(self.url("/system/ping")?).send().await?;
        Ok(resp.status().is_success())
    }

    /// Exchanges credentials for a session token. Doesn't take `&self`: a
    /// client isn't authenticated yet when this runs, so this builds its own
    /// short-lived client and hands back the token for the caller to attach
    /// with `with_token`.
    pub async fn login(
        base_url: &str,
        login_id: &str,
        password: &str,
    ) -> Result<(String, AuthenticatedUser), ApiError> {
        let client = Self::new(base_url);
        let resp = client
            .http
            .post(client.url("/users/login")?)
            .json(&serde_json::json!({ "login_id": login_id, "password": password }))
            .send()
            .await?;

        if !resp.status().is_success() {
            let status = resp.status().as_u16();
            let body = resp.text().await.unwrap_or_default();
            return Err(ApiError::from_response(status, body));
        }

        let token = resp
            .headers()
            .get("Token")
            .and_then(|v| v.to_str().ok())
            .map(|s| s.to_string())
            .ok_or(ApiError::MissingToken)?;

        let user: AuthenticatedUser = Self::decode_json("/users/login", resp).await?;
        Ok((token, user))
    }

    /// Ends this session on the server, so the token stops working anywhere —
    /// signing out used to only make this app forget it, and a copy of it
    /// stayed good until it expired on its own. A token the server already
    /// refuses is as good as ended: that 401 counts as success here rather
    /// than as an expired session, whose answer is a sign-in screen the user
    /// is on their way to anyway.
    pub async fn logout(&self) -> Result<(), ApiError> {
        let mut req = self.http.post(self.url("/users/logout")?);
        if let Some(token) = &self.token {
            req = req.bearer_auth(token);
        }
        let resp = req.send().await?;
        let status = resp.status().as_u16();
        if resp.status().is_success() || status == 401 {
            return Ok(());
        }
        let body = resp.text().await.unwrap_or_default();
        Err(ApiError::from_response(status, body))
    }

    pub async fn get_teams(&self) -> Result<Vec<Team>, ApiError> {
        self.get_json("/users/me/teams").await
    }

    pub async fn get_channels_for_team(&self, team_id: &str) -> Result<Vec<Channel>, ApiError> {
        self.get_json(&format!("/users/me/teams/{team_id}/channels"))
            .await
    }

    /// Every public channel on the team, joined or not — what the "browse
    /// channels" panel lists. Paginated by the server, so this walks pages
    /// until one comes back short, with a hard ceiling so a very large
    /// server can't turn one panel open into an unbounded crawl. Filtering
    /// out the ones already joined is the caller's job: it's the client
    /// that knows the user's own channel list.
    pub async fn get_public_channels_for_team(&self, team_id: &str) -> Result<Vec<PublicChannel>, ApiError> {
        const PER_PAGE: usize = 200;
        const MAX_PAGES: usize = 5;

        let mut all = Vec::new();
        for page in 0..MAX_PAGES {
            let batch: Vec<PublicChannel> = self
                .get_json(&format!(
                    "/teams/{team_id}/channels?page={page}&per_page={PER_PAGE}"
                ))
                .await?;
            let is_last = batch.len() < PER_PAGE;
            all.extend(batch);
            if is_last {
                break;
            }
        }
        all.retain(|channel| channel.delete_at == 0);
        Ok(all)
    }

    /// Joins a public channel. Mattermost is happy to be told this about a
    /// channel the user is already in (it just returns the existing
    /// membership), so this doesn't need a "check first" round trip.
    pub async fn join_channel(&self, channel_id: &str, user_id: &str) -> Result<(), ApiError> {
        let body = serde_json::json!({ "user_id": user_id });
        let _: serde_json::Value = self
            .post_json(&format!("/channels/{channel_id}/members"), &body)
            .await?;
        Ok(())
    }

    /// Opens (or, if one already exists between these two users, just
    /// returns) a 1:1 direct-message channel — what "message this person"
    /// resolves to, driven from a profile popover rather than the sidebar.
    pub async fn create_direct_channel(&self, user_id: &str, other_user_id: &str) -> Result<Channel, ApiError> {
        let body = serde_json::json!([user_id, other_user_id]);
        self.post_json("/channels/direct", &body).await
    }

    /// Marks a channel as read — the server resets that channel member's
    /// msg_count (and mention_count) as if every message currently in it
    /// had been seen. Called whenever the user opens a channel.
    pub async fn mark_channel_viewed(&self, channel_id: &str) -> Result<(), ApiError> {
        let body = serde_json::json!({ "channel_id": channel_id });
        let _: serde_json::Value = self.post_json("/channels/members/me/view", &body).await?;
        Ok(())
    }

    /// Mutes/unmutes a channel — the same server-side preference the
    /// official clients use (`notify_props.mark_unread`), so it shows up
    /// muted there too, not just locally in this app.
    pub async fn set_channel_muted(&self, user_id: &str, channel_id: &str, muted: bool) -> Result<(), ApiError> {
        let body = serde_json::json!({ "mark_unread": if muted { "mention" } else { "all" } });
        let _: serde_json::Value = self
            .put_json(&format!("/channels/{channel_id}/members/{user_id}/notify_props"), &body)
            .await?;
        Ok(())
    }

    /// This user's per-channel read state (how many of each channel's
    /// messages they've actually seen) — a separate endpoint from the
    /// channels themselves, one call covering every channel in the team.
    pub async fn get_channel_members_for_team(&self, team_id: &str) -> Result<Vec<ChannelMember>, ApiError> {
        self.get_json(&format!("/users/me/teams/{team_id}/channels/members"))
            .await
    }

    /// One channel on its own — for a channel that shows up live (a group
    /// someone just started with this user) before any full list refetch.
    pub async fn get_channel(&self, channel_id: &str) -> Result<Channel, ApiError> {
        self.get_json(&format!("/channels/{channel_id}")).await
    }

    /// This user's read state for one channel — the single-channel form of
    /// `get_channel_members_for_team`.
    pub async fn get_my_channel_member(&self, channel_id: &str) -> Result<ChannelMember, ApiError> {
        self.get_json(&format!("/channels/{channel_id}/members/me")).await
    }

    /// Every member of one specific channel — used to resolve a group DM's
    /// participant list, since a GM channel's `name` (unlike a 1:1 DM's)
    /// isn't parseable into user ids, and to fill the channel's member list.
    /// The server pages this endpoint (60 by default, 200 at most), so a
    /// busy channel needs several calls; the page cap bounds a server that
    /// never returns a short page.
    pub async fn get_channel_members(&self, channel_id: &str) -> Result<Vec<ChannelParticipant>, ApiError> {
        const PER_PAGE: usize = 200;
        const MAX_PAGES: usize = 50;
        let mut members: Vec<ChannelParticipant> = Vec::new();
        for page in 0..MAX_PAGES {
            let batch: Vec<ChannelParticipant> = self
                .get_json(&format!("/channels/{channel_id}/members?page={page}&per_page={PER_PAGE}"))
                .await?;
            let received = batch.len();
            members.extend(batch);
            if received < PER_PAGE {
                break;
            }
        }
        Ok(members)
    }

    /// Users matching `term`, restricted to members of `channel_id` — what
    /// drives the composer's @mention autocomplete popup. `term` may be
    /// empty (returns the channel's members, most-recently-active first),
    /// same as typing a bare "@" in the official client.
    pub async fn search_users(&self, channel_id: &str, term: &str) -> Result<Vec<AuthenticatedUser>, ApiError> {
        let body = serde_json::json!({ "term": term, "in_channel_id": channel_id });
        self.post_json("/users/search", &body).await
    }

    /// Users anywhere on the team — what drives "start a conversation with
    /// anyone", as opposed to `search_users`, which is scoped to one
    /// channel's members. An empty `term` lists the team rather than
    /// searching, so the panel has something to show before any typing:
    /// `/users/search` requires a non-empty term and would just error.
    pub async fn search_team_users(&self, team_id: &str, term: &str) -> Result<Vec<AuthenticatedUser>, ApiError> {
        if term.is_empty() {
            return self
                .get_json(&format!("/users?in_team={team_id}&per_page=60&active=true"))
                .await;
        }
        let body = serde_json::json!({
            "term": term,
            "team_id": team_id,
            "allow_inactive": false,
        });
        self.post_json("/users/search", &body).await
    }

    /// A channel's newest posts: one page of `POSTS_PAGE`, the server's
    /// default, newest first. A full page means older ones may follow.
    pub async fn get_posts(&self, channel_id: &str) -> Result<Vec<Post>, ApiError> {
        let list: PostList = self
            .get_json(&format!("/channels/{channel_id}/posts?page=0&per_page={POSTS_PAGE}"))
            .await?;
        Ok(list.into_ordered_posts())
    }

    /// Up to `per_page` posts older than `post_id` in its channel, newest
    /// first, and whether the server may have still older ones (a full page).
    pub async fn get_posts_before(&self, channel_id: &str, post_id: &str, per_page: u32) -> Result<(Vec<Post>, bool), ApiError> {
        let list: PostList = self
            .get_json(&format!("/channels/{channel_id}/posts?before={post_id}&per_page={per_page}"))
            .await?;
        let full = list.order.len() >= per_page as usize;
        Ok((list.into_ordered_posts(), full))
    }

    /// The root post plus all its replies.
    pub async fn get_thread(&self, root_id: &str) -> Result<Vec<Post>, ApiError> {
        let list: PostList = self.get_json(&format!("/posts/{root_id}/thread")).await?;
        Ok(list.into_ordered_posts())
    }

    /// Every post pinned in this channel, in the order the server reports.
    pub async fn get_pinned_posts(&self, channel_id: &str) -> Result<Vec<Post>, ApiError> {
        let list: PostList = self.get_json(&format!("/channels/{channel_id}/pinned")).await?;
        Ok(list.into_ordered_posts())
    }

    /// One page of the files posted in a channel, newest first — what the
    /// official client's "Channel files" panel shows. There is no channel
    /// route for this: like that client, it searches the team's files with
    /// the `channel:<id>` filter. Returns the page and whether another one
    /// may follow.
    ///
    /// The channel id goes into a search term rather than a route, so it is
    /// checked here: anything but an id's characters could add search
    /// operators to the query.
    pub async fn search_channel_files(
        &self,
        team_id: &str,
        channel_id: &str,
        page: u32,
        per_page: u32,
    ) -> Result<(Vec<ChannelFile>, bool), ApiError> {
        if channel_id.is_empty() || !channel_id.chars().all(|c| c.is_ascii_alphanumeric()) {
            return Err(ApiError::UnsafeRoute(format!("channel:{channel_id}")));
        }
        let body = serde_json::json!({
            "terms": format!("channel:{channel_id}"),
            "is_or_search": false,
            "include_deleted_channels": false,
            "time_zone_offset": 0,
            "page": page,
            "per_page": per_page,
        });
        let list: serde_json::Value = self.post_json(&format!("/teams/{team_id}/files/search"), &body).await?;

        // A FileInfoList: ids in `order`, the files themselves in `file_infos`.
        // Read one by one, so one odd entry is dropped rather than the page.
        let infos = list.get("file_infos").and_then(|v| v.as_object());
        let order: Vec<&str> = list
            .get("order")
            .and_then(|v| v.as_array())
            .map(|ids| ids.iter().filter_map(|id| id.as_str()).collect())
            .unwrap_or_default();
        let received = order.len();
        let mut files: Vec<ChannelFile> = order
            .into_iter()
            .filter_map(|id| infos.and_then(|m| m.get(id)).cloned())
            .filter_map(|value| match serde_json::from_value::<ChannelFile>(value) {
                Ok(file) => Some(file),
                Err(e) => {
                    crate::db::log("api", &format!("dropped an unreadable channel file: {e}"));
                    None
                }
            })
            // The search can match a file by its channel only; a stray from
            // elsewhere (or a deleted one) has no place in this channel's list.
            .filter(|f| f.delete_at == 0 && (f.channel_id.is_empty() || f.channel_id == channel_id))
            .collect();
        files.sort_by(|a, b| b.create_at.cmp(&a.create_at));
        Ok((files, received >= per_page as usize))
    }

    /// The channel's bookmarks, in the order the bar shows them, deleted
    /// ones left out.
    ///
    /// A server without bookmarks — older than 9.4, or with the feature
    /// switched off — answers 404 or 501. That is "no bookmarks", not a
    /// failure: every channel switch would otherwise log an error.
    ///
    /// Entries are read one by one, so a single entry this app can't read is
    /// dropped (and logged) rather than taking the whole bar with it.
    pub async fn get_channel_bookmarks(&self, channel_id: &str) -> Result<Vec<ChannelBookmark>, ApiError> {
        let raw: Vec<serde_json::Value> = match self.get_json(&format!("/channels/{channel_id}/bookmarks")).await {
            Ok(raw) => raw,
            Err(ApiError::Server { status: status @ (404 | 501), message }) => {
                // Once per run: on such a server every channel switch answers
                // the same ("Your license does not support channel bookmarks."
                // on an unlicensed one), and one line says it all.
                static LOGGED: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);
                if !LOGGED.swap(true, std::sync::atomic::Ordering::Relaxed) {
                    crate::db::log("api", &format!("bookmarks: server answered {status} ({message}), taken as none"));
                }
                return Ok(Vec::new());
            }
            Err(e) => return Err(e),
        };
        let mut bookmarks: Vec<ChannelBookmark> = raw
            .into_iter()
            .filter_map(|value| match serde_json::from_value::<ChannelBookmark>(value) {
                Ok(bookmark) => Some(bookmark),
                Err(e) => {
                    crate::db::log("api", &format!("dropped an unreadable channel bookmark: {e}"));
                    None
                }
            })
            .filter(|b| b.delete_at == 0)
            .collect();
        bookmarks.sort_by_key(|b| b.sort_order);
        Ok(bookmarks)
    }

    /// Pins a post to its channel. Mattermost answers {"status":"OK"} rather
    /// than the updated post, so the caller re-reads the post afterwards to
    /// get the cache back in step — the same shape as adding a reaction.
    pub async fn pin_post(&self, post_id: &str) -> Result<(), ApiError> {
        let _: serde_json::Value =
            self.post_json(&format!("/posts/{post_id}/pin"), &serde_json::json!({})).await?;
        Ok(())
    }

    pub async fn unpin_post(&self, post_id: &str) -> Result<(), ApiError> {
        let _: serde_json::Value =
            self.post_json(&format!("/posts/{post_id}/unpin"), &serde_json::json!({})).await?;
        Ok(())
    }

    /// Presence for a batch of users — not cached anywhere (see db.rs):
    /// it's ephemeral by nature, so re-asking the server each time the DM
    /// list loads is simpler than trying to keep a stored copy fresh.
    pub async fn get_statuses_by_ids(&self, user_ids: &[String]) -> Result<Vec<UserStatus>, ApiError> {
        if user_ids.is_empty() {
            return Ok(Vec::new());
        }
        self.post_json("/users/status/ids", user_ids).await
    }

    /// Sets this user's own presence — `status` is one of Mattermost's own
    /// status strings ("online", "away", "dnd", "offline").
    pub async fn set_status(&self, user_id: &str, status: &str) -> Result<(), ApiError> {
        let body = serde_json::json!({ "user_id": user_id, "status": status });
        let _: serde_json::Value = self.put_json(&format!("/users/{user_id}/status"), &body).await?;
        Ok(())
    }

    /// This user's own names, and which of them the server manages itself.
    ///
    /// The locks are read from the account's sign-in method and the server's
    /// public settings, the way the web client greys the same fields. They
    /// only spare a refused attempt: the server checks again on every change.
    /// A server whose settings can't be read leaves every field open.
    pub async fn get_my_profile(&self) -> Result<MyProfile, ApiError> {
        let me: serde_json::Value = self.get_json("/users/me").await?;
        let user: AuthenticatedUser = serde_json::from_value(me.clone())
            .map_err(|_| ApiError::UnexpectedResponse { path: "/users/me".to_string() })?;
        let auth_service = me.get("auth_service").and_then(|v| v.as_str()).unwrap_or("");
        let config = match self.get_json::<serde_json::Value>("/config/client?format=old").await {
            Ok(config) => config,
            Err(ApiError::SessionExpired) => return Err(ApiError::SessionExpired),
            Err(e) => {
                crate::db::log("api", &format!("profile: server settings unreadable ({e}), no field taken as locked"));
                serde_json::Value::Null
            }
        };
        Ok(profile_locks(user, auth_service, &config))
    }

    /// Changes this user's own names. Only the fields given are sent: the
    /// server refuses any change to a field its directory manages, even to
    /// the value it already has, so an untouched field must stay out.
    /// The answer is the user as the server now has it.
    pub async fn patch_my_names(
        &self,
        user_id: &str,
        first_name: Option<&str>,
        last_name: Option<&str>,
        nickname: Option<&str>,
    ) -> Result<AuthenticatedUser, ApiError> {
        let mut body = serde_json::Map::new();
        for (key, value) in [("first_name", first_name), ("last_name", last_name), ("nickname", nickname)] {
            if let Some(value) = value {
                body.insert(key.to_string(), serde_json::Value::String(value.to_string()));
            }
        }
        self.put_json(&format!("/users/{user_id}/patch"), &serde_json::Value::Object(body)).await
    }

    /// Posts don't carry author names, only `user_id` — this resolves a
    /// batch of ids to users in one call instead of one request per author.
    pub async fn get_users_by_ids(
        &self,
        user_ids: &[String],
    ) -> Result<Vec<AuthenticatedUser>, ApiError> {
        if user_ids.is_empty() {
            return Ok(Vec::new());
        }
        self.post_json("/users/ids", user_ids).await
    }

    /// The single post fetch used to refresh a post's reactions right after
    /// this client's own add/remove call — cheaper and simpler than teaching
    /// the cache how to patch just the reactions list in place.
    pub async fn get_post(&self, post_id: &str) -> Result<Post, ApiError> {
        self.get_json(&format!("/posts/{post_id}")).await
    }

    /// Sends a new message — a top-level post if `root_id` is `None`, a
    /// thread reply otherwise. The returned `Post` is what dispatch.rs
    /// upserts into the cache, same as any other server response.
    ///
    /// `local_id` rides along in the post's props, which the server keeps
    /// with the message. A send that failed without an answer may still
    /// have landed; `find_sent_post` looks for this tag before the outbox
    /// sends the same message a second time.
    pub async fn create_post(
        &self,
        channel_id: &str,
        message: &str,
        root_id: Option<&str>,
        file_ids: &[String],
        local_id: &str,
    ) -> Result<Post, ApiError> {
        let mut body = serde_json::json!({
            "channel_id": channel_id,
            "message": message,
            "root_id": root_id.unwrap_or(""),
            "props": { LOCAL_ID_PROP: local_id },
        });
        if !file_ids.is_empty() {
            body["file_ids"] = serde_json::json!(file_ids);
        }
        self.post_json("/posts", &body).await
    }

    /// The post `create_post` tagged with `local_id`, if it reached the
    /// server after all — searched among the channel's posts changed since
    /// `since` (milliseconds). Comes back as raw JSON: a post found but not
    /// readable here still proves the message was sent, and must not be
    /// sent again.
    pub async fn find_sent_post(
        &self,
        channel_id: &str,
        since: i64,
        local_id: &str,
    ) -> Result<Option<serde_json::Value>, ApiError> {
        let list: PostList = self
            .get_json(&format!("/channels/{channel_id}/posts?since={since}"))
            .await?;
        Ok(list.posts.into_values().find(|raw| {
            raw.get("props")
                .and_then(|props| props.get(LOCAL_ID_PROP))
                .and_then(|value| value.as_str())
                == Some(local_id)
        }))
    }

    /// Edits an already-sent message's text — only the author (or someone
    /// with the server-side permission) can actually do this; the server
    /// enforces that, not this client.
    pub async fn update_post(&self, post_id: &str, message: &str) -> Result<Post, ApiError> {
        let body = serde_json::json!({ "id": post_id, "message": message });
        self.put_json(&format!("/posts/{post_id}"), &body).await
    }

    /// Deletes an already-sent message — same permission note as `update_post`.
    pub async fn delete_post(&self, post_id: &str) -> Result<(), ApiError> {
        let mut req = self.http.delete(self.url(&format!("/posts/{post_id}"))?);
        if let Some(token) = &self.token {
            req = req.bearer_auth(token);
        }
        let resp = req.send().await?;
        if !resp.status().is_success() {
            let status = resp.status().as_u16();
            let body = resp.text().await.unwrap_or_default();
            return Err(ApiError::from_authenticated_response(status, body));
        }
        Ok(())
    }

    /// Uploads a file to attach to a not-yet-sent message, returning its
    /// server-assigned info (id, name, size) to carry in the eventual
    /// `create_post`'s `file_ids`. Unlike a text message, there's no offline
    /// queue for this — an upload genuinely requires a live connection, so a
    /// failure here just fails the attach attempt outright.
    ///
    /// `sent`, when given, counts the bytes as the HTTP client takes them to
    /// write (see `upload_progress`): the body goes out in chunks of
    /// [`UPLOAD_CHUNK`], each counted when the connection is ready for it,
    /// so the count follows the network, not the reading of the file.
    pub async fn upload_file(
        &self,
        channel_id: &str,
        file_name: &str,
        bytes: Vec<u8>,
        sent: Option<Arc<std::sync::atomic::AtomicU64>>,
    ) -> Result<FileInfo, ApiError> {
        // Timings for the log line below: when the HTTP client took the first
        // and the last chunk, in ms since the start (u64::MAX until then).
        let started = std::time::Instant::now();
        let size = bytes.len();
        let first_taken = Arc::new(std::sync::atomic::AtomicU64::new(u64::MAX));
        let last_taken = Arc::new(std::sync::atomic::AtomicU64::new(u64::MAX));
        let tracked = sent.is_some();
        let part = match sent {
            None => reqwest::multipart::Part::bytes(bytes),
            Some(sent) => {
                let total = bytes.len() as u64;
                let (first_shared, last_shared) = (Arc::clone(&first_taken), Arc::clone(&last_taken));
                // One chunk copied out at a time, so the file is never held
                // twice in memory.
                let chunks = futures_util::stream::unfold((bytes, 0usize), move |(bytes, offset)| {
                    let sent = Arc::clone(&sent);
                    let first_taken = Arc::clone(&first_shared);
                    let last_taken = Arc::clone(&last_shared);
                    async move {
                        if offset >= bytes.len() {
                            return None;
                        }
                        let end = (offset + UPLOAD_CHUNK).min(bytes.len());
                        let chunk = bytes[offset..end].to_vec();
                        sent.fetch_add(chunk.len() as u64, std::sync::atomic::Ordering::Relaxed);
                        let now = started.elapsed().as_millis() as u64;
                        if offset == 0 {
                            first_taken.store(now, std::sync::atomic::Ordering::Relaxed);
                        }
                        if end == bytes.len() {
                            last_taken.store(now, std::sync::atomic::Ordering::Relaxed);
                        }
                        Some((Ok::<_, std::io::Error>(chunk), (bytes, end)))
                    }
                });
                reqwest::multipart::Part::stream_with_length(reqwest::Body::wrap_stream(chunks), total)
            }
        }
        .file_name(file_name.to_string());
        let form = reqwest::multipart::Form::new()
            .text("channel_id", channel_id.to_string())
            .part("files", part);

        let mut req = upload_http_client().post(self.url("/files")?).multipart(form);
        if let Some(token) = &self.token {
            req = req.bearer_auth(token);
        }
        let resp = req.send().await?;
        if tracked {
            // Says where an upload's time goes, to tell a slow network from a
            // server slow to finish with the file. No name, no address.
            let ms = |a: &std::sync::atomic::AtomicU64| match a.load(std::sync::atomic::Ordering::Relaxed) {
                u64::MAX => "never".to_string(),
                v => format!("{v} ms"),
            };
            crate::db::log(
                "upload",
                &format!(
                    "{size} bytes over {:?}: first chunk taken {}, last {}, server answered {} after {} ms",
                    resp.version(),
                    ms(&first_taken),
                    ms(&last_taken),
                    resp.status().as_u16(),
                    started.elapsed().as_millis()
                ),
            );
        }
        if !resp.status().is_success() {
            let status = resp.status().as_u16();
            let body = resp.text().await.unwrap_or_default();
            return Err(ApiError::from_authenticated_response(status, body));
        }

        #[derive(serde::Deserialize)]
        struct UploadResponse {
            file_infos: Vec<FileInfo>,
        }
        let parsed: UploadResponse = Self::decode_json("/files", resp).await?;
        parsed
            .file_infos
            .into_iter()
            .next()
            .ok_or_else(|| ApiError::Server { status: 200, message: "upload response had no file info".to_string() })
    }

    /// A window of messages around one specific post — what it's next to,
    /// the post itself, and what comes after — for "jump to this message"
    /// (e.g. from a search result) where the target might be far outside
    /// the channel's normal most-recent-messages view.
    pub async fn get_posts_around(&self, channel_id: &str, post_id: &str) -> Result<Vec<Post>, ApiError> {
        let before: PostList = self
            .get_json(&format!("/channels/{channel_id}/posts?before={post_id}&per_page=30"))
            .await?;
        let after: PostList = self
            .get_json(&format!("/channels/{channel_id}/posts?after={post_id}&per_page=30"))
            .await?;
        let anchor = self.get_post(post_id).await?;

        let mut posts = before.into_ordered_posts();
        posts.extend(after.into_ordered_posts());
        posts.push(anchor);
        posts.sort_by_key(|p| p.create_at);
        let mut seen = std::collections::HashSet::new();
        posts.retain(|p| seen.insert(p.id.clone()));
        Ok(posts)
    }

    /// Searches every message the server will let this user see across the
    /// whole team — not just what's locally cached — same response shape as
    /// get_posts/get_thread, so it reuses the same ordering helper.
    pub async fn search_posts(&self, team_id: &str, terms: &str) -> Result<Vec<Post>, ApiError> {
        let body = serde_json::json!({ "terms": terms, "is_or_search": false });
        let list: PostList = self
            .post_json(&format!("/teams/{team_id}/posts/search"), &body)
            .await?;
        Ok(list.into_ordered_posts())
    }

    pub async fn add_reaction(
        &self,
        user_id: &str,
        post_id: &str,
        emoji_name: &str,
    ) -> Result<(), ApiError> {
        let body = serde_json::json!({ "user_id": user_id, "post_id": post_id, "emoji_name": emoji_name });
        let _: serde_json::Value = self.post_json("/reactions", &body).await?;
        Ok(())
    }

    pub async fn remove_reaction(
        &self,
        user_id: &str,
        post_id: &str,
        emoji_name: &str,
    ) -> Result<(), ApiError> {
        let mut req = self.http.delete(
            self.url(&format!("/users/{user_id}/posts/{post_id}/reactions/{emoji_name}"))?,
        );
        if let Some(token) = &self.token {
            req = req.bearer_auth(token);
        }
        let resp = req.send().await?;
        if !resp.status().is_success() {
            let status = resp.status().as_u16();
            let body = resp.text().await.unwrap_or_default();
            return Err(ApiError::from_authenticated_response(status, body));
        }
        Ok(())
    }

    /// The server's custom emoji — sorted by name so it's browsable as a
    /// picker. `per_page=200` is the server's own maximum, and a server can
    /// easily hold more than that, so this keeps asking for the next page
    /// until one comes back short. A name whose emoji never arrives here
    /// can't be drawn at all — it stays on screen as the ":shortcode:"
    /// someone typed — so stopping at the first page silently hid every
    /// emoji past the 200th in alphabetical order.
    ///
    /// The page walk is capped so a server that keeps answering with full
    /// pages can't spin this forever.
    pub async fn get_custom_emoji_list(&self) -> Result<Vec<CustomEmoji>, ApiError> {
        const PER_PAGE: usize = 200;
        const MAX_PAGES: usize = 50;

        let mut all: Vec<CustomEmoji> = Vec::new();
        for page in 0..MAX_PAGES {
            let batch: Vec<CustomEmoji> = self
                .get_json(&format!("/emoji?page={page}&per_page={PER_PAGE}&sort=name"))
                .await?;
            let short_page = batch.len() < PER_PAGE;
            all.extend(batch);
            if short_page {
                break;
            }
        }
        Ok(all)
    }

    /// Raw image bytes for one custom emoji — not JSON, so this bypasses
    /// `get_json` and reads the response body directly.
    pub async fn get_emoji_image(&self, emoji_id: &str) -> Result<Vec<u8>, ApiError> {
        let mut req = self.http.get(self.url(&format!("/emoji/{emoji_id}/image"))?);
        if let Some(token) = &self.token {
            req = req.bearer_auth(token);
        }
        let resp = req.send().await?;
        if !resp.status().is_success() {
            let status = resp.status().as_u16();
            let body = resp.text().await.unwrap_or_default();
            return Err(ApiError::from_authenticated_response(status, body));
        }
        body_bytes(resp).await
    }

    /// Raw bytes for one message attachment — same shape as
    /// `get_emoji_image`, just a different endpoint.
    pub async fn get_file_bytes(&self, file_id: &str) -> Result<Vec<u8>, ApiError> {
        let mut req = self.http.get(self.url(&format!("/files/{file_id}"))?);
        if let Some(token) = &self.token {
            req = req.bearer_auth(token);
        }
        let resp = req.send().await?;
        if !resp.status().is_success() {
            let status = resp.status().as_u16();
            let body = resp.text().await.unwrap_or_default();
            return Err(ApiError::from_authenticated_response(status, body));
        }
        body_bytes(resp).await
    }

    /// The server's own preview of an attached picture: a JPEG at most 1920
    /// pixels wide, made when the file was uploaded. This is what a thumbnail
    /// in the conversation is drawn from — far lighter than the attachment
    /// itself, which can be a 12 MB photo, and always a format the app can
    /// decode whatever was uploaded. (The server's "thumbnail" endpoint is no
    /// use here: 120 × 100, too coarse for the size a picture is shown at.)
    pub async fn get_file_preview(&self, file_id: &str) -> Result<Vec<u8>, ApiError> {
        let mut req = self.http.get(self.url(&format!("/files/{file_id}/preview"))?);
        if let Some(token) = &self.token {
            req = req.bearer_auth(token);
        }
        let resp = req.send().await?;
        if !resp.status().is_success() {
            let status = resp.status().as_u16();
            let body = resp.text().await.unwrap_or_default();
            return Err(ApiError::from_authenticated_response(status, body));
        }
        body_bytes(resp).await
    }

    /// A user's profile picture — Mattermost always returns *something*
    /// here (a generated default avatar if they never set a custom one),
    /// so this only fails for a genuinely unreachable server or unknown user.
    pub async fn get_user_avatar(&self, user_id: &str) -> Result<Vec<u8>, ApiError> {
        let mut req = self.http.get(self.url(&format!("/users/{user_id}/image"))?);
        if let Some(token) = &self.token {
            req = req.bearer_auth(token);
        }
        let resp = req.send().await?;
        if !resp.status().is_success() {
            let status = resp.status().as_u16();
            let body = resp.text().await.unwrap_or_default();
            return Err(ApiError::from_authenticated_response(status, body));
        }
        body_bytes(resp).await
    }

    /// Channels favorited via the standard Mattermost preferences mechanism
    /// (`category: "favorite_channel"`) — the same store the official
    /// clients use, so favorites stay in sync across devices rather than
    /// being an Almatter-only local flag.
    pub async fn get_favorite_channel_ids(&self, user_id: &str) -> Result<Vec<String>, ApiError> {
        let prefs: Vec<Preference> = self
            .get_json(&format!("/users/{user_id}/preferences/favorite_channel"))
            .await?;
        Ok(prefs.into_iter().filter(|p| p.value == "true").map(|p| p.name).collect())
    }

    pub async fn set_favorite_channel(
        &self,
        user_id: &str,
        channel_id: &str,
        is_favorite: bool,
    ) -> Result<(), ApiError> {
        let body = serde_json::json!([{
            "user_id": user_id,
            "category": "favorite_channel",
            "name": channel_id,
            "value": if is_favorite { "true" } else { "false" },
        }]);
        let _: serde_json::Value = self.put_json(&format!("/users/{user_id}/preferences"), &body).await?;
        Ok(())
    }

    /// The names this user gave channels for themselves, as (channel id,
    /// name) pairs. Kept in the server's preferences store under a category
    /// of Almatter's own: Mattermost accepts any category a client makes up,
    /// keeps it private to the user, and hands it back on every device —
    /// the official clients simply never read it.
    ///
    /// The server answers 404 rather than an empty list when a category has
    /// nothing in it yet, which is the normal state for anyone who never
    /// renamed anything — so that reads as "no names", not as a failure.
    pub async fn get_channel_aliases(&self, user_id: &str) -> Result<Vec<(String, String)>, ApiError> {
        let result: Result<Vec<Preference>, ApiError> = self
            .get_json(&format!("/users/{user_id}/preferences/{CHANNEL_ALIAS_CATEGORY}"))
            .await;
        match result {
            Ok(prefs) => Ok(prefs
                .into_iter()
                .filter(|p| !p.value.trim().is_empty())
                .map(|p| (p.name, p.value))
                .collect()),
            Err(ApiError::Server { status: 404, .. }) => Ok(Vec::new()),
            Err(e) => Err(e),
        }
    }

    /// Gives a channel a name of this user's own, or takes it away again
    /// when `alias` is empty — deleted outright rather than stored blank, so
    /// the category doesn't slowly fill with channels that no longer have one.
    pub async fn set_channel_alias(&self, user_id: &str, channel_id: &str, alias: &str) -> Result<(), ApiError> {
        let body = serde_json::json!([{
            "user_id": user_id,
            "category": CHANNEL_ALIAS_CATEGORY,
            "name": channel_id,
            "value": alias,
        }]);
        if alias.trim().is_empty() {
            let _: serde_json::Value = self
                .post_json(&format!("/users/{user_id}/preferences/delete"), &body)
                .await?;
        } else {
            let _: serde_json::Value = self.put_json(&format!("/users/{user_id}/preferences"), &body).await?;
        }
        Ok(())
    }

    async fn get_json<T: serde::de::DeserializeOwned>(&self, path: &str) -> Result<T, ApiError> {
        let mut req = self.http.get(self.url(path)?);
        if let Some(token) = &self.token {
            req = req.bearer_auth(token);
        }
        let resp = req.send().await?;
        Self::parse_json(path, resp).await
    }

    async fn post_json<B: serde::Serialize + ?Sized, T: serde::de::DeserializeOwned>(
        &self,
        path: &str,
        body: &B,
    ) -> Result<T, ApiError> {
        let mut req = self.http.post(self.url(path)?).json(body);
        if let Some(token) = &self.token {
            req = req.bearer_auth(token);
        }
        let resp = req.send().await?;
        Self::parse_json(path, resp).await
    }

    async fn put_json<B: serde::Serialize + ?Sized, T: serde::de::DeserializeOwned>(
        &self,
        path: &str,
        body: &B,
    ) -> Result<T, ApiError> {
        let mut req = self.http.put(self.url(path)?).json(body);
        if let Some(token) = &self.token {
            req = req.bearer_auth(token);
        }
        let resp = req.send().await?;
        Self::parse_json(path, resp).await
    }

    async fn parse_json<T: serde::de::DeserializeOwned>(
        path: &str,
        resp: reqwest::Response,
    ) -> Result<T, ApiError> {
        if !resp.status().is_success() {
            let status = resp.status().as_u16();
            let body = resp.text().await.unwrap_or_default();
            return Err(ApiError::from_authenticated_response(status, body));
        }
        Self::decode_json(path, resp).await
    }

    /// A successful response's body as `T`. Both ways this can fail are
    /// written to core.log with the endpoint: on screen there's only room
    /// for a sentence, and without the log a failure seen late gives no
    /// clue which action caused it.
    async fn decode_json<T: serde::de::DeserializeOwned>(path: &str, resp: reqwest::Response) -> Result<T, ApiError> {
        let bytes = body_bytes(resp).await.inspect_err(|e| {
            if let ApiError::Interrupted(source) = e {
                crate::db::log("api", &format!("{path}: connection lost while reading the response: {source:?}"));
            }
        })?;
        serde_json::from_slice(&bytes).map_err(|e| {
            let near = excerpt_around(&bytes, e.line(), e.column());
            crate::db::log("api", &format!("{path}: unreadable response: {e} — near: {near}"));
            // The query string is noise on screen; the log keeps it.
            let path = path.split('?').next().unwrap_or(path).to_string();
            ApiError::UnexpectedResponse { path }
        })
    }
}

/// A short stretch of `body` around the spot serde_json stopped at, so the
/// log shows the offending field without dumping a whole page of messages.
fn excerpt_around(body: &[u8], line: usize, column: usize) -> String {
    const RADIUS: usize = 120;
    let line_start: usize = body
        .split(|&b| b == b'\n')
        .take(line.saturating_sub(1))
        .map(|l| l.len() + 1)
        .sum();
    let offset = (line_start + column).min(body.len());
    let start = offset.saturating_sub(RADIUS);
    let end = (offset + RADIUS).min(body.len());
    // Cutting mid-character just shows a replacement mark at the edges.
    String::from_utf8_lossy(&body[start..end]).into_owned()
}

/// Which of the user's names the server fills itself, from the account's
/// sign-in method (`auth_service`) and the server's public settings — the
/// same rule the server applies when it refuses a change (its
/// `CheckProviderAttributes`): a directory account is locked field by field,
/// as the directory is set up to supply them; a sign-in provider supplies
/// the full name, never the nickname.
fn profile_locks(user: AuthenticatedUser, auth_service: &str, config: &serde_json::Value) -> MyProfile {
    let set = |key: &str| config.get(key).and_then(|v| v.as_str()) == Some("true");
    let (first_name_locked, last_name_locked, nickname_locked) = match auth_service {
        "ldap" => (set("LdapFirstNameAttributeSet"), set("LdapLastNameAttributeSet"), set("LdapNicknameAttributeSet")),
        "saml" => (set("SamlFirstNameAttributeSet"), set("SamlLastNameAttributeSet"), set("SamlNicknameAttributeSet")),
        "gitlab" | "google" | "office365" | "openid" => (true, true, false),
        _ => (false, false, false),
    };
    MyProfile { user, first_name_locked, last_name_locked, nickname_locked }
}

/// The longest first name, last name or nickname Mattermost keeps, in
/// characters.
pub const PROFILE_NAME_MAX_CHARS: usize = 64;

/// A name as it may be sent: trimmed, within Mattermost's length, and free
/// of control characters and of the invisible marks that reorder text
/// (bidi overrides and isolates) or hide in it (zero-width characters) —
/// in a name, those only serve to pass for someone else.
pub fn checked_profile_name(field: &str, value: &str) -> Result<String, String> {
    let value = value.trim();
    if value.chars().count() > PROFILE_NAME_MAX_CHARS {
        return Err(format!("The {field} is longer than {PROFILE_NAME_MAX_CHARS} characters."));
    }
    let hidden = |c: char| {
        c.is_control()
            || matches!(c, '\u{200B}'..='\u{200F}' | '\u{202A}'..='\u{202E}' | '\u{2060}'..='\u{2069}' | '\u{FEFF}')
    };
    if value.chars().any(hidden) {
        return Err(format!("The {field} contains an invisible or control character."));
    }
    Ok(value.to_string())
}

/// The most a picture from another website may weigh. Nobody vouches for
/// what a link's page declares as its image, and the whole body is held in
/// memory (then decoded, which is heavier still) — a real preview picture is a
/// few hundred kilobytes, and one past this is not a picture worth showing.
const MAX_EXTERNAL_BYTES: usize = 12 * 1024 * 1024;

/// The most time such a download may take from start to finish. The read
/// timeout only measures silence between two pieces, so a server that hands
/// over one byte every twenty seconds was never cut off — and each such
/// download holds one of the few image-fetching slots the app has, so three of
/// them would have stopped every avatar and emoji from loading.
const EXTERNAL_FETCH_TIMEOUT: Duration = Duration::from_secs(25);

/// As many redirects as reqwest's own default policy follows.
const MAX_EXTERNAL_REDIRECTS: usize = 10;

/// The client for other people's websites: same identity and timeouts as the
/// shared one, but it only ever reaches public addresses. Built lazily, and
/// left unbuilt on failure so a later call can retry — never swapped for a
/// stock client, which would reach anything.
static EXTERNAL_HTTP_CLIENT: OnceLock<reqwest::Client> = OnceLock::new();

fn external_http_client() -> Result<reqwest::Client, ApiError> {
    if let Some(client) = EXTERNAL_HTTP_CLIENT.get() {
        return Ok(client.clone());
    }
    let built = external_client_reaching(is_public_address)?;
    Ok(EXTERNAL_HTTP_CLIENT.get_or_init(|| built).clone())
}

/// A client for other people's websites that connects only to addresses
/// `allowed` accepts. The check has to happen in three places, because an
/// address can come in three ways: written out in the URL (checked by
/// `fetch_external`, and here for every redirect), or behind a name, which
/// only the DNS answer reveals — "intranet.example.com" can resolve to
/// 192.168.1.1 as easily as an address can be typed. The names are resolved
/// here and the answers filtered, so the address connected to is the very
/// one that was checked.
///
/// One gap: when the system sends web traffic through a proxy, the proxy
/// resolves the names, not this app. Addresses written out in the URL are
/// still refused.
fn external_client_reaching(allowed: fn(IpAddr) -> bool) -> Result<reqwest::Client, reqwest::Error> {
    reqwest::Client::builder()
        .user_agent(USER_AGENT)
        .connect_timeout(CONNECT_TIMEOUT)
        .read_timeout(READ_TIMEOUT)
        .dns_resolver(Arc::new(AllowedAddressResolver { allowed }))
        .redirect(reqwest::redirect::Policy::custom(move |attempt| {
            if attempt.previous().len() >= MAX_EXTERNAL_REDIRECTS {
                attempt.error("too many redirects")
            } else if !url_address_allowed(attempt.url(), allowed) {
                attempt.error(PrivateAddressRefused)
            } else {
                attempt.follow()
            }
        }))
        .build()
}

/// Resolves names as the system would, then keeps only the answers
/// `allowed` accepts — and fails when none is left.
struct AllowedAddressResolver {
    allowed: fn(IpAddr) -> bool,
}

impl reqwest::dns::Resolve for AllowedAddressResolver {
    fn resolve(&self, name: reqwest::dns::Name) -> reqwest::dns::Resolving {
        let allowed = self.allowed;
        let host = name.as_str().to_string();
        Box::pin(async move {
            let addresses: Vec<SocketAddr> = tokio::net::lookup_host((host.as_str(), 0))
                .await?
                .filter(|address| allowed(address.ip()))
                .collect();
            if addresses.is_empty() {
                return Err(Box::new(PrivateAddressRefused) as Box<dyn std::error::Error + Send + Sync>);
            }
            Ok(Box::new(addresses.into_iter()) as reqwest::dns::Addrs)
        })
    }
}

/// Raised inside reqwest (by the resolver or the redirect policy) and
/// recognised on the way out, to become `ApiError::PrivateAddress`.
#[derive(Debug)]
struct PrivateAddressRefused;

impl std::fmt::Display for PrivateAddressRefused {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("address on this computer or its local network")
    }
}

impl std::error::Error for PrivateAddressRefused {}

fn caused_by_private_address(error: &reqwest::Error) -> bool {
    let mut source: Option<&(dyn std::error::Error + 'static)> = Some(error);
    while let Some(current) = source {
        if current.is::<PrivateAddressRefused>() {
            return true;
        }
        source = current.source();
    }
    false
}

/// False when the URL's host is an address written out and `allowed` refuses
/// it. A name passes here: it is checked once resolved.
fn url_address_allowed(url: &reqwest::Url, allowed: fn(IpAddr) -> bool) -> bool {
    let Some(host) = url.host_str() else {
        return true;
    };
    // An IPv6 address keeps its brackets in a URL ("[::1]").
    match host.trim_start_matches('[').trim_end_matches(']').parse::<IpAddr>() {
        Ok(address) => allowed(address),
        Err(_) => true,
    }
}

/// Whether an address belongs to the Internet at large, as opposed to this
/// computer (127.0.0.1, ::1), a local network (192.168.x.x, 10.x.x.x,
/// fd00::…), a link (169.254.x.x, where cloud machines keep their secrets,
/// fe80::…) or a range that is never anyone's website. Written out rather
/// than taken from the standard library, whose IPv6 helpers are recent and
/// whose IPv4 ones leave out the carrier-grade NAT range (100.64.0.0/10) —
/// also where some VPNs put the machines of a private network.
fn is_public_address(address: IpAddr) -> bool {
    match address {
        IpAddr::V4(v4) => is_public_v4(v4),
        IpAddr::V6(v6) => {
            if let Some(v4) = v6.to_ipv4_mapped() {
                return is_public_v4(v4);
            }
            let s = v6.segments();
            if s[0] == 0x0064 && s[1] == 0xff9b && s[2..6] == [0, 0, 0, 0] {
                // NAT64: an IPv4 address reached from an IPv6-only network.
                return is_public_v4(Ipv4Addr::new((s[6] >> 8) as u8, s[6] as u8, (s[7] >> 8) as u8, s[7] as u8));
            }
            if s[0] == 0x2002 {
                // 6to4: the IPv4 address sits in the second and third groups.
                return is_public_v4(Ipv4Addr::new((s[1] >> 8) as u8, s[1] as u8, (s[2] >> 8) as u8, s[2] as u8));
            }
            !(v6.is_unspecified()
                || v6.is_loopback()
                || v6.is_multicast()
                || s[0..6] == [0, 0, 0, 0, 0, 0] // the retired IPv4-compatible form
                || (s[0] & 0xfe00) == 0xfc00 // unique local, fc00::/7
                || (s[0] & 0xffc0) == 0xfe80 // link-local, fe80::/10
                || (s[0] & 0xffc0) == 0xfec0) // the retired site-local, fec0::/10
        }
    }
}

fn is_public_v4(address: Ipv4Addr) -> bool {
    let [a, b, c, _] = address.octets();
    !(a == 0 // "this network", 0.0.0.0/8
        || address.is_loopback()
        || address.is_private()
        || address.is_link_local()
        || (a == 100 && (b & 0xc0) == 64) // carrier-grade NAT, 100.64.0.0/10
        || (a == 192 && b == 0 && c == 0) // protocol assignments, 192.0.0.0/24
        || (a == 198 && (b & 0xfe) == 18) // benchmarking, 198.18.0.0/15
        || address.is_multicast()
        || a >= 240) // reserved, broadcast included
}

/// Raw bytes from an arbitrary external URL — a link preview's `og:image`,
/// say. Deliberately a free function rather than a `MattermostClient`
/// method: the target here is some third-party site, not this Mattermost
/// server, so it must never carry the session's bearer token.
///
/// Only public addresses are reached. The page a link leads to chooses its
/// picture's address, and the picture is fetched by every reader's app the
/// moment the message is shown, without a click: pointed at
/// "http://192.168.1.1/…" or "http://localhost:…", it made each of them send
/// a request into their own computer or network, wherever they were.
pub async fn fetch_external_bytes(url: &str) -> Result<Vec<u8>, ApiError> {
    fetch_external(&external_http_client()?, is_public_address, url).await
}

/// A small document from another website — so far, the list of Almatter's
/// releases on GitHub. Same client and same guards as `fetch_external_bytes`
/// (public addresses only, never the session token, a time limit), but asking
/// for `accept` and holding no more than `max_bytes`: a JSON answer has no
/// business coming anywhere near a picture's size.
pub async fn fetch_external_document(url: &str, accept: &str, max_bytes: usize) -> Result<Vec<u8>, ApiError> {
    fetch_external_limited(&external_http_client()?, is_public_address, url, accept, max_bytes).await
}

/// `fetch_external_bytes` with the client and the address rule given — the
/// tests' local mock server is, after all, on this computer.
async fn fetch_external(client: &reqwest::Client, allowed: fn(IpAddr) -> bool, url: &str) -> Result<Vec<u8>, ApiError> {
    fetch_external_limited(client, allowed, url, "image/*,*/*;q=0.8", MAX_EXTERNAL_BYTES).await
}

async fn fetch_external_limited(
    client: &reqwest::Client,
    allowed: fn(IpAddr) -> bool,
    url: &str,
    accept: &str,
    max_bytes: usize,
) -> Result<Vec<u8>, ApiError> {
    // A URL that doesn't parse is left to reqwest, which reports it as before.
    if reqwest::Url::parse(url).is_ok_and(|parsed| !url_address_allowed(&parsed, allowed)) {
        return Err(ApiError::PrivateAddress);
    }
    let mut resp = client
        .get(url)
        .header(reqwest::header::ACCEPT, accept)
        .timeout(EXTERNAL_FETCH_TIMEOUT)
        .send()
        .await
        // Without the address: a picture's often carries an access token in
        // its query, and this error ends up in the app's log.
        .map_err(|e| if caused_by_private_address(&e) { ApiError::PrivateAddress } else { ApiError::Request(e.without_url()) })?;
    if !resp.status().is_success() {
        // What a stranger's server sends along with an error is neither worth
        // reading nor worth holding in memory.
        return Err(ApiError::from_response(resp.status().as_u16(), String::new()));
    }

    let limit_mb = (max_bytes / (1024 * 1024)).max(1);
    if resp.content_length().is_some_and(|len| len > max_bytes as u64) {
        return Err(ApiError::TooLarge { limit_mb });
    }
    // Piece by piece rather than `bytes()`: the declared length can be absent
    // or wrong, so the count has to be kept as the body actually arrives.
    let mut bytes = Vec::new();
    while let Some(chunk) = resp.chunk().await.map_err(ApiError::Interrupted)? {
        if bytes.len() + chunk.len() > max_bytes {
            return Err(ApiError::TooLarge { limit_mb });
        }
        bytes.extend_from_slice(&chunk);
    }
    Ok(bytes)
}

/// A large file from another website, written to `dest` as it arrives rather
/// than held in memory — so far, an Almatter installer from GitHub. Same
/// client and guards as `fetch_external_document`, but `total_timeout` for
/// the whole download, since a few megabytes take longer than a picture on a
/// slow line (the read timeout still cuts off a server that goes silent).
/// `dest` is overwritten; on failure it may be left half written, and it is
/// the caller's to remove. Returns the number of bytes written.
pub async fn download_external_file(
    url: &str,
    dest: &std::path::Path,
    max_bytes: u64,
    total_timeout: Duration,
) -> Result<u64, String> {
    use std::io::Write;

    let fail = |e: ApiError| e.to_string();
    if reqwest::Url::parse(url).is_ok_and(|parsed| !url_address_allowed(&parsed, is_public_address)) {
        return Err(fail(ApiError::PrivateAddress));
    }
    let mut resp = external_http_client()
        .map_err(fail)?
        .get(url)
        .header(reqwest::header::ACCEPT, "application/octet-stream")
        .timeout(total_timeout)
        .send()
        .await
        .map_err(|e| fail(if caused_by_private_address(&e) { ApiError::PrivateAddress } else { ApiError::Request(e) }))?;
    if !resp.status().is_success() {
        return Err(fail(ApiError::from_response(resp.status().as_u16(), String::new())));
    }
    let limit_mb = (max_bytes / (1024 * 1024)).max(1) as usize;
    if resp.content_length().is_some_and(|len| len > max_bytes) {
        return Err(fail(ApiError::TooLarge { limit_mb }));
    }
    let mut file = std::fs::File::create(dest).map_err(|e| format!("cannot write {}: {e}", dest.display()))?;
    let mut written: u64 = 0;
    while let Some(chunk) = resp.chunk().await.map_err(|e| fail(ApiError::Interrupted(e)))? {
        written += chunk.len() as u64;
        if written > max_bytes {
            return Err(fail(ApiError::TooLarge { limit_mb }));
        }
        file.write_all(&chunk).map_err(|e| format!("cannot write {}: {e}", dest.display()))?;
    }
    file.sync_all().map_err(|e| format!("cannot write {}: {e}", dest.display()))?;
    Ok(written)
}

/// Reads a whole response body. A failure at this point can only be the
/// connection giving out mid-download — the status line already arrived.
async fn body_bytes(resp: reqwest::Response) -> Result<Vec<u8>, ApiError> {
    resp.bytes().await.map(|bytes| bytes.to_vec()).map_err(ApiError::Interrupted)
}

#[cfg(test)]
mod tests {
    use super::*;
    use wiremock::matchers::{body_json, method, path, query_param};
    use wiremock::{Mock, MockServer, ResponseTemplate};

    #[tokio::test]
    async fn login_succeeds_and_returns_token() {
        let server = MockServer::start().await;
        Mock::given(method("POST"))
            .and(path("/api/v4/users/login"))
            .respond_with(ResponseTemplate::new(200).insert_header("Token", "abc123").set_body_json(
                serde_json::json!({ "id": "u1", "username": "jdupont", "email": "v@example.com" }),
            ))
            .mount(&server)
            .await;

        let (token, user) = MattermostClient::login(&server.uri(), "jdupont", "hunter2")
            .await
            .expect("login should succeed against the mock server");

        assert_eq!(token, "abc123");
        assert_eq!(user.username, "jdupont");
    }

    /// An id from the server that would steer a request carrying the token
    /// to another route is refused before anything is sent.
    #[test]
    fn url_refuses_a_route_that_could_lead_elsewhere() {
        let client = MattermostClient::new("https://chat.example.com/");
        assert_eq!(
            client.url("/users/u1/posts/p1/reactions/+1").unwrap(),
            "https://chat.example.com/api/v4/users/u1/posts/p1/reactions/+1"
        );
        assert!(client.url("/emoji/x/image").is_ok());
        assert!(client.url("/reactions/e-mail_2").is_ok());
        assert!(client.url("/channels/c1/posts?since=17&per_page=30").is_ok(), "the query is not checked");
        for bad in ["/posts/../users/me", "/posts/%2e%2e", "/posts/a b", "/posts/x\\y", "/reactions/a:b", "/posts/x#y", "/files/x.exe"] {
            assert!(
                matches!(client.url(bad), Err(ApiError::UnsafeRoute(_))),
                "{bad:?} should be refused"
            );
        }
    }

    #[test]
    fn is_permanent_rejection_distinguishes_bad_messages_from_transient_failures() {
        let permanent = [400, 403, 404, 410, 413, 422];
        for status in permanent {
            let err = ApiError::Server { status, message: "x".into() };
            assert!(err.is_permanent_rejection(), "status {status} should be permanent");
        }

        let transient = [401, 408, 409, 429, 500, 502, 503, 504];
        for status in transient {
            let err = ApiError::Server { status, message: "x".into() };
            assert!(!err.is_permanent_rejection(), "status {status} should not be permanent");
        }

        assert!(!ApiError::MissingToken.is_permanent_rejection());
    }

    #[tokio::test]
    async fn login_fails_with_wrong_credentials() {
        let server = MockServer::start().await;
        Mock::given(method("POST"))
            .and(path("/api/v4/users/login"))
            .respond_with(ResponseTemplate::new(401).set_body_json(serde_json::json!({
                "id": "api.user.login.invalid_credentials_email_username",
                "message": "Enter a valid email or username and/or password."
            })))
            .mount(&server)
            .await;

        let err = MattermostClient::login(&server.uri(), "jdupont", "wrong")
            .await
            .expect_err("login with wrong credentials should fail");

        assert!(matches!(err, ApiError::Server { status: 401, .. }));
    }

    #[tokio::test]
    async fn channel_bookmarks_come_back_sorted_without_deleted_or_unreadable_ones() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/channels/c1/bookmarks"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!([
                { "id": "b2", "channel_id": "c1", "display_name": "Docs", "sort_order": 1, "type": "link",
                  "link_url": "https://example.com/docs", "emoji": "", "delete_at": 0, "image_url": null },
                { "id": "b1", "channel_id": "c1", "display_name": "Plan.pdf", "sort_order": 0, "type": "file",
                  "link_url": null, "emoji": "rocket", "delete_at": 0,
                  "file": { "id": "f1", "name": "Plan.pdf", "size": 2048, "extension": "pdf" } },
                { "id": "b3", "channel_id": "c1", "display_name": "Old", "sort_order": 2, "type": "link",
                  "link_url": "https://example.com/old", "delete_at": 1700000000000_i64 },
                { "display_name": "no ids at all" }
            ])))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let bookmarks = client.get_channel_bookmarks("c1").await.expect("bookmarks should parse");

        let ids: Vec<&str> = bookmarks.iter().map(|b| b.id.as_str()).collect();
        assert_eq!(ids, ["b1", "b2"], "sorted, deleted and unreadable ones left out");
        assert_eq!(bookmarks[0].kind, "file");
        assert_eq!(bookmarks[0].file.as_ref().map(|f| f.name.as_str()), Some("Plan.pdf"));
        assert_eq!(bookmarks[1].link_url, "https://example.com/docs");
    }

    #[tokio::test]
    async fn channel_files_are_searched_by_channel_and_come_back_newest_first() {
        let server = MockServer::start().await;
        Mock::given(method("POST"))
            .and(path("/api/v4/teams/t1/files/search"))
            .and(wiremock::matchers::body_partial_json(serde_json::json!({ "terms": "channel:c1", "page": 0, "per_page": 2 })))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!({
                "order": ["f1", "f2", "f3"],
                "file_infos": {
                    "f1": { "id": "f1", "user_id": "u1", "post_id": "p1", "channel_id": "c1", "create_at": 100,
                            "delete_at": 0, "name": "old.pdf", "extension": "pdf", "size": 10, "mime_type": "application/pdf" },
                    "f2": { "id": "f2", "user_id": "u2", "post_id": "p2", "channel_id": "c1", "create_at": 300,
                            "delete_at": 0, "name": "new.png", "extension": "png", "size": 20, "has_preview_image": true },
                    "f3": { "id": "f3", "user_id": "u2", "post_id": "p3", "channel_id": "other", "create_at": 200,
                            "delete_at": 0, "name": "elsewhere.txt" }
                },
                "next_file_info_id": "", "prev_file_info_id": ""
            })))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let (files, has_more) = client.search_channel_files("t1", "c1", 0, 2).await.expect("files should parse");

        let names: Vec<&str> = files.iter().map(|f| f.name.as_str()).collect();
        assert_eq!(names, ["new.png", "old.pdf"], "newest first, another channel's file left out");
        assert!(files[0].has_preview_image);
        assert!(has_more, "a full page may have a next one");
    }

    #[tokio::test]
    async fn a_channel_id_that_would_add_search_operators_is_refused() {
        let client = MattermostClient::new("http://127.0.0.1:9").with_token("abc123");
        let err = client.search_channel_files("t1", "c1 from:someone", 0, 20).await.expect_err("must refuse");
        assert!(matches!(err, ApiError::UnsafeRoute(_)), "got {err:?}");
    }

    #[tokio::test]
    async fn a_server_without_bookmarks_means_no_bookmarks() {
        for status in [404, 501] {
            let server = MockServer::start().await;
            Mock::given(method("GET"))
                .and(path("/api/v4/channels/c1/bookmarks"))
                .respond_with(ResponseTemplate::new(status).set_body_json(serde_json::json!({ "message": "nope" })))
                .mount(&server)
                .await;

            let client = MattermostClient::new(server.uri()).with_token("abc123");
            let bookmarks = client.get_channel_bookmarks("c1").await.expect("not an error");
            assert!(bookmarks.is_empty(), "status {status}");
        }
    }

    #[tokio::test]
    async fn get_teams_parses_the_real_response_shape() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/users/me/teams"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!([
                { "id": "t1", "name": "acme", "display_name": "Acme Corp", "type": "O", "extra_field_the_server_might_send": 42 }
            ])))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let teams = client.get_teams().await.expect("teams should parse");

        assert_eq!(teams.len(), 1);
        assert_eq!(teams[0].display_name, "Acme Corp");
    }

    #[tokio::test]
    async fn an_unreadable_success_response_names_the_endpoint() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/users/me/teams"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!([
                { "id": "t1", "name": "acme", "display_name": null }
            ])))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let err = client.get_teams().await.expect_err("a null display_name should not parse");

        assert!(matches!(&err, ApiError::UnexpectedResponse { path } if path == "/users/me/teams"), "got {err:?}");
        assert!(!err.is_permanent_rejection());
    }

    #[test]
    fn excerpt_around_points_at_the_parse_error() {
        let body = br#"{"a": 1,
"broken": null}"#;
        let err = serde_json::from_slice::<std::collections::HashMap<String, i64>>(body).unwrap_err();
        assert!(excerpt_around(body, err.line(), err.column()).contains("broken"));
    }

    #[tokio::test]
    async fn mark_channel_viewed_posts_the_expected_body() {
        let server = MockServer::start().await;
        Mock::given(method("POST"))
            .and(path("/api/v4/channels/members/me/view"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!({ "status": "OK" })))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        client
            .mark_channel_viewed("c1")
            .await
            .expect("marking a channel viewed should succeed");
    }

    #[tokio::test]
    async fn set_channel_muted_puts_the_expected_notify_prop() {
        let server = MockServer::start().await;
        Mock::given(method("PUT"))
            .and(path("/api/v4/channels/c1/members/u1/notify_props"))
            .and(wiremock::matchers::body_json(serde_json::json!({ "mark_unread": "mention" })))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!({ "mark_unread": "mention" })))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        client
            .set_channel_muted("u1", "c1", true)
            .await
            .expect("muting a channel should succeed");
    }

    #[tokio::test]
    async fn get_channel_members_returns_participant_user_ids() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/channels/gm1/members"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!([
                { "channel_id": "gm1", "user_id": "u1", "msg_count": 3 },
                { "channel_id": "gm1", "user_id": "u2", "msg_count": 0 },
                { "channel_id": "gm1", "user_id": "u3", "msg_count": 5 }
            ])))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let members = client.get_channel_members("gm1").await.expect("members should parse");

        assert_eq!(members.len(), 3);
        assert_eq!(members[0].user_id, "u1");
        assert_eq!(members[2].user_id, "u3");
    }

    #[tokio::test]
    async fn get_channel_members_reads_every_page() {
        let server = MockServer::start().await;
        let full_page: Vec<_> = (0..200).map(|i| serde_json::json!({ "user_id": format!("u{i}") })).collect();
        Mock::given(method("GET"))
            .and(path("/api/v4/channels/c1/members"))
            .and(query_param("page", "0"))
            .respond_with(ResponseTemplate::new(200).set_body_json(full_page))
            .mount(&server)
            .await;
        Mock::given(method("GET"))
            .and(path("/api/v4/channels/c1/members"))
            .and(query_param("page", "1"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!([{ "user_id": "last" }])))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let members = client.get_channel_members("c1").await.expect("members should parse");

        assert_eq!(members.len(), 201);
        assert_eq!(members[200].user_id, "last");
    }

    #[tokio::test]
    async fn search_users_posts_the_expected_body_and_parses_matches() {
        let server = MockServer::start().await;
        Mock::given(method("POST"))
            .and(path("/api/v4/users/search"))
            .and(wiremock::matchers::body_json(serde_json::json!({ "term": "vin", "in_channel_id": "c1" })))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!([
                { "id": "u1", "username": "jdupont", "nickname": "", "first_name": "Jean", "last_name": "Dupont" }
            ])))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let users = client.search_users("c1", "vin").await.expect("search should succeed");

        assert_eq!(users.len(), 1);
        assert_eq!(users[0].username, "jdupont");
    }

    #[tokio::test]
    async fn get_channel_members_for_team_parses_read_state() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/users/me/teams/t1/channels/members"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!([
                { "channel_id": "c1", "user_id": "u1", "msg_count": 7, "mention_count": 2 }
            ])))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let members = client
            .get_channel_members_for_team("t1")
            .await
            .expect("members should parse");

        assert_eq!(members.len(), 1);
        assert_eq!(members[0].channel_id, "c1");
        assert_eq!(members[0].msg_count, 7);
        // No notify_props sent at all — must default to "not muted", not fail to parse.
        assert!(!members[0].is_muted());
    }

    #[tokio::test]
    async fn get_channel_members_for_team_recognizes_a_muted_channel() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/users/me/teams/t1/channels/members"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!([
                { "channel_id": "c1", "user_id": "u1", "msg_count": 7, "mention_count": 2,
                  "notify_props": { "mark_unread": "mention" } },
                { "channel_id": "c2", "user_id": "u1", "msg_count": 3, "mention_count": 0,
                  "notify_props": { "mark_unread": "all" } }
            ])))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let members = client
            .get_channel_members_for_team("t1")
            .await
            .expect("members should parse");

        assert!(members[0].is_muted());
        assert!(!members[1].is_muted());
    }

    #[tokio::test]
    async fn get_posts_flattens_the_order_and_map_shape() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/channels/c1/posts"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!({
                "order": ["p2", "p1"],
                "posts": {
                    "p1": { "id": "p1", "channel_id": "c1", "user_id": "u1", "message": "first", "create_at": 1000 },
                    "p2": { "id": "p2", "channel_id": "c1", "user_id": "u1", "message": "second", "create_at": 2000 }
                }
            })))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let posts = client.get_posts("c1").await.expect("posts should parse");

        assert_eq!(posts.len(), 2);
        assert_eq!(posts[0].message, "second");
        assert_eq!(posts[1].message, "first");
    }

    #[tokio::test]
    async fn get_statuses_by_ids_resolves_presence() {
        let server = MockServer::start().await;
        Mock::given(method("POST"))
            .and(path("/api/v4/users/status/ids"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!([
                { "user_id": "u1", "status": "online" }
            ])))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let statuses = client
            .get_statuses_by_ids(&["u1".to_string()])
            .await
            .expect("statuses should resolve");

        assert_eq!(statuses.len(), 1);
        assert_eq!(statuses[0].status, "online");
    }

    #[tokio::test]
    async fn get_thread_returns_root_and_replies() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/posts/p1/thread"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!({
                "order": ["p1", "p2"],
                "posts": {
                    "p1": { "id": "p1", "channel_id": "c1", "user_id": "u1", "message": "root", "create_at": 1000, "reply_count": 1 },
                    "p2": { "id": "p2", "channel_id": "c1", "root_id": "p1", "user_id": "u2", "message": "reply", "create_at": 2000 }
                }
            })))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let posts = client.get_thread("p1").await.expect("thread should parse");

        assert_eq!(posts.len(), 2);
        assert_eq!(posts[0].reply_count, 1);
        assert_eq!(posts[1].root_id, "p1");
    }

    #[tokio::test]
    async fn get_posts_around_merges_before_after_and_the_anchor_in_order() {
        use wiremock::matchers::query_param;

        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/channels/c1/posts"))
            .and(query_param("before", "p2"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!({
                "order": ["p1"],
                "posts": { "p1": { "id": "p1", "channel_id": "c1", "user_id": "u1", "message": "before", "create_at": 1000 } }
            })))
            .mount(&server)
            .await;
        Mock::given(method("GET"))
            .and(path("/api/v4/channels/c1/posts"))
            .and(query_param("after", "p2"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!({
                "order": ["p3"],
                "posts": { "p3": { "id": "p3", "channel_id": "c1", "user_id": "u1", "message": "after", "create_at": 3000 } }
            })))
            .mount(&server)
            .await;
        Mock::given(method("GET"))
            .and(path("/api/v4/posts/p2"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!(
                { "id": "p2", "channel_id": "c1", "user_id": "u1", "message": "anchor", "create_at": 2000 }
            )))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let posts = client
            .get_posts_around("c1", "p2")
            .await
            .expect("posts around should merge");

        assert_eq!(posts.len(), 3);
        assert_eq!(posts.iter().map(|p| p.id.as_str()).collect::<Vec<_>>(), vec!["p1", "p2", "p3"]);
    }

    #[tokio::test]
    async fn get_users_by_ids_resolves_authors() {
        let server = MockServer::start().await;
        Mock::given(method("POST"))
            .and(path("/api/v4/users/ids"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!([
                { "id": "u1", "username": "jdupont", "nickname": "", "first_name": "Jean", "last_name": "Dupont" }
            ])))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let users = client
            .get_users_by_ids(&["u1".to_string()])
            .await
            .expect("users should resolve");

        assert_eq!(users.len(), 1);
        assert_eq!(users[0].display_name(), "Jean Dupont");
    }

    #[tokio::test]
    async fn get_users_by_ids_skips_the_call_when_empty() {
        // No mock registered: if this made a request, wiremock would panic
        // on the unexpected call, so an Ok([]) here proves it didn't.
        let server = MockServer::start().await;
        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let users = client.get_users_by_ids(&[]).await.expect("should short-circuit");
        assert!(users.is_empty());
    }

    #[tokio::test]
    async fn add_reaction_posts_the_expected_body() {
        let server = MockServer::start().await;
        Mock::given(method("POST"))
            .and(path("/api/v4/reactions"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!({
                "user_id": "u1", "post_id": "p1", "emoji_name": "+1"
            })))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        client
            .add_reaction("u1", "p1", "+1")
            .await
            .expect("adding a reaction should succeed");
    }

    #[tokio::test]
    async fn update_post_puts_the_expected_body_and_parses_the_response() {
        let server = MockServer::start().await;
        Mock::given(method("PUT"))
            .and(path("/api/v4/posts/p1"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!({
                "id": "p1", "channel_id": "c1", "user_id": "u1", "message": "edited", "create_at": 1000
            })))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let post = client.update_post("p1", "edited").await.expect("editing a post should succeed");

        assert_eq!(post.message, "edited");
    }

    #[tokio::test]
    async fn delete_post_calls_the_expected_route() {
        let server = MockServer::start().await;
        Mock::given(method("DELETE"))
            .and(path("/api/v4/posts/p1"))
            .respond_with(ResponseTemplate::new(200))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        client.delete_post("p1").await.expect("deleting a post should succeed");
    }

    #[tokio::test]
    async fn remove_reaction_calls_the_expected_delete_route() {
        let server = MockServer::start().await;
        Mock::given(method("DELETE"))
            .and(path("/api/v4/users/u1/posts/p1/reactions/+1"))
            .respond_with(ResponseTemplate::new(200))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        client
            .remove_reaction("u1", "p1", "+1")
            .await
            .expect("removing a reaction should succeed");
    }

    #[tokio::test]
    async fn get_custom_emoji_list_parses_the_real_response_shape() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/emoji"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!([
                { "id": "e1", "name": "party-parrot", "creator_id": "u1" }
            ])))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let emoji = client.get_custom_emoji_list().await.expect("emoji list should parse");

        assert_eq!(emoji.len(), 1);
        assert_eq!(emoji[0].name, "party-parrot");
    }

    /// A server can hold more custom emoji than one page returns. Anything
    /// missing from this list can't be drawn in a message at all — it shows
    /// as the raw ":name:" — so the walk has to keep going past a full page.
    #[tokio::test]
    async fn get_custom_emoji_list_walks_past_a_full_page() {
        use wiremock::matchers::query_param;

        let full_page: Vec<_> = (0..200)
            .map(|i| serde_json::json!({ "id": format!("e{i}"), "name": format!("a{i}"), "creator_id": "u1" }))
            .collect();

        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/emoji"))
            .and(query_param("page", "0"))
            .respond_with(ResponseTemplate::new(200).set_body_json(full_page))
            .mount(&server)
            .await;
        Mock::given(method("GET"))
            .and(path("/api/v4/emoji"))
            .and(query_param("page", "1"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!([
                { "id": "z1", "name": "zebra", "creator_id": "u1" }
            ])))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let emoji = client.get_custom_emoji_list().await.expect("emoji list should parse");

        assert_eq!(emoji.len(), 201);
        assert_eq!(emoji[200].name, "zebra");
    }

    #[tokio::test]
    async fn get_emoji_image_returns_raw_bytes() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/emoji/e1/image"))
            .respond_with(ResponseTemplate::new(200).set_body_bytes(vec![0x89, 0x50, 0x4E, 0x47]))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let bytes = client.get_emoji_image("e1").await.expect("image bytes should download");

        assert_eq!(bytes, vec![0x89, 0x50, 0x4E, 0x47]);
    }

    #[tokio::test]
    async fn get_user_avatar_returns_raw_bytes() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/users/u1/image"))
            .respond_with(ResponseTemplate::new(200).set_body_bytes(vec![0x89, 0x50, 0x4E, 0x47]))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let bytes = client.get_user_avatar("u1").await.expect("avatar bytes should download");

        assert_eq!(bytes, vec![0x89, 0x50, 0x4E, 0x47]);
    }

    #[tokio::test]
    async fn get_favorite_channel_ids_filters_out_unfavorited_preferences() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/users/u1/preferences/favorite_channel"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!([
                { "user_id": "u1", "category": "favorite_channel", "name": "c1", "value": "true" },
                { "user_id": "u1", "category": "favorite_channel", "name": "c2", "value": "false" }
            ])))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let ids = client.get_favorite_channel_ids("u1").await.expect("favorites should parse");

        assert_eq!(ids, vec!["c1".to_string()]);
    }

    #[tokio::test]
    async fn set_favorite_channel_puts_the_expected_preference() {
        let server = MockServer::start().await;
        Mock::given(method("PUT"))
            .and(path("/api/v4/users/u1/preferences"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!([
                { "user_id": "u1", "category": "favorite_channel", "name": "c1", "value": "true" }
            ])))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        client
            .set_favorite_channel("u1", "c1", true)
            .await
            .expect("favoriting a channel should succeed");
    }

    #[tokio::test]
    async fn get_channel_aliases_reads_names_and_skips_blank_ones() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/users/u1/preferences/almatter_channel_alias"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!([
                { "user_id": "u1", "category": "almatter_channel_alias", "name": "c1", "value": "Projet Dupont" },
                { "user_id": "u1", "category": "almatter_channel_alias", "name": "c2", "value": " " }
            ])))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let aliases = client.get_channel_aliases("u1").await.expect("aliases should parse");

        assert_eq!(aliases, vec![("c1".to_string(), "Projet Dupont".to_string())]);
    }

    #[tokio::test]
    async fn get_channel_aliases_treats_an_empty_category_as_no_names() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/users/u1/preferences/almatter_channel_alias"))
            .respond_with(ResponseTemplate::new(404).set_body_json(serde_json::json!({
                "id": "api.preference.preferences_category.get.app_error",
                "message": "Unable to find preferences for this category."
            })))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let aliases = client.get_channel_aliases("u1").await.expect("a 404 should read as empty");

        assert!(aliases.is_empty());
    }

    #[tokio::test]
    async fn set_channel_alias_puts_a_name_and_deletes_a_blank_one() {
        let server = MockServer::start().await;
        Mock::given(method("PUT"))
            .and(path("/api/v4/users/u1/preferences"))
            .and(body_json(serde_json::json!([
                { "user_id": "u1", "category": "almatter_channel_alias", "name": "c1", "value": "Projet Dupont" }
            ])))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!({ "status": "OK" })))
            .expect(1)
            .mount(&server)
            .await;
        Mock::given(method("POST"))
            .and(path("/api/v4/users/u1/preferences/delete"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!({ "status": "OK" })))
            .expect(1)
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        client
            .set_channel_alias("u1", "c1", "Projet Dupont")
            .await
            .expect("naming a channel should succeed");
        client
            .set_channel_alias("u1", "c1", "")
            .await
            .expect("clearing a name should succeed");
    }

    #[tokio::test]
    async fn set_status_puts_the_expected_body() {
        let server = MockServer::start().await;
        Mock::given(method("PUT"))
            .and(path("/api/v4/users/u1/status"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!(
                { "user_id": "u1", "status": "away" }
            )))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        client
            .set_status("u1", "away")
            .await
            .expect("setting status should succeed");
    }

    #[tokio::test]
    async fn patch_my_names_sends_only_the_fields_given() {
        let server = MockServer::start().await;
        Mock::given(method("PUT"))
            .and(path("/api/v4/users/u1/patch"))
            .and(body_json(serde_json::json!({ "nickname": "Vince" })))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!(
                { "id": "u1", "username": "vh", "nickname": "Vince", "first_name": "Vincent", "last_name": "H" }
            )))
            .expect(1)
            .mount(&server)
            .await;

        let user = MattermostClient::new(server.uri())
            .with_token("abc123")
            .patch_my_names("u1", None, None, Some("Vince"))
            .await
            .expect("the patch should succeed");
        assert_eq!(user.display_name(), "Vince");
    }

    #[tokio::test]
    async fn get_my_profile_reads_the_directory_locks() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/users/me"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!(
                { "id": "u1", "username": "vh", "first_name": "V", "last_name": "H", "nickname": "", "auth_service": "ldap" }
            )))
            .mount(&server)
            .await;
        Mock::given(method("GET"))
            .and(path("/api/v4/config/client"))
            .and(query_param("format", "old"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!({
                "LdapFirstNameAttributeSet": "true", "LdapLastNameAttributeSet": "true", "LdapNicknameAttributeSet": "false"
            })))
            .mount(&server)
            .await;

        let profile = MattermostClient::new(server.uri()).with_token("abc123").get_my_profile().await.unwrap();
        assert_eq!(profile.user.username, "vh");
        assert!(profile.first_name_locked && profile.last_name_locked && !profile.nickname_locked);
    }

    #[tokio::test]
    async fn get_my_profile_leaves_fields_open_when_settings_are_unreadable() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/users/me"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!(
                { "id": "u1", "username": "vh", "auth_service": "" }
            )))
            .mount(&server)
            .await;
        Mock::given(method("GET"))
            .and(path("/api/v4/config/client"))
            .respond_with(ResponseTemplate::new(500).set_body_json(serde_json::json!({ "message": "boom" })))
            .mount(&server)
            .await;

        let profile = MattermostClient::new(server.uri()).with_token("abc123").get_my_profile().await.unwrap();
        assert!(!profile.first_name_locked && !profile.last_name_locked && !profile.nickname_locked);
    }

    #[test]
    fn profile_locks_follow_the_sign_in_method() {
        let user = || AuthenticatedUser {
            id: "u1".into(),
            username: "vh".into(),
            email: String::new(),
            nickname: String::new(),
            first_name: String::new(),
            last_name: String::new(),
        };
        let config = serde_json::json!({
            "LdapFirstNameAttributeSet": "true", "LdapLastNameAttributeSet": "true", "LdapNicknameAttributeSet": "true",
            "SamlFirstNameAttributeSet": "false", "SamlLastNameAttributeSet": "true", "SamlNicknameAttributeSet": "false",
        });
        let locks = |service: &str| {
            let p = profile_locks(user(), service, &config);
            (p.first_name_locked, p.last_name_locked, p.nickname_locked)
        };
        assert_eq!(locks(""), (false, false, false));
        assert_eq!(locks("email"), (false, false, false));
        assert_eq!(locks("ldap"), (true, true, true));
        assert_eq!(locks("saml"), (false, true, false));
        assert_eq!(locks("gitlab"), (true, true, false));
        assert_eq!(locks("office365"), (true, true, false));
    }

    #[test]
    fn checked_profile_name_trims_and_refuses_what_hides_in_a_name() {
        assert_eq!(checked_profile_name("nickname", "  Vince ").unwrap(), "Vince");
        assert_eq!(checked_profile_name("nickname", "").unwrap(), "");
        assert_eq!(checked_profile_name("first name", "Élodie-Anaïs").unwrap(), "Élodie-Anaïs");
        assert!(checked_profile_name("nickname", &"é".repeat(PROFILE_NAME_MAX_CHARS)).is_ok());
        assert!(checked_profile_name("nickname", &"é".repeat(PROFILE_NAME_MAX_CHARS + 1)).is_err());
        for hidden in [0x202E_u32, 0x200B, 0x2066, 0xFEFF, 0x07, 0x0A] {
            let name = format!("ab{}cd", char::from_u32(hidden).unwrap());
            assert!(checked_profile_name("nickname", &name).is_err(), "U+{hidden:04X} should be refused");
        }
    }

    #[tokio::test]
    async fn create_post_sends_the_expected_body_and_parses_the_response() {
        let server = MockServer::start().await;
        Mock::given(method("POST"))
            .and(path("/api/v4/posts"))
            .respond_with(ResponseTemplate::new(201).set_body_json(serde_json::json!({
                "id": "p1", "channel_id": "c1", "user_id": "u1", "message": "hi", "create_at": 1000
            })))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let post = client
            .create_post("c1", "hi", None, &[], "local-1")
            .await
            .expect("creating a post should succeed");

        assert_eq!(post.id, "p1");
        assert_eq!(post.message, "hi");
    }

    #[tokio::test]
    async fn create_post_includes_file_ids_only_when_given() {
        let server = MockServer::start().await;
        Mock::given(method("POST"))
            .and(path("/api/v4/posts"))
            .and(wiremock::matchers::body_json(serde_json::json!({
                "channel_id": "c1", "message": "hi", "root_id": "", "file_ids": ["f1", "f2"],
                "props": { "almatter_local_id": "local-1" }
            })))
            .respond_with(ResponseTemplate::new(201).set_body_json(serde_json::json!({
                "id": "p1", "channel_id": "c1", "user_id": "u1", "message": "hi", "create_at": 1000
            })))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        client
            .create_post("c1", "hi", None, &["f1".to_string(), "f2".to_string()], "local-1")
            .await
            .expect("creating a post with attachments should succeed");
    }

    #[tokio::test]
    async fn upload_file_returns_the_first_file_infos_entry() {
        let server = MockServer::start().await;
        Mock::given(method("POST"))
            .and(path("/api/v4/files"))
            .respond_with(ResponseTemplate::new(201).set_body_json(serde_json::json!({
                "file_infos": [{ "id": "f1", "name": "cat.png", "size": 42 }],
                "client_ids": []
            })))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let file = client
            .upload_file("c1", "cat.png", vec![1, 2, 3], None)
            .await
            .expect("upload should succeed");

        assert_eq!(file.id, "f1");
        assert_eq!(file.name, "cat.png");
        assert_eq!(file.size, 42);
    }

    #[tokio::test]
    async fn upload_with_progress_sends_the_whole_file_and_counts_every_byte() {
        let server = MockServer::start().await;
        Mock::given(method("POST"))
            .and(path("/api/v4/files"))
            .respond_with(ResponseTemplate::new(201).set_body_json(serde_json::json!({
                "file_infos": [{ "id": "f1", "name": "big.bin", "size": 1 }],
                "client_ids": []
            })))
            .mount(&server)
            .await;

        // Several chunks and a partial last one, with a pattern that would
        // show a chunk sent twice or out of order.
        let bytes: Vec<u8> = (0..(UPLOAD_CHUNK * 3 + 1234)).map(|i| (i % 251) as u8).collect();
        let sent = Arc::new(std::sync::atomic::AtomicU64::new(0));
        let client = MattermostClient::new(server.uri()).with_token("abc123");
        client
            .upload_file("c1", "big.bin", bytes.clone(), Some(Arc::clone(&sent)))
            .await
            .expect("upload should succeed");

        assert_eq!(sent.load(std::sync::atomic::Ordering::Relaxed), bytes.len() as u64);
        let requests = server.received_requests().await.expect("requests recorded");
        let body = &requests[0].body;
        assert!(body.windows(bytes.len()).any(|w| w == bytes.as_slice()), "the file must arrive whole and in order");
        let length: usize = requests[0].headers.get("content-length").expect("a known length").to_str().unwrap().parse().unwrap();
        assert_eq!(length, body.len());
    }

    #[tokio::test]
    async fn get_file_bytes_returns_raw_bytes() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/files/f1"))
            .respond_with(ResponseTemplate::new(200).set_body_bytes(vec![0x25, 0x50, 0x44, 0x46]))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let bytes = client.get_file_bytes("f1").await.expect("file bytes should download");

        assert_eq!(bytes, vec![0x25, 0x50, 0x44, 0x46]);
    }

    #[tokio::test]
    async fn get_file_preview_asks_for_the_preview_not_the_file() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/files/f1/preview"))
            .respond_with(ResponseTemplate::new(200).set_body_bytes(vec![0xFF, 0xD8, 0xFF]))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let bytes = client.get_file_preview("f1").await.expect("preview bytes should download");

        assert_eq!(bytes, vec![0xFF, 0xD8, 0xFF]);
    }

    #[tokio::test]
    async fn create_direct_channel_posts_both_user_ids_and_parses_the_channel() {
        let server = MockServer::start().await;
        Mock::given(method("POST"))
            .and(path("/api/v4/channels/direct"))
            .and(wiremock::matchers::body_json(serde_json::json!(["u1", "u2"])))
            .respond_with(ResponseTemplate::new(201).set_body_json(serde_json::json!({
                "id": "dm1", "team_id": "", "name": "u1__u2", "display_name": "", "type": "D"
            })))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let channel = client
            .create_direct_channel("u1", "u2")
            .await
            .expect("opening a direct channel should succeed");

        assert_eq!(channel.id, "dm1");
        assert_eq!(channel.channel_type, crate::models::ChannelType::Direct);
    }

    #[tokio::test]
    async fn fetch_external_bytes_downloads_from_an_arbitrary_url_without_a_token() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/img.png"))
            .respond_with(ResponseTemplate::new(200).set_body_bytes(vec![0x89, 0x50, 0x4e, 0x47]))
            .mount(&server)
            .await;

        let bytes = fetch_from_test_server(&format!("{}/img.png", server.uri()))
            .await
            .expect("external bytes should download");

        assert_eq!(bytes, vec![0x89, 0x50, 0x4e, 0x47]);
    }

    #[tokio::test]
    async fn get_post_fetches_a_single_post() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/posts/p1"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!(
                { "id": "p1", "channel_id": "c1", "user_id": "u1", "message": "hi", "create_at": 1000 }
            )))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("abc123");
        let post = client.get_post("p1").await.expect("post should fetch");

        assert_eq!(post.message, "hi");
    }

    /// A 401 on a call made with the session token means the token is dead —
    /// but a 401 from `login` is just a wrong password, and keeps the server's
    /// own explanation. The two must not be mixed up: one sends the user back
    /// to the sign-in screen, the other must not.
    #[tokio::test]
    async fn a_refused_session_token_is_told_apart_from_a_failed_login() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/users/me/teams"))
            .respond_with(ResponseTemplate::new(401).set_body_json(serde_json::json!({
                "id": "api.context.session_expired.app_error",
                "message": "Invalid or expired session, please login again."
            })))
            .mount(&server)
            .await;
        Mock::given(method("DELETE"))
            .and(path("/api/v4/posts/p1"))
            .respond_with(ResponseTemplate::new(401))
            .mount(&server)
            .await;

        let client = MattermostClient::new(server.uri()).with_token("stale");
        let err = client.get_teams().await.expect_err("a refused token must fail");
        assert!(matches!(err, ApiError::SessionExpired), "got {err:?}");
        assert!(!err.is_permanent_rejection(), "queued messages must survive until the next sign-in");
        assert_eq!(err.to_string(), "Your session has expired. Please sign in again.");

        let err = client.delete_post("p1").await.expect_err("the other request kinds map it too");
        assert!(matches!(err, ApiError::SessionExpired), "got {err:?}");
    }

    /// What a link preview's picture is fetched with: an honest User-Agent —
    /// Wikimedia and others answer 403 to a request that has none.
    #[tokio::test]
    async fn requests_identify_the_app_with_a_user_agent() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/thumb.png"))
            .and(wiremock::matchers::header_regex("user-agent", r"^Almatter/\d+\.\d+\.\d+ "))
            .respond_with(ResponseTemplate::new(200).set_body_bytes(vec![1, 2, 3]))
            .expect(1)
            .mount(&server)
            .await;
        Mock::given(method("GET"))
            .and(path("/api/v4/users/me/teams"))
            .and(wiremock::matchers::header_regex("user-agent", r"^Almatter/"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!([])))
            .expect(1)
            .mount(&server)
            .await;

        let bytes = fetch_from_test_server(&format!("{}/thumb.png", server.uri()))
            .await
            .expect("a request with the User-Agent must be answered");
        assert_eq!(bytes, vec![1, 2, 3]);
        MattermostClient::new(server.uri()).with_token("t").get_teams().await.unwrap();
    }

    /// The link's page decides what its picture weighs, and the whole body
    /// ends up in memory — so past a limit, it is refused, whether or not
    /// the server was honest about the length up front.
    #[tokio::test]
    async fn an_oversized_external_picture_is_refused() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/huge.png"))
            .respond_with(ResponseTemplate::new(200).set_body_bytes(vec![0u8; MAX_EXTERNAL_BYTES + 1]))
            .mount(&server)
            .await;
        Mock::given(method("GET"))
            .and(path("/exactly-at-the-limit.png"))
            .respond_with(ResponseTemplate::new(200).set_body_bytes(vec![0u8; MAX_EXTERNAL_BYTES]))
            .mount(&server)
            .await;

        let err = fetch_from_test_server(&format!("{}/huge.png", server.uri()))
            .await
            .expect_err("a picture over the limit must not be downloaded");
        assert!(matches!(err, ApiError::TooLarge { .. }), "got {err:?}");

        let bytes = fetch_from_test_server(&format!("{}/exactly-at-the-limit.png", server.uri()))
            .await
            .expect("one exactly at the limit is fine");
        assert_eq!(bytes.len(), MAX_EXTERNAL_BYTES);
    }

    /// A stranger's server answering with an error keeps its status, and its
    /// (possibly enormous) error page is never read.
    #[tokio::test]
    async fn an_external_error_keeps_its_status_without_reading_the_page() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/blocked.png"))
            .respond_with(ResponseTemplate::new(403).set_body_string("<html>go away</html>"))
            .mount(&server)
            .await;

        let err = fetch_from_test_server(&format!("{}/blocked.png", server.uri()))
            .await
            .expect_err("a 403 is a failure");
        assert!(matches!(err, ApiError::Server { status: 403, .. }), "got {err:?}");
    }

    #[tokio::test]
    async fn logout_ends_the_session_on_the_server() {
        let server = MockServer::start().await;
        Mock::given(method("POST"))
            .and(path("/api/v4/users/logout"))
            .and(wiremock::matchers::header("authorization", "Bearer live"))
            .respond_with(ResponseTemplate::new(200).set_body_json(serde_json::json!({ "status": "OK" })))
            .expect(1)
            .mount(&server)
            .await;
        Mock::given(method("POST"))
            .and(path("/api/v4/users/logout"))
            .and(wiremock::matchers::header("authorization", "Bearer dead"))
            .respond_with(ResponseTemplate::new(401))
            .mount(&server)
            .await;
        Mock::given(method("POST"))
            .and(path("/api/v4/users/logout"))
            .and(wiremock::matchers::header("authorization", "Bearer unlucky"))
            .respond_with(ResponseTemplate::new(503))
            .mount(&server)
            .await;

        MattermostClient::new(server.uri()).with_token("live").logout().await.expect("a live session ends");
        // Already refused: ended all the same, and not reported as an expired session.
        MattermostClient::new(server.uri()).with_token("dead").logout().await.expect("a dead token is as good as ended");
        let err = MattermostClient::new(server.uri()).with_token("unlucky").logout().await.expect_err("a server error is one");
        assert!(matches!(err, ApiError::Server { status: 503, .. }), "got {err:?}");
    }

    /// The mock server listens on this computer, which the real rule refuses:
    /// the download tests above go through a client that allows any address.
    async fn fetch_from_test_server(url: &str) -> Result<Vec<u8>, ApiError> {
        let client = external_client_reaching(|_| true).expect("test client should build");
        fetch_external(&client, |_| true, url).await
    }

    #[test]
    fn only_internet_addresses_count_as_public() {
        for public in ["93.184.216.34", "8.8.8.8", "2606:4700::1111", "64:ff9b::808:808", "2002:808:808::1"] {
            assert!(is_public_address(public.parse().unwrap()), "{public} is on the Internet");
        }
        for local in [
            "127.0.0.1", "127.8.9.10", "0.0.0.0", "10.1.2.3", "172.16.0.1", "172.31.255.255", "192.168.1.1",
            "169.254.169.254", "100.64.0.1", "100.127.255.254", "192.0.0.1", "198.18.0.1", "224.0.0.1",
            "255.255.255.255", "::1", "::", "fd12:3456::1", "fe80::1", "fec0::1", "ff02::1",
            "::ffff:192.168.1.1", "::ffff:127.0.0.1", "64:ff9b::a00:1", "2002:c0a8:101::1", "::127.0.0.1",
        ] {
            assert!(!is_public_address(local.parse().unwrap()), "{local} is not on the Internet");
        }
        // Next door to the private ranges, but public.
        for edge in ["172.32.0.1", "100.128.0.1", "11.0.0.1", "192.169.0.1"] {
            assert!(is_public_address(edge.parse().unwrap()), "{edge} is on the Internet");
        }
    }

    /// The real rule, against a picture on this computer: refused before a
    /// single request goes out — written as an address, or as a name that
    /// resolves to one.
    #[tokio::test]
    async fn a_picture_on_this_computer_or_its_network_is_never_requested() {
        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .respond_with(ResponseTemplate::new(200).set_body_bytes(vec![1, 2, 3]))
            .expect(0)
            .mount(&server)
            .await;
        let port = server.address().port();

        for url in [
            format!("http://127.0.0.1:{port}/img.png"),
            format!("http://localhost:{port}/img.png"),
            format!("http://[::1]:{port}/img.png"),
            "http://192.168.1.1/admin.png".to_string(),
            "http://169.254.169.254/latest/meta-data".to_string(),
        ] {
            let err = fetch_external_bytes(&url).await.expect_err("must be refused");
            assert!(matches!(err, ApiError::PrivateAddress), "{url}: got {err:?}");
        }
    }

    /// A public page can redirect its picture to a local address: every hop
    /// is checked, not only the first.
    #[tokio::test]
    async fn a_redirect_to_a_refused_address_is_not_followed() {
        let server = MockServer::start().await;
        let port = server.address().port();
        Mock::given(method("GET"))
            .and(path("/img.png"))
            .respond_with(ResponseTemplate::new(302).insert_header("Location", format!("http://127.0.0.2:{port}/inside.png")))
            .mount(&server)
            .await;

        // 127.0.0.1 plays the public website here, 127.0.0.2 the local network.
        fn only_the_mock(address: IpAddr) -> bool {
            address == IpAddr::V4(Ipv4Addr::LOCALHOST)
        }
        let client = external_client_reaching(only_the_mock).expect("test client should build");
        let err = fetch_external(&client, only_the_mock, &format!("http://127.0.0.1:{port}/img.png"))
            .await
            .expect_err("the redirect must be refused");
        assert!(matches!(err, ApiError::PrivateAddress), "got {err:?}");
    }

    /// Hits a real, live third-party Mattermost server — not run by default.
    /// `cargo test -- --ignored` to confirm real-world reachability and that
    /// a genuine 401 from a real server round-trips through `ApiError`.
    #[tokio::test]
    #[ignore]
    async fn real_server_is_reachable_and_rejects_bad_login() {
        let client = MattermostClient::new("https://community.mattermost.com");
        assert!(client.ping().await.expect("real server should answer ping"));

        let err = MattermostClient::login(
            "https://community.mattermost.com",
            "almatter-verification-nonexistent-user",
            "definitely-wrong-password-123!",
        )
        .await
        .expect_err("bogus credentials should be rejected");

        assert!(matches!(err, ApiError::Server { status: 401, .. }), "got {err:?}");
    }

    /// Whichever TLS stack this system builds with (native-tls on Windows,
    /// rustls on Linux), a certificate the system doesn't trust stops the
    /// connection, for the API, external fetches and the WebSocket alike.
    /// badssl.com keeps hosts with each kind of broken certificate.
    #[tokio::test]
    #[ignore = "reaches badssl.com"]
    async fn untrusted_certificates_are_refused() {
        for host in ["expired.badssl.com", "self-signed.badssl.com", "wrong.host.badssl.com", "untrusted-root.badssl.com"] {
            let url = format!("https://{host}/");
            assert!(MattermostClient::new(&url).ping().await.is_err(), "API client accepted {host}");
            assert!(fetch_external_document(&url, "text/html", 64 * 1024).await.is_err(), "external client accepted {host}");
            // No WebSocket is served there, so even past TLS this fails —
            // but with the server's HTTP answer. Refused at TLS, there is no
            // answer at all (native-tls reports Error::Tls, rustls an
            // InvalidData I/O error naming the certificate).
            let ws = tokio_tungstenite::connect_async(format!("wss://{host}/")).await;
            assert!(ws.is_err() && !matches!(ws, Err(tokio_tungstenite::tungstenite::Error::Http(_))), "WebSocket got past TLS with {host}: {ws:?}");
        }
        // The control: a sound certificate gets past TLS, to the HTTP answer.
        let ws = tokio_tungstenite::connect_async("wss://badssl.com/").await;
        assert!(matches!(ws, Err(tokio_tungstenite::tungstenite::Error::Http(_))), "{ws:?}");
        assert!(fetch_external_document("https://badssl.com/", "text/html", 256 * 1024).await.is_ok());
    }
}
