//! One saved server, as the core sees it: its own cache database, its own
//! folders of fetched files, its own live connection and the queues that go
//! with it. Several stay open at once — every saved server keeps its
//! connection up, so a mention on one shows up while another is on screen.
//!
//! Before this, all of that was one set of process-wide statics, and signing
//! in to a second server emptied the first one's cache.
//!
//! An account is named by an id the app picks when the server is added. It
//! becomes a folder name, so only short lowercase ASCII letters and digits
//! are accepted: nothing the app (or anything that wrote its settings file)
//! hands over can climb out of the accounts folder.

use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Mutex, MutexGuard, OnceLock, PoisonError};

use crate::db::Database;

/// Longest account id accepted. The app uses 16 random hex digits.
const MAX_ID_LEN: usize = 32;

pub struct Account {
    /// The account's folder: its cache file, and the folders of files fetched
    /// with it. None for the scratch account (see `scratch`), which keeps
    /// nothing on disk.
    dir: Option<PathBuf>,
    pub db: Mutex<Database>,
    /// The live connection's state — see `ws`.
    pub(crate) live: crate::ws::Live,
    /// Channels checked for a hole (see `dispatch::fetch_channel_posts`),
    /// with the `ws::connection_count` they were checked under.
    pub(crate) checked_channels: Mutex<HashMap<String, u64>>,
    /// Set when SQLite reports this account's cache file damaged — see
    /// `recover_if_damaged`. Kept out of the database's lock on purpose: it
    /// is set from error paths that may run while that lock is held.
    damage_seen: AtomicBool,
    /// How many times this account's cache was replaced during the session.
    /// The UI compares it from one poll to the next: a change means the cache
    /// is empty again and everything on screen must be fetched anew.
    cache_resets: AtomicU64,
}

impl Account {
    fn new(dir: Option<PathBuf>, db: Database) -> Self {
        Self {
            dir,
            db: Mutex::new(db),
            live: crate::ws::Live::default(),
            checked_channels: Mutex::new(HashMap::new()),
            damage_seen: AtomicBool::new(false),
            cache_resets: AtomicU64::new(0),
        }
    }

    /// An account with an in-memory cache and no folder, for requests that
    /// name no account (the update check, which runs before anyone signs in)
    /// and for unit tests.
    pub fn in_memory() -> rusqlite::Result<Self> {
        Ok(Self::with_database(Database::open_in_memory()?))
    }

    /// An account around a database opened elsewhere, with no folder of its
    /// own — for the measuring programs in `examples/` and for unit tests.
    pub fn with_database(db: Database) -> Self {
        Self::new(None, db)
    }

    pub(crate) fn checked_channels(&self) -> MutexGuard<'_, HashMap<String, u64>> {
        self.checked_channels.lock().unwrap_or_else(PoisonError::into_inner)
    }

    /// One of this account's folders of fetched files. The scratch account
    /// has none, and gets a folder under the system's temporary one that
    /// nothing is ever written to by a real request (they all name an
    /// account).
    fn files_dir(&self, name: &str) -> PathBuf {
        match &self.dir {
            Some(dir) => dir.join(name),
            None => std::env::temp_dir().join("almatter-scratch").join(name),
        }
    }

    /// Cached custom-emoji images, one file per emoji id — disk rather than
    /// the SQLite cache, since the FFI boundary is JSON and images are much
    /// cheaper to hand over as a file path than as base64.
    pub fn emoji_image_dir(&self) -> PathBuf {
        self.files_dir("emoji")
    }

    /// Downloaded message attachments, one subfolder per file id (so the
    /// original filename — extension included, which matters for the OS to
    /// know how to open it — can be kept as-is without name collisions
    /// between different attachments that happen to share a filename).
    pub fn downloads_dir(&self) -> PathBuf {
        self.files_dir("files")
    }

    /// Cached user avatar images, one file per user id.
    pub fn avatar_image_dir(&self) -> PathBuf {
        self.files_dir("avatars")
    }

    /// Cached link-preview images, one file per (hashed) source URL.
    pub fn link_preview_image_dir(&self) -> PathBuf {
        self.files_dir("link-previews")
    }

    /// Cached attachment thumbnails, one file per file id — the server's own
    /// preview picture of an attached image, not the attachment itself.
    pub fn file_preview_image_dir(&self) -> PathBuf {
        self.files_dir("file-previews")
    }

    /// The folders emptied along with the database when another user signs
    /// in to this account's server.
    pub fn file_dirs(&self) -> [PathBuf; 5] {
        [
            self.downloads_dir(),
            self.file_preview_image_dir(),
            self.avatar_image_dir(),
            self.emoji_image_dir(),
            self.link_preview_image_dir(),
        ]
    }

    /// Takes note of a failed cache call. Only SQLite's verdict that the
    /// file itself is damaged counts; anything else (a busy file, a full
    /// disk, a query error) is left to the caller.
    pub fn note_error(&self, error: &rusqlite::Error) {
        if crate::db::is_damaged_file(error) {
            self.damage_seen.store(true, Ordering::SeqCst);
        }
    }

    pub fn cache_resets(&self) -> u64 {
        self.cache_resets.load(Ordering::SeqCst)
    }

    /// Replaces the cache file if a call found it damaged since the last
    /// time, and returns whether it did — see `db::replace_damaged`. Takes
    /// the lock: must not be called while holding it.
    pub fn recover_if_damaged(&self) -> bool {
        if !self.damage_seen.load(Ordering::SeqCst) {
            return false;
        }
        if !crate::db::replace_damaged(&self.db) {
            return false;
        }
        // Errors noted against the old file while this was waiting for the
        // lock say nothing about the new one.
        self.damage_seen.store(false, Ordering::SeqCst);
        self.cache_resets.fetch_add(1, Ordering::SeqCst);
        true
    }
}

/// Whether `id` may name an account (and so a folder).
pub fn is_valid_id(id: &str) -> bool {
    !id.is_empty() && id.len() <= MAX_ID_LEN && id.bytes().all(|b| b.is_ascii_lowercase() || b.is_ascii_digit())
}

/// The accounts opened during this run. Each is leaked on purpose: the live
/// connection's tasks and every request hold a plain `&'static` to theirs,
/// and a run opens a handful at most. A removed one is taken out of the map
/// and its database closed (`remove`), leaving only the small struct behind.
fn registry() -> MutexGuard<'static, HashMap<String, &'static Account>> {
    static ACCOUNTS: OnceLock<Mutex<HashMap<String, &'static Account>>> = OnceLock::new();
    ACCOUNTS.get_or_init(|| Mutex::new(HashMap::new())).lock().unwrap_or_else(PoisonError::into_inner)
}

/// The account `id`, opened on first use: its folder created, its cache
/// database opened (or replaced if damaged). Left unopened on failure, so a
/// later call can retry.
pub fn get(id: &str) -> Result<&'static Account, String> {
    if !is_valid_id(id) {
        return Err("invalid account id".to_string());
    }
    let mut accounts = registry();
    if let Some(account) = accounts.get(id) {
        return Ok(account);
    }
    let dir = crate::db::accounts_dir().join(id);
    crate::db::adopt_single_account_data(&dir);
    crate::db::make_private(&dir);
    let db = Database::open_or_replace(&dir.join("cache.sqlite3"))
        .map_err(|e| format!("failed to open the local cache database: {e}"))?;
    let account: &'static Account = Box::leak(Box::new(Account::new(Some(dir), db)));
    accounts.insert(id.to_string(), account);
    Ok(account)
}

/// The account for requests that name none — see `Account::in_memory`.
pub fn scratch() -> Result<&'static Account, String> {
    static SCRATCH: OnceLock<&'static Account> = OnceLock::new();
    if let Some(account) = SCRATCH.get() {
        return Ok(account);
    }
    let account = Account::in_memory().map_err(|e| format!("failed to open the local cache database: {e}"))?;
    Ok(SCRATCH.get_or_init(|| Box::leak(Box::new(account))))
}

/// Forgets the account `id` for good: its live connection stopped, its
/// cache closed, its folder deleted — what removing a server from the app
/// does. Safe to call for an account never opened in this run, or already
/// gone.
pub fn remove(id: &str) -> Result<(), String> {
    if !is_valid_id(id) {
        return Err("invalid account id".to_string());
    }
    if let Some(account) = registry().remove(id) {
        crate::ws::stop(account);
        // Closes the file (Windows will not delete one something holds
        // open). Anything still running for this account — a request in
        // flight, the connection winding down — writes into memory instead.
        if let Ok(in_memory) = Database::open_in_memory() {
            drop(std::mem::replace(&mut *crate::db::lock(&account.db), in_memory));
        }
    }
    let dir = crate::db::accounts_dir().join(id);
    if cfg!(test) {
        return Ok(());
    }
    match std::fs::remove_dir_all(&dir) {
        Ok(()) => Ok(()),
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(()),
        Err(e) => Err(format!("could not delete the server's local data: {e}")),
    }
}

#[cfg(test)]
pub(crate) fn test_account() -> &'static Account {
    Box::leak(Box::new(Account::in_memory().expect("in-memory db")))
}


#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ids_cannot_name_another_folder() {
        assert!(is_valid_id("a1b2c3d4e5f60718"));
        for bad in ["", "..", "../x", "a/b", "a\\b", "A1", "a b", "é", "c:", &"a".repeat(33)] {
            assert!(!is_valid_id(bad), "{bad:?} must be refused");
        }
        assert!(get("../escape").is_err());
        assert!(remove("..").is_err());
    }

    /// Two saved servers share nothing: what one caches, and what its live
    /// connection queues for the UI, the other never sees.
    #[tokio::test]
    async fn two_accounts_keep_their_caches_and_queues_apart() {
        let first = test_account();
        let second = test_account();
        crate::db::lock(&first.db)
            .upsert_team(&crate::models::Team { id: "t1".into(), name: "a".into(), display_name: "A".into() })
            .unwrap();
        assert!(crate::db::lock(&second.db).cached_teams().unwrap().is_empty());

        let client = crate::api::MattermostClient::new("http://127.0.0.1:1");
        let event = serde_json::json!({ "event": "status_change", "data": { "user_id": "u1", "status": "away" } });
        crate::ws::handle_event_for_tests(&event.to_string(), "me", &client, first).await;
        assert!(crate::ws::take_status_changes(second).is_empty());
        assert_eq!(crate::ws::take_status_changes(first).len(), 1);

        first.note_error(&rusqlite::Error::SqliteFailure(rusqlite::ffi::Error::new(rusqlite::ffi::SQLITE_CORRUPT), None));
        assert!(!second.recover_if_damaged(), "damage on one cache says nothing about the other");
    }

    /// A request names its account; one naming a malformed one is refused
    /// before anything is opened, and one naming none still runs (on an
    /// empty cache) for the requests that need no account.
    #[tokio::test]
    async fn requests_are_routed_by_their_account_field() {
        let refused = crate::dispatch::dispatch(r#"{"account":"../x","command":"get_cached_teams"}"#).await;
        assert!(refused.contains(r#""ok":false"#) && refused.contains("invalid account id"), "{refused}");
        let anonymous = crate::dispatch::dispatch(r#"{"command":"get_cached_teams"}"#).await;
        assert!(anonymous.contains(r#""ok":true"#), "{anonymous}");
    }
}
