use std::collections::HashMap;
use std::sync::atomic::{AtomicBool, AtomicI64, AtomicU64, Ordering};
use std::sync::Mutex;
use std::time::Duration;

use futures_util::{SinkExt, StreamExt};
use serde::Deserialize;
use serde_json::json;
use thiserror::Error;
use tokio::sync::mpsc;
use tokio_tungstenite::tungstenite::Message;

use crate::api::MattermostClient;
use crate::account::Account;
use crate::models::{Channel, ChannelType, Post};

#[derive(Debug, Error)]
pub enum WsError {
    #[error("websocket connection failed: {0}")]
    Connect(#[from] tokio_tungstenite::tungstenite::Error),
}

fn websocket_url(base_url: &str) -> String {
    let url = base_url.trim_end_matches('/');
    let url = url.replacen("https://", "wss://", 1);
    let url = url.replacen("http://", "ws://", 1);
    format!("{url}/api/v4/websocket")
}

/// The subset of a Mattermost WebSocket event this app currently acts on.
/// `data.post` and `data.mentions` are each themselves a JSON-encoded
/// *string*, not a nested value — that's how the server sends them.
#[derive(Deserialize)]
struct EventEnvelope {
    event: Option<String>,
    data: Option<EventData>,
    /// Only `typing` events carry the channel here rather than in `data` —
    /// a wire-format quirk of that one event type.
    broadcast: Option<Broadcast>,
}

#[derive(Deserialize)]
struct EventData {
    post: Option<String>,
    /// Set on reaction_added / reaction_removed: the reaction itself,
    /// JSON-encoded. It carries the post id, so applying it needs no extra
    /// round trip to fetch the message.
    reaction: Option<String>,
    /// Present only when this post mentions someone — a JSON-encoded array
    /// of the mentioned users' ids.
    mentions: Option<String>,
    /// Set on a `typing` event: who's typing. Absent (not this user's own
    /// typing being echoed back) on every other event type this app reads.
    user_id: Option<String>,
    /// Set on `channel_viewed`: the channel this user just read, possibly
    /// on another device (the phone, the web app).
    channel_id: Option<String>,
    /// Set on `multiple_channels_viewed`, the newer servers' batched form
    /// of `channel_viewed`: channel id → when it was viewed.
    channel_times: Option<HashMap<String, i64>>,
    /// Set on `post_unread`, when this user marks a channel unread from a
    /// message on another device: the read state the server now holds.
    msg_count: Option<i64>,
    mention_count: Option<i64>,
    /// Set on `status_change` (with `user_id`): someone's new status.
    status: Option<String>,
    /// Set on `channel_updated`: the channel as it now stands — renamed, a
    /// new header. The server sends it JSON-encoded inside a string, like
    /// `post`; `embedded` also takes a plain object.
    channel: Option<serde_json::Value>,
    /// Set on `update_team`: the team as it now stands, same encoding.
    team: Option<serde_json::Value>,
}

/// Reads a payload field that the server sends as JSON inside a string
/// (`"channel": "{\"id\":…}"`), or as a plain object should a server ever
/// send it that way. None when it is neither or does not fit `T`.
fn embedded<T: serde::de::DeserializeOwned>(value: &serde_json::Value) -> Option<T> {
    match value {
        serde_json::Value::String(json) => serde_json::from_str(json).ok(),
        other => serde_json::from_value(other.clone()).ok(),
    }
}

#[derive(Deserialize)]
struct Broadcast {
    channel_id: Option<String>,
}

/// One `reaction_added`/`reaction_removed` payload.
#[derive(Deserialize)]
struct ReactionEvent {
    post_id: String,
    user_id: String,
    emoji_name: String,
}

/// One account's live connection: whether it runs, the queues the UI
/// drains, the counters it compares from one poll to the next. Each saved
/// server has its own (see `crate::account`); until several servers could
/// be saved, these were process-wide statics.
#[derive(Default)]
pub(crate) struct Live {
    /// Whether the reconnect loop is running: `start` is a no-op while it is.
    started: AtomicBool,
    /// Set by `stop` so the reconnect loop can tell a deliberate shutdown
    /// (logout) from a connection that merely dropped — one must stay down,
    /// the other must come back.
    shutdown: AtomicBool,
    /// Bumped by every `start`. A reconnect loop carries the generation it
    /// was born with and retires the moment a newer one exists. `shutdown`
    /// alone is not enough: logging out during a backoff sleep, then straight
    /// back in, clears it before the sleeping loop wakes — it would reconnect
    /// under the old token alongside the new loop, and every live message
    /// would be handled (and notified) twice.
    generation: AtomicU64,
    /// How many times a reconnection has finished catching up on what it
    /// missed — see `resync_count`.
    resyncs: AtomicU64,
    /// Statuses the server announced live since the app last asked: user id
    /// → newest status. Kept in memory only, like every presence value (a
    /// stale one read back later would mislead), and drained on each poll
    /// tick.
    status_changes: Mutex<Option<HashMap<String, String>>>,
    /// Teams the server announced as changed (renamed) since the app last
    /// asked, newest per team. Drained on each poll tick with the statuses:
    /// the app reads the team's name only when it loads the channel list, so
    /// without this a renamed team kept its old name until the next start.
    team_updates: Mutex<Option<HashMap<String, crate::models::Team>>>,
    /// How many times the live connection has come up in this run — see
    /// `connection_count`.
    connections: AtomicU64,
    /// When (Unix ms, this machine's clock) the live connection last came up.
    connected_at_ms: AtomicI64,
    /// When this account first asked when messages started coming live,
    /// before any connection — see `live_since_ms`.
    run_started_ms: std::sync::OnceLock<i64>,
    /// The live connection's outbound half — `None` until `run` has
    /// connected (or after it's dropped), so `send_typing` before login/while
    /// offline is just a harmless no-op rather than something callers need to
    /// guard against.
    sender: Mutex<Option<mpsc::UnboundedSender<String>>>,
    /// Tells the current connection's task to shut itself down — `stop`'s
    /// way of reaching into `run`'s select loop from outside it. `None` when
    /// there's nothing running (mirrors `sender`).
    stop: Mutex<Option<mpsc::UnboundedSender<()>>>,
    /// Channels whose fetch is running, or failed at the given time. Keeps a
    /// burst of messages from starting the same fetch several times, and a
    /// channel the server won't hand over (403, archived) from being asked
    /// for again on every one of its messages.
    new_channel_fetches: Mutex<Option<HashMap<String, Option<std::time::Instant>>>>,
}

/// How long to wait before the first reconnect attempt, and the ceiling the
/// backoff climbs to. A laptop waking up or a Wi-Fi change should recover in
/// about a second; a server that is genuinely down should not be hammered.
const RECONNECT_MIN: Duration = Duration::from_secs(1);
const RECONNECT_MAX: Duration = Duration::from_secs(60);

/// How long a connection has to have stayed up for its dropping to count as
/// "it was working, and something happened" rather than "the server takes us
/// and hangs up". A server refusing the session token (revoked, expired)
/// accepts the socket, reads the authentication challenge and closes it: the
/// connection *opens*, so that alone proves nothing about the credentials.
const HEALTHY_CONNECTION: Duration = Duration::from_secs(20);

/// The delay before reconnecting after a connection that opened and then
/// ended. Restarts from the short delay only when it had lived long enough to
/// have been a real one; otherwise the backoff carries on climbing. Resetting
/// it every time made a refused token reconnect once a second for as long as
/// the app stayed open — each attempt with its own round of channel requests,
/// all refused as well.
fn backoff_after_drop(current: Duration, lived: Duration) -> Duration {
    if lived >= HEALTHY_CONNECTION {
        RECONNECT_MIN
    } else {
        current
    }
}

/// Mattermost's own clients ping on this cadence, and for the same reason:
/// servers and the proxies in front of them close connections that look
/// idle. Without it the socket dies quietly after a few minutes of silence —
/// which is exactly how a "Connection reset without closing handshake"
/// shows up in the log.
const HEARTBEAT: Duration = if cfg!(test) { Duration::from_millis(100) } else { Duration::from_secs(30) };

/// How long opening the connection may take, handshake included.
const CONNECT_TIMEOUT: Duration = Duration::from_secs(15);

/// How long the server may stay silent before the connection is taken for
/// dead. It answers every heartbeat ping with a pong, and pings on its own
/// as well, so a live link never goes quiet for more than about half a
/// minute. A heartbeat that merely *sends* fine proves nothing: after a
/// laptop wakes up or the network changes underneath it, the old socket can
/// keep accepting writes into the void for minutes while nothing ever comes
/// back — live messages and notifications silently stop, and the read below
/// would wait forever.
const SILENCE_LIMIT: Duration = if cfg!(test) { Duration::from_millis(500) } else { Duration::from_secs(75) };

/// How long one write to the socket may take. A link that has gone away can
/// leave a send pending until the operating system gives up on it, and the
/// whole read loop is waiting on that send meanwhile.
const SEND_TIMEOUT: Duration = Duration::from_secs(10);

/// How many times a reconnection has finished catching up on what it missed.
/// The UI compares it from one poll to the next: when it moves, the messages
/// posted in the open channel while the socket was down are fetched — the
/// catch-up itself only refreshes the channel list and its read state, and
/// the UI otherwise reads the open channel from the cache alone.
pub fn resync_count(account: &Account) -> u64 {
    account.live.resyncs.load(Ordering::SeqCst)
}

/// A large server announces everyone's changes; the app drains this several
/// times a second, so the cap only matters if it stopped draining.
const MAX_PENDING_STATUSES: usize = 10_000;

/// Mattermost's own status strings. Anything else is not passed on.
const KNOWN_STATUSES: &[&str] = &["online", "away", "dnd", "offline"];

fn note_status_change(account: &Account, user_id: &str, status: &str) {
    if user_id.is_empty() || !KNOWN_STATUSES.contains(&status) {
        return;
    }
    let mut pending = slot(&account.live.status_changes);
    let map = pending.get_or_insert_with(HashMap::new);
    if map.len() >= MAX_PENDING_STATUSES && !map.contains_key(user_id) {
        return;
    }
    map.insert(user_id.to_owned(), status.to_owned());
}

/// Takes the statuses announced since the last call. What made the app's
/// own status follow the server at once instead of at the next minute's
/// read: coming back showed "away" for up to a minute after the server had
/// already put the user back online.
pub fn take_status_changes(account: &Account) -> Vec<crate::models::UserStatus> {
    slot(&account.live.status_changes)
        .take()
        .unwrap_or_default()
        .into_iter()
        .map(|(user_id, status)| crate::models::UserStatus { user_id, status, manual: false })
        .collect()
}

/// A user belongs to a handful of teams; this only guards against an app
/// that stopped draining.
const MAX_PENDING_TEAMS: usize = 1_000;

fn note_team_update(account: &Account, team: crate::models::Team) {
    let mut pending = slot(&account.live.team_updates);
    let map = pending.get_or_insert_with(HashMap::new);
    if map.len() >= MAX_PENDING_TEAMS && !map.contains_key(&team.id) {
        return;
    }
    map.insert(team.id.clone(), team);
}

/// Takes the team changes announced since the last call.
pub fn take_team_updates(account: &Account) -> Vec<crate::models::Team> {
    slot(&account.live.team_updates).take().unwrap_or_default().into_values().collect()
}

/// How many times the live connection has come up in this run, the first
/// included. Before each one, messages may have been posted that no event
/// will ever bring (the app closed, a laptop asleep, a network gone), so a
/// channel's cache can have a hole between what it held and what arrived
/// live since. `dispatch::fetch_channel_posts` checks a channel for one the
/// first time it is opened after each new connection.
pub fn connection_count(account: &Account) -> u64 {
    account.live.connections.load(Ordering::SeqCst)
}

/// When messages started coming live: the latest connection, or before the
/// first one, the start of this run. A message cached that is older than
/// this was cached before the gap a new connection may leave.
pub fn live_since_ms(account: &Account) -> i64 {
    match account.live.connected_at_ms.load(Ordering::SeqCst) {
        0 => *account.live.run_started_ms.get_or_init(|| chrono::Utc::now().timestamp_millis()),
        at => at,
    }
}

/// The two slots below are only ever swapped or emptied, never left half
/// written, so one poisoned by a panic elsewhere is still fine to use —
/// refusing it would have turned typing indicators and logout into panics.
fn slot<T>(m: &Mutex<T>) -> std::sync::MutexGuard<'_, T> {
    m.lock().unwrap_or_else(std::sync::PoisonError::into_inner)
}

/// Empties `slot_m` only if it still holds this connection's sender: by the
/// time an old connection winds down, a newer one may have put its own there,
/// and wiping that left logout unable to reach the live connection.
fn clear_if_ours<T>(slot_m: &Mutex<Option<mpsc::UnboundedSender<T>>>, ours: &mpsc::UnboundedSender<T>) {
    let mut current = slot(slot_m);
    if current.as_ref().is_some_and(|sender| sender.same_channel(ours)) {
        *current = None;
    }
}

/// Sends one frame, giving up after SEND_TIMEOUT. False means the connection
/// is gone (or as good as).
async fn send_within<S>(write: &mut S, message: Message) -> bool
where
    S: futures_util::Sink<Message> + Unpin,
{
    matches!(tokio::time::timeout(SEND_TIMEOUT, write.send(message)).await, Ok(Ok(())))
}

/// Whether the connection belonging to `generation` should wind down: the
/// user logged out, or logged in again and a newer connection took over.
fn is_retired(account: &Account, generation: u64) -> bool {
    account.live.shutdown.load(Ordering::SeqCst) || account.live.generation.load(Ordering::SeqCst) != generation
}

/// Ends the current connection (if any) and clears `started`, so a
/// following `start` call actually opens a fresh one instead of being a
/// no-op — without this, logging out and back in (same process, same as
/// switching accounts) left the old session's connection running forever
/// under its now-stale token, with no new one for whoever logs in next.
pub fn stop(account: &Account) {
    account.live.shutdown.store(true, Ordering::SeqCst);
    if let Some(tx) = slot(&account.live.stop).take() {
        let _ = tx.send(());
    }
    account.live.started.store(false, Ordering::SeqCst);
}

fn typing_action_message(channel_id: &str, parent_id: &str) -> String {
    json!({
        "seq": 2,
        "action": "user_typing",
        "data": { "channel_id": channel_id, "parent_id": parent_id }
    })
    .to_string()
}

/// Tells the server this user is typing in `channel_id` (`parent_id` set
/// when it's a thread reply) — the send-side counterpart to
/// `handle_typing_event` below. Best-effort: if the WebSocket isn't
/// connected right now, this silently does nothing rather than erroring,
/// same spirit as every other "nice to have, not load-bearing" live feature
/// in this app.
pub fn send_typing(account: &Account, channel_id: &str, parent_id: &str) {
    if let Some(tx) = slot(&account.live.sender).as_ref() {
        let _ = tx.send(typing_action_message(channel_id, parent_id));
    }
}

fn active_status_message(is_active: bool) -> String {
    json!({
        "seq": 3,
        "action": "user_update_active_status",
        "data": { "user_is_active": is_active, "manual": false }
    })
    .to_string()
}

/// Tells the server whether this user is at the keyboard. The server only
/// counts *these* as activity — a socket that stays open, answers pings and
/// fetches data still reads as idle, and after five minutes it flips the
/// user to "away" on its own, while the app's own picker still says
/// available. Mattermost's desktop client sends the same message. `manual`
/// is false, so a status the user picked by hand (away, do not disturb)
/// always wins over it. Best-effort, like `send_typing`.
pub fn send_active_status(account: &Account, is_active: bool) {
    if let Some(tx) = slot(&account.live.sender).as_ref() {
        let _ = tx.send(active_status_message(is_active));
    }
}

/// Starts the background connection once per process (repeat calls, e.g. a
/// second login in the same run, are no-ops). Keeps the local cache warm in
/// real time: every `posted` event is written straight to SQLite, so the
/// next cache read — the UI polls it periodically — sees it without another
/// network round trip. `user_id` is who to watch for in each post's
/// `mentions` list, to queue a desktop notification.
pub fn start(base_url: String, token: String, user_id: String, account: &'static Account) {
    if account.live.started.swap(true, Ordering::SeqCst) {
        return;
    }
    account.live.shutdown.store(false, Ordering::SeqCst);
    let generation = account.live.generation.fetch_add(1, Ordering::SeqCst) + 1;
    tokio::spawn(async move {
        // A dropped connection is the normal case, not the exception: a
        // laptop sleeping, a Wi-Fi hop, a proxy timing the socket out. Left
        // unhandled it is silent — the UI keeps reading its cache and looks
        // fine while live messages, and every mention notification with
        // them, quietly stop arriving. So reconnect, backing off so a server
        // that is genuinely down is not hammered.
        let mut backoff = RECONNECT_MIN;
        // The first connection comes right alongside the app's own channel
        // fetch; only a reconnection has a gap of missed events to make up.
        let mut is_reconnect = false;
        loop {
            let attempt_started = std::time::Instant::now();
            let outcome = run(base_url.clone(), token.clone(), user_id.clone(), account, is_reconnect, generation).await;
            is_reconnect = true;
            match outcome {
                Ok(Ended::ByRequest) => break,
                Ok(Ended::Dropped) => {
                    // It connected, so the server is reachable — but whether
                    // the credentials work is only shown by the connection
                    // staying up. See `backoff_after_drop`.
                    backoff = backoff_after_drop(backoff, attempt_started.elapsed());
                }
                Err(e) => crate::db::log("ws", &format!("connection ended: {e}")),
            }

            if is_retired(account, generation) {
                break;
            }
            crate::db::log("ws", &format!("reconnecting in {}s", backoff.as_secs()));
            tokio::time::sleep(backoff).await;
            if is_retired(account, generation) {
                break;
            }
            backoff = (backoff * 2).min(RECONNECT_MAX);
        }
        crate::db::log("ws", "reconnect loop finished");
        // Only the newest loop owns the flag — an outgoing one must not
        // clear it out from under its replacement.
        if account.live.generation.load(Ordering::SeqCst) == generation {
            account.live.started.store(false, Ordering::SeqCst);
        }
    });
}

/// Why a connection attempt came back — the reconnect loop has to tell a
/// deliberate logout from a socket that simply died.
#[derive(Debug)]
enum Ended {
    ByRequest,
    Dropped,
}

async fn run(
    base_url: String,
    token: String,
    user_id: String,
    account: &'static Account,
    is_reconnect: bool,
    generation: u64,
) -> Result<Ended, WsError> {
    let db = &account.db;
    let url = websocket_url(&base_url);
    crate::db::log("ws", &format!("connecting to {url}"));
    // Without a limit, an attempt into a network that swallows packets
    // could hang for as long as the operating system cares to wait, and the
    // retry loop with it.
    let connecting = tokio::time::timeout(CONNECT_TIMEOUT, tokio_tungstenite::connect_async(&url)).await;
    let connecting = connecting.unwrap_or_else(|_| {
        Err(tokio_tungstenite::tungstenite::Error::Io(std::io::Error::new(
            std::io::ErrorKind::TimedOut,
            "no answer from the server",
        )))
    });
    let (stream, _response) = match connecting {
        Ok(connected) => connected,
        Err(e) => {
            crate::db::log("ws", &format!("connect failed: {e}"));
            // STARTED stays set: the reconnect loop above owns it and is
            // about to try again. Clearing it here would let a concurrent
            // `start` open a second, competing connection.
            return Err(e.into());
        }
    };
    crate::db::log("ws", "connected, sending auth challenge");

    // Split so this task can read incoming events and forward outbound
    // ones (send_typing, below) concurrently on the same connection.
    let (mut write, mut read) = stream.split();

    let auth = json!({
        "seq": 1,
        "action": "authentication_challenge",
        "data": { "token": token }
    });
    if !send_within(&mut write, Message::Text(auth.to_string().into())).await {
        crate::db::log("ws", "could not send the auth challenge");
        return Ok(Ended::Dropped);
    }

    // This connection keeps its own copy of both senders, to recognise them
    // in the slots when it winds down (see `clear_if_ours`).
    let (tx, mut rx) = mpsc::unbounded_channel::<String>();
    *slot(&account.live.sender) = Some(tx.clone());
    let (stop_tx, mut stop_rx) = mpsc::unbounded_channel::<()>();
    *slot(&account.live.stop) = Some(stop_tx.clone());

    // A logout while the connection was still opening found no stop slot to
    // signal, and the connection would then have run on under the old token —
    // alongside the next login's, every live message handled twice. `stop`
    // sets SHUTDOWN before it looks at the slot, and the slot is filled above
    // before SHUTDOWN is read here, so one of the two always sees the other.
    if is_retired(account, generation) {
        crate::db::log("ws", "connected after a stop, closing again");
        let _ = send_within(&mut write, Message::Close(None)).await;
        clear_if_ours(&account.live.sender, &tx);
        clear_if_ours(&account.live.stop, &stop_tx);
        return Ok(Ended::ByRequest);
    }

    account.live.connected_at_ms.store(chrono::Utc::now().timestamp_millis(), Ordering::SeqCst);
    account.live.connections.fetch_add(1, Ordering::SeqCst);
    let client = MattermostClient::new(base_url).with_token(token);

    // Whatever happened while the socket was down — a laptop asleep while
    // the phone read half the conversations — sent no event this app will
    // ever see. Re-read every cached team's channels and read state once,
    // in the background so live events keep flowing meanwhile.
    if is_reconnect {
        let client = client.clone();
        tokio::spawn(async move {
            let teams = crate::db::lock(db).cached_teams().unwrap_or_default();
            for team in teams {
                if let Err(e) = crate::dispatch::refresh_team_channels(&client, account, &team.id).await {
                    crate::db::log("ws", &format!("read-state resync failed for team {}: {e}", team.id));
                }
            }
            account.live.resyncs.fetch_add(1, Ordering::SeqCst);
        });
    }

    let mut event_count = 0u64;
    let mut ended = Ended::Dropped;
    // Fires immediately on its first tick, so consume that one now and let
    // the real cadence start a full interval from here.
    let mut heartbeat = tokio::time::interval(HEARTBEAT);
    heartbeat.tick().await;
    let mut last_heard = std::time::Instant::now();
    loop {
        tokio::select! {
            item = read.next() => {
                if let Some(Ok(_)) = &item {
                    last_heard = std::time::Instant::now();
                }
                match item {
                    Some(Ok(Message::Text(text))) => {
                        event_count += 1;
                        if event_count <= 5 || event_count % 50 == 0 {
                            crate::db::log("ws", &format!("event #{event_count}: {}", describe_event(&text)));
                        }
                        handle_event(&text, &user_id, &client, account).await;
                    }
                    // The stream is split, so tungstenite cannot answer a
                    // server ping by itself — its automatic pong would have
                    // to go out through the write half, which lives here.
                    // Unanswered pings are read as a dead peer and the
                    // server hangs up.
                    Some(Ok(Message::Ping(payload))) => {
                        if !send_within(&mut write, Message::Pong(payload)).await {
                            break;
                        }
                    }
                    Some(Ok(Message::Close(_))) => {
                        crate::db::log("ws", "server closed the connection");
                        break;
                    }
                    Some(Ok(_)) => {}
                    Some(Err(e)) => {
                        crate::db::log("ws", &format!("stream error: {e}"));
                        break;
                    }
                    None => break,
                }
            }
            _ = heartbeat.tick() => {
                // A newer login took over while this one was busy: it is no
                // longer anyone's connection.
                if is_retired(account, generation) {
                    crate::db::log("ws", "superseded, closing");
                    ended = Ended::ByRequest;
                    break;
                }
                // See SILENCE_LIMIT: the half-open connection a wake from
                // sleep leaves behind only shows as silence.
                if last_heard.elapsed() > SILENCE_LIMIT {
                    crate::db::log("ws", &format!("nothing from the server for {}s, reconnecting", last_heard.elapsed().as_secs()));
                    break;
                }
                // Keeps the socket visibly alive to the server and to
                // whatever proxy sits in between; its pong is what keeps
                // `last_heard` moving.
                if !send_within(&mut write, Message::Ping(Default::default())).await {
                    crate::db::log("ws", "heartbeat failed, connection is gone");
                    break;
                }
            }
            outgoing = rx.recv() => {
                // This task holds a sender itself, so the channel never
                // closes under it and `None` cannot come.
                if let Some(text) = outgoing {
                    if !send_within(&mut write, Message::Text(text.into())).await {
                        crate::db::log("ws", "send failed, connection is gone");
                        break;
                    }
                }
            }
            _ = stop_rx.recv() => {
                crate::db::log("ws", "stopped (logout)");
                ended = Ended::ByRequest;
                break;
            }
        }
    }
    crate::db::log("ws", &format!("stream ended after {event_count} events"));
    clear_if_ours(&account.live.sender, &tx);
    clear_if_ours(&account.live.stop, &stop_tx);
    // STARTED deliberately stays set: the reconnect loop in `start` owns it
    // for the whole lifetime of the retry sequence, and clears it only once
    // it gives up or is told to stop. Clearing it here would let a
    // concurrent `start` open a second connection alongside the retry.

    Ok(ended)
}

/// What core.log says about one live event: its kind and size, never its
/// contents. The log is the file a user attaches to a bug report, and an
/// event carries what was said, by whom, in which private channel.
fn describe_event(text: &str) -> String {
    let kind = serde_json::from_str::<serde_json::Value>(text)
        .ok()
        .and_then(|v| v.get("event").and_then(|e| e.as_str()).map(str::to_owned))
        .unwrap_or_else(|| "(no event name)".to_owned());
    format!("{kind}, {} bytes", text.len())
}

async fn handle_event(text: &str, user_id: &str, client: &MattermostClient, account: &'static Account) {
    let db = &account.db;
    let Ok(envelope) = serde_json::from_str::<EventEnvelope>(text) else {
        return;
    };
    match envelope.event.as_deref() {
        Some("typing") => {
            handle_typing_event(&envelope, user_id, account);
            return;
        }
        Some("status_change") => {
            if let Some(data) = envelope.data.as_ref() {
                if let (Some(who), Some(status)) = (data.user_id.as_deref(), data.status.as_deref()) {
                    note_status_change(account, who, status);
                }
            }
            return;
        }
        // Someone else corrected a message. Without this the old text sat
        // there, "(modifié)" and all, until the channel was reopened. Pinning
        // and unpinning a message go through this same event — the server
        // treats them as an update of the post — so its pin flag is applied
        // too, which is what makes a colleague's pin show up live.
        Some("post_edited") => {
            if let Some(post) = envelope.data.as_ref().and_then(|d| d.post.as_deref())
                .and_then(|json| serde_json::from_str::<Post>(json).ok())
            {
                let cache = crate::db::lock(db);
                if let Err(e) = cache.update_post_text(&post.id, &post.message, post.edit_at, post.is_pinned) {
                    account.note_error(&e);
                    crate::db::log("ws", &format!("failed to apply an edit: {e}"));
                }
            }
            return;
        }
        // Same story for a deletion: the message stayed on screen.
        Some("post_deleted") => {
            if let Some(post) = envelope.data.as_ref().and_then(|d| d.post.as_deref())
                .and_then(|json| serde_json::from_str::<Post>(json).ok())
            {
                let cache = crate::db::lock(db);
                if let Err(e) = cache.delete_post(&post.id) {
                    account.note_error(&e);
                    crate::db::log("ws", &format!("failed to apply a deletion: {e}"));
                }
            }
            return;
        }
        // Someone reacted. The payload carries the post id, the user and
        // the emoji, so this is a direct cache write with no refetch — which
        // is what makes it cheap enough to apply on every event.
        Some("reaction_added") | Some("reaction_removed") => {
            let added = envelope.event.as_deref() == Some("reaction_added");
            if let Some(reaction) = envelope.data.as_ref().and_then(|d| d.reaction.as_deref())
                .and_then(|json| serde_json::from_str::<ReactionEvent>(json).ok())
            {
                {
                    let cache = crate::db::lock(db);
                    let result = if added {
                        cache.add_cached_reaction(&reaction.post_id, &reaction.emoji_name, &reaction.user_id)
                    } else {
                        cache.remove_cached_reaction(&reaction.post_id, &reaction.emoji_name, &reaction.user_id)
                    };
                    if let Err(e) = result {
                        crate::db::log("ws", &format!("failed to apply a reaction: {e}"));
                    }
                }
                if added {
                    queue_reaction_notification(&reaction, user_id, client, account).await;
                } else {
                    let cache = crate::db::lock(db);
                    if let Err(e) =
                        cache.cancel_reaction_event(&reaction.post_id, &reaction.user_id, &reaction.emoji_name)
                    {
                        crate::db::log("ws", &format!("failed to drop a reaction notification: {e}"));
                    }
                }
            }
            return;
        }
        // This user read a channel somewhere else — the phone, the web app,
        // or this very app, whose own view comes back as an echo (harmless:
        // it's already marked read). Older servers send one channel per
        // event; newer ones batch them into `channel_times`.
        Some("channel_viewed") | Some("multiple_channels_viewed") => {
            let Some(data) = envelope.data.as_ref() else {
                return;
            };
            let viewed: Vec<&str> = data
                .channel_id
                .as_deref()
                .into_iter()
                .chain(data.channel_times.iter().flat_map(|times| times.keys().map(String::as_str)))
                .collect();
            let cache = crate::db::lock(db);
            for channel_id in viewed {
                if let Err(e) = cache.mark_channel_read(channel_id) {
                    account.note_error(&e);
                    crate::db::log("ws", &format!("failed to apply a channel view: {e}"));
                }
            }
            return;
        }
        // The reverse: "mark as unread" from another device. The event
        // carries the resulting counts, so they are applied as-is.
        Some("post_unread") => {
            let channel_id = envelope.broadcast.as_ref().and_then(|b| b.channel_id.as_deref());
            let data = envelope.data.as_ref();
            if let (Some(channel_id), Some(msg_count)) = (channel_id, data.and_then(|d| d.msg_count)) {
                let mention_count = data.and_then(|d| d.mention_count).unwrap_or(0);
                let cache = crate::db::lock(db);
                if let Err(e) = cache.set_channel_read_state(channel_id, msg_count, mention_count) {
                    account.note_error(&e);
                    crate::db::log("ws", &format!("failed to apply a mark-unread: {e}"));
                }
            }
            return;
        }
        // Someone added, edited, removed or reordered a channel bookmark.
        // The channel's list is fetched again in the background — rare
        // events, one small request — and the fingerprint's bookmark stamp
        // then tells the app to repaint the bar.
        Some("channel_bookmark_created")
        | Some("channel_bookmark_updated")
        | Some("channel_bookmark_deleted")
        | Some("channel_bookmark_sorted") => {
            if let Some(channel_id) = envelope.broadcast.as_ref().and_then(|b| b.channel_id.clone()) {
                let client = client.clone();
                tokio::spawn(async move {
                    if let Err(e) = crate::dispatch::refresh_channel_bookmarks(&client, account, &channel_id).await {
                        crate::db::log("ws", &format!("bookmark refresh failed: {e}"));
                    }
                });
            }
            return;
        }
        // A channel was renamed, or its header changed. Only those fields
        // are taken from the event: its counts are the channel's totals,
        // not this user's read state, which the cache keeps as it is.
        // A channel not in the cache (one this user is not in) is ignored.
        Some("channel_updated") => {
            if let Some(channel) = envelope.data.as_ref().and_then(|d| d.channel.as_ref())
                .and_then(embedded::<Channel>)
            {
                let cache = crate::db::lock(db);
                if let Err(e) = cache.apply_channel_update(&channel) {
                    account.note_error(&e);
                    crate::db::log("ws", &format!("failed to apply a channel update: {e}"));
                }
            }
            return;
        }
        // A team was renamed. Passed on to the app only for a team this
        // user is in (one the cache already holds): the server can tell
        // about others, and their names are none of this app's business.
        Some("update_team") => {
            if let Some(team) = envelope.data.as_ref().and_then(|d| d.team.as_ref())
                .and_then(embedded::<crate::models::Team>)
            {
                let applied = {
                    let cache = crate::db::lock(db);
                    cache.apply_team_update(&team).unwrap_or_else(|e| {
                        account.note_error(&e);
                        crate::db::log("ws", &format!("failed to apply a team update: {e}"));
                        false
                    })
                };
                if applied {
                    note_team_update(account, team);
                }
            }
            return;
        }
        Some("posted") => {}
        _ => return,
    }
    let Some(data) = envelope.data.as_ref() else {
        return;
    };
    let Some(post_json) = data.post.as_deref() else {
        return;
    };
    let post = match serde_json::from_str::<Post>(post_json) {
        Ok(post) => post,
        Err(e) => {
            // Never silent: a post this can't read is a message that simply
            // never shows up, with nothing anywhere to say one went missing.
            // The parser's error names the field and position, which is what
            // a fix needs; the post itself (its text) stays out of the log.
            crate::db::log("ws", &format!("dropped an unreadable live post ({} bytes): {e}", post_json.len()));
            return;
        }
    };

    let author_already_cached = {
        let cache = crate::db::lock(db);
        if let Err(e) = cache.upsert_post(&post) {
            account.note_error(&e);
            crate::db::log("ws", &format!("failed to cache a live post: {e}"));
        }
        // The author has just sent what they were typing: their typing
        // indicator ends with this message, not 6 s later.
        if let Err(e) = cache.clear_typing(&post.channel_id, &post.user_id) {
            account.note_error(&e);
            crate::db::log("ws", &format!("failed to clear typing: {e}"));
        }
        // Reply counts are computed live from the posts table on every read
        // (see Database::cached_posts_for_channel), so a newly-cached reply
        // is reflected the moment it's inserted — nothing more to do here.
        cache.cached_user(&post.user_id).ok().flatten().is_some()
    };

    if !author_already_cached {
        if let Ok(users) = client.get_users_by_ids(std::slice::from_ref(&post.user_id)).await {
            let cache = crate::db::lock(db);
            for user in &users {
                let _ = cache.upsert_user(user);
            }
        }
    }

    let mentioned = data
        .mentions
        .as_deref()
        .and_then(|raw| serde_json::from_str::<Vec<String>>(raw).ok())
        .is_some_and(|ids| ids.iter().any(|id| id == user_id));

    // Updates the channel live — someone else's message shouldn't need a
    // full channel-list refetch (or a restart) before the sidebar's
    // bold/badge state and DM ordering notice it. The user's own message
    // (from here or another device) moves the conversation up too, just
    // without making it unread.
    let channel_known = {
        let cache = crate::db::lock(db);
        let own_post = post.user_id == user_id;
        match cache.bump_channel_activity(&post.channel_id, post.create_at, own_post, mentioned && !own_post) {
            Ok(known) => known,
            Err(e) => {
                crate::db::log("ws", &format!("failed to bump channel activity: {e}"));
                true
            }
        }
    };
    if !channel_known && claim_new_channel_fetch(account, &post.channel_id) {
        // In the background: the fetch is several requests in a row (up to
        // 50 member pages for a group), and the read loop must keep
        // answering the server's pings and handling events meanwhile.
        let channel_id = post.channel_id.clone();
        let client = client.clone();
        tokio::spawn(async move {
            let cached = cache_new_channel(&channel_id, &client, account).await;
            settle_new_channel_fetch(account, &channel_id, cached);
        });
    }

    // Every message from someone else queues a notification event now, not
    // just mentions/DMs — the UI decides how loud to be about it (a message
    // aimed at the user stands out from the rest) but even a plain channel
    // message the user isn't currently looking at should raise *something*.
    if post.user_id != user_id {
        let personal = mentioned || addresses_user(&post, user_id, client, account).await;
        if personal {
            crate::db::log("ws", &format!("personal message detected in channel {}", post.channel_id));
        }
        let cache = crate::db::lock(db);
        match cache.enqueue_mention_event(&post.id, &post.channel_id, &post.user_id, &post.message, post.create_at, personal) {
            Ok(()) => {}
            Err(e) => crate::db::log("ws", &format!("failed to queue notification: {e}")),
        }
    }
}

/// A message in a channel the cache has never seen — typically a group
/// conversation someone just started with this user, or a channel they were
/// just added to. The sidebar only lists cached channels, so without this the
/// notification fires but the conversation stays invisible until the next
/// full channel refetch (a restart, in practice). Fetched after the post
/// landed, the server's counts already include it: nothing to bump on top.
/// Returns whether the channel ended up cached.
async fn cache_new_channel(channel_id: &str, client: &MattermostClient, account: &'static Account) -> bool {
    let db = &account.db;
    // The id comes straight from the event and goes into request paths:
    // `../..` in it would aim this user's token at another endpoint.
    if let Err(e) = crate::dispatch::require_plain_id(channel_id) {
        crate::db::log("ws", &format!("ignored new channel: {e}"));
        return false;
    }
    let mut channel = match client.get_channel(channel_id).await {
        Ok(channel) => channel,
        Err(e) => {
            crate::db::log("ws", &format!("failed to fetch new channel {channel_id}: {e}"));
            return false;
        }
    };
    // Cached under another id, the channel would stay "unknown" and every
    // later message in it would fetch it again.
    if channel.id != channel_id {
        crate::db::log("ws", &format!("server answered channel {:?} for {channel_id}", channel.id));
        return false;
    }
    if let Ok(member) = client.get_my_channel_member(channel_id).await {
        channel.msg_count = member.msg_count;
        channel.mention_count = member.mention_count;
        channel.is_muted = member.is_muted();
    }

    // A group's name comes from its members, which the sidebar reads from
    // the cache when it repaints between refetches — a group without them
    // there is skipped, as are names it can't resolve.
    let mut participant_ids = Vec::new();
    if channel.channel_type == ChannelType::Group {
        match client.get_channel_members(channel_id).await {
            Ok(members) => participant_ids = members.into_iter().map(|m| m.user_id).collect(),
            Err(e) => crate::db::log("ws", &format!("failed to fetch new group's members: {e}")),
        }
    }
    let unknown_users: Vec<String> = {
        let cache = crate::db::lock(db);
        participant_ids
            .iter()
            .filter(|id| cache.cached_user(id).ok().flatten().is_none())
            .cloned()
            .collect()
    };
    let users = if unknown_users.is_empty() {
        Vec::new()
    } else {
        client.get_users_by_ids(&unknown_users).await.unwrap_or_default()
    };

    let cache = crate::db::lock(db);
    for user in &users {
        let _ = cache.upsert_user(user);
    }
    if !participant_ids.is_empty() {
        if let Err(e) = cache.replace_channel_participants(channel_id, &participant_ids) {
            account.note_error(&e);
            crate::db::log("ws", &format!("failed to cache new group's members: {e}"));
        }
    }
    if let Err(e) = cache.upsert_channel(&channel) {
        account.note_error(&e);
        crate::db::log("ws", &format!("failed to cache new channel: {e}"));
        return false;
    }
    true
}


/// How long a failed fetch waits before a later message may try again.
const NEW_CHANNEL_RETRY: Duration = Duration::from_secs(5 * 60);

fn claim_new_channel_fetch(account: &Account, channel_id: &str) -> bool {
    let mut guard = account.live.new_channel_fetches.lock().unwrap_or_else(|e| e.into_inner());
    let fetches = guard.get_or_insert_with(HashMap::new);
    match fetches.get(channel_id) {
        Some(None) => false,
        Some(Some(failed_at)) if failed_at.elapsed() < NEW_CHANNEL_RETRY => false,
        _ => {
            fetches.insert(channel_id.to_string(), None);
            true
        }
    }
}

fn settle_new_channel_fetch(account: &Account, channel_id: &str, cached: bool) {
    let mut guard = account.live.new_channel_fetches.lock().unwrap_or_else(|e| e.into_inner());
    let fetches = guard.get_or_insert_with(HashMap::new);
    if cached {
        fetches.remove(channel_id);
    } else {
        fetches.insert(channel_id.to_string(), Some(std::time::Instant::now()));
    }
}

/// Whether a message is aimed at this user without naming them: a reply in
/// a thread they started, or a link to one of their messages — which is how
/// Mattermost quotes a message, showing it in a box under the link. Neither
/// shows up in the server's `mentions` list, so the message the reply or the
/// link points to has to be looked up, the same way a reaction's is: the
/// cache first, one fetch when it doesn't know the message.
async fn addresses_user(post: &Post, user_id: &str, client: &MattermostClient, account: &'static Account) -> bool {
    if post.is_thread_reply() && author_of(&post.root_id, client, account).await.as_deref() == Some(user_id) {
        return true;
    }
    for linked_id in linked_post_ids(&post.message) {
        if author_of(&linked_id, client, account).await.as_deref() == Some(user_id) {
            return true;
        }
    }
    false
}

async fn author_of(post_id: &str, client: &MattermostClient, account: &'static Account) -> Option<String> {
    let db = &account.db;
    let cached = {
        let cache = crate::db::lock(db);
        cache.cached_post(post_id).ok().flatten()
    };
    match cached {
        Some(post) => Some(post.user_id),
        None => client.get_post(post_id).await.ok().map(|post| post.user_id),
    }
}

/// The message ids in a message's links to other messages —
/// `https://server/team/pl/<id>`, the form Mattermost's "Copy link" gives.
/// Capped at three: each unknown one costs a fetch, and a message quoting
/// more than that is a list of links, not a reply to anyone.
fn linked_post_ids(message: &str) -> Vec<String> {
    message
        .match_indices("/pl/")
        .filter_map(|(at, marker)| {
            let id: String = message[at + marker.len()..]
                .chars()
                .take_while(|c| c.is_ascii_alphanumeric())
                .collect();
            // Mattermost ids are always 26 characters.
            (id.len() == 26).then_some(id)
        })
        .take(3)
        .collect()
}

/// Queues a notification when someone else reacts to one of *this* user's
/// messages, which Mattermost has no event of its own for: the reaction
/// payload names the post but never its author, so the message has to be
/// looked up. The cache answers for anything recent; a reaction on an older
/// message (or one written from another device, in a channel this app has
/// never opened) falls back to a single fetch. Reactions are rare enough
/// for that to stay cheap, and a reaction to your own message is skipped
/// before either lookup.
async fn queue_reaction_notification(
    reaction: &ReactionEvent,
    user_id: &str,
    client: &MattermostClient,
    account: &'static Account,
) {
    let db = &account.db;
    if reaction.user_id == user_id {
        return;
    }

    let cached = {
        let cache = crate::db::lock(db);
        cache.cached_post(&reaction.post_id).ok().flatten()
    };
    let post = match cached {
        Some(post) => post,
        None => match client.get_post(&reaction.post_id).await {
            Ok(post) => post,
            Err(e) => {
                crate::db::log("ws", &format!("could not look up the message a reaction landed on: {e}"));
                return;
            }
        },
    };
    if post.user_id != user_id {
        return;
    }

    // The notification names whoever reacted, and the UI resolves that name
    // from the cache — so someone never seen here before has to be fetched,
    // exactly as a live post's unknown author is.
    let reactor_cached = {
        let cache = crate::db::lock(db);
        cache.cached_user(&reaction.user_id).ok().flatten().is_some()
    };
    if !reactor_cached {
        if let Ok(users) = client.get_users_by_ids(std::slice::from_ref(&reaction.user_id)).await {
            let cache = crate::db::lock(db);
            for user in &users {
                let _ = cache.upsert_user(user);
            }
        }
    }

    let cache = crate::db::lock(db);
    let queued = cache.enqueue_reaction_event(
        &reaction.post_id,
        &post.channel_id,
        &reaction.user_id,
        &reaction.emoji_name,
        &post.message,
        chrono::Utc::now().timestamp_millis(),
    );
    if let Err(e) = queued {
        crate::db::log("ws", &format!("failed to queue a reaction notification: {e}"));
    }
}

/// Records that someone (never the watched user themself — Mattermost
/// shouldn't echo your own typing back to you, but this stays defensive
/// about it anyway) is typing in a channel, with a timestamp — the UI's own
/// poll loop reads (and expires) this via `Database::typing_users_for_channel`.
/// Deliberately not persisted as anything more permanent than that: typing
/// state is meaningless the moment it goes stale.
fn handle_typing_event(envelope: &EventEnvelope, user_id: &str, account: &'static Account) {
    let db = &account.db;
    let Some(typing_user_id) = envelope.data.as_ref().and_then(|d| d.user_id.as_deref()) else {
        return;
    };
    if typing_user_id == user_id {
        return;
    }
    let Some(channel_id) = envelope.broadcast.as_ref().and_then(|b| b.channel_id.as_deref()) else {
        return;
    };

    let now = chrono::Utc::now().timestamp_millis();
    let cache = crate::db::lock(db);
    if let Err(e) = cache.record_typing(channel_id, typing_user_id, now) {
        account.note_error(&e);
        crate::db::log("ws", &format!("failed to record typing: {e}"));
    }
}

/// `handle_event`, for tests elsewhere in the crate.
#[cfg(test)]
pub(crate) async fn handle_event_for_tests(text: &str, user_id: &str, client: &MattermostClient, account: &'static Account) {
    handle_event(text, user_id, client, account).await;
}

/// Taken by every test that touches the connection globals (SHUTDOWN, the
/// slots), so that one calling `stop` cannot cut short another one's live
/// connection running in parallel.
#[cfg(test)]
pub(crate) static TEST_GLOBALS: tokio::sync::Mutex<()> = tokio::sync::Mutex::const_new(());

#[cfg(test)]
mod tests {
    use super::*;
    use crate::db::Database;

    #[test]
    fn converts_http_base_urls_to_websocket_urls() {
        assert_eq!(websocket_url("https://example.com"), "wss://example.com/api/v4/websocket");
        assert_eq!(websocket_url("http://localhost:8065/"), "ws://localhost:8065/api/v4/websocket");
    }

    #[tokio::test]
    async fn a_new_channel_id_that_is_not_a_plain_id_is_never_fetched() {
        let account = crate::account::test_account();
        // Port 1 refuses connections: reaching the network would also be
        // `false`, so the log line is what tells the two apart in practice;
        // here it is enough that a traversal id is turned down.
        let client = MattermostClient::new("http://127.0.0.1:1");
        for bad in ["../../users/me", "a/b", "", "c1?x=1"] {
            assert!(!cache_new_channel(bad, &client, account).await, "{bad:?}");
        }
    }

    #[test]
    fn a_new_channel_fetch_runs_once_and_a_failure_waits_before_retrying() {
        let account = crate::account::test_account();
        let id = "claimtestchannel";
        assert!(claim_new_channel_fetch(account, id));
        assert!(!claim_new_channel_fetch(account, id), "already running");
        settle_new_channel_fetch(account, id, false);
        assert!(!claim_new_channel_fetch(account, id), "failed just now");
        settle_new_channel_fetch(account, id, true);
        assert!(claim_new_channel_fetch(account, id), "cached, so free again");
        settle_new_channel_fetch(account, id, true);
    }

    #[tokio::test]
    async fn handle_event_ignores_non_posted_events() {
        let account = crate::account::test_account();
        let db = &account.db;
        let client = MattermostClient::new("http://127.0.0.1:1");

        handle_event(r#"{"event":"typing","data":{}}"#, "me", &client, account).await;

        let cache = db.lock().unwrap();
        assert!(cache.cached_posts_for_channel("any").unwrap().is_empty());
    }

    #[tokio::test]
    async fn status_change_events_are_handed_over_once_newest_first_known_only() {
        let account = crate::account::test_account();
        let client = MattermostClient::new("http://127.0.0.1:1");
        let event = |who: &str, status: &str| {
            json!({ "event": "status_change", "data": { "user_id": who, "status": status } }).to_string()
        };

        handle_event(&event("statususer", "away"), "me", &client, account).await;
        handle_event(&event("statususer", "online"), "me", &client, account).await;
        handle_event(&event("statusother", "<script>"), "me", &client, account).await;

        let mine: Vec<_> = take_status_changes(account)
            .into_iter()
            .filter(|s| s.user_id.starts_with("status"))
            .collect();
        assert_eq!(mine.len(), 1);
        assert_eq!(mine[0].user_id, "statususer");
        assert_eq!(mine[0].status, "online");
        assert!(take_status_changes(account).iter().all(|s| !s.user_id.starts_with("status")), "a drain, not a peek");
    }

    #[tokio::test]
    async fn handle_event_caches_a_posted_event() {
        let account = crate::account::test_account();
        let db = &account.db;
        let client = MattermostClient::new("http://127.0.0.1:1");

        let post = json!({
            "id": "p1", "channel_id": "c1", "user_id": "u1", "message": "hi", "create_at": 1000
        });
        let event = json!({
            "event": "posted",
            "data": { "post": post.to_string() }
        });

        handle_event(&event.to_string(), "me", &client, account).await;

        let cache = db.lock().unwrap();
        let posts = cache.cached_posts_for_channel("c1").unwrap();
        assert_eq!(posts.len(), 1);
        assert_eq!(posts[0].message, "hi");
    }

    /// An edit must change the text and nothing else. The trap is reusing
    /// `upsert_post`, which replaces reactions and files from whatever it is
    /// handed — and a live edit event carries no metadata, so every reaction
    /// on the message would silently disappear.
    #[tokio::test]
    async fn handle_event_applies_an_edit_without_losing_reactions() {
        use crate::models::{PostMetadata, Reaction};

        let account = crate::account::test_account();
        let db = &account.db;
        let client = MattermostClient::new("http://127.0.0.1:1");

        db.lock()
            .unwrap()
            .upsert_post(&Post {
                id: "p1".into(),
                channel_id: "c1".into(),
                root_id: "".into(),
                user_id: "u1".into(),
                message: "typo heer".into(),
                create_at: 1000,
                reply_count: 0,
                edit_at: 0,
                is_pinned: false,
                metadata: PostMetadata {
                    reactions: vec![Reaction { user_id: "u2".into(), emoji_name: "+1".into() }],
                    ..Default::default()
                },
            })
            .unwrap();

        let edited = json!({
            "id": "p1", "channel_id": "c1", "user_id": "u1",
            "message": "typo here", "create_at": 1000, "edit_at": 2000
        });
        handle_event(
            &json!({ "event": "post_edited", "data": { "post": edited.to_string() } }).to_string(),
            "me",
            &client,
            account,
        )
        .await;

        let cache = db.lock().unwrap();
        let posts = cache.cached_posts_for_channel("c1").unwrap();
        assert_eq!(posts.len(), 1);
        assert_eq!(posts[0].message, "typo here");
        assert_eq!(posts[0].edit_at, 2000);
        assert_eq!(posts[0].metadata.reactions.len(), 1, "the edit must not wipe reactions");
    }

    /// Once someone's message arrives, their "is typing" must go with it —
    /// not linger for the rest of the TTL as if they were writing another.
    /// Someone else typing in the same channel stays.
    #[tokio::test]
    async fn handle_event_posted_clears_the_authors_typing_indicator() {
        let account = crate::account::test_account();
        let db = &account.db;
        let client = MattermostClient::new("http://127.0.0.1:1");
        for who in ["u1", "u2"] {
            handle_event(
                &json!({ "event": "typing", "data": { "user_id": who }, "broadcast": { "channel_id": "c1" } }).to_string(),
                "me",
                &client,
                account,
            )
            .await;
        }
        let now = chrono::Utc::now().timestamp_millis();
        let mut typing = db.lock().unwrap().typing_users_for_channel("c1", now, 6000).unwrap();
        typing.sort();
        assert_eq!(typing, vec!["u1".to_string(), "u2".to_string()]);

        let post = json!({ "id": "p1", "channel_id": "c1", "user_id": "u1", "message": "hi", "create_at": 1000 });
        handle_event(
            &json!({ "event": "posted", "data": { "post": post.to_string() } }).to_string(),
            "me",
            &client,
            account,
        )
        .await;

        let typing = db.lock().unwrap().typing_users_for_channel("c1", now, 6000).unwrap();
        assert_eq!(typing, vec!["u2".to_string()]);
    }

    /// A reaction event carries the reaction, not the message — so it must
    /// be applied without refetching the post, and must leave the post's
    /// own text alone.
    #[tokio::test]
    async fn handle_event_applies_a_reaction_from_someone_else() {
        let account = crate::account::test_account();
        let db = &account.db;
        let client = MattermostClient::new("http://127.0.0.1:1");

        let post = json!({
            "id": "p1", "channel_id": "c1", "user_id": "u1", "message": "ship it", "create_at": 1000
        });
        handle_event(
            &json!({ "event": "posted", "data": { "post": post.to_string() } }).to_string(),
            "me",
            &client,
            account,
        )
        .await;

        let reaction = json!({ "post_id": "p1", "user_id": "u2", "emoji_name": "tada" });
        handle_event(
            &json!({ "event": "reaction_added", "data": { "reaction": reaction.to_string() } }).to_string(),
            "me",
            &client,
            account,
        )
        .await;

        {
            let cache = db.lock().unwrap();
            let posts = cache.cached_posts_for_channel("c1").unwrap();
            assert_eq!(posts[0].metadata.reactions.len(), 1);
            assert_eq!(posts[0].metadata.reactions[0].emoji_name, "tada");
            assert_eq!(posts[0].message, "ship it", "the message itself must be untouched");
        }

        handle_event(
            &json!({ "event": "reaction_removed", "data": { "reaction": reaction.to_string() } }).to_string(),
            "me",
            &client,
            account,
        )
        .await;

        let cache = db.lock().unwrap();
        let posts = cache.cached_posts_for_channel("c1").unwrap();
        assert!(posts[0].metadata.reactions.is_empty());
    }

    /// Someone reacting to one of this user's own messages is the only
    /// reaction worth a notification — Mattermost sends no event saying so,
    /// so the post's author is looked up to decide.
    #[tokio::test]
    async fn a_reaction_on_your_own_message_queues_a_notification() {
        let account = crate::account::test_account();
        let db = &account.db;
        let client = MattermostClient::new("http://127.0.0.1:1");

        let post = json!({
            "id": "p1", "channel_id": "c1", "user_id": "me", "message": "ship it", "create_at": 1000
        });
        handle_event(
            &json!({ "event": "posted", "data": { "post": post.to_string() } }).to_string(),
            "me",
            &client,
            account,
        )
        .await;

        let reaction = json!({ "post_id": "p1", "user_id": "u2", "emoji_name": "tada" });
        handle_event(
            &json!({ "event": "reaction_added", "data": { "reaction": reaction.to_string() } }).to_string(),
            "me",
            &client,
            account,
        )
        .await;

        let queued = db.lock().unwrap().drain_reaction_events().unwrap();
        assert_eq!(queued.len(), 1);
        assert_eq!(queued[0].post_id, "p1");
        assert_eq!(queued[0].channel_id, "c1");
        assert_eq!(queued[0].user_id, "u2");
        assert_eq!(queued[0].emoji_name, "tada");
        assert_eq!(queued[0].message, "ship it", "the notification quotes the message reacted to");
    }

    /// Someone else's message, and this user's own reaction, are both silent:
    /// the first isn't about them, the second is them.
    #[tokio::test]
    async fn only_reactions_from_others_on_your_own_messages_notify() {
        let account = crate::account::test_account();
        let db = &account.db;
        let client = MattermostClient::new("http://127.0.0.1:1");

        for post in [
            json!({ "id": "mine", "channel_id": "c1", "user_id": "me", "message": "mine", "create_at": 1000 }),
            json!({ "id": "theirs", "channel_id": "c1", "user_id": "u1", "message": "theirs", "create_at": 2000 }),
        ] {
            handle_event(
                &json!({ "event": "posted", "data": { "post": post.to_string() } }).to_string(),
                "me",
                &client,
                account,
            )
            .await;
        }

        for reaction in [
            json!({ "post_id": "theirs", "user_id": "u2", "emoji_name": "tada" }),
            json!({ "post_id": "mine", "user_id": "me", "emoji_name": "tada" }),
        ] {
            handle_event(
                &json!({ "event": "reaction_added", "data": { "reaction": reaction.to_string() } }).to_string(),
                "me",
                &client,
                account,
            )
            .await;
        }

        assert!(db.lock().unwrap().drain_reaction_events().unwrap().is_empty());
    }

    /// A reaction taken back before the UI's next poll must take its pending
    /// notification with it, rather than announcing something no longer there.
    #[tokio::test]
    async fn taking_a_reaction_back_drops_its_queued_notification() {
        let account = crate::account::test_account();
        let db = &account.db;
        let client = MattermostClient::new("http://127.0.0.1:1");

        let post = json!({
            "id": "p1", "channel_id": "c1", "user_id": "me", "message": "ship it", "create_at": 1000
        });
        handle_event(
            &json!({ "event": "posted", "data": { "post": post.to_string() } }).to_string(),
            "me",
            &client,
            account,
        )
        .await;

        let reaction = json!({ "post_id": "p1", "user_id": "u2", "emoji_name": "tada" });
        for event in ["reaction_added", "reaction_removed"] {
            handle_event(
                &json!({ "event": event, "data": { "reaction": reaction.to_string() } }).to_string(),
                "me",
                &client,
                account,
            )
            .await;
        }

        assert!(db.lock().unwrap().drain_reaction_events().unwrap().is_empty());
    }

    #[tokio::test]
    async fn handle_event_applies_a_deletion() {
        let account = crate::account::test_account();
        let db = &account.db;
        let client = MattermostClient::new("http://127.0.0.1:1");

        let post = json!({
            "id": "p1", "channel_id": "c1", "user_id": "u1", "message": "oops", "create_at": 1000
        });
        handle_event(
            &json!({ "event": "posted", "data": { "post": post.to_string() } }).to_string(),
            "me",
            &client,
            account,
        )
        .await;
        assert_eq!(db.lock().unwrap().cached_posts_for_channel("c1").unwrap().len(), 1);

        handle_event(
            &json!({ "event": "post_deleted", "data": { "post": post.to_string() } }).to_string(),
            "me",
            &client,
            account,
        )
        .await;
        assert!(db.lock().unwrap().cached_posts_for_channel("c1").unwrap().is_empty());
    }

    #[tokio::test]
    async fn handle_event_queues_a_notification_for_every_message_flagging_real_mentions() {
        let account = crate::account::test_account();
        let db = &account.db;
        let client = MattermostClient::new("http://127.0.0.1:1");

        let post = json!({
            "id": "p1", "channel_id": "c1", "user_id": "u1", "message": "hey @me", "create_at": 1000
        });
        let event = json!({
            "event": "posted",
            "data": { "post": post.to_string(), "mentions": json!(["me", "someone-else"]).to_string() }
        });

        // Not mentioned — still queued, but flagged as a plain message.
        handle_event(&event.to_string(), "not-me", &client, account).await;
        let events = db.lock().unwrap().drain_mention_events().unwrap();
        assert_eq!(events.len(), 1);
        assert!(!events[0].is_mention);

        // Mentioned — queued and flagged as a real mention.
        handle_event(&event.to_string(), "me", &client, account).await;
        let events = db.lock().unwrap().drain_mention_events().unwrap();
        assert_eq!(events.len(), 1);
        assert_eq!(events[0].post_id, "p1");
        assert_eq!(events[0].message, "hey @me");
        assert!(events[0].is_mention);
    }

    /// A reply in your thread and a link to your message name nobody, so
    /// the server's `mentions` list misses them; they still count as aimed
    /// at you. The same on someone else's message stays a plain one.
    #[tokio::test]
    async fn replies_to_your_thread_and_links_to_your_message_count_as_personal() {
        let account = crate::account::test_account();
        let db = &account.db;
        let client = MattermostClient::new("http://127.0.0.1:1");

        let mine = "mmmmmmmmmmmmmmmmmmmmmmmmmm";
        let theirs = "tttttttttttttttttttttttttt";
        for (id, author) in [(mine, "me"), (theirs, "u2")] {
            let root: Post = serde_json::from_value(json!({
                "id": id, "channel_id": "c1", "user_id": author, "message": "root", "create_at": 500
            }))
            .unwrap();
            db.lock().unwrap().upsert_post(&root).unwrap();
        }

        let posted = |id: &str, root_id: &str, message: &str| {
            let post = json!({
                "id": id, "channel_id": "c1", "root_id": root_id, "user_id": "u1", "message": message, "create_at": 1000
            });
            json!({ "event": "posted", "data": { "post": post.to_string() } }).to_string()
        };
        let personal_flag = || db.lock().unwrap().drain_mention_events().unwrap()[0].is_mention;

        handle_event(&posted("p1", mine, "agreed"), "me", &client, account).await;
        assert!(personal_flag(), "a reply in a thread you started");

        handle_event(&posted("p2", theirs, "agreed"), "me", &client, account).await;
        assert!(!personal_flag(), "a reply in someone else's thread");

        handle_event(&posted("p3", "", &format!("see https://chat.example/team/pl/{mine} again")), "me", &client, account).await;
        assert!(personal_flag(), "a link to one of your messages");

        handle_event(&posted("p4", "", &format!("see https://chat.example/team/pl/{theirs}")), "me", &client, account).await;
        assert!(!personal_flag(), "a link to someone else's message");
    }

    #[test]
    fn linked_post_ids_reads_only_full_message_links() {
        let id = "abcdefghijklmnopqrstuvwxyz";
        assert_eq!(linked_post_ids(&format!("https://x/t/pl/{id}")), vec![id.to_string()]);
        assert!(linked_post_ids("https://x/t/pl/short").is_empty());
        assert!(linked_post_ids("no links here").is_empty());
    }

    #[tokio::test]
    async fn handle_event_never_queues_a_notification_for_the_users_own_post() {
        let account = crate::account::test_account();
        let db = &account.db;
        let client = MattermostClient::new("http://127.0.0.1:1");

        let post = json!({
            "id": "p1", "channel_id": "c1", "user_id": "me", "message": "hello", "create_at": 1000
        });
        let event = json!({ "event": "posted", "data": { "post": post.to_string() } });

        handle_event(&event.to_string(), "me", &client, account).await;
        assert!(db.lock().unwrap().drain_mention_events().unwrap().is_empty());
    }

    /// A database holding one team with `channel_ids`, each 10 messages
    /// long with 7 already read and 2 mentions among the rest.
    fn db_with_unread_channels(channel_ids: &[&str]) -> &'static Account {
        use crate::models::{Channel, ChannelType, Team};

        let account = crate::account::test_account();
        let db = &account.db;
        let cache = db.lock().unwrap();
        cache.upsert_team(&Team { id: "t1".into(), name: "acme".into(), display_name: "Acme".into() }).unwrap();
        for id in channel_ids {
            cache
                .upsert_channel(&Channel {
                    id: (*id).into(),
                    team_id: "t1".into(),
                    name: (*id).into(),
                    display_name: (*id).into(),
                    channel_type: ChannelType::Public,
                    total_msg_count: 10,
                    last_post_at: 0,
                    msg_count: 7,
                    mention_count: 2,
                    is_muted: false,
                    header: String::new(),
                })
                .unwrap();
        }
        drop(cache);
        account
    }

    /// A rename or a new header shows up live, and the user's read state
    /// survives: the event's counts are the channel's own totals, and taking
    /// them would mark the channel read or unread out of nowhere.
    #[tokio::test]
    async fn a_channel_update_renames_and_keeps_read_state() {
        let account = db_with_unread_channels(&["renamed", "untouched"]);
        let db = &account.db;
        let client = MattermostClient::new("http://127.0.0.1:1");
        let channel = json!({
            "id": "renamed", "team_id": "t1", "name": "renamed-url", "display_name": "Équipe projet 🎉",
            "type": "P", "header": "Nouvel en-tête", "total_msg_count": 999, "msg_count": 0,
        });
        // As the server sends it: the channel JSON-encoded inside a string.
        let event = json!({ "event": "channel_updated", "data": { "channel": channel.to_string() } });

        handle_event(&event.to_string(), "me", &client, account).await;

        let channels = db.lock().unwrap().cached_channels_for_team("t1").unwrap();
        let renamed = channels.iter().find(|c| c.id == "renamed").unwrap();
        assert_eq!(renamed.display_name, "Équipe projet 🎉");
        assert_eq!(renamed.name, "renamed-url");
        assert_eq!(renamed.header, "Nouvel en-tête");
        assert_eq!(renamed.channel_type, ChannelType::Private);
        assert_eq!((renamed.total_msg_count, renamed.msg_count, renamed.mention_count), (10, 7, 2), "read state kept");
        let untouched = channels.iter().find(|c| c.id == "untouched").unwrap();
        assert_eq!(untouched.display_name, "untouched");

        // A plain object is read too, should a server send one.
        let event = json!({ "event": "channel_updated", "data": { "channel": {
            "id": "renamed", "team_id": "t1", "name": "renamed-url", "display_name": "Encore", "type": "P",
        } } });
        handle_event(&event.to_string(), "me", &client, account).await;
        let channels = db.lock().unwrap().cached_channels_for_team("t1").unwrap();
        assert_eq!(channels.iter().find(|c| c.id == "renamed").unwrap().display_name, "Encore");
    }

    /// A channel this user is not in must not appear because the server
    /// mentioned it, and a malformed payload changes nothing.
    #[tokio::test]
    async fn a_channel_update_for_an_unknown_channel_or_garbage_changes_nothing() {
        let account = db_with_unread_channels(&["known"]);
        let db = &account.db;
        let client = MattermostClient::new("http://127.0.0.1:1");
        let stranger = json!({ "id": "stranger", "team_id": "t1", "name": "s", "display_name": "S", "type": "O" });
        handle_event(
            &json!({ "event": "channel_updated", "data": { "channel": stranger.to_string() } }).to_string(),
            "me", &client, account,
        ).await;
        handle_event(
            &json!({ "event": "channel_updated", "data": { "channel": "{not json" } }).to_string(),
            "me", &client, account,
        ).await;
        handle_event(r#"{"event":"channel_updated","data":{}}"#, "me", &client, account).await;

        let channels = db.lock().unwrap().cached_channels_for_team("t1").unwrap();
        assert_eq!(channels.len(), 1);
        assert_eq!(channels[0].display_name, "known");
    }

    /// The team's new name is cached and handed to the app once; a team this
    /// user is not in is neither cached nor passed on.
    #[tokio::test]
    async fn a_team_update_is_cached_and_handed_over_once_for_own_teams_only() {
        let account = db_with_unread_channels(&[]);
        let db = &account.db;
        let client = MattermostClient::new("http://127.0.0.1:1");
        let event = |id: &str, name: &str| {
            let team = json!({ "id": id, "name": "acme", "display_name": name, "email": "x@example.test" });
            json!({ "event": "update_team", "data": { "team": team.to_string() } }).to_string()
        };

        handle_event(&event("t1", "Acmé renommée"), "me", &client, account).await;
        handle_event(&event("other-team", "Pas la mienne"), "me", &client, account).await;

        let cached = db.lock().unwrap().cached_teams().unwrap();
        assert_eq!(cached.len(), 1);
        assert_eq!(cached[0].display_name, "Acmé renommée");
        let mine: Vec<_> = take_team_updates(account).into_iter().filter(|t| t.id == "t1" || t.id == "other-team").collect();
        assert_eq!(mine.len(), 1);
        assert_eq!(mine[0].display_name, "Acmé renommée");
        assert!(take_team_updates(account).iter().all(|t| t.id != "t1"), "a drain, not a peek");
    }

    fn read_state(db: &Mutex<Database>, channel_id: &str) -> (i64, i64) {
        let channels = db.lock().unwrap().cached_channels_for_team("t1").unwrap();
        let channel = channels.iter().find(|c| c.id == channel_id).unwrap();
        (channel.total_msg_count - channel.msg_count, channel.mention_count)
    }

    #[tokio::test]
    async fn handle_event_marks_a_channel_read_on_another_devices_view() {
        let account = db_with_unread_channels(&["c1", "c2"]);
        let db = &account.db;
        let client = MattermostClient::new("http://127.0.0.1:1");

        let event = json!({ "event": "channel_viewed", "data": { "channel_id": "c1" } });
        handle_event(&event.to_string(), "me", &client, account).await;

        assert_eq!(read_state(db, "c1"), (0, 0));
        assert_eq!(read_state(db, "c2"), (3, 2), "only the viewed channel is cleared");
    }

    #[tokio::test]
    async fn handle_event_marks_every_channel_in_a_batched_view_read() {
        let account = db_with_unread_channels(&["c1", "c2", "c3"]);
        let db = &account.db;
        let client = MattermostClient::new("http://127.0.0.1:1");

        let event = json!({
            "event": "multiple_channels_viewed",
            "data": { "channel_times": { "c1": 1_700_000_000_000i64, "c2": 1_700_000_000_000i64 } }
        });
        handle_event(&event.to_string(), "me", &client, account).await;

        assert_eq!(read_state(db, "c1"), (0, 0));
        assert_eq!(read_state(db, "c2"), (0, 0));
        assert_eq!(read_state(db, "c3"), (3, 2));
    }

    #[tokio::test]
    async fn handle_event_applies_a_mark_unread_from_another_device() {
        let account = db_with_unread_channels(&["c1"]);
        let db = &account.db;
        let client = MattermostClient::new("http://127.0.0.1:1");
        db.lock().unwrap().mark_channel_read("c1").unwrap();

        let event = json!({
            "event": "post_unread",
            "data": { "msg_count": 4, "mention_count": 1, "post_id": "p5", "last_viewed_at": 0 },
            "broadcast": { "channel_id": "c1" }
        });
        handle_event(&event.to_string(), "me", &client, account).await;

        assert_eq!(read_state(db, "c1"), (6, 1));
    }

    #[test]
    fn typing_action_message_has_the_expected_shape() {
        let msg = typing_action_message("c1", "root1");
        let value: serde_json::Value = serde_json::from_str(&msg).unwrap();
        assert_eq!(value["action"], "user_typing");
        assert_eq!(value["data"]["channel_id"], "c1");
        assert_eq!(value["data"]["parent_id"], "root1");
    }

    #[test]
    fn active_status_message_never_overrides_a_hand_picked_status() {
        let msg = active_status_message(true);
        let value: serde_json::Value = serde_json::from_str(&msg).unwrap();
        assert_eq!(value["action"], "user_update_active_status");
        assert_eq!(value["data"]["user_is_active"], true);
        assert_eq!(value["data"]["manual"], false);
    }

    #[test]
    fn stop_is_a_harmless_no_op_without_an_active_connection() {
        let _globals = TEST_GLOBALS.blocking_lock();
        // No live WebSocket in this test process, so WS_STOP stays None —
        // this just confirms that doesn't panic (e.g. logging out before
        // ever logging in, or logging out twice).
        stop(crate::account::test_account());
    }

    #[test]
    fn send_typing_is_a_harmless_no_op_without_an_active_connection() {
        // No live WebSocket in this test process, so WS_SENDER stays None —
        // this just confirms that doesn't panic (e.g. calling it while
        // logged out or offline).
        send_typing(crate::account::test_account(), "c1", "");
    }

    #[tokio::test]
    async fn handle_event_records_someone_else_typing_but_not_the_watched_users_own() {
        let account = crate::account::test_account();
        let db = &account.db;
        let client = MattermostClient::new("http://127.0.0.1:1");

        let event = json!({
            "event": "typing",
            "data": { "parent_id": "", "user_id": "someone-else" },
            "broadcast": { "channel_id": "c1" }
        });
        handle_event(&event.to_string(), "me", &client, account).await;

        let typing = db.lock().unwrap().typing_users_for_channel("c1", 9_999_999_999_999, i64::MAX).unwrap();
        assert_eq!(typing, vec!["someone-else".to_string()]);

        // The watched user's own typing (echoed back, if it ever is) must not be recorded.
        let own_event = json!({
            "event": "typing",
            "data": { "parent_id": "", "user_id": "me" },
            "broadcast": { "channel_id": "c1" }
        });
        handle_event(&own_event.to_string(), "me", &client, account).await;
        let typing = db.lock().unwrap().typing_users_for_channel("c1", 9_999_999_999_999, i64::MAX).unwrap();
        assert_eq!(typing, vec!["someone-else".to_string()]);
    }

    /// Mattermost announces a pin — and an unpin — as a `post_edited` event
    /// whose only difference is the flag. It has to reach the cache, or a
    /// colleague pinning a message never shows up until the channel is reopened.
    #[tokio::test]
    async fn handle_event_applies_a_pin_and_an_unpin_from_someone_else() {
        let account = crate::account::test_account();
        let db = &account.db;
        let client = MattermostClient::new("http://127.0.0.1:1");

        db.lock()
            .unwrap()
            .upsert_post(&Post {
                id: "p1".into(),
                channel_id: "c1".into(),
                root_id: "".into(),
                user_id: "u1".into(),
                message: "worth keeping".into(),
                create_at: 1000,
                reply_count: 0,
                edit_at: 0,
                is_pinned: false,
                metadata: Default::default(),
            })
            .unwrap();

        let pinned = json!({
            "id": "p1", "channel_id": "c1", "user_id": "u1",
            "message": "worth keeping", "create_at": 1000, "is_pinned": true
        });
        handle_event(
            &json!({ "event": "post_edited", "data": { "post": pinned.to_string() } }).to_string(),
            "me",
            &client,
            account,
        )
        .await;
        assert_eq!(db.lock().unwrap().cached_pinned_posts("c1").unwrap().len(), 1, "the pin must reach the cache");

        // An unpin arrives with the flag simply absent — the server omits a false one.
        let unpinned = json!({
            "id": "p1", "channel_id": "c1", "user_id": "u1", "message": "worth keeping", "create_at": 1000
        });
        handle_event(
            &json!({ "event": "post_edited", "data": { "post": unpinned.to_string() } }).to_string(),
            "me",
            &client,
            account,
        )
        .await;
        assert!(db.lock().unwrap().cached_pinned_posts("c1").unwrap().is_empty(), "and so must the unpin");
    }

    /// A local WebSocket server that completes the handshake and reads the
    /// authentication challenge, then hands the socket to `then`.
    async fn local_ws_server<F, Fut>(then: F) -> (String, tokio::task::JoinHandle<()>)
    where
        F: FnOnce(tokio_tungstenite::WebSocketStream<tokio::net::TcpStream>) -> Fut + Send + 'static,
        Fut: std::future::Future<Output = ()> + Send,
    {
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let url = format!("http://{}", listener.local_addr().unwrap());
        let server = tokio::spawn(async move {
            let (tcp, _) = listener.accept().await.unwrap();
            let mut ws = tokio_tungstenite::accept_async(tcp).await.unwrap();
            let auth = ws.next().await;
            assert!(matches!(auth, Some(Ok(Message::Text(_)))), "the client starts with its auth challenge");
            then(ws).await;
        });
        (url, server)
    }

    /// What a laptop waking up leaves behind: a socket that still takes
    /// writes, from a server that will never answer again. Waiting on the
    /// read forever silently ended live messages and notifications; the
    /// silence has to be noticed and the connection given up, so that the
    /// reconnect loop opens a new one.
    #[tokio::test]
    async fn a_connection_the_server_stopped_answering_is_given_up() {
        let _globals = TEST_GLOBALS.lock().await;
        let (url, server) = local_ws_server(|ws| async move {
            // Holds the socket open without ever reading from it again, so
            // the client's pings go unanswered.
            tokio::time::sleep(Duration::from_secs(30)).await;
            drop(ws);
        })
        .await;
        let account = crate::account::test_account();

        let started = std::time::Instant::now();
        let generation = account.live.generation.load(Ordering::SeqCst);
        let outcome = tokio::time::timeout(
            Duration::from_secs(10),
            run(url, "tok".into(), "me".into(), account, false, generation),
        )
        .await
        .expect("a silent server must not hold the connection forever");

        assert!(matches!(outcome, Ok(Ended::Dropped)), "a dead link is a drop, to be reconnected: {outcome:?}");
        assert!(started.elapsed() >= SILENCE_LIMIT, "not before the server had its chance to answer");
        server.abort();
    }

    /// The connection a logout (or a newer login) overtook while it was
    /// still opening: it must close again at once instead of running on
    /// under the old token, and leave the slots to whoever holds them now.
    #[tokio::test]
    async fn a_connection_that_opens_after_being_superseded_closes_at_once() {
        let _globals = TEST_GLOBALS.lock().await;
        let (url, server) = local_ws_server(|mut ws| async move {
            let next = tokio::time::timeout(Duration::from_secs(5), ws.next()).await;
            assert!(
                matches!(next, Ok(Some(Ok(Message::Close(_)))) | Ok(None) | Ok(Some(Err(_)))),
                "the superseded client must close, not stay connected"
            );
        })
        .await;
        let account = crate::account::test_account();

        let stale_generation = account.live.generation.load(Ordering::SeqCst).wrapping_add(1000);
        let outcome = tokio::time::timeout(
            Duration::from_secs(5),
            run(url, "tok".into(), "me".into(), account, false, stale_generation),
        )
        .await
        .expect("a superseded connection must return straight away");

        assert!(matches!(outcome, Ok(Ended::ByRequest)), "superseded is not a drop: no reconnect");
        server.await.expect("the server saw the client close");
    }

    /// An old connection winding down must not empty a slot a newer one
    /// has filled meanwhile — logout would then have no way to reach it.
    #[test]
    fn an_old_connection_leaves_a_newer_ones_slot_alone() {
        let slot_m: Mutex<Option<mpsc::UnboundedSender<()>>> = Mutex::new(None);
        let (old, _old_rx) = mpsc::unbounded_channel::<()>();
        let (new, _new_rx) = mpsc::unbounded_channel::<()>();

        *slot(&slot_m) = Some(new.clone());
        clear_if_ours(&slot_m, &old);
        assert!(slot(&slot_m).as_ref().is_some_and(|s| s.same_channel(&new)), "the newer sender stays");

        clear_if_ours(&slot_m, &new);
        assert!(slot(&slot_m).is_none(), "its own sender is cleared");
    }

    /// A connection that opens and is closed straight away is what a refused
    /// session token looks like. It must not send the backoff back to one
    /// second each time; one that ran for a while is a real connection that
    /// dropped, and gets the quick retry.
    #[test]
    fn a_connection_that_is_closed_at_once_does_not_reset_the_reconnect_delay() {
        let long_delay = Duration::from_secs(16);
        assert_eq!(backoff_after_drop(long_delay, Duration::from_millis(300)), long_delay);
        assert_eq!(backoff_after_drop(long_delay, HEALTHY_CONNECTION - Duration::from_secs(1)), long_delay);
        assert_eq!(backoff_after_drop(long_delay, HEALTHY_CONNECTION), RECONNECT_MIN);
        assert_eq!(backoff_after_drop(long_delay, Duration::from_secs(3600)), RECONNECT_MIN);
    }

    /// A group created just to send this user a message: the notification
    /// fired, but the group never reached the sidebar, which only lists
    /// cached channels. The channel, its members and their names all have to
    /// land in the cache for the sidebar's cache-only repaint to show it.
    #[tokio::test]
    async fn a_message_in_a_group_never_seen_caches_the_group_and_its_members() {
        use wiremock::matchers::{method, path};
        use wiremock::{Mock, MockServer, ResponseTemplate};

        let server = MockServer::start().await;
        Mock::given(method("GET"))
            .and(path("/api/v4/channels/gm1"))
            .respond_with(ResponseTemplate::new(200).set_body_json(json!({
                "id": "gm1", "team_id": "", "name": "abc", "display_name": "u1, u2, me",
                "type": "G", "total_msg_count": 1, "last_post_at": 1000
            })))
            .mount(&server)
            .await;
        Mock::given(method("GET"))
            .and(path("/api/v4/channels/gm1/members/me"))
            .respond_with(ResponseTemplate::new(200).set_body_json(json!({
                "channel_id": "gm1", "msg_count": 0, "mention_count": 0
            })))
            .mount(&server)
            .await;
        Mock::given(method("GET"))
            .and(path("/api/v4/channels/gm1/members"))
            .respond_with(ResponseTemplate::new(200).set_body_json(json!([
                { "user_id": "u1" }, { "user_id": "u2" }, { "user_id": "me" }
            ])))
            .mount(&server)
            .await;
        Mock::given(method("POST"))
            .and(path("/api/v4/users/ids"))
            .respond_with(ResponseTemplate::new(200).set_body_json(json!([
                { "id": "u1", "username": "alice" },
                { "id": "u2", "username": "bob" },
                { "id": "me", "username": "me" }
            ])))
            .mount(&server)
            .await;

        let account = crate::account::test_account();
        let db = &account.db;
        let client = MattermostClient::new(server.uri());
        let post = json!({
            "id": "p1", "channel_id": "gm1", "user_id": "u1", "message": "hello all", "create_at": 1000
        });
        handle_event(
            &json!({ "event": "posted", "data": { "post": post.to_string() } }).to_string(),
            "me",
            &client,
            account,
        )
        .await;

        // The fetch runs in the background, off the read loop: wait for it.
        for _ in 0..500 {
            if !db.lock().unwrap().cached_channels_for_team("t1").unwrap().is_empty() {
                break;
            }
            tokio::time::sleep(Duration::from_millis(10)).await;
        }

        let cache = db.lock().unwrap();
        let channels = cache.cached_channels_for_team("t1").unwrap();
        assert_eq!(channels.len(), 1);
        assert_eq!(channels[0].channel_type, ChannelType::Group);
        // The server's count already includes this message, and it's unread.
        assert_eq!(channels[0].total_msg_count, 1);
        assert_eq!(channels[0].msg_count, 0);
        assert_eq!(cache.cached_channel_participants("gm1").unwrap().len(), 3);
        assert!(cache.cached_user("u2").unwrap().is_some());
    }
}
